using System.IO;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>
    /// Host -> clients: the current state of the elevator vote. Phase values are
    /// ElevatorPhase (Idle, Gathering, LockIn, Forced, Departing). Phase == Departing
    /// is the "go" signal: every client runs its own elevator departure.
    /// </summary>
    public class ElevatorStatusPacket : INetworkPacket
    {
        public PacketType Type => PacketType.ElevatorStatus;

        public byte Phase;
        public byte ReadyCount;
        public byte TotalCount;
        public float SecondsLeft;   // for LockIn / Forced

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(Phase);
            writer.Write(ReadyCount);
            writer.Write(TotalCount);
            writer.Write(SecondsLeft);
        }

        public void Deserialize(BinaryReader reader)
        {
            Phase = reader.ReadByte();
            ReadyCount = reader.ReadByte();
            TotalCount = reader.ReadByte();
            SecondsLeft = reader.ReadSingle();
        }
    }
}
