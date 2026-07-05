using System.Collections.Generic;
using UnityEngine;
using GungeonTogether.Networking.Steam;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking
{
    public class PlayerManager : MonoBehaviour
    {
        private static PlayerManager _instance;
        public static PlayerManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("PlayerManager");
                    _instance = go.AddComponent<PlayerManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private Dictionary<ulong, RemotePlayerAvatar> _remotePlayers = new Dictionary<ulong, RemotePlayerAvatar>();

        public PlayerPositionPacket CreateLocalPositionPacket(ulong playerId)
        {
            GameManager gameManager = Object.FindObjectOfType<GameManager>();
            PlayerController player = gameManager != null ? gameManager.PrimaryPlayer : null;
            if (player == null) return null;

            Vector3 pos3 = player.transform.position;
            var packet = new PlayerPositionPacket
            {
                PlayerId = playerId,
                Position = new Vector2(pos3.x, pos3.y),
                Velocity = Vector2.zero,
                Rotation = player.transform.eulerAngles.z,
                IsGrounded = true,
                IsDodgeRolling = player.IsDodgeRolling,
                AnimationState = player.spriteAnimator != null ? player.spriteAnimator.CurrentFrame : 0,
                SpriteId = -1,
                FlipX = player.sprite != null && player.sprite.FlipX
            };

            return packet;
        }

        public void SpawnRemotePlayer(ulong steamId, Vector2 position, float rotation)
        {
            if (_remotePlayers.ContainsKey(steamId)) return;

            RemotePlayerAvatar player = RemotePlayerAvatar.Create(steamId, position, rotation);
            _remotePlayers[steamId] = player;
            Debug.Log($"[PlayerManager] Spawned remote player {steamId} at {position}");
        }

        public void UpdateRemotePlayer(ulong steamId, Vector2 position, float rotation, bool flipX = false)
        {
            RemotePlayerAvatar player;
            _remotePlayers.TryGetValue(steamId, out player);

            // Unity's overloaded null check also catches avatars destroyed by a
            // scene change (e.g. foyer -> dungeon), so stale entries are dropped
            // and the avatar is respawned instead of throwing on Apply().
            if (player == null)
            {
                _remotePlayers.Remove(steamId);
                SpawnRemotePlayer(steamId, position, rotation);
                _remotePlayers.TryGetValue(steamId, out player);
            }

            if (player != null)
            {
                player.Apply(position, rotation, flipX);
            }
        }

        public void RemoveRemotePlayer(ulong steamId)
        {
            RemotePlayerAvatar player;
            if (_remotePlayers.TryGetValue(steamId, out player))
            {
                Destroy(player.gameObject);
                _remotePlayers.Remove(steamId);
                Debug.Log($"[PlayerManager] Removed remote player {steamId}");
            }
        }

        public void ClearAll()
        {
            foreach (var kvp in _remotePlayers)
                Destroy(kvp.Value.gameObject);
            _remotePlayers.Clear();
        }
    }
}
