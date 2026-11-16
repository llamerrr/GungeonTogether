using System.IO;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>
    /// Client -> host: "my bullets hit puppet enemy <see cref="EnemyId"/> for
    /// <see cref="Damage"/> in total". The host applies it to the real enemy.
    /// Damage is accumulated client-side for a few frames before sending.
    /// </summary>
    public class EnemyDamagePacket : INetworkPacket
    {
        public PacketType Type => PacketType.EnemyDamage;

        public int EnemyId;
        public float Damage;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(EnemyId);
            writer.Write(Damage);
        }

        public void Deserialize(BinaryReader reader)
        {
            EnemyId = reader.ReadInt32();
            Damage = reader.ReadSingle();
        }
    }
}
