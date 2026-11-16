using System.IO;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>
    /// A short fingerprint of the floor a peer just generated (room names, positions
    /// and sizes). Both sides exchange these so a mismatch - the same seed producing a
    /// different floor because of different save progression - is reported
    /// immediately instead of showing up later as "enemies in the wrong places".
    /// </summary>
    public class LevelFingerprintPacket : INetworkPacket
    {
        public PacketType Type => PacketType.LevelFingerprint;

        public int LevelId;     // GungeonLevels.LevelId of the scene the fingerprint is for
        public int RoomCount;
        public int Hash;           // layout: room names, positions, sizes
        public int ContentCount;
        public int ContentHash;    // content: shop items, chests, pedestals (what RNG/pools decided)

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(LevelId);
            writer.Write(RoomCount);
            writer.Write(Hash);
            writer.Write(ContentCount);
            writer.Write(ContentHash);
        }

        public void Deserialize(BinaryReader reader)
        {
            LevelId = reader.ReadInt32();
            RoomCount = reader.ReadInt32();
            Hash = reader.ReadInt32();
            ContentCount = reader.ReadInt32();
            ContentHash = reader.ReadInt32();
        }
    }
}
