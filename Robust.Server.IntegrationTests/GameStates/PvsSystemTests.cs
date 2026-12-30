using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
// SCM-start
using System.Reflection;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Client.GameStates;
using Robust.Server.GameStates;
using Robust.Shared.Timing;
// SCM-end
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Player;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsSystemTests : RobustIntegrationTest
{
    // SCM-start
    /* SCM - Count actual fixture copies across recipients and consecutive PVS passes.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    [Test]
    public async Task FixtureSnapshotsExpireAfterEachSerializationPass()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var players = await server.AddDummySessions(4);
        var pvs = server.System<PvsSystem>();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.ThreadParallelCount, 1);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetPVS, false);
            var em = server.EntMan;
            var map = server.System<SharedMapSystem>().CreateMap();
            var uid = em.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var body = em.AddComponent<PhysicsComponent>(uid);
            var shape = new PolygonShape();
            shape.SetAsBox(0.5f, 0.5f);
            server.System<FixtureSystem>().CreateFixture(uid, "box", new Fixture(shape, 0, 0, false), body: body);
            var comp = em.GetComponent<FixturesComponent>(uid);
            server.PvsTick(players);
            server.PvsTick(players);

            var field = typeof(PvsSystem).GetField("_getStateHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var handlers = (EntityEventBus.DirectedEventHandler?[]) field.GetValue(pvs)!;
            var netId = em.ComponentFactory.GetRegistration<FixturesComponent>().NetID!.Value;
            var original = handlers[netId]!;
            var copies = 0;
            handlers[netId] = (EntityUid entity, IComponent component, ref EntityEventBus.Unit args) =>
            {
                if (component == comp)
                    copies++;
                original(entity, component, ref args);
            };

            try
            {
                em.Dirty(uid, comp);
                server.PvsTick(players);
                Assert.That(copies, Is.EqualTo(1));

                shape = new PolygonShape();
                shape.SetAsBox(0.2f, 0.2f);
                server.System<FixtureSystem>().CreateFixture(uid, "other", new Fixture(shape, 0, 0, false), body: body);
                server.PvsTick(players);
                Assert.That(copies, Is.EqualTo(2));

                foreach (var player in players)
                    Assert.That(pvs.TryQueueFullState(pvs.PlayerData[player]), Is.True);
                server.PvsTick(players);
                Assert.That(copies, Is.EqualTo(2 + players.Length));
            }
            finally
            {
                handlers[netId] = original;
            }
        });
    }

    [Test]
    public async Task DeletionsFollowVisibilityAndMapReferencesUntilAck()
    {
        using var server = StartServer();
        await server.WaitIdleAsync();
        var players = await server.AddDummySessions(2);
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            var pvs = server.System<PvsSystem>();
            var overrides = server.System<Robust.Server.GameStates.PvsOverrideSystem>();
            var em = server.EntMan;
            var map = server.System<SharedMapSystem>().CreateMap();
            overrides.SetRangeLimited(map, true);
            var coords = new EntityCoordinates(map, Vector2.Zero);
            var seen = em.SpawnAttachedTo(null, coords);
            var referenced = em.SpawnAttachedTo(null, coords);
            var unseen = em.SpawnAttachedTo(null, coords);
            var expected = new[] { em.GetNetEntity(seen), em.GetNetEntity(referenced) };

            // Only the first session receives the map and one of its children.
            overrides.AddForceSend(seen, players[0]);
            overrides.LimitDeletionToMap(referenced, map);
            server.PvsTick(players);
            server.PvsTick(players);
            em.DeleteEntity(seen);
            em.DeleteEntity(referenced);
            em.DeleteEntity(unseen);
            server.PvsTick(players);

            var history = pvs.PlayerData[players[0]].DeletionHistory;
            Assert.That(history.Select(entry => entry.Entity), Is.EquivalentTo(expected));
            Assert.That(pvs.PlayerData[players[1]].DeletionHistory, Is.Empty);
            server.PvsTick(players);
            Assert.That(history, Is.Empty);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task MovingBodyMatchesClientSnapshotAcrossResync(bool asyncSend)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var state = client.ResolveDependency<IClientGameStateManager>();
        var timing = client.ResolveDependency<Robust.Client.Timing.IClientGameTiming>();
        await RunTicksSync(server, client, 10);
        Assert.That(client.CfgMan.IsCVarRegistered(CVars.ThreadPhysicsParallelCount.Name), Is.False);
        Assert.That(client.CfgMan.IsCVarRegistered(CVars.ThreadPvsParallelCount.Name), Is.False);
        var compression = server.CfgMan.GetCVar(CVars.NetPvsCompressLevel);
        var em = server.EntMan;
        NetEntity target = default;
        PhysicsComponent body = default!;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            // The initially synchronous case switches to cooperative jobs during recovery.
            server.CfgMan.SetCVar(PvsCVars.CooperativeJobs, !asyncSend);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncSend);
            var map = server.System<SharedMapSystem>().CreateMap();
            var player = em.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
            var uid = em.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.One));
            target = em.GetNetEntity(uid);
            body = em.AddComponent<PhysicsComponent>(uid);
            var shape = new PolygonShape();
            shape.SetAsBox(0.5f, 0.5f);
            server.System<FixtureSystem>().CreateFixture(uid, "box", new Fixture(shape, 0, 0, false), body: body);
            var physics = server.System<SharedPhysicsSystem>();
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetLinearDamping(uid, body, 1f);
            physics.SetAngularDamping(uid, body, 1f);
            physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
            physics.SetAngularVelocity(uid, 1f, body: body);
        });

        var history = new Dictionary<GameTick, (Vector2 Linear, float Angular)>();
        for (var i = 0; i < 36; i++)
        {
            if (i is 8 or 16 or 26)
            {
                await server.WaitPost(() =>
                {
                    server.CfgMan.SetCVar(CVars.ThreadPhysicsParallelCount, i == 8 ? 1 : 0);
                    server.CfgMan.SetCVar(CVars.ThreadPvsParallelCount, i == 16 ? 1 : 0);
                    // Switch on a live session, resync in the new mode, then restore both settings.
                    if (i is 8 or 26)
                    {
                        server.CfgMan.SetCVar(CVars.NetPvsAsync, i == 8 ? !asyncSend : asyncSend);
                        server.CfgMan.SetCVar(CVars.NetPvsCompressLevel, i == 8 ? (compression == 1 ? 3 : 1) : compression);
                    }
                });
            }
            if (i == 16)
                await client.WaitPost(() => state.RequestFullState());
            var tick = server.Timing.CurTick;
            await RunTicksSync(server, client, 1);
            history[tick] = (body.LinearVelocity, body.AngularVelocity);
            if (i < 8 || i >= 16 && i < 26)
                continue;

            await client.WaitAssertion(() =>
            {
                var snapshot = state.GetFullRep()[target].Values.OfType<PhysicsComponentState>().Single();
                var expected = history[timing.LastRealTick];
                Assert.That(snapshot.LinearVelocity, Is.EqualTo(expected.Linear));
                Assert.That(snapshot.AngularVelocity, Is.EqualTo(expected.Angular));
            });
        }
        Assert.That(timing.LastRealTick, Is.GreaterThan(server.Timing.CurTick - 10));
    }

    /* SCM - PVS recovery - Verify bounded work, ordering, disconnects and reliable delivery.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    [Test]
    public async Task ConcurrentFullStateRequestsAreServedInOrder()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var players = await server.AddDummySessions(100);
        var pvs = server.System<PvsSystem>();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.PvsTick(players);
            server.PvsTick(players);

            // One unaffected player keeps receiving deltas. One queued player disconnects.
            foreach (var player in players[..^1])
            {
                var data = pvs.PlayerData[player];
                Assert.That(pvs.TryQueueFullState(data), Is.True);
                Assert.That(pvs.TryQueueFullState(data), Is.False);
            }
        });

        await server.RemoveDummySession(players[0]);
        await server.WaitPost(() =>
        {
            var remaining = players[1..];
            var served = 0;
            while (served < remaining.Length - 1)
            {
                var tick = server.Timing.CurTick;
                server.PvsTick(remaining);
                var batch = remaining.Where(p => pvs.PlayerData[p].LastReceivedAck == tick
                    && pvs.PlayerData[p].FromTick == GameTick.Zero).ToArray();
                var expected = remaining[served..^1].Take(PvsCVars.FullStatesPerTick.DefaultValue).ToArray();
                Assert.That(batch, Is.EqualTo(expected));
                Assert.That(pvs.PlayerData[remaining[^1]].LastReceivedAck, Is.EqualTo(tick));
                foreach (var player in batch)
                {
                    Assert.That(pvs.PlayerData[player].ForceSendReliably, Is.True);
                    Assert.That(pvs.PlayerData[player].FullStateRequestCooldownEnd, Is.GreaterThan(TimeSpan.Zero));
                }

                served += batch.Length;
            }

            Assert.That(pvs.PlayerData.ContainsKey(players[0]), Is.False);
            server.PvsTick(remaining);
            Assert.That(remaining.All(p => pvs.PlayerData[p].FromTick != GameTick.Zero), Is.True);
        });
    }

    [Test]
    public async Task FullStateLimitAppliesToAlreadyQueuedRequests()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var players = await server.AddDummySessions(40);
        var pvs = server.System<PvsSystem>();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.PvsTick(players);
            server.PvsTick(players);
            foreach (var player in players)
                Assert.That(pvs.TryQueueFullState(pvs.PlayerData[player]), Is.True);

            var served = 0;
            void CheckBatch(int expected)
            {
                var tick = server.Timing.CurTick;
                server.PvsTick(players);
                var batch = players.Where(p => pvs.PlayerData[p].LastReceivedAck == tick
                    && pvs.PlayerData[p].FromTick == GameTick.Zero);
                Assert.That(batch, Is.EqualTo(players[served..(served + expected)]));
                served += expected;
            }

            CheckBatch(12);
            server.ConsoleHost.ExecuteCommand("cvar net.pvs_full_states_per_tick 8");
            CheckBatch(8);
            server.ConsoleHost.ExecuteCommand("cvar net.pvs_full_states_per_tick 16");
            CheckBatch(16);
            server.ConsoleHost.ExecuteCommand("cvar net.pvs_full_states_per_tick 0");
            CheckBatch(1);
            server.ConsoleHost.ExecuteCommand("cvar net.pvs_full_states_per_tick -1");
            CheckBatch(1);
            server.ConsoleHost.ExecuteCommand("cvar net.pvs_full_states_per_tick 12");
            CheckBatch(2);
        });
    }

    [Test]
    public async Task DeferredFullStateDoesNotBlockReadySessions()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var players = await server.AddDummySessions(PvsCVars.FullStatesPerTick.DefaultValue + 1);
        var pvs = server.System<PvsSystem>();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.PvsTick(players);
            server.PvsTick(players);

            var delayed = pvs.PlayerData[players[0]];
            var previousAck = delayed.LastReceivedAck;
            delayed.FullStateRequestCooldownEnd = TimeSpan.MaxValue;
            foreach (var player in players)
                Assert.That(pvs.TryQueueFullState(pvs.PlayerData[player]), Is.True);

            var tick = server.Timing.CurTick;
            server.PvsTick(players);
            Assert.That(delayed.LastReceivedAck, Is.EqualTo(previousAck));
            Assert.That(pvs.TryQueueFullState(delayed), Is.False);
            foreach (var player in players[1..])
            {
                Assert.That(pvs.PlayerData[player].LastReceivedAck, Is.EqualTo(tick));
                Assert.That(pvs.PlayerData[player].FromTick, Is.EqualTo(GameTick.Zero));
            }

            // Only the deferred entry remains. No retry should be needed when its cooldown expires.
            server.PvsTick(players);
            Assert.That(delayed.LastReceivedAck, Is.EqualTo(previousAck));
            delayed.FullStateRequestCooldownEnd = TimeSpan.Zero;
            tick = server.Timing.CurTick;
            server.PvsTick(players);
            Assert.That(delayed.LastReceivedAck, Is.EqualTo(tick));
            Assert.That(delayed.FromTick, Is.EqualTo(GameTick.Zero));
            Assert.That(delayed.ForceSendReliably, Is.True);
            server.PvsTick(players);
            Assert.That(delayed.FromTick, Is.EqualTo(tick));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public Task ClientResumesAfterFullStateRequest(bool asyncSend)
        => VerifyFullStateRecovery(asyncSend, repeatDuringCooldown: false);

    [TestCase(true)]
    [TestCase(false)]
    public Task ClientResumesAfterSecondFullStateRequestDuringCooldown(bool asyncSend)
        => VerifyFullStateRecovery(asyncSend, repeatDuringCooldown: true);

    private async Task VerifyFullStateRecovery(bool asyncSend, bool repeatDuringCooldown)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var state = client.ResolveDependency<IClientGameStateManager>();
        var timing = client.ResolveDependency<Robust.Client.Timing.IClientGameTiming>();

        // StartConnectedPair initiates the connection. Process the handshake before accessing the session.
        await RunTicksSync(server, client, 10);
        var session = server.PlayerMan.Sessions.Single();
        NetEntity player = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncSend);
            var map = server.System<SharedMapSystem>().CreateMap();
            var uid = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            server.PlayerMan.SetAttachedEntity(session, uid);
            server.PlayerMan.JoinGame(session);
            player = server.EntMan.GetNetEntity(uid);
        });
        await RunTicksSync(server, client, 10);
        Assert.That(client.EntMan.TryGetEntity(player, out _), Is.True);
        var before = server.Timing.CurTick;
        await client.WaitPost(() => state.RequestFullState());
        await RunTicksSync(server, client, 10);

        var data = server.System<PvsSystem>().PlayerData[session];
        Assert.That(data.FullStateRequestCooldownEnd, Is.GreaterThan(TimeSpan.Zero));
        Assert.That(timing.LastRealTick, Is.GreaterThan(before));

        if (repeatDuringCooldown)
        {
            // Control the deadline explicitly so a slow machine cannot skip the cooldown or need a sleep.
            var lastApplied = timing.LastRealTick;
            await server.WaitPost(() => data.FullStateRequestCooldownEnd = TimeSpan.MaxValue);
            await client.WaitPost(() => state.RequestFullState());
            await RunTicksSync(server, client, 5);
            Assert.That(timing.LastRealTick, Is.EqualTo(lastApplied));

            var release = server.Timing.CurTick;
            await server.WaitPost(() => data.FullStateRequestCooldownEnd = TimeSpan.Zero);
            await RunTicksSync(server, client, 10);
            Assert.That(data.FullStateRequestCooldownEnd, Is.GreaterThan(TimeSpan.Zero));
            Assert.That(timing.LastRealTick, Is.GreaterThan(release));
        }

        Assert.That(client.EntMan.TryGetEntity(player, out var local), Is.True);
        Assert.That(client.PlayerMan.LocalEntity, Is.EqualTo(local));
    }

    [Test]
    public async Task ServerStateProfileContainsPvsPhases()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var profiler = server.ResolveDependency<Robust.Shared.Profiling.ProfManager>();
        await server.WaitPost(() => server.ResolveDependency<IConfigurationManager>().SetCVar(CVars.ProfEnabled, true));
        await RunTicksSync(server, client, 3);

        await server.WaitPost(() =>
        {
            foreach (var phase in new[]
                     {
                         "Input console", "Input packets", "Input tasks", "Input callbacks", "Input post engine", // SCM
                         "Server CVars", "Server commands", "Entity network dispatch", "Server PostEngine",
                         "Server state", "PVS sync", "PVS prepare", "PVS serialize", "PVS finish"
                     })
                Assert.That(profiler.GetStringIdx(phase), Is.Not.Null, phase);
        });
    }
    // SCM-end

    /// <summary>
    /// Checks that there are no issues when an entity changes PVS chunk location multiple times in a single tick.
    /// </summary>
    [Test]
    public async Task TestMultipleIndexChange()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var confMan = server.ResolveDependency<IConfigurationManager>();
        var sPlayerMan = server.ResolveDependency<ISharedPlayerManager>();
        var xforms = sEntMan.System<SharedTransformSystem>();
        var maps = sEntMan.System<SharedMapSystem>();

        var cEntMan = client.ResolveDependency<IEntityManager>();
        var cPlayerMan = client.ResolveDependency<ISharedPlayerManager>();

        server.Post(() => confMan.SetCVar(CVars.NetPVS, true));

        await RunTicksSync(server, client, 10);

        // Set up map and grid
        EntityUid grid = default;
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            map = server.System<SharedMapSystem>().CreateMap(out var mapId);
            var gridComp = maps.CreateGridEntity(mapId);
            maps.SetTile(gridComp, Vector2i.Zero, new Tile(1));
            grid = gridComp.Owner;
        });

        // Spawn player entity on grid 1
        EntityUid player = default;
        EntityUid other = default;
        TransformComponent otherXform = default!;
        var gridCoords = new EntityCoordinates(grid, new Vector2(0.5f, 0.5f));
        var mapCoords = new EntityCoordinates(map, new Vector2(2, 2));
        await server.WaitPost(() =>
        {
            player = sEntMan.SpawnAttachedTo(null, gridCoords);
            other = sEntMan.SpawnAttachedTo(null, gridCoords);
            otherXform = sEntMan.GetComponent<TransformComponent>(other);

            // Ensure map PVS chunk is not empty
            sEntMan.SpawnAttachedTo(null, mapCoords);

            // Attach player.
            var session = sPlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            sPlayerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 10);

        // Check player got properly attached
        await client.WaitPost(() =>
        {
            var ent = cEntMan.GetNetEntity(cPlayerMan.LocalEntity);
            Assert.That(ent, Is.EqualTo(sEntMan.GetNetEntity(player)));
        });

        // Move the player off-grid and back onto the grid in the same tick
        xforms.SetCoordinates(other, otherXform, mapCoords);
        xforms.SetCoordinates(other, otherXform, gridCoords);

        // Run for a few ticks. The test just checks that no PVS asserts/errors happen.
        await RunTicksSync(server, client, 10);

        // Repeat but in the opposite direction ( map -> grid -> map )
        // first move to map and wait a bit.
        xforms.SetCoordinates(other, otherXform, mapCoords);
        await RunTicksSync(server, client, 10);

        // Move to and off grid in the same tick
        xforms.SetCoordinates(other, otherXform, gridCoords);
        xforms.SetCoordinates(other, otherXform, mapCoords);

        // wait for errors.
        await RunTicksSync(server, client, 10);

    }
}

