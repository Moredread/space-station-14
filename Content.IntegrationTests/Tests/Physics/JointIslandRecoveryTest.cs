#nullable enable
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests.Physics;

/// <summary>
/// <para>
///     Regression test for the physics island builder being permanently poisoned by a single joint whose (relayed)
///     end has no <see cref="PhysicsComponent"/>. Content feeds such joints to the engine in a few ways: a grappling
///     hook relayed onto a grid without physics (planets), a pull joint whose other end is outside PVS on the client
///     (<c>EntityUid.Invalid</c>), etc.
/// </para>
/// <para>
///     RobustToolbox #6871 (v289.0.0) turned the island-joint scratch list into a field that is only cleared
///     <i>after</i> the body lookup that throws. Once one bad joint has been seen the stale copy is re-visited on
///     every later tick, the solver throws before integrating anything, and — because the exception is swallowed by
///     <c>EXCEPTION_TOLERANCE</c> on live servers — nothing on the map ever moves again, even after the offending
///     joint is gone. This test emulates that tolerance by calling the physics update directly and swallowing the
///     first throw, then checks that the solver recovers once the bad joint is removed.
/// </para>
/// </summary>
[TestOf(typeof(SharedPhysicsSystem))]
public sealed class JointIslandRecoveryTest : GameTest
{
    private static readonly EntProtoId MobHuman = "MobHuman";

    public override PoolSettings PoolSettings => PsDisconnected;

