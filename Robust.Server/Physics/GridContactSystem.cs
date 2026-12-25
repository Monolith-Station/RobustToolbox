// Mono Start
using System;
using System.Collections.Generic;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Systems;

namespace Robust.Server.Physics;

public delegate void GridContactMask(EntityUid grid, Vector2i chunkIndices, int size, Span<bool> solid);

public sealed partial class GridContactSystem : EntitySystem
{
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private IConfigurationManager _config = default!;

    private Dictionary<EntityUid, GridContactMask> _providers = new();
    private HashSet<(EntityUid Grid, Vector2i Chunk)> _pending = new();
    private HashSet<(EntityUid Grid, Vector2i Chunk)> _processing = new();
    private HashSet<EntityUid> _changed = new();
    private HashSet<EntityUid>? _refiltered;
    private List<Fixture> _retired = new();
    private List<Box2i> _rows = new();
    private List<(string, Fixture)> _view = new();
    private bool[] _mask = [];
    private int _warnings;

    public bool Enable(EntityUid grid, GridContactMask provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (_providers.TryGetValue(grid, out var existing))
            return existing == provider;
        if (!TryComp(grid, out MapGridComponent? mapGrid) || HasComp<MapComponent>(grid) ||
            mapGrid.TileSize != 1 || TerminatingOrDeleted(grid))
            return false;

        if (!mapGrid.FilterGridContacts && TryComp(grid, out PhysicsComponent? body))
        {
            foreach (var contact in body.Contacts)
            {
                if ((contact.Flags & ContactFlags.Grid) != 0)
                    contact.Flags |= ContactFlags.Filter;
            }
        }

        _refiltered ??= new();
        mapGrid.FilterGridContacts = true;
        _providers.Add(grid, provider);
        InvalidateGrid(grid);
        return true;
    }

    public bool IsEnabled(EntityUid grid) => _providers.ContainsKey(grid);

    public void Disable(EntityUid grid)
    {
        InvalidateGrid(grid);
        _providers.Remove(grid);
    }

    public void InvalidateTile(EntityUid grid, Vector2i tile)
    {
        if (!_providers.ContainsKey(grid) || !TryComp(grid, out MapGridComponent? mapGrid))
            return;

        var index = SharedMapSystem.GetChunkIndices(tile, mapGrid.ChunkSize);
        if (mapGrid.Chunks.ContainsKey(index))
            _pending.Add((grid, index));
    }

    public void InvalidateGrid(EntityUid grid)
    {
        if (!_providers.ContainsKey(grid) || !TryComp(grid, out MapGridComponent? mapGrid))
            return;

        foreach (var index in mapGrid.Chunks.Keys)
            _pending.Add((grid, index));
    }

    [SubscribeLocalEvent]
    private void OnGridRemoved(GridRemovalEvent ev)
    {
        _providers.Remove(ev.EntityUid);
    }

    [SubscribeLocalEvent]
    private void OnBounds(ref RegenerateGridBoundsEvent ev)
    {
        if (!_providers.ContainsKey(ev.Entity))
            return;

        foreach (var chunk in ev.ChunkRectangles.Keys)
            _pending.Add((ev.Entity, chunk.Indices));
    }

    [SubscribeLocalEvent]
    private void OnTiles(ref TileChangedEvent ev)
    {
        if (!_providers.ContainsKey(ev.Entity.Owner))
            return;

        foreach (var change in ev.Changes)
            _pending.Add((ev.Entity.Owner, change.ChunkIndex));
    }

    internal void Refilter(EntityUid grid) => _refiltered?.Add(grid);

