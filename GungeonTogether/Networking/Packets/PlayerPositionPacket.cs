using System.IO;
using UnityEngine;
using GungeonTogether.Networking.Interfaces;
using GungeonTogether.Networking.Enums;

namespace GungeonTogether.Networking.Packets
{
    public class PlayerPositionPacket : INetworkPacket
    {
        public PacketType Type => PacketType.PlayerPosition;

        public ulong PlayerId;
        public Vector2 Position;
        public Vector2 Velocity;
        public float Rotation;
        public bool IsGrounded;
        public bool IsDodgeRolling;
        public int AnimationState;
        public int SpriteId;
        public bool FlipX;

        /// <summary>Resource name of the sender's character prefab, e.g. "PlayerConvict".</summary>
        public string CharacterPrefab = "";
        /// <summary>Name of the sender's current body animation clip, e.g. "run_south".</summary>
        public string AnimationClip = "";
        /// <summary>GungeonLevels.LevelId of the sender's level (0 = not in a stable level).</summary>
        public int LevelId;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(PlayerId);
            writer.Write(Position.x);
            writer.Write(Position.y);
            writer.Write(Velocity.x);
            writer.Write(Velocity.y);
            writer.Write(Rotation);
            writer.Write(IsGrounded);
            writer.Write(IsDodgeRolling);
            writer.Write(AnimationState);
            writer.Write(SpriteId);
            writer.Write(FlipX);
            writer.Write(CharacterPrefab ?? "");
            writer.Write(AnimationClip ?? "");
            writer.Write(LevelId);
        }

        public void Deserialize(BinaryReader reader)
        {
            PlayerId = reader.ReadUInt64();
            Position = new Vector2(reader.ReadSingle(), reader.ReadSingle());
            Velocity = new Vector2(reader.ReadSingle(), reader.ReadSingle());
            Rotation = reader.ReadSingle();
            IsGrounded = reader.ReadBoolean();
            IsDodgeRolling = reader.ReadBoolean();
            AnimationState = reader.ReadInt32();
            SpriteId = reader.ReadInt32();
            FlipX = reader.ReadBoolean();
            CharacterPrefab = reader.ReadString();
            AnimationClip = reader.ReadString();
            LevelId = reader.ReadInt32();
        }
    }
}
