using System.IO;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>
    /// Client -> host: "my player is standing in the elevator" (or has stepped out again).
    /// LevelId says which level that elevator is in, so the host never counts a player
    /// who is in a different level's elevator.
    /// </summary>
    public class ElevatorReadyPacket : INetworkPacket
    {
        public PacketType Type => PacketType.ElevatorReady;

        public bool Ready;
        public int LevelId;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(Ready);
            writer.Write(LevelId);
        }

        public void Deserialize(BinaryReader reader)
        {
            Ready = reader.ReadBoolean();
            LevelId = reader.ReadInt32();
        }
    }
}
