using System;
using System.Buffers;
using System.IO;
using Lidgren.Network;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;
using Robust.Shared.Timing; // Mono

#nullable disable

namespace Robust.Shared.Network.Messages
{
    public sealed class MsgState : NetMessage
    {
        // If a state is larger than this, we will compress it
        // TODO PVS make this a cvar
        // TODO PVS figure out optimal value
        public const int CompressionThreshold = 128; // Mono
        private const int CompressedSizeEstimateDivisor = 4;

        public override MsgGroups MsgGroup => MsgGroups.Entity;

        public GameState State;
        public MemoryStream StateStream;

        public ZStdCompressionContext CompressionContext;

        internal bool HasWritten;

        internal bool ForceSendReliably;

        // Mono Start
        internal enum DeliveryHint : byte
        {
            Default,
            Sparse,
            Entry,
            Recovery,
        }

        internal DeliveryHint Hint;
        internal bool Accepted;
        internal StateBaseline Baseline;
        internal bool Packed;
        internal bool Fresh;
        // Mono End

        public override int EstimateBufferSize()
        {
            // Mono Start
            if (State != null)
                return 17;
            // Mono End
            var uncompressedLength = (int) StateStream.Length;
            // We have no idea what the compressed size will be but we'll try and guess slightly over
            // mostly want to avoid a small initial size and then immediately copying.
            var payloadLength = uncompressedLength > CompressionThreshold
                ? Math.Max(Math.Min(256, uncompressedLength), uncompressedLength / CompressedSizeEstimateDivisor) // Mono
                : uncompressedLength;
            var compressedLength = uncompressedLength > CompressionThreshold ? payloadLength : 0;

            // Message ID + two variable-length size prefixes + payload.
            return 1
                + VariableInt32Size(uncompressedLength)
                + VariableInt32Size(compressedLength)
                + payloadLength;
        }

        private static int VariableInt32Size(int value)
        {
            // Look at NetSerializer if you want to understand the zigzag.
            var zigzag = (uint) ((value << 1) ^ (value >> 31));
            var size = 1;

            while (zigzag >= 0x80)
            {
                zigzag >>= 7;
                size++;
            }

            return size;
        }

        public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
        {
            MsgSize = buffer.LengthBytes;
            var uncompressedLength = buffer.ReadVariableInt32();
            // Mono Start
            if (uncompressedLength == 0)
            {
                var to = buffer.ReadVariableUInt32();
                var age = buffer.ReadVariableUInt32();
                var input = buffer.ReadVariableUInt32();
                State = new GameState(new GameTick(to - age), new GameTick(to), input,
                    Array.Empty<EntityState>(), Array.Empty<SessionState>(), Array.Empty<NetEntity>());
                return;
            }
            ushort flags = 0;
            if (uncompressedLength < 0)
            {
                uncompressedLength = checked(-uncompressedLength);
                flags = buffer.ReadUInt16();
                Baseline = StateBaseline.For(MsgChannel);
            }
            var compressedLength = buffer.ReadVariableInt32();
            if (compressedLength < 0 || (buffer.Position & 7) != 0)
                throw new InvalidDataException();
            buffer.AssertAtLeastSize(compressedLength == 0 ? uncompressedLength : compressedLength);
            using var finalStream = RobustMemoryManager.GetMemoryStream(uncompressedLength);

            // State is compressed.
            if (compressedLength > 0)
            {
                finalStream.SetLength(uncompressedLength);
                var prefix = (flags & StateBaseline.PrefixMask) != 0 ? Baseline.Prefix(flags) : default;
                ZStdCompressionContext.DecompressWithPrefix(finalStream.AsSpan(),
                    buffer.Data.AsSpan(buffer.PositionInBytes, compressedLength), prefix);
                buffer.Position += compressedLength * 8;
            }
            // State is uncompressed.
            else
            {
                buffer.ReadAlignedMemory(finalStream, uncompressedLength);
            }

            serializer.DeserializeDirect(finalStream, out State);
            if ((flags & StateBaseline.TemplateFlag) != 0)
            {
                var templates = ((RobustSerializer)serializer).Templates.Value ?? throw new InvalidDataException();
                templates.Expand(State);
            }
            if ((flags & StateBaseline.SeedMask) != 0)
                Baseline.Received(flags, finalStream.AsSpan());
            // Mono End

            State.PayloadSize = uncompressedLength;
        }

