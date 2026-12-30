using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsStaleOverrideTest : RobustIntegrationTest
{
    [Test]
    public async Task DeletedEntityIsNotAddedToOverrides()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var (entMan, pvsOverride, session) = await Setup(pair);

        await server.WaitAssertion(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var uid = entMan.SpawnAttachedTo(null, new EntityCoordinates(map, default));
            entMan.DeleteEntity(uid);

            pvsOverride.AddGlobalOverride(uid);
            pvsOverride.AddForceSend(uid);
            pvsOverride.AddForceSend(uid, session);
            pvsOverride.AddSessionOverride(uid, session);
            pvsOverride.AddSessionOverrides(uid, Filter.SinglePlayer(session));

            Assert.That(pvsOverride.GlobalOverride, Does.Not.Contain(uid));
            Assert.That(pvsOverride.ForceSend, Does.Not.Contain(uid));
            Assert.That(pvsOverride.SessionOverrides.Values.SelectMany(x => x), Does.Not.Contain(uid));
            Assert.That(pvsOverride.SessionForceSend.Values.SelectMany(x => x), Does.Not.Contain(uid));
        });

        await RunTicksSync(server, client, 10);
    }

    [Test]
    public async Task StaleOverrideIsRemovedOnMainThread()
    {
        await using var pair = await StartConnectedPair(serverOptions: new ServerIntegrationOptions { FailureLogLevel = LogLevel.Fatal });
        var (client, server) = pair;
        var (entMan, pvsOverride, session) = await Setup(pair);

        EntityUid uid = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            uid = entMan.SpawnAttachedTo(null, new EntityCoordinates(map, default));
            entMan.DeleteEntity(uid);
            pvsOverride.GlobalOverride.Add(uid);
            pvsOverride.SessionOverrides.GetOrNew(session).Add(uid);
        });

        await RunTicksSync(server, client, 10);

        await server.WaitAssertion(() =>
        {
            Assert.That(pvsOverride.GlobalOverride, Does.Not.Contain(uid));
            Assert.That(pvsOverride.SessionOverrides.Values.SelectMany(x => x), Does.Not.Contain(uid));
        });
    }

    private static async Task<(IEntityManager, PvsOverrideSystem, ICommonSession)> Setup(ConnectedIntegrationPair pair)
    {
        var (client, server) = pair;
        var entMan = server.ResolveDependency<IEntityManager>();
        var playerMan = server.ResolveDependency<ISharedPlayerManager>();
        server.Post(() => server.ResolveDependency<IConfigurationManager>().SetCVar(CVars.NetPVS, true));
        await RunTicksSync(server, client, 10);

        ICommonSession session = default!;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var player = entMan.SpawnAttachedTo(null, new EntityCoordinates(map, default));
            session = playerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            playerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 10);
        return (entMan, entMan.System<PvsOverrideSystem>(), session);
    }
}
