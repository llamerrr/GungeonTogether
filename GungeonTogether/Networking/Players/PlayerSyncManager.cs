using System.Collections.Generic;
using UnityEngine;
using GungeonTogether.Networking.Packets;
using GungeonTogether.Networking.Steam;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Shares each player's vitals (health/armor/ammo/gun) with everyone else.
    ///
    /// Every peer sends its OWN state: the host broadcasts, clients send to the
    /// host, and the host relays to the other clients. Received state is stored
    /// per remote player (for HUDs, name plates, revive logic, etc.) and is
    /// NEVER written into the local player. (Previously a client applied the
    /// host's health/armor/gun onto its own player.)
    /// </summary>
    public class PlayerSyncManager : MonoBehaviour
    {
        private static PlayerSyncManager _instance;
        public static PlayerSyncManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("PlayerSyncManager");
                    _instance = go.AddComponent<PlayerSyncManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private float _lastSyncTime = 0f;
        private const float SYNC_INTERVAL = 0.5f;

        private readonly Dictionary<ulong, PlayerStatePacket> _remoteStates = new Dictionary<ulong, PlayerStatePacket>();
        private readonly Dictionary<ulong, float> _remoteStateTimes = new Dictionary<ulong, float>();

        /// <summary>Latest known vitals for every remote player, keyed by Steam ID.</summary>
        public IEnumerable<KeyValuePair<ulong, PlayerStatePacket>> RemoteStates { get { return _remoteStates; } }

        public bool TryGetRemoteState(ulong playerId, out PlayerStatePacket state)
        {
            return _remoteStates.TryGetValue(playerId, out state);
        }

        /// <summary>Same, plus how many seconds ago that state arrived.</summary>
        public bool TryGetRemoteState(ulong playerId, out PlayerStatePacket state, out float ageSeconds)
        {
            ageSeconds = float.MaxValue;
            if (!_remoteStates.TryGetValue(playerId, out state)) return false;

            float receivedAt;
            if (_remoteStateTimes.TryGetValue(playerId, out receivedAt))
                ageSeconds = Time.time - receivedAt;
            return true;
        }

        private void Awake()
        {
            ETGReflectionHelper.Initialise();
        }

        private void Update()
        {
            var net = NetworkManager.Instance;

            bool isHost = net.IsHost && net.Host != null;
            bool isClient = net.IsClient && net.Client != null && net.Client.IsConnected;
            if (!isHost && !isClient) return;

            if (Time.time - _lastSyncTime <= SYNC_INTERVAL) return;
            _lastSyncTime = Time.time;

            var packet = BuildLocalState();
            if (packet == null) return;

            if (isHost)
                net.Host.Broadcast(packet, reliable: false);
            else
                net.Client.SendPacket(0, packet, reliable: false); // 0 => host
        }

        private PlayerStatePacket BuildLocalState()
        {
            var gm = ETGReflectionHelper.GetGameManager();
            if (gm == null) return null;

            ulong localId = SteamReflectionHelper.GetLocalSteamId();
            if (localId == 0) return null;

            return new PlayerStatePacket
            {
                PlayerId = localId,
                Health = ETGReflectionHelper.GetPlayerHealth(),
                MaxHealth = ETGReflectionHelper.GetPlayerMaxHealth(),
                Armor = ETGReflectionHelper.GetPlayerArmor(),
                MaxArmor = ETGReflectionHelper.GetPlayerMaxArmor(),
                Ammo = ETGReflectionHelper.GetPlayerAmmo(),
                MaxAmmo = ETGReflectionHelper.GetPlayerMaxAmmo(),
                CurrentGunIndex = ETGReflectionHelper.GetPlayerCurrentGunIndex(),
                ActiveItemName = ETGReflectionHelper.GetActiveItemName()
            };
        }

        /// <summary>
        /// Stores another player's vitals. Used on clients (from the host) and on
        /// the host (from clients, via HostController.HandlePlayerState).
        /// </summary>
        public void ApplyPlayerState(PlayerStatePacket packet)
        {
            if (packet == null) return;
            if (packet.PlayerId == SteamReflectionHelper.GetLocalSteamId()) return; // never our own

            _remoteStates[packet.PlayerId] = packet;
            _remoteStateTimes[packet.PlayerId] = Time.time;
        }

        public void ClearRemote(ulong playerId)
        {
            _remoteStates.Remove(playerId);
            _remoteStateTimes.Remove(playerId);
        }

        public void ClearAll()
        {
            _remoteStates.Clear();
            _remoteStateTimes.Clear();
        }
    }
}