        public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
        {
            // Mono Start
            if (State != null)
            {
                DebugTools.Assert(StateStream.Length == 0);
                buffer.WriteVariableInt32(0);
                buffer.WriteVariableUInt32(State.ToSequence.Value);
                buffer.WriteVariableUInt32(State.ToSequence.Value - State.FromSequence.Value);
                buffer.WriteVariableUInt32(State.LastProcessedInput);
                HasWritten = true;
                MsgSize = buffer.LengthBytes;
                return;
            }
            ushort flags = Packed ? StateBaseline.TemplateFlag : (ushort)0;
            if (Baseline != null && StateStream.Length >= StateBaseline.MinFrameBytes)
                flags |= Baseline.Prepare(StateStream.AsSpan(), Fresh);
            buffer.WriteVariableInt32(flags == 0 ? (int)StateStream.Length : -(int)StateStream.Length);
            if (flags != 0)
                buffer.Write(flags);
            // Mono End

            // We compress the state.
            if (StateStream.Length > CompressionThreshold)
            {
                // var sw = Stopwatch.StartNew();
                StateStream.Position = 0;
                var buf = ArrayPool<byte>.Shared.Rent(ZStd.CompressBound((int)StateStream.Length));
                // Mono Start
                try
                {
                    var length = (flags & StateBaseline.PrefixMask) == 0
                        ? CompressionContext.Compress2(buf, StateStream.AsSpan())
                        : Baseline.Compress(CompressionContext, buf, StateStream.AsSpan(), flags);
                    if (length + VariableInt32Size(length) < StateStream.Length + 1)
                    {
                        buffer.WriteVariableInt32(length);
                        buffer.Write(buf.AsSpan(0, length));
                    }
                    else
                    {
                        buffer.WriteVariableInt32(0);
                        buffer.Write(StateStream.AsSpan());
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
                // Mono End
            }
            // The state is sent as is.
            else
            {
                // 0 means that the state isn't compressed.
                buffer.WriteVariableInt32(0);
                buffer.Write(StateStream.AsSpan());
            }

            HasWritten = true;
            MsgSize = buffer.LengthBytes;
        }

        // Mono Start
        internal void CheckSendWindow(int packetBytes, int mtu, bool encrypted, NetConnection connection = null)
        {
            var bytes = packetBytes + (encrypted ? NetEncryption.EncryptionOverhead : 0);
            if (ForceSendReliably || !NetUtility.FitsUnreliableWindow(bytes, mtu))
            {
                ForceSendReliably = true;
                return;
            }

            if (Hint == DeliveryHint.Default || packetBytes < CompressionThreshold)
                return;

            var window = NetUtility.GetWindowSize(NetDeliveryMethod.ReliableUnordered);
            var free = window;
            connection?.GetSendQueueInfo(NetDeliveryMethod.ReliableUnordered, SequenceChannel, out window, out free);
            ForceSendReliably = FitsReliableWindow(bytes, mtu, window, free, Hint);
        }

        internal static bool FitsReliableWindow(int bytes, int mtu, int window, int free, DeliveryHint hint)
        {
            const int maxFragmentOverhead = 32;
            var batchLimit = hint == DeliveryHint.Sparse ? 1 : window / 4;
            var available = Math.Min(batchLimit, free - (window - window / 4));
            return available > 0 && mtu > maxFragmentOverhead && bytes <= (mtu - maxFragmentOverhead) * available;
        }
        // Mono End

        /// <summary>
        /// Mono - Delayed connections can send entry batches and isolated updates reliably, as can states beyond the unreliable window.
        ///     Whether this state is sent reliably. Other forced states are: full state requests, and states for a client
        ///     that has not acked for <see cref="CVars.NetForceAckThreshold"/> ticks.
        /// </summary>
        /// <remarks>
        ///     Every other state is sent unreliably. The issue is if we drop a fragment for a state then we can choke waiting for the next reliable one.
        ///     Instead just keep sending the deltas from the last ack and one of them is likely to get through successfully before recovering the dropped packet.
        /// </remarks>
        public bool ShouldSendReliably()
        {
            return ForceSendReliably;
        }

        public override NetDeliveryMethod DeliveryMethod => ShouldSendReliably()
                ? NetDeliveryMethod.ReliableUnordered
                : base.DeliveryMethod;
    }
}
