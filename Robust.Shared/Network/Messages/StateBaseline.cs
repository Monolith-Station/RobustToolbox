// Mono Start
using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using Robust.Shared.GameStates;
using Robust.Shared.Utility;

namespace Robust.Shared.Network.Messages;

internal sealed class StateBaseline
{
    private const int SlotBytes = 10 * 1024;
    private const int Slots = 8;
    private const int Padding = sizeof(uint);
    internal const int MinFrameBytes = 2048;
    internal const ushort TemplateFlag = 0x8000;
    internal const ushort PrefixMask = 0xff;
    internal const ushort SeedMask = 0x0f00;
    private static ConditionalWeakTable<INetChannel, StateBaseline> _channels = new();
    private byte[]? _slots;
    private volatile byte _filled;
    private volatile byte _confirmed;
    private byte _lastMask;
    private byte[]? _sparse;
    private ZStdCompressionDictionary? _dictionary;
    private int _advertisements = 3;
    internal PvsTemplates? Templates { get; private set; }

    internal static StateBaseline For(INetChannel channel) => _channels.GetOrCreateValue(channel);

    internal static void Release(INetChannel? channel)
    {
        if (channel != null && _channels.Remove(channel, out var baseline))
            baseline._dictionary?.Dispose();
    }

    internal ushort Prepare(ReadOnlySpan<byte> state, bool fresh)
    {
        ushort flags = _confirmed;
        if (fresh && state.Length >= SlotBytes && _filled != PrefixMask)
        {
            var index = BitOperations.PopCount(_filled);
            Store(index, state);
            flags |= (ushort)((index + 1) << 8);
        }
        return flags;
    }

    internal void Received(ushort flags, ReadOnlySpan<byte> state)
    {
        var index = ((flags & SeedMask) >> 8) - 1;
        if (index < 0)
            return;
        if (index >= Slots || state.Length < SlotBytes)
            throw new InvalidDataException();
        if ((_filled & (1 << index)) == 0)
        {
            Store(index, state);
            _advertisements = 3;
        }
    }

    private void Store(int index, ReadOnlySpan<byte> state)
    {
        _slots ??= new byte[Padding + Slots * SlotBytes];
        state[^SlotBytes..].CopyTo(_slots.AsSpan(Padding + index * SlotBytes));
        _filled |= (byte)(1 << index);
    }

    internal ReadOnlySpan<byte> Prefix(ushort flags)
    {
        var mask = (byte)(flags & PrefixMask);
        if (mask == 0)
            return default;
        if ((mask & _filled) != mask || _slots == null)
            throw new InvalidDataException();

        var size = Padding + BitOperations.PopCount(mask) * SlotBytes;
        if ((mask & (mask + 1)) == 0)
            return _slots.AsSpan(0, size);

        if (_lastMask != mask)
        {
            _sparse ??= new byte[Padding + (Slots - 1) * SlotBytes];
            var offset = Padding;
            for (var i = 0; i < Slots; i++)
            {
                if ((mask & (1 << i)) == 0)
                    continue;
                _slots.AsSpan(Padding + i * SlotBytes, SlotBytes).CopyTo(_sparse.AsSpan(offset));
                offset += SlotBytes;
            }
            _lastMask = mask;
        }
        return _sparse.AsSpan(0, size);
    }

    internal int Compress(ZStdCompressionContext context, Span<byte> destination, ReadOnlySpan<byte> source, ushort flags)
    {
        var prefix = Prefix(flags);
        if ((flags & PrefixMask) != PrefixMask)
            return context.CompressWithPrefix(destination, source, prefix);

        if (_dictionary == null || _dictionary.Level != context.Level)
        {
            var dictionary = new ZStdCompressionDictionary(prefix, context.Level);
            _dictionary?.Dispose();
            _dictionary = dictionary;
        }
        return context.CompressWithPrefix(destination, source, default, _dictionary);
    }

    internal bool Advertise(out byte mask)
    {
        mask = _filled;
        if (_advertisements == 0)
            return false;
        _advertisements--;
        return true;
    }

    internal void Confirm(byte mask, ulong version, PvsTemplates? local)
    {
        _confirmed |= (byte)(mask & _filled);
        if (version != 0 && local?.Version == version)
            Templates = local;
    }
}
// Mono End
