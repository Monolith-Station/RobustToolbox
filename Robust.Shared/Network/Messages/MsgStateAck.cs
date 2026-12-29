using Lidgren.Network;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

#nullable disable

namespace Robust.Shared.Network.Messages
{
    public sealed class MsgStateAck : NetMessage
    {
        public override MsgGroups MsgGroup => MsgGroups.Entity;

        public GameTick Sequence { get; set; }

        public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
        {
            Sequence = new GameTick(buffer.ReadUInt32());
            // Mono Start
            if (buffer.LengthBits - buffer.Position == 72 && MsgChannel != null && serializer is RobustSerializer robust)
                StateBaseline.For(MsgChannel).Confirm(buffer.ReadByte(), buffer.ReadUInt64(), robust.Templates.Value);
            // Mono End
        }

        public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
        {
            buffer.Write(Sequence.Value);
            // Mono Start
            if (MsgChannel != null && serializer is RobustSerializer robust && StateBaseline.For(MsgChannel).Advertise(out var mask))
            {
                buffer.Write(mask);
                buffer.Write(robust.Templates.Value?.Version ?? 0);
            }
            // Mono End
        }
    }
}
