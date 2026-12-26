// Mono Start
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Robust.Shared.GameObjects;

internal sealed class NetComponentTable : IReadOnlyDictionary<ushort, IComponent>
{
    private struct Entry
    {
        public IComponent? Component;
        public int BucketHeadPlusOne;
        public ushort Id;
        private ushort _next;

        public int Next(int index) => _next == index ? -1 : _next;
        public void SetNext(int index, int next) => _next = (ushort) (next < 0 ? index : next);
    }

    private Entry[] _entries = [];
    private int _used;
    private int _free = -1;
    private int _version;

    public int Count { get; private set; }
    public int Capacity => _entries.Length;
    public IEnumerable<ushort> Keys => this.Select(pair => pair.Key);
    public IEnumerable<IComponent> Values => this.Select(pair => pair.Value);
    public IComponent this[ushort id] => TryGetValue(id, out var component) ? component : throw new KeyNotFoundException();

    public bool ContainsKey(ushort id) => TryGetValue(id, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IComponent? Find(Entry[] entries, int index, ushort id)
    {
        var remaining = entries.Length;
        while (index >= 0)
        {
            ref var slot = ref entries[index];
            if (slot.Id == id)
                return slot.Component;
            if (--remaining < 0)
                throw new InvalidOperationException();
            index = slot.Next(index);
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(ushort id, [NotNullWhen(true)] out IComponent? component)
    {
        var entries = _entries;
        component = entries.Length == 0 ? null : Find(entries, entries[id % (uint) entries.Length].BucketHeadPlusOne - 1, id);
        return component != null;
    }

    public void Add(ushort id, IComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);
        var entries = _entries;
        var bucket = entries.Length == 0 ? 0 : id % (uint) entries.Length;
        if (entries.Length != 0 && Find(entries, entries[bucket].BucketHeadPlusOne - 1, id) != null)
            throw new ArgumentException(nameof(id));

        if (Count == entries.Length)
        {
            EnsureCapacity(CapacityFor(Count + 1));
            entries = _entries;
            bucket = id % (uint) entries.Length;
        }

        int index;
        if (_free >= 0)
        {
            index = _free;
            _free = entries[index].Next(index);
        }
        else
            index = _used++;

        ref var head = ref entries[bucket].BucketHeadPlusOne;
        ref var slot = ref entries[index];
        slot.Id = id;
        slot.Component = component;
        slot.SetNext(index, head - 1);
        head = index + 1;
        Count++;
        _version++;
    }

    internal static int CapacityFor(int count) => count switch
    {
        0 => 0,
        <= 3 => 3,
        <= 7 => 7,
        <= 17 => 17,
        <= 37 => 37,
        <= 89 => 89,
        <= 197 => 197,
        _ => Math.Min(ushort.MaxValue + 1, count * 2 - 1),
    };

    public bool Remove(ushort id)
    {
        if (_entries.Length == 0)
            return false;

        ref var head = ref _entries[id % (uint) _entries.Length].BucketHeadPlusOne;
        var remaining = _entries.Length;
        var previous = -1;
        var index = head - 1;
        while (index >= 0)
        {
            ref var slot = ref _entries[index];
            if (slot.Id == id)
            {
                if (previous < 0)
                    head = slot.Next(index) + 1;
                else
                    _entries[previous].SetNext(previous, slot.Next(index));

                slot.Component = null;
                slot.SetNext(index, _free);
                _free = index;
                Count--;
                return true;
            }

            if (--remaining < 0)
                throw new InvalidOperationException();
            previous = index;
            index = slot.Next(index);
        }

        return false;
    }

    public void EnsureCapacity(int capacity)
    {
        if (capacity <= Capacity)
            return;

        var entries = new Entry[capacity];
        for (var i = 0; i < _used; i++)
        {
            ref var entry = ref entries[i];
            entry.Component = _entries[i].Component;
            entry.Id = _entries[i].Id;
            if (entry.Component == null)
            {
                entry.SetNext(i, _entries[i].Next(i));
                continue;
            }

            ref var head = ref entries[entry.Id % (uint) capacity].BucketHeadPlusOne;
            entry.SetNext(i, head - 1);
            head = i + 1;
        }
        _entries = entries;
        _version++;
    }

    public Enumerator GetEnumerator() => new(this);

    internal struct Enumerator
    {
        private NetComponentTable _table;
        private int _version;
        private int _index;
        public (ushort netId, IComponent component) Current { get; private set; }

        internal Enumerator(NetComponentTable table)
        {
            _table = table;
            _version = table._version;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (_version != _table._version)
                throw new InvalidOperationException();
            while (_index < _table._used)
            {
                ref var slot = ref _table._entries[_index++];
                if (slot.Component == null)
                    continue;
                Current = (slot.Id, slot.Component);
                return true;
            }
            Current = default;
            return false;
        }
    }

    IEnumerator<KeyValuePair<ushort, IComponent>> IEnumerable<KeyValuePair<ushort, IComponent>>.GetEnumerator()
    {
        foreach (var (id, component) in this)
            yield return new(id, component);
    }

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<KeyValuePair<ushort, IComponent>>) this).GetEnumerator();
}
// Mono End
