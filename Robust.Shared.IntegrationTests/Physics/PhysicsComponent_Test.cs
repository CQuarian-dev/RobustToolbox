using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Timing; // LuaM
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;

namespace Robust.UnitTesting.Shared.Physics
{
    [TestFixture]
    [TestOf(typeof(PhysicsComponent))]
    internal sealed class PhysicsComponent_Test : RobustIntegrationTest
    {
        // LuaM-start
        /* LuaCorp - Validate solver deltas against a full snapshot, including missed ACKs.
           This code is licensed under AGPLv3. See AGPLv3.txt */
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task SolverVelocityDeltas(bool linear, bool angular)
        {
            var server = StartServer();
            await server.WaitIdleAsync();
            var em = server.EntMan;
            var physics = server.System<SharedPhysicsSystem>();
            EntityUid uid = default;
            PhysicsComponent body = default!;
            await server.WaitPost(() =>
            {
                server.System<SharedMapSystem>().CreateMap(out var map);
                uid = em.SpawnEntity(null, new MapCoordinates(Vector2.Zero, map));
                body = em.AddComponent<PhysicsComponent>(uid);
                var shape = new PolygonShape();
                shape.SetAsBox(0.5f, 0.5f);
                server.System<FixtureSystem>().CreateFixture(uid, "box", new Fixture(shape, 0, 0, false), body: body);
                physics.SetBodyType(uid, BodyType.Dynamic, body: body);
                physics.SetLinearDamping(uid, body, 1f);
                physics.SetAngularDamping(uid, body, 1f);
                if (linear)
                    physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
                if (angular)
                    physics.SetAngularVelocity(uid, 1f, body: body);
            });

            await server.WaitRunTicks(3);
            var baseline = server.Timing.CurTick - 1;
            PhysicsComponentState previous = default!;
            PhysicsComponentState Full() =>
                (PhysicsComponentState) em.GetComponentState(em.EventBus, body, null, GameTick.Zero)!;
            await server.WaitPost(() => previous = Full());

            // Skip two ACKs and reconstruct the latest state from the old baseline.
            await server.WaitRunTicks(3);
            await server.WaitAssertion(() =>
            {
                var transform = em.GetComponent<TransformComponent>(uid);
                var movement = (TransformComponentDeltaState) em.GetComponentState(em.EventBus, transform, null, baseline)!;
                Assert.That(movement.ChangedFields, Is.EqualTo(
                    (1UL << SharedTransformSystem.TransformLocalPositionIndex) |
                    (1UL << SharedTransformSystem.TransformLocalRotationIndex)));
                Assert.That(movement.LocalPosition, Is.EqualTo(transform.LocalPosition));
                Assert.That(movement.Rotation, Is.EqualTo(transform.LocalRotation));

                var state = em.GetComponentState(em.EventBus, body, null, baseline);
                Assert.That(state, Is.TypeOf<PhysicsComponentDeltaState>());
                var delta = (PhysicsComponentDeltaState) state!;
                var expected = (linear ? 1UL << PhysicsComponentDeltaState.LinearVelocityIndex : 0UL) |
                               (angular ? 1UL << PhysicsComponentDeltaState.AngularVelocityIndex : 0UL);
                Assert.That(delta.ChangedFields, Is.EqualTo(expected));
                var current = Full();
                var restored = delta.CreateNewFullState(previous);
                Assert.That(restored.LinearVelocity, Is.EqualTo(current.LinearVelocity));
                Assert.That(restored.AngularVelocity, Is.EqualTo(current.AngularVelocity));

                physics.SetFriction(uid, body, 0.75f);
                var combined = (PhysicsComponentDeltaState) em.GetComponentState(em.EventBus, body, null, baseline)!;
                Assert.That(combined.ChangedFields, Is.EqualTo(expected | (1UL << PhysicsComponentDeltaState.FrictionIndex)));
                Assert.That(combined.CreateNewFullState(previous).Friction, Is.EqualTo(Full().Friction));

                physics.ApplyForce(uid, Vector2.UnitX, body: body);
                var pending = em.GetComponentState(em.EventBus, body, null, baseline);
                Assert.That(pending, Is.TypeOf<PhysicsComponentState>());
                Assert.That(((PhysicsComponentState) pending!).Force, Is.EqualTo(Vector2.UnitX));
            });
            await server.WaitRunTicks(1);
            await server.WaitAssertion(() =>
            {
                var cleared = (PhysicsComponentDeltaState) em.GetComponentState(em.EventBus, body, null, baseline)!;
                Assert.That(cleared.ChangedFields & (1UL << PhysicsComponentDeltaState.ForceIndex), Is.Not.Zero);
                Assert.That(cleared.Force, Is.EqualTo(Vector2.Zero));
                em.Dirty(uid, body);
                Assert.That(em.GetComponentState(em.EventBus, body, null, baseline), Is.TypeOf<PhysicsComponentState>());
                server.CfgMan.SetCVar(Robust.Shared.CVars.AutoClearForces, false);
            });

            await server.WaitRunTicks(1);
            baseline = server.Timing.CurTick - 1;
            await server.WaitPost(() => physics.ApplyForce(uid, Vector2.UnitY, body: body));
            await server.WaitRunTicks(1);
            await server.WaitAssertion(() =>
            {
                var state = em.GetComponentState(em.EventBus, body, null, baseline);
                Assert.That(state, Is.TypeOf<PhysicsComponentState>());
                Assert.That(((PhysicsComponentState) state!).Force, Is.EqualTo(Vector2.UnitY));
            });
        }