    [Test]
    public async Task BadJointEndDoesNotPermanentlyBreakSolver()
    {
        var map = await Pair.CreateTestMap();
        var physics = Server.System<SharedPhysicsSystem>();
        var joints = Server.System<SharedJointSystem>();
        var fixtures = Server.System<FixtureSystem>();
        var pulling = Server.System<PullingSystem>();
        var xforms = Server.System<SharedTransformSystem>();
        var frameTime = (float) SGameTiming.TickPeriod.TotalSeconds;

        var puller = EntityUid.Invalid;
        var pullable = EntityUid.Invalid;
        var freeBody = EntityUid.Invalid;
        var noPhysics = EntityUid.Invalid;

        await Server.WaitPost(() =>
        {
            puller = SEntMan.SpawnEntity(MobHuman, map.GridCoords);
            pullable = SEntMan.SpawnEntity(MobHuman, map.GridCoords.Offset(new Vector2(1, 0)));

            // Stands in for a physics-less relay target, e.g. a planet grid.
            noPhysics = SEntMan.SpawnEntity(null, map.GridCoords.Offset(new Vector2(0, 3)));

            // A dynamic body that is not part of any joint. Whether it moves tells us whether the solver still runs.
            freeBody = SEntMan.SpawnEntity(null, map.GridCoords.Offset(new Vector2(0, -3)));
            var body = SEntMan.AddComponent<PhysicsComponent>(freeBody);
            fixtures.TryCreateFixture(freeBody, new PhysShapeCircle(0.3f), "fix1", collisionLayer: 1, collisionMask: 1, body: body);
            physics.SetBodyType(freeBody, BodyType.Dynamic, body: body);
            physics.SetCanCollide(freeBody, true, body: body);
        });

        // Content path: one mob grabs/pulls another, which creates a distance joint between them.
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<PhysicsComponent>(noPhysics), Is.False);
            Assert.That(pulling.TryStartPull(puller, pullable), $"{puller} failed to start pulling {pullable}");
            Assert.That(SEntMan.GetComponent<PullableComponent>(pullable).PullJointId, Is.Not.Null);
        });

        // Sanity: the world ticks fine with a healthy joint.
        await Server.WaitRunTicks(2);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<PullerComponent>(puller).Pulling, Is.EqualTo(pullable));
        });

        // Now relay the pulled mob's joints onto an entity without physics. This is the same shape as
        // SharedGrapplingGunSystem relaying a hook onto a grid that has no PhysicsComponent.
        // Error logs about the physics-less entity are expected while the bad joint exists.
        Pair.ServerLogHandler.JudgeLog += IgnorePhysicsErrors;
        try
        {
            // Emulate EXCEPTION_TOLERANCE (Release builds): run the physics update directly and swallow whatever it
            // throws. Whether the engine throws here or logs and skips the joint is an implementation detail;
            // recovery afterwards is what matters.
            await Server.WaitAssertion(() =>
            {
                joints.SetRelay(pullable, noPhysics);

                // The island builder only visits awake bodies, and mobs at rest fall asleep quickly.
                physics.WakeBody(puller);
                physics.WakeBody(pullable);
                Assert.That(SEntMan.GetComponent<PhysicsComponent>(puller).Awake, "Puller is asleep");
                Assert.That(SEntMan.GetComponent<PhysicsComponent>(pullable).Awake, "Pulled mob is asleep");

                try
                {
                    physics.Update(frameTime);
                }
                catch (Exception)
                {
                    // Swallowed, like EntitySystemManager.TickUpdate does on live servers.
                }
            });
        }
        finally
        {
            Pair.ServerLogHandler.JudgeLog -= IgnorePhysicsErrors;
        }

        // Remove the bad state entirely: no relay, no joint.
        await Server.WaitAssertion(() =>
        {
            joints.SetRelay(pullable, null);
            Assert.That(pulling.TryStopPull(pullable, SEntMan.GetComponent<PullableComponent>(pullable)));
            Assert.That(SEntMan.GetComponent<PullerComponent>(puller).Pulling, Is.Null);
            Assert.That(SEntMan.GetComponent<PullableComponent>(pullable).PullJointId, Is.Null);
        });

        // With no bad joint left in the world, the solver must run again and move things.
        var start = Vector2.Zero;
        await Server.WaitAssertion(() =>
        {
            physics.SetLinearVelocity(freeBody, new Vector2(2f, 0f));
            start = xforms.GetWorldPosition(freeBody);

            for (var i = 0; i < 5; i++)
            {
                Assert.DoesNotThrow(() => physics.Update(frameTime),
                    $"Physics update {i} still throws after the bad joint was removed: the island builder is stuck.");
            }

            Assert.That(xforms.GetWorldPosition(freeBody).X, Is.GreaterThan(start.X + 0.05f),
                "Free body did not move after the bad joint was removed: the solver is stuck.");
        });

        // And the ordinary tick loop is healthy too. Content's tile friction damps the body quickly, so give it a
        // fresh push first.
        var mid = Vector2.Zero;
        var midTick = GameTick.Zero;
        var midInfo = "";
        await Server.WaitAssertion(() =>
        {
            physics.SetLinearVelocity(freeBody, new Vector2(2f, 0f));
            mid = xforms.GetWorldPosition(freeBody);
            midTick = SGameTiming.CurTick;
            midInfo = Describe(SEntMan.GetComponent<PhysicsComponent>(freeBody));
        });
        await Server.WaitRunTicks(5);
        await Server.WaitAssertion(() =>
        {
            var body = SEntMan.GetComponent<PhysicsComponent>(freeBody);
            Assert.That(xforms.GetWorldPosition(freeBody).X, Is.GreaterThan(mid.X + 0.05f),
                $"Free body stopped moving during normal ticks. before: {midInfo} tick {midTick}; after: {Describe(body)} tick {SGameTiming.CurTick}");
        });

        await Server.WaitPost(() =>
        {
            SEntMan.DeleteEntity(puller);
            SEntMan.DeleteEntity(pullable);
            SEntMan.DeleteEntity(freeBody);
            SEntMan.DeleteEntity(noPhysics);
        });
    }

    private static string Describe(PhysicsComponent body)
        => $"vel={body.LinearVelocity} damping={body.LinearDamping} awake={body.Awake} status={body.BodyStatus} canCollide={body.CanCollide} type={body.BodyType} island={body.Island}";

    private static bool IgnorePhysicsErrors(string sawmill, Serilog.Events.LogEvent _) => sawmill is "system.physics" or "resolve";
}