    internal HashSet<EntityUid>? Flush()
    {
        if (_pending.Count == 0 && _retired.Count == 0 && _refiltered is not { Count: > 0 })
            return null;

        _changed.Clear();
        var enlargement = _config.GetCVar(CVars.GridFixtureEnlargement);
        do
        {
            (_processing, _pending) = (_pending, _processing);
            foreach (var (uid, index) in _processing)
            {
                if (!TryComp(uid, out MapGridComponent? grid) || !grid.Chunks.TryGetValue(index, out var chunk) ||
                    !TryComp(uid, out FixturesComponent? fixtures) || TerminatingOrDeleted(uid))
                    continue;

                _providers.TryGetValue(uid, out var provider);
                if (Rebuild(uid, chunk, fixtures, provider, enlargement))
                    _changed.Add(uid);
            }
            _processing.Clear();
            _view.Clear();
            if (_retired.Count == 0)
                break;

            for (var i = 0; i < _retired.Count; i++)
                _physics.DestroyGridContacts(_retired[i]);
            _retired.Clear();
        } while (_pending.Count != 0);

        if (_refiltered is { Count: > 0 })
        {
            _changed.UnionWith(_refiltered);
            _refiltered.Clear();
        }
        _changed.RemoveWhere(InvalidGrid);
        return _changed.Count == 0 ? null : _changed;
    }

    private bool InvalidGrid(EntityUid uid) => TerminatingOrDeleted(uid) || !HasComp<MapGridComponent>(uid) ||
        !HasComp<FixturesComponent>(uid) || !HasComp<PhysicsComponent>(uid);

    private bool Rebuild(EntityUid uid, MapChunk chunk, FixturesComponent fixtures, GridContactMask? provider, float enlargement)
    {
        var size = (int) chunk.ChunkSize;
        if (provider == null || chunk.Fixtures.Count == 0)
            return Restore(chunk, fixtures);

        if (_mask.Length < size * size)
            _mask = new bool[size * size];
        var mask = _mask.AsSpan(0, size * size);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
            mask[y * size + x] = !chunk.Tiles[x, y].IsEmpty;

        try
        {
            provider(uid, chunk.Indices, size, mask);
        }
        catch (Exception e)
        {
            return Invalid(uid, chunk, fixtures, e.GetType().Name);
        }

        if (TerminatingOrDeleted(uid) || !TryComp(uid, out MapGridComponent? grid) ||
            !grid.Chunks.TryGetValue(chunk.Indices, out var current) || !ReferenceEquals(current, chunk))
            return false;
        if (!_providers.TryGetValue(uid, out var active) || active != provider)
            return Restore(chunk, fixtures);

        var cleared = false;
        var anySolid = false;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            if (mask[y * size + x] && chunk.Tiles[x, y].IsEmpty)
                return Invalid(uid, chunk, fixtures, "solid cell outside occupied tiles");
            anySolid |= mask[y * size + x];
            cleared |= !mask[y * size + x] && !chunk.Tiles[x, y].IsEmpty;
        }

        if (!cleared)
            return Restore(chunk, fixtures);

        if (!anySolid)
        {
            if (chunk.GridContacts is { Length: 0 })
                return false;
            foreach (var id in chunk.Fixtures)
            {
                if (!fixtures.Fixtures.TryGetValue(id, out var source))
                    continue;
                Restore(source);
                if (source.Contacts.Count != 0)
                    _retired.Add(source);
            }
            chunk.GridContacts = [];
            return true;
        }

        GridChunkPartition.PartitionChunk(chunk, out _, out var occupied);
        var origin = chunk.Indices * size;
        _view.Clear();
        foreach (var bounds in occupied)
        {
            var id = SharedGridFixtureSystem.GridFixtureId(bounds.Translated(origin));
            if (!chunk.Fixtures.Contains(id) || !fixtures.Fixtures.TryGetValue(id, out var source))
                return Invalid(uid, chunk, fixtures, "missing source fixture");

            Partition(mask, size, bounds);
            if (_rows.Count == 1 && _rows[0].Equals(bounds))
            {
                Restore(source);
                _view.Add((id, source));
                continue;
            }

            var parts = Replace(uid, chunk.Indices, origin, source, enlargement);
            foreach (var part in parts.Parts)
                _view.Add((id, part));
        }

        if (chunk.GridContacts is { } previous && SameView(previous))
            return false;