        [Test]
        public async Task IsolatedBodiesReuseIslandScratchLists()
        {
            var server = StartServer();
            await server.WaitIdleAsync();
            var entities = server.ResolveDependency<IEntityManager>();
            var profiler = server.ResolveDependency<Robust.Shared.Profiling.ProfManager>();
            var bodies = new List<TransformComponent>();
            await server.WaitPost(() =>
            {
                server.ResolveDependency<Robust.Shared.Configuration.IConfigurationManager>()
                    .SetCVar(Robust.Shared.CVars.ProfEnabled, true);
                entities.System<SharedMapSystem>().CreateMap(out var map);
                var fixtures = entities.System<FixtureSystem>();
                var physics = entities.System<SharedPhysicsSystem>();
                for (var i = 0; i < 128; i++)
                {
                    var uid = entities.SpawnEntity(null, new MapCoordinates(new Vector2(0, i * 3), map));
                    var body = entities.AddComponent<PhysicsComponent>(uid);
                    var shape = new PolygonShape();
                    shape.SetAsBox(0.5f, 0.5f);
                    fixtures.CreateFixture(uid, "box", new Fixture(shape, 0, 0, false), body: body);
                    physics.SetBodyType(uid, BodyType.Dynamic, body: body);
                    physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
                    bodies.Add(entities.GetComponent<TransformComponent>(uid));
                }
            });

            await server.WaitRunTicks(4);
            var start = profiler.Buffer.LogWriteOffset;
            await server.WaitRunTicks(1);
            await server.WaitAssertion(() =>
            {
                foreach (var transform in bodies)
                    Assert.That(transform.LocalPosition.X, Is.GreaterThan(0f));

                var id = profiler.GetStringIdx("Build Islands");
                var loneId = profiler.GetStringIdx("Lone island bodies");
                var awakeId = profiler.GetStringIdx("Awake bodies");
                var islandsId = profiler.GetStringIdx("Connected islands");
                var contactsId = profiler.GetStringIdx("Solver contacts");
                var largestId = profiler.GetStringIdx("Largest island");
                var counts = 0;
                var awake = 0;
                var empty = 0;
                var samples = 0;
                for (var i = start; i < profiler.Buffer.LogWriteOffset; i++)
                {
                    var log = profiler.Buffer.Log(i);
                    if (log.Type == Robust.Shared.Profiling.ProfLogType.Value)
                    {
                        var key = log.Value.StringId;
                        if (key == awakeId)
                        {
                            Assert.That(log.Value.Value.Int32, Is.GreaterThanOrEqualTo(bodies.Count));
                            awake++;
                        }
                        if (key == islandsId || key == contactsId || key == largestId)
                        {
                            Assert.That(log.Value.Value.Int32, Is.Zero, "Lone bodies do not form connected islands");
                            empty++;
                        }
                    }

                    if (log.Type == Robust.Shared.Profiling.ProfLogType.Value && log.Value.StringId == loneId)
                    {
                        Assert.That(log.Value.Value.Type, Is.EqualTo(Robust.Shared.Profiling.ProfValueType.Int32));
                        Assert.That(log.Value.Value.Int32, Is.GreaterThanOrEqualTo(bodies.Count));
                        counts++;
                    }

                    if (log.Type != Robust.Shared.Profiling.ProfLogType.GroupEnd || log.GroupEnd.StringId != id)
                        continue;

                    // Allow fixed bookkeeping but not three fresh lists per body (>12 KiB).
                    Assert.That(log.GroupEnd.Value.TimeAllocSample.Alloc, Is.LessThan(8192L));
                    samples++;
                }
                Assert.That(samples, Is.Positive);
                Assert.That(counts, Is.EqualTo(samples));
                Assert.That(awake, Is.EqualTo(samples));
                Assert.That(empty, Is.EqualTo(3 * samples));
            });
        }
        // LuaM-end

        [Test]
        public async Task TestPointLinearImpulse()
        {
            var server = StartServer();
            await server.WaitIdleAsync();
            var entManager = server.ResolveDependency<IEntityManager>();
            var fixtureSystem = server.ResolveDependency<IEntitySystemManager>()
                .GetEntitySystem<FixtureSystem>();
            var physicsSystem = server.ResolveDependency<IEntitySystemManager>()
                .GetEntitySystem<SharedPhysicsSystem>();

            await server.WaitAssertion(() =>
            {
                entManager.System<SharedMapSystem>().CreateMap(out var mapId);
                var boxEnt = entManager.SpawnEntity(null, new MapCoordinates(Vector2.Zero, mapId));
                var box = entManager.AddComponent<PhysicsComponent>(boxEnt);
                var poly = new PolygonShape();
                poly.SetAsBox(0.5f, 0.5f);
                fixtureSystem.CreateFixture(boxEnt, "fix1", new Fixture(poly, 0, 0, false), body: box);
                physicsSystem.SetFixedRotation(boxEnt, false, body: box);
                physicsSystem.SetBodyType(boxEnt, BodyType.Dynamic, body: box);
                Assert.That(box.InvI, Is.GreaterThan(0f));

                // Check regular impulse works
                physicsSystem.ApplyLinearImpulse(boxEnt, new Vector2(0f, 1f), body: box);
                Assert.That(box.LinearVelocity.Length(), Is.GreaterThan(0f));

                // Reset the box
                physicsSystem.SetLinearVelocity(boxEnt, Vector2.Zero, body: box);
                Assert.That(box.LinearVelocity.Length(), Is.EqualTo(0f));
                Assert.That(box.AngularVelocity, Is.EqualTo(0f));

                // Check the angular impulse is applied from the point
                physicsSystem.ApplyLinearImpulse(boxEnt, new Vector2(0f, 1f), new Vector2(0.5f, 0f), body: box);
                Assert.That(box.LinearVelocity.Length(), Is.GreaterThan(0f));
                Assert.That(box.AngularVelocity, Is.Not.EqualTo(0f));
            });
        }
    }
}
