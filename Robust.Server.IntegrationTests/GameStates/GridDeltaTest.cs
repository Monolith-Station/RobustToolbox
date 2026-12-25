// Mono Start
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class GridDeltaTest : RobustIntegrationTest
{
    [TestCase((ushort) 7)]
    [TestCase((ushort) 16)]
    public async Task OnlyEditsAfterAckAreSent(ushort size)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var em = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        Entity<MapGridComponent> grid = default;
        var a = new Vector2i(-size, 1);
        var b = new Vector2i(2, 3);
        var left = new Vector2i(-1, 0);
        var first = new Tile(1, 1, 2, 3);
        var second = new Tile(1, 2, 3, 0);
        await server.WaitPost(() =>
        {
            maps.CreateMap(out var id);
            grid = maps.CreateGridEntity(id, new GridCreateOptions(size));
            grid.Comp.CanSplit = false;
            maps.SetTile(grid, a, first);
            maps.SetTile(grid, b, first);
        });
        await server.WaitRunTicks(3);
        var before = server.Timing.CurTick - 1;
        var ack = server.Timing.CurTick;
        MapGridComponentState initial = default!;
        await server.WaitAssertion(() =>
        {
            initial = Full();
            Assert.That(initial.FullGridData[left].TileData![1], Is.EqualTo(first));
            Assert.That(initial.FullGridData[Vector2i.Zero].TileData![2 * size + 3], Is.EqualTo(first));
            maps.SetTile(grid, a, second);
        });
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            Assert.That(Delta(ack).ChunkData, Is.Null);
            maps.SetTile(grid, b, second);
            var delta = Delta(ack);
            Assert.That(delta.ChunkData!.Keys, Is.EquivalentTo(new[] { Vector2i.Zero }));
            Assert.That(delta.ChunkData[Vector2i.Zero].TileData![2 * size + 3], Is.EqualTo(second));
            var combined = Delta(before);
            Assert.That(combined.ChunkData!.Count, Is.EqualTo(2));
            var applied = combined.CreateNewFullState(initial);
            var full = Full();
            foreach (var (index, chunk) in full.FullGridData)
                Assert.That(applied.FullGridData[index].TileData, Is.EqualTo(chunk.TileData));
            Assert.That(initial.FullGridData[left].TileData![1], Is.EqualTo(first));
        });
        await server.WaitRunTicks(1);
        var deleted = server.Timing.CurTick;
        await server.WaitAssertion(() =>
        {
            maps.SetTile(grid, a, Tile.Empty);
            Assert.That(Delta(ack).ChunkData![left].IsDeleted());
        });
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            var history = grid.Comp!.ChunkDeletionHistory;
            if (history.Count == 0)
                history.Add((deleted, left));
            maps.SetTile(grid, b, first);
            Assert.That(Delta(deleted).ChunkData!.ContainsKey(left), Is.False);
            maps.SetTile(grid, a, first);
            Assert.That(Delta(ack).ChunkData![left].TileData![1], Is.EqualTo(first));
            maps.SetTile(grid, a, Tile.Empty);
            Assert.That(history.Count, Is.EqualTo(2));
            Assert.That(Delta(ack).ChunkData![left].IsDeleted());
        });

        MapGridComponentState Full() => (MapGridComponentState) em.GetComponentState(em.EventBus, grid.Comp!, null, GameTick.Zero)!;
        MapGridComponentDeltaState Delta(GameTick tick) => (MapGridComponentDeltaState) em.GetComponentState(em.EventBus, grid.Comp!, null, tick)!;
    }
}
// Mono End
