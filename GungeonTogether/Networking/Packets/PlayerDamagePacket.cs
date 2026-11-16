using System.IO;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>
    /// Host -> client: the host-side stand-in for this client's player just lost
    /// <see cref="Damage"/> (health + armor combined). The client applies it to its
    /// own player so enemy hits simulated on the host actually hurt the client.
    /// </summary>
    public class PlayerDamagePacket : INetworkPacket
    {
        public PacketType Type => PacketType.PlayerDamage;

        public float Damage;

        public void Serialize(BinaryWriter writer) => writer.Write(Damage);
        public void Deserialize(BinaryReader reader) => Damage = reader.ReadSingle();
    }
}
