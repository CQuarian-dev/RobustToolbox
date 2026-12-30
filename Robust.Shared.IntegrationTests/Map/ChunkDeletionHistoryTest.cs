using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Robust.UnitTesting.Shared.Map;

[TestFixture]
internal sealed class ChunkDeletionHistoryTest : RobustIntegrationTest
{
    [Test]
    public async Task ChunkDeletedTwiceStillGetsState()
    {
        var server = StartServer();
        await server.WaitIdleAsync();

        var entMan = server.EntMan;
        var mapSys = entMan.System<SharedMapSystem>();
        Entity<MapGridComponent> grid = default;

        await server.WaitPost(() =>
        {
            mapSys.CreateMap(out var mapId);
            grid = mapSys.CreateGridEntity(mapId);
            mapSys.SetTile(grid, Vector2i.Zero, new Tile(1));
            mapSys.SetTile(grid, new Vector2i(100, 0), new Tile(1));
        });

        await server.WaitRunTicks(5);
        var fromTick = server.Timing.CurTick;
        await server.WaitRunTicks(1);

        await server.WaitAssertion(() =>
        {
            var far = new Vector2i(100, 0);
            mapSys.SetTile(grid, far, Tile.Empty);
            mapSys.SetTile(grid, far, new Tile(1));
            mapSys.SetTile(grid, far, Tile.Empty);

            Assert.DoesNotThrow(() => entMan.GetComponentState(entMan.EventBus, grid.Comp!, null, fromTick));
        });
    }
}
