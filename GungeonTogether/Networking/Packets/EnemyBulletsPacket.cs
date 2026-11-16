using System.Collections.Generic;
using System.IO;
using UnityEngine;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Interfaces;

namespace GungeonTogether.Networking.Packets
{
    /// <summary>One enemy bullet, as the host saw it a moment after it spawned.</summary>
    public struct EnemyBulletEvent
    {
        public int EnemyId;       // which enemy fired it
        public byte BankIndex;    // which AIBulletBank on that enemy (bosses can have several)
        public int NameHash;      // FNV-1a hash of the bullet's name in that bank
        public Vector2 Position;  // where it was
        public Vector2 Velocity;  // measured velocity (units per second)
    }

    /// <summary>
    /// Host -> client (unreliable): a batch of enemy bullets to show. The client
    /// draws them as harmless visuals; real hits are decided by the host.
    /// Kept small enough (<= MaxEvents) to fit in one unreliable Steam packet.
    /// </summary>
    public class EnemyBulletsPacket : INetworkPacket
    {
        public const int MaxEvents = 36; // 36 * 25 bytes = 900 B (+ header), under the ~1.2 KB unreliable limit

        public PacketType Type => PacketType.EnemyBullets;

        public List<EnemyBulletEvent> Events = new List<EnemyBulletEvent>();

        public void Serialize(BinaryWriter writer)
        {
            int count = Events.Count > MaxEvents ? MaxEvents : Events.Count;
            writer.Write((byte)count);
            for (int i = 0; i < count; i++)
            {
                var e = Events[i];
                writer.Write(e.EnemyId);
                writer.Write(e.BankIndex);
                writer.Write(e.NameHash);
                writer.Write(e.Position.x);
                writer.Write(e.Position.y);
                writer.Write(e.Velocity.x);
                writer.Write(e.Velocity.y);
            }
        }

        public void Deserialize(BinaryReader reader)
        {
            Events.Clear();
            int count = reader.ReadByte();
            if (count > MaxEvents) count = MaxEvents; // never trust the wire
            for (int i = 0; i < count; i++)
            {
                Events.Add(new EnemyBulletEvent
                {
                    EnemyId = reader.ReadInt32(),
                    BankIndex = reader.ReadByte(),
                    NameHash = reader.ReadInt32(),
                    Position = new Vector2(reader.ReadSingle(), reader.ReadSingle()),
                    Velocity = new Vector2(reader.ReadSingle(), reader.ReadSingle())
                });
            }
        }
    }
}
