using UnityEngine;
using GungeonTogether.Networking;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Host -> client world state (foyer/floor/room + host position).
    ///
    /// Two rules this class now enforces:
    ///  1. The host only broadcasts when the foyer/floor/ROOM changes. Position is
    ///     carried in the packet but is never what triggers a send. (Previously the
    ///     host broadcast a reliable packet on every movement step.)
    ///  2. The client is placed at the host's position only ONCE per level: after
    ///     joining, and after each level load. (Previously every packet teleported
    ///     the client, pinning it to the host.) Level changes themselves are owned
    ///     by LevelSyncManager - this class never loads floors.
    /// </summary>
    public class WorldSyncManager : MonoBehaviour
    {
        private static WorldSyncManager _instance;
        public static WorldSyncManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("WorldSyncManager");
                    _instance = go.AddComponent<WorldSyncManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        // If the host's packet never matches our floor (e.g. floor index mismatch),
        // place the client anyway after this long rather than leaving it stranded.
        private const float PlacementFallbackSeconds = 10f;
        private const float PlacementCheckInterval = 0.25f;

        // Host state
        private string _lastWorldState = "";

        // Client state
        private WorldStatePacket _lastReceived;
        private bool _needsPlacement = true;
        private float _placementRequestedAt;
        private float _nextPlacementCheck;

        private void Awake()
        {
            ETGReflectionHelper.Initialise();
            _placementRequestedAt = Time.realtimeSinceStartup;
        }

        private void Update()
        {
            var net = NetworkManager.Instance;
            if (net.IsHost)
            {
                SyncHostWorldState();
            }
            else if (net.IsClient && _needsPlacement && _lastReceived != null)
            {
                if (Time.realtimeSinceStartup < _nextPlacementCheck) return;
                _nextPlacementCheck = Time.realtimeSinceStartup + PlacementCheckInterval;
                TryPlace();
            }
        }

        // ------------------------------------------------------------------
        // Host
        // ------------------------------------------------------------------

        private void SyncHostWorldState()
        {
            var gm = ETGReflectionHelper.GetGameManager();
            if (gm == null) return;
            if (NetworkManager.Instance.Host == null) return;

            bool isFoyer = ETGReflectionHelper.IsInFoyer();
            int floorIndex = ETGReflectionHelper.GetCurrentFloorIndex();
            string roomId = ETGReflectionHelper.GetCurrentRoomIdentifier();

            // Position is deliberately NOT part of the change key.
            string key = isFoyer + "|" + floorIndex + "|" + roomId;
            if (key == _lastWorldState) return;
            _lastWorldState = key;

            Vector3 pos = ETGReflectionHelper.GetPlayerPosition();
            float rot = ETGReflectionHelper.GetPlayerRotation();

            Debug.Log("[WorldSync] Host world changed: isFoyer=" + isFoyer + ", floor=" + floorIndex + ", room=" + roomId);

            var packet = new WorldStatePacket
            {
                IsFoyer = isFoyer,
                FloorIndex = floorIndex,
                RoomIdentifier = roomId,
                Position = new Vector2(pos.x, pos.y),
                Rotation = rot
            };
            NetworkManager.Instance.Host.Broadcast(packet, reliable: true);
        }

        // ------------------------------------------------------------------
        // Client
        // ------------------------------------------------------------------

        /// <summary>Called from NetworkManager when a WorldStatePacket arrives.</summary>
        public void ApplyWorldState(WorldStatePacket packet)
        {
            _lastReceived = packet;     // always remember the latest host state
            if (_needsPlacement) TryPlace();
        }

        /// <summary>
        /// Called by LevelSyncManager after the client finished loading the host's
        /// level, so the client gets placed near the host once on the new floor.
        /// </summary>
        public void RequestPlacement()
        {
            _needsPlacement = true;
            _placementRequestedAt = Time.realtimeSinceStartup;
        }

        /// <summary>Clears all session state (call on connect / disconnect).</summary>
        public void ResetState()
        {
            _lastWorldState = "";
            _lastReceived = null;
            _needsPlacement = true;
            _placementRequestedAt = Time.realtimeSinceStartup;
        }

        private void TryPlace()
        {
            if (_lastReceived == null) return;

            // Never place mid-load.
            if (LevelSyncManager.Instance.IsApplyingLevel || !GungeonLevels.IsStableGameplayScene()) return;

            bool sameLevel = _lastReceived.IsFoyer == ETGReflectionHelper.IsInFoyer()
                && (_lastReceived.IsFoyer || _lastReceived.FloorIndex == ETGReflectionHelper.GetCurrentFloorIndex());

            bool timedOut = Time.realtimeSinceStartup - _placementRequestedAt > PlacementFallbackSeconds;
            if (!sameLevel && !timedOut) return; // wait for a packet from our own level

            _needsPlacement = false;
            ETGReflectionHelper.TeleportToPosition(_lastReceived.Position, _lastReceived.Rotation);
            Debug.Log("[WorldSync] Client placed at host position " + _lastReceived.Position + (sameLevel ? "" : " (fallback)"));
        }
    }
}
