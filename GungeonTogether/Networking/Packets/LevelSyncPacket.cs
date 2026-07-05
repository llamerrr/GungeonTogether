using System.IO;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>
    /// Host -> client. Authoritative level state: which scene the host is on and
    /// the dungeon seed to use, so clients generate an identical dungeon and are
    /// forced onto the same level as the host.
    /// </summary>
    public class LevelSyncPacket : INetworkPacket
    {
        public PacketType Type => PacketType.LevelSync;

        public int Seed;            // Run seed - must be applied BEFORE dungeon generation
        public string SceneName;    // ETG scene name, e.g. "tt_castle"
        public bool IsFoyer;        // True when the host is in the Breach
        public int LevelIndex;      // Host floor index (informational)

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(Seed);
            writer.Write(SceneName ?? "");
            writer.Write(IsFoyer);
            writer.Write(LevelIndex);
        }

        public void Deserialize(BinaryReader reader)
        {
            Seed = reader.ReadInt32();
            SceneName = reader.ReadString();
            IsFoyer = reader.ReadBoolean();
            LevelIndex = reader.ReadInt32();
        }
    }
}
