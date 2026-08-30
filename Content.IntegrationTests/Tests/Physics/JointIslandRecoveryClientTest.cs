#nullable enable
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Shared.Mind;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Players;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests.Physics;

/// <summary>
/// <para>
///     Client-side counterpart of <see cref="JointIslandRecoveryTest"/>. The client only simulates <i>predicted</i>
///     bodies: the local player, whatever it pulls, and anything jointed to those. On a live client the bad joint end
///     usually comes from a joint/relay state whose NetEntity is outside PVS and resolves to <c>EntityUid.Invalid</c>;
///     here the client relays the pulled mob's joint onto an entity without physics itself.
/// </para>
/// <para>
///     Once the client's island builder is poisoned the player's body is never integrated locally again, so the
///     player only moves when a server state arrives ("walking on ice"), while the server keeps simulating fine.
/// </para>
/// </summary>
[TestOf(typeof(SharedPhysicsSystem))]
public sealed class JointIslandRecoveryClientTest : GameTest
{
    private static readonly EntProtoId MobHuman = "MobHuman";

    [Test]
    public async Task ClientBadJointEndDoesNotPermanentlyBreakSolver()
    {
        var map = await Pair.CreateTestMap();
        var sPhysics = Server.System<SharedPhysicsSystem>();
        var sPulling = Server.System<PullingSystem>();
        var sXforms = Server.System<SharedTransformSystem>();
        var cPlayerMan = Client.ResolveDependency<Robust.Client.Player.IPlayerManager>();
        var frameTime = (float) SGameTiming.TickPeriod.TotalSeconds;

        Assert.That(ServerSession, Is.Not.Null, "No player session");

        var player = EntityUid.Invalid;
        var pullable = EntityUid.Invalid;
        var noPhysics = EntityUid.Invalid;

        await Server.WaitPost(() =>
        {
            SEntMan.System<SharedMindSystem>().WipeMind(ServerSession!.ContentData()?.Mind);
            player = SEntMan.SpawnEntity(MobHuman, map.GridCoords);
            pullable = SEntMan.SpawnEntity(MobHuman, map.GridCoords.Offset(new Vector2(1, 0)));
            noPhysics = SEntMan.SpawnEntity(null, map.GridCoords.Offset(new Vector2(0, 3)));
            Server.PlayerMan.SetAttachedEntity(ServerSession!, player);
        });

        await Server.WaitAssertion(() =>
        {
            Assert.That(sPulling.TryStartPull(player, pullable), $"{player} failed to start pulling {pullable}");
        });

        // Let the client attach and receive everything. Client entity systems only exist once it is in-game.
        await Pair.RunTicksSync(5);
        var cPhysics = Client.System<Robust.Client.Physics.PhysicsSystem>();
        var cJoints = Client.System<Robust.Client.Physics.JointSystem>();
        var cXforms = Client.System<Robust.Client.GameObjects.TransformSystem>();

        var cPlayer = CEntMan.GetEntity(SEntMan.GetNetEntity(player));
        var cPullable = CEntMan.GetEntity(SEntMan.GetNetEntity(pullable));
        var cNoPhysics = CEntMan.GetEntity(SEntMan.GetNetEntity(noPhysics));

        await Client.WaitAssertion(() =>
        {
            Assert.That(cPlayerMan.LocalEntity, Is.EqualTo(cPlayer));
            Assert.That(CEntMan.HasComponent<PhysicsComponent>(cNoPhysics), Is.False);
            Assert.That(CEntMan.GetComponent<PullableComponent>(cPullable).PullJointId, Is.Not.Null);
            // Both ends of the pull joint are predicted, i.e. simulated locally.
            Assert.That(CEntMan.GetComponent<PhysicsComponent>(cPlayer).Predict, Is.True, "Player is not predicted");
            Assert.That(CEntMan.GetComponent<PhysicsComponent>(cPullable).Predict, Is.True, "Pulled mob is not predicted");
        });

        // Poison the client only. The server is never touched. Outside of a state application the client is always
        // "in prediction", so a manual physics update simulates exactly the predicted bodies like a real client tick.
        Pair.ClientLogHandler.JudgeLog += IgnorePhysicsErrors;
        try
        {
            await Client.WaitAssertion(() =>
            {
                cJoints.SetRelay(cPullable, cNoPhysics);

                // The island builder only visits awake bodies, and mobs at rest fall asleep quickly.
                cPhysics.WakeBody(cPlayer);
                cPhysics.WakeBody(cPullable);
                Assert.That(CEntMan.GetComponent<PhysicsComponent>(cPlayer).Awake, "Player is asleep");
                Assert.That(CEntMan.GetComponent<PhysicsComponent>(cPullable).Awake, "Pulled mob is asleep");

                try
                {
                    cPhysics.Update(frameTime);
                }
                catch (Exception)
                {
                    // Swallowed, like EntitySystemManager.TickUpdate does on live clients.
                }
            });
        }
        finally
        {
            Pair.ClientLogHandler.JudgeLog -= IgnorePhysicsErrors;
        }

        // Bad relay gone again on the client; the joint itself is healthy.
        await Client.WaitPost(() => cJoints.SetRelay(cPullable, null));

        // The server is unaffected and keeps integrating the player...
        var sStart = Vector2.Zero;
        await Server.WaitAssertion(() =>
        {
            sPhysics.SetLinearVelocity(player, new Vector2(2f, 0f));
            sStart = sXforms.GetWorldPosition(player);
            for (var i = 0; i < 5; i++)
            {
                sPhysics.Update(frameTime);
            }

            Assert.That(sXforms.GetWorldPosition(player).X, Is.GreaterThan(sStart.X + 0.05f), "Server solver is stuck?");
        });

        // ...and so must the client, or the player only moves when a server state arrives.
        var cStart = Vector2.Zero;
        await Client.WaitAssertion(() =>
        {
            cPhysics.SetLinearVelocity(cPlayer, new Vector2(2f, 0f));
            cStart = cXforms.GetWorldPosition(cPlayer);

            for (var i = 0; i < 5; i++)
            {
                Assert.DoesNotThrow(() => cPhysics.Update(frameTime),
                    $"Client physics update {i} still throws after the bad relay was removed: the client island builder is stuck.");
            }

            var cBody = CEntMan.GetComponent<PhysicsComponent>(cPlayer);
            Assert.That(cXforms.GetWorldPosition(cPlayer).X, Is.GreaterThan(cStart.X + 0.05f),
                $"Client did not integrate the player locally after the bad relay was removed: client physics is dead. vel={cBody.LinearVelocity} awake={cBody.Awake} predict={cBody.Predict}");
        });

        // Normal networked ticks are healthy afterwards.
        await Pair.RunTicksSync(5);

        await Server.WaitPost(() =>
        {
            Server.PlayerMan.SetAttachedEntity(ServerSession!, null);
            SEntMan.DeleteEntity(player);
            SEntMan.DeleteEntity(pullable);
            SEntMan.DeleteEntity(noPhysics);
        });
        await Pair.RunTicksSync(2);
    }

    private static bool IgnorePhysicsErrors(string sawmill, Serilog.Events.LogEvent _) => sawmill is "system.physics" or "resolve";
}
