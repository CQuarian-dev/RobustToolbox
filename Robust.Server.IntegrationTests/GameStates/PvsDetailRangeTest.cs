using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsDetailRangeTest : RobustIntegrationTest
{
    [Test]
    public async Task DetailEntitiesAreSentOnlyNearby()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var cEntMan = client.ResolveDependency<IEntityManager>();
        var playerMan = server.ResolveDependency<ISharedPlayerManager>();
        var confMan = server.ResolveDependency<IConfigurationManager>();

        server.Post(() =>
        {
            confMan.SetCVar(CVars.NetPVS, true);
            confMan.SetCVar(CVars.NetPvsDetailRange, 4f);
            confMan.SetCVar(CVars.NetMaxUpdateRange, 50f);
        });
        await RunTicksSync(server, client, 10);

        EntityUid player = default;
        EntityUid map = default;
        NetEntity detail = default;
        NetEntity plain = default;
        await server.WaitPost(() =>
        {
            map = server.System<SharedMapSystem>().CreateMap();
            player = sEntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var detailUid = sEntMan.SpawnEntity(null, MapCoordinates.Nullspace);
            server.System<MetaDataSystem>().SetFlag(detailUid, MetaDataFlags.PvsDetail, true);
            server.System<SharedTransformSystem>().SetCoordinates(detailUid, new EntityCoordinates(map, new Vector2(20f, 0f)));
            var plainUid = sEntMan.SpawnEntity(null, new EntityCoordinates(map, new Vector2(20f, 0f)));
            detail = sEntMan.GetNetEntity(detailUid);
            plain = sEntMan.GetNetEntity(plainUid);

            var session = playerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            playerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 20);

        await client.WaitAssertion(() =>
        {
            Assert.That(cEntMan.TryGetEntity(plain, out _), Is.True);
            Assert.That(cEntMan.TryGetEntity(detail, out _), Is.False);
        });

        await server.WaitPost(() =>
            server.System<SharedTransformSystem>().SetCoordinates(player, new EntityCoordinates(map, new Vector2(20f, 0f))));

        await RunTicksSync(server, client, 20);

        await client.WaitAssertion(() => Assert.That(cEntMan.TryGetEntity(detail, out _), Is.True));
    }

    // LuaM-start
    [Test]
    public async Task CarriedDetailEntitiesStayWhenEyeIsFar()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var cEntMan = client.ResolveDependency<IEntityManager>();
        var playerMan = server.ResolveDependency<ISharedPlayerManager>();
        var confMan = server.ResolveDependency<IConfigurationManager>();

        server.Post(() =>
        {
            confMan.SetCVar(CVars.NetPVS, true);
            confMan.SetCVar(CVars.NetPvsDetailRange, 4f);
            confMan.SetCVar(CVars.NetMaxUpdateRange, 100f);
        });
        await RunTicksSync(server, client, 10);

        NetEntity carried = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var player = sEntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var eye = sEntMan.EnsureComponent<EyeComponent>(player);
            server.System<SharedEyeSystem>().SetOffset(player, new Vector2(40f, 0f), eye);

            var carriedUid = sEntMan.SpawnEntity(null, MapCoordinates.Nullspace);
            server.System<MetaDataSystem>().SetFlag(carriedUid, MetaDataFlags.PvsDetail, true);
            server.System<SharedTransformSystem>().SetCoordinates(carriedUid, new EntityCoordinates(player, Vector2.Zero));
            carried = sEntMan.GetNetEntity(carriedUid);

            var session = playerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            playerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 20);

        await client.WaitAssertion(() => Assert.That(cEntMan.TryGetEntity(carried, out _), Is.True));
    }
    // LuaM-end
}
