using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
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
                var counts = 0;
                var samples = 0;
                for (var i = start; i < profiler.Buffer.LogWriteOffset; i++)
                {
                    var log = profiler.Buffer.Log(i);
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
