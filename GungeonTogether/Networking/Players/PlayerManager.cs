using System.Collections.Generic;
using UnityEngine;
using GungeonTogether.Networking.Steam;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking
{
    /// <summary>What we currently know about one remote player (from their position packets).</summary>
    public class RemotePlayerInfo
    {
        public ulong Id;
        public readonly SnapshotBuffer Motion = new SnapshotBuffer();
        public string CharacterPrefab = "";
        public string AnimationClip = "";
        public bool FlipX;
        public int LevelId;          // 0 = unknown / not in a stable level
        public float LastPacketTime;
    }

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

        // How long without a packet before a remote player is considered gone/loading.
        private const float StaleSeconds = 2.5f;

        private readonly Dictionary<ulong, RemotePlayerInfo> _info = new Dictionary<ulong, RemotePlayerInfo>();
        private readonly Dictionary<ulong, RemotePlayerAvatar> _avatars = new Dictionary<ulong, RemotePlayerAvatar>();

        /// <summary>
        /// When true (a real co-op partner is standing in for the remote player) the
        /// sprite stand-ins are not shown.
        /// </summary>
        public bool SuppressAvatars;

        // ------------------------------------------------------------------
        // Receiving
        // ------------------------------------------------------------------

        private RemotePlayerInfo GetOrCreateInfo(ulong id)
        {
            RemotePlayerInfo info;
            if (!_info.TryGetValue(id, out info))
            {
                info = new RemotePlayerInfo { Id = id };
                _info[id] = info;
            }
            return info;
        }

        /// <summary>Records a position packet (host: from a client; client: from host/relay).</summary>
        public void ReceivePosition(PlayerPositionPacket packet)
        {
            RemotePlayerInfo info = GetOrCreateInfo(packet.PlayerId);

            // Changing level: old-level snapshots would glide the avatar across the map.
            if (info.LevelId != packet.LevelId) info.Motion.Clear();

            info.LevelId = packet.LevelId;
            info.FlipX = packet.FlipX;
            if (!string.IsNullOrEmpty(packet.CharacterPrefab)) info.CharacterPrefab = packet.CharacterPrefab;
            if (!string.IsNullOrEmpty(packet.AnimationClip)) info.AnimationClip = packet.AnimationClip;
            info.LastPacketTime = Time.time;
            info.Motion.Add(Time.time, packet.Position, packet.Velocity);
        }

        /// <summary>Called when the host announces a player (PlayerJoin) before any position arrives.</summary>
        public void SpawnRemotePlayer(ulong steamId, Vector2 position, float rotation)
        {
            // Just remember the player. The avatar is created by Update() once the first
            // real position packet says which level they are in (so nobody pops up at 0,0).
            GetOrCreateInfo(steamId);
            Debug.Log($"[PlayerManager] Remote player {steamId} joined");
        }

        public bool TryGetInfo(ulong playerId, out RemotePlayerInfo info)
        {
            return _info.TryGetValue(playerId, out info);
        }

        /// <summary>The most recently heard-from remote player (single-client co-op).</summary>
        public bool TryGetPrimaryRemote(out RemotePlayerInfo info)
        {
            info = null;
            float best = float.MinValue;
            foreach (var kv in _info)
            {
                if (Time.time - kv.Value.LastPacketTime > StaleSeconds) continue;
                if (kv.Value.LastPacketTime > best)
                {
                    best = kv.Value.LastPacketTime;
                    info = kv.Value;
                }
            }
            return info != null;
        }

        /// <summary>True if this player is fresh AND in the same stable level as us.</summary>
        public static bool IsInSameLevel(RemotePlayerInfo info)
        {
            if (info == null || info.LevelId == 0) return false;
            if (Time.time - info.LastPacketTime > StaleSeconds) return false;
            return info.LevelId == GungeonLevels.CurrentLevelId();
        }

        // ------------------------------------------------------------------
        // Avatars (sprite stand-ins) - kept in sync with the data every frame so
        // they survive scene changes without waiting for a packet.
        // ------------------------------------------------------------------

        private void Update()
        {
            using (GungeonTogether.Core.Watchdog.Enter("PlayerManager.Update"))
            {
                UpdateAvatars();
            }
        }

        private void UpdateAvatars()
        {
            foreach (var kv in _info)
            {
                bool shouldShow = !SuppressAvatars && IsInSameLevel(kv.Value);

                RemotePlayerAvatar avatar;
                _avatars.TryGetValue(kv.Key, out avatar);

                // Unity's overloaded == also catches avatars destroyed by a scene change.
                if (avatar == null && _avatars.ContainsKey(kv.Key)) _avatars.Remove(kv.Key);

                if (shouldShow && avatar == null)
                {
                    avatar = RemotePlayerAvatar.Create(kv.Key);
                    _avatars[kv.Key] = avatar;
                    Debug.Log($"[PlayerManager] Showing avatar for {kv.Key} (character={kv.Value.CharacterPrefab})");
                }
                else if (!shouldShow && avatar != null)
                {
                    Destroy(avatar.gameObject);
                    _avatars.Remove(kv.Key);
                }
            }
        }

        /// <summary>Destroys the sprite stand-ins without forgetting the players.</summary>
        public void DestroyAvatars()
        {
            foreach (var kvp in _avatars)
                if (kvp.Value != null) Destroy(kvp.Value.gameObject);
            _avatars.Clear();
        }

        public void RemoveRemotePlayer(ulong steamId)
        {
            RemotePlayerAvatar avatar;
            if (_avatars.TryGetValue(steamId, out avatar))
            {
                if (avatar != null) Destroy(avatar.gameObject);
                _avatars.Remove(steamId);
            }

            if (_info.Remove(steamId))
                Debug.Log($"[PlayerManager] Removed remote player {steamId}");
        }

        public void ClearAll()
        {
            DestroyAvatars();
            _info.Clear();
        }

        // ------------------------------------------------------------------
        // Sending
        // ------------------------------------------------------------------

        /// <summary>Builds our own position packet, or null if we are not in a stable level.</summary>
        public PlayerPositionPacket CreateLocalPositionPacket(ulong playerId)
        {
            // While loading / on a loading screen there is nothing meaningful to say.
            // (Peers notice the silence and hide us instead of showing stale coordinates.)
            if (!GungeonLevels.IsStableGameplayScene()) return null;

            PlayerController player = GameManager.Instance.PrimaryPlayer;
            if (player == null) return null;

            Vector3 pos3 = player.transform.position;
            tk2dSpriteAnimator animator = player.spriteAnimator;
            string clip = (animator != null && animator.CurrentClip != null) ? animator.CurrentClip.name : "";

            return new PlayerPositionPacket
            {
                PlayerId = playerId,
                Position = new Vector2(pos3.x, pos3.y),
                Velocity = player.specRigidbody != null ? player.specRigidbody.Velocity : Vector2.zero,
                Rotation = player.transform.eulerAngles.z,
                IsGrounded = true,
                IsDodgeRolling = player.IsDodgeRolling,
                AnimationState = animator != null ? animator.CurrentFrame : 0,
                SpriteId = -1,
                FlipX = player.sprite != null && player.sprite.FlipX,
                // The object's own name IS its prefab/resource name: "PlayerConvict(Clone)".
                CharacterPrefab = player.gameObject.name.Replace("(Clone)", "").Trim(),
                AnimationClip = clip,
                LevelId = GungeonLevels.CurrentLevelId()
            };
        }
    }
}
