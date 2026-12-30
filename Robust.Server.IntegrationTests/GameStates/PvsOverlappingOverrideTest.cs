using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsOverlappingOverrideTest : RobustIntegrationTest
{
    [Test]
    public async Task OverlappingGlobalOverridesKeepSiblings()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var cEntMan = client.ResolveDependency<IEntityManager>();
        var playerMan = server.ResolveDependency<ISharedPlayerManager>();
        var pvsOverride = sEntMan.System<PvsOverrideSystem>();

        server.Post(() => server.ResolveDependency<IConfigurationManager>().SetCVar(CVars.NetPVS, true));
        await RunTicksSync(server, client, 10);

        EntityUid root = default;
        EntityUid leaf = default;
        EntityUid sibling = default;
        await server.WaitPost(() =>
        {
            var playerMap = server.System<SharedMapSystem>().CreateMap();
            var overrideMap = server.System<SharedMapSystem>().CreateMap();

            var player = sEntMan.SpawnAttachedTo(null, new EntityCoordinates(playerMap, Vector2.Zero));
            root = sEntMan.SpawnAttachedTo(null, new EntityCoordinates(overrideMap, Vector2.Zero));
            var branch = sEntMan.SpawnAttachedTo(null, new EntityCoordinates(root, Vector2.Zero));
            leaf = sEntMan.SpawnAttachedTo(null, new EntityCoordinates(branch, Vector2.Zero));
            sibling = sEntMan.SpawnAttachedTo(null, new EntityCoordinates(root, Vector2.One));

            var session = playerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            playerMan.JoinGame(session);

            pvsOverride.AddGlobalOverride(leaf);
            pvsOverride.AddGlobalOverride(root);
        });

        await RunTicksSync(server, client, 10);

        await client.WaitAssertion(() =>
        {
            Assert.That(cEntMan.TryGetEntity(sEntMan.GetNetEntity(root), out _));
            Assert.That(cEntMan.TryGetEntity(sEntMan.GetNetEntity(leaf), out _));
            Assert.That(cEntMan.TryGetEntity(sEntMan.GetNetEntity(sibling), out _));
        });
    }
}