        chunk.GridContacts = _view.ToArray();
        return true;
    }

    private bool SameView((string Id, Fixture Fixture)[] previous)
    {
        if (previous.Length != _view.Count)
            return false;
        for (var i = 0; i < previous.Length; i++)
        {
            if (!ReferenceEquals(previous[i].Fixture, _view[i].Item2))
                return false;
        }
        return true;
    }

    private void Partition(ReadOnlySpan<bool> mask, int size, Box2i bounds)
    {
        _rows.Clear();
        for (var y = bounds.Bottom; y < bounds.Top; y++)
        {
            var start = bounds.Left;
            for (var x = bounds.Left; x < bounds.Right; x++)
            {
                if (mask[y * size + x])
                    continue;
                if (x > start)
                    _rows.Add(new Box2i(start, y, x, y + 1));
                start = x + 1;
            }
            if (start < bounds.Right)
                _rows.Add(new Box2i(start, y, bounds.Right, y + 1));
        }
        GridChunkPartition.MergeRows(_rows);
    }

    private Fixture.GridContactParts NewParts(EntityUid uid, Vector2i index) =>
        new(() => _pending.Add((uid, index)), _retired);

    private static bool SameProperties(Fixture old, Fixture source) =>
        old.Density == source.Density && old.Friction == source.Friction && old.Restitution == source.Restitution &&
        old.Hard == source.Hard && old.CollisionLayer == source.CollisionLayer && old.CollisionMask == source.CollisionMask;

    private bool Unchanged(Fixture.GridContactParts view, Fixture source, float enlargement)
    {
        if (view.Enlargement != enlargement || view.Shapes.Count != _rows.Count)
            return false;
        foreach (var rect in _rows)
        {
            if (!view.Shapes.TryGetValue(rect, out var old) || !SameProperties(old, source))
                return false;
        }
        return true;
    }

    private Fixture.GridContactParts Replace(EntityUid uid, Vector2i index, Vector2i origin, Fixture source, float enlargement)
    {
        var view = source.GridParts;
        if (view == null)
        {
            if (source.Contacts.Count != 0)
                _retired.Add(source);
            view = NewParts(uid, index);
            source.GridParts = view;
        }
        else if (Unchanged(view, source, enlargement))
            return view;

        var next = new Dictionary<Box2i, Fixture>(_rows.Count);
        foreach (var rect in _rows)
        {
            if (view.Enlargement == enlargement && view.Shapes.TryGetValue(rect, out var old) && SameProperties(old, source))
            {
                view.Shapes.Remove(rect);
                next.Add(rect, old);
                continue;
            }

            var box = ((Box2) rect.Translated(origin)).Enlarged(enlargement);
            var shape = SharedGridFixtureSystem.CreateGridShape(box);
            next.Add(rect, new Fixture(shape, source.CollisionLayer, source.CollisionMask, source.Hard,
                source.Density, source.Friction, source.Restitution) { Owner = uid });
        }

        foreach (var removed in view.Shapes.Values)
        {
            if (removed.Contacts.Count != 0)
                _retired.Add(removed);
        }

        view.Enlargement = enlargement;
        view.Shapes = next;
        view.Parts = new Fixture[next.Count];
        next.Values.CopyTo(view.Parts, 0);
        return view;
    }

    private bool Invalid(EntityUid uid, MapChunk chunk, FixturesComponent fixtures, string reason)
    {
        if (_warnings++ < 8)
            Log.Warning($"Using ordinary grid contacts on {uid} chunk {chunk.Indices}: {reason}.");
        return Restore(chunk, fixtures);
    }

    private bool Restore(MapChunk chunk, FixturesComponent fixtures)
    {
        var changed = chunk.GridContacts != null;
        chunk.GridContacts = null;
        foreach (var id in chunk.Fixtures)
        {
            if (fixtures.Fixtures.TryGetValue(id, out var fixture))
                changed |= Restore(fixture);
        }
        return changed;
    }

    private bool Restore(Fixture source)
    {
        if (source.GridParts is not { } view)
            return false;
        source.GridParts = null;
        foreach (var part in view.Parts)
        {
            if (part.Contacts.Count != 0)
                _retired.Add(part);
        }
        return true;
    }
}
// Mono End
