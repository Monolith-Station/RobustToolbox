// Mono Start
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Serialization;
using TransformState = Robust.Shared.GameObjects.TransformComponentState;

namespace Robust.Shared.GameStates;

internal sealed class PvsTemplates
{
    private record struct Slot(string Prototype, byte Tile, long Rotation);

    [Serializable, NetSerializable]
    private sealed class Activation : IComponentState
    {
        public ushort Slot;
        public byte MetaIndex;
        public short ChunkX;
        public short ChunkY;
        public NetEntity Parent;
        public bool NoLocalRotation;
    }

    private Dictionary<Slot, ushort> _indices = new();
    private List<Slot> _slots = new();
    internal ulong Version { get; private set; }

    internal static PvsTemplates? Load(IResourceManager resources)
    {
        if (!resources.TryContentFileRead("/Network/MapTemplates.bin", out var stream))
            return null;

        using (stream)
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            return Read(buffer.ToArray());
        }
    }

    internal static PvsTemplates? Read(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(stream);
        if (stream.Length == 0 || reader.ReadByte() != 1)
            return null;

        var catalog = new PvsTemplates();
        try
        {
            while (stream.Position < stream.Length)
            {
                var proto = reader.ReadString();
                var count = reader.ReadUInt16();
                if (proto.Length == 0 || count == 0)
                    return null;

                for (var i = 0; i < count; i++)
                {
                    var rotation = reader.ReadInt64();
                    var tiles = reader.ReadUInt64();
                    if (tiles == 0 || !double.IsFinite(BitConverter.Int64BitsToDouble(rotation)))
                        return null;

                    while (tiles != 0)
                    {
                        var tile = (byte)BitOperations.TrailingZeroCount(tiles);
                        var slot = new Slot(proto, tile, rotation);
                        if (catalog._slots.Count > ushort.MaxValue || !catalog._indices.TryAdd(slot, (ushort)catalog._slots.Count))
                            return null;
                        catalog._slots.Add(slot);
                        tiles &= tiles - 1;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or FormatException)
        {
            return null;
        }

        catalog.Version = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));
        return catalog;
    }

    internal bool Pack(GameState state)
    {
        var any = false;
        foreach (var entity in state.EntityStates.Span)
        {
            if (entity.ComponentChanges.Value is not List<ComponentChange> { Count: >= 2 } changes)
                continue;

            var meta = -1;
            var transform = -1;
            for (var i = 0; i < changes.Count; i++)
            {
                if (changes[i].State is MetaDataComponentState)
                    meta = i;
                else if (changes[i].State is TransformState)
                    transform = i;
                if (meta >= 0 && transform >= 0)
                    break;
            }

            if ((uint)meta > byte.MaxValue || transform < 0 ||
                changes[meta].State is not MetaDataComponentState { Name: null, Description: null, PauseTime: null, PrototypeId: { } proto } ||
                changes[transform].State is not TransformState { Anchored: true } xform)
                continue;

            var pos = xform.LocalPosition;
            var x = (int)MathF.Floor(pos.X);
            var y = (int)MathF.Floor(pos.Y);
            if (x >> 3 is < short.MinValue or > short.MaxValue || y >> 3 is < short.MinValue or > short.MaxValue ||
                pos.X != x + 0.5f || pos.Y != y + 0.5f)
                continue;

            var key = new Slot(proto, (byte)((x & 7) | ((y & 7) << 3)), BitConverter.DoubleToInt64Bits(xform.Rotation.Theta));
            if (!_indices.TryGetValue(key, out var slot))
                continue;

            var activation = new Activation
            {
                Slot = slot,
                MetaIndex = (byte)meta,
                ChunkX = (short)(x >> 3),
                ChunkY = (short)(y >> 3),
                Parent = xform.ParentID,
                NoLocalRotation = xform.NoLocalRotation,
            };
            changes[meta] = Replace(changes[meta], null);
            changes[transform] = Replace(changes[transform], activation);
            any = true;
        }

        return any;
    }

    internal void Expand(GameState state)
    {
        foreach (var entity in state.EntityStates.Span)
        {
            if (entity.ComponentChanges.Value is not IList<ComponentChange> { Count: >= 2 } changes)
                continue;

            for (var i = 0; i < changes.Count; i++)
            {
                if (changes[i].State is not Activation activation)
                    continue;

                var meta = activation.MetaIndex;
                if (activation.Slot >= _slots.Count || meta >= changes.Count || changes[meta].State != null)
                    throw new InvalidDataException();
                var slot = _slots[activation.Slot];
                var pos = new Vector2(activation.ChunkX * 8 + (slot.Tile & 7) + 0.5f, activation.ChunkY * 8 + (slot.Tile >> 3) + 0.5f);
                changes[meta] = Replace(changes[meta], new MetaDataComponentState(null, null, slot.Prototype, null));
                changes[i] = Replace(changes[i], new TransformState(pos, BitConverter.Int64BitsToDouble(slot.Rotation),
                    activation.Parent, activation.NoLocalRotation, true));
                break;
            }
        }
    }

    private static ComponentChange Replace(ComponentChange change, IComponentState? state)
        => new(change.NetID, state, change.LastModifiedTick);
}
// Mono End
