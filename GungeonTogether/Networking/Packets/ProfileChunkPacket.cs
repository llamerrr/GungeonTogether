using System.IO;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>
    /// One piece of the host's (compressed, serialized) progression profile. A profile is
    /// far bigger than any other packet, so it is split into chunks and reassembled by
    /// the client. TransferId identifies one transfer; Index/Count position the chunk.
    /// </summary>
    public class ProfileChunkPacket : INetworkPacket
    {
        public PacketType Type => PacketType.ProfileChunk;

        public int TransferId;
        public ushort Index;
        public ushort Count;
        public byte[] Data = new byte[0];

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(TransferId);
            writer.Write(Index);
            writer.Write(Count);
            writer.Write(Data.Length);
            writer.Write(Data);
        }

        public void Deserialize(BinaryReader reader)
        {
            TransferId = reader.ReadInt32();
            Index = reader.ReadUInt16();
            Count = reader.ReadUInt16();
            int length = reader.ReadInt32();
            Data = (length > 0 && length <= 1024 * 1024) ? reader.ReadBytes(length) : new byte[0];
        }
    }
}
