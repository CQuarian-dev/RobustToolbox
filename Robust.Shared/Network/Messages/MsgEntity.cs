using System;
using System.IO;
using Lidgren.Network;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

#nullable disable

namespace Robust.Shared.Network.Messages
{
    public sealed class MsgEntity : NetMessage
    {
        public override MsgGroups MsgGroup => MsgGroups.EntityEvent;

        // SCM-start
        [ThreadStatic] private static MemoryStream _writeStream;
        // SCM-end

        public EntityMessageType Type { get; set; }

        public EntityEventArgs SystemMessage { get; set; }
        public uint Sequence { get; set; }
        public GameTick SourceTick { get; set; }

        public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
        {
            Type = (EntityMessageType)buffer.ReadByte();
            SourceTick = buffer.ReadGameTick();
            Sequence = buffer.ReadUInt32();

            switch (Type)
            {
                case EntityMessageType.SystemMessage:
                {
                    var length = buffer.ReadVariableInt32();
                    buffer.AssertAtLeastSize(length);
                    using var stream = RobustMemoryManager.GetMemoryStream(length);
                    buffer.ReadAlignedMemory(stream, length);
                    SystemMessage = serializer.Deserialize<EntityEventArgs>(stream);
                }
                    break;
            }
        }

        public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
        {
            buffer.Write((byte)Type);
            buffer.Write(SourceTick);
            buffer.Write(Sequence);

            switch (Type)
            {
                case EntityMessageType.SystemMessage:
                {
                    // SCM-start
                    // Nested sends must never write to the outer event's buffer.
                    var stream = _writeStream ?? new MemoryStream();
                    _writeStream = null;
                    serializer.Serialize(stream, SystemMessage);

                    buffer.WriteVariableInt32((int)stream.Length);
                    buffer.Write(stream.AsSpan());

                    // Keep a small scratch buffer per thread, never a large event payload.
                    if (stream.Capacity <= 4096)
                    {
                        stream.SetLength(0);
                        _writeStream = stream;
                    }
                    // SCM-end
                }
                    break;
            }
        }

        public override string ToString()
        {
            var timingData = $"T: {SourceTick} S: {Sequence}";
            switch (Type)
            {
                case EntityMessageType.Error:
                    return "MsgEntity Error";
                case EntityMessageType.SystemMessage:
                    return $"MsgEntity Comp, {timingData}, {SystemMessage}";
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
    }
}
