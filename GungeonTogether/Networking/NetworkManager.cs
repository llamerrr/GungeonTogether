using System;
using System.Collections.Generic;
using UnityEngine;
using GungeonTogether.Core;
using GungeonTogether.Systems.Logging;
using GungeonTogether.Networking.Interfaces;
using GungeonTogether.Networking.Enums;
using GungeonTogether.Networking.Serialization;
using GungeonTogether.Networking.Steam;
using GungeonTogether.Networking.Packets;
using Debug = GungeonTogether.Systems.Logging.Debug;
using static ETGMod;
using GungeonTogether.Networking.Sync;

namespace GungeonTogether.Networking
{
    public class NetworkManager
    {
        private static NetworkManager _instance;
        public static NetworkManager Instance => _instance ?? (_instance = new NetworkManager());

        public bool IsHost { get; private set; }
        public bool IsClient { get; private set; }
        public bool IsConnected => (CurrentRole != null);

        public INetworkRole CurrentRole { get; private set; }
        public HostController Host { get; private set; }
        public ClientController Client { get; private set; }

        private SteamP2PManager _p2p;
        private SteamLobbyManager _lobby;

        // v9: adds ProfileChunk (host progression sync for matching floors).
        // v8: adds ElevatorReady / ElevatorStatus (everyone-in-the-elevator vote).
        // v7: adds LevelFingerprint (floor match check).
        // v6: position packets carry character/animation/level; level sync only announces real levels.
        // v5: adds EnemyBullets (host -> client enemy fire visuals).
        // v4: adds PlayerDamage / EnemyDamage packets and host-side co-op partner.
        // v3: PlayerState is now "each peer sends its own vitals" (no longer applied to the
        // local player), WorldState no longer carries per-step movement, and rejected
        // connections are reported to the client. Old builds must not mix with this one.
        public const int ProtocolVersion = 9;

        public void Initialise()
        {
            try
            {
                Debug.Log("NetworkManager: Initializing P2P Manager...");
                _p2p = SteamP2PManager.Instance;
                _p2p.Initialise();
                _p2p.OnPacketReceived += HandlePacket;
                Debug.Log("NetworkManager: P2P Manager initialized.");

                Debug.Log("NetworkManager: Initializing Lobby Manager...");
                _lobby = SteamLobbyManager.Instance;
                _lobby.Initialise();
                Debug.Log("NetworkManager: Lobby Manager initialized.");
                
                Debug.Log("NetworkManager Initialised.");
                PlayerManager.Instance.gameObject.SetActive(true);
                ETGReflectionHelper.Initialise();
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"NetworkManager: Exception during initialization: {ex.GetType().Name}: {ex.Message}");
                Debug.LogError($"NetworkManager: Stack trace: {ex.StackTrace}");
                throw;
            }
        }

        public void Update()
        {
            _lobby?.Update();
            _p2p?.Update();
            CurrentRole?.Update();
        }

        public void StartHosting()
        {
            if (CurrentRole != null) Shutdown();
            ResetSessionState();

            IsHost = true;
            IsClient = false;
            
            Host = new HostController();
            Host.Initialise();
            Host.StartSession();
            
            CurrentRole = Host;

            // Make sure this session has a deterministic dungeon seed that
            // can be shared with clients so they generate identical floors.
            LevelSyncManager.Instance.EnsureHostSeed();

            Debug.Log("Started Hosting.");
        }

        public void ConnectTo(ulong hostId)
        {
            if (CurrentRole != null) Shutdown();
            ResetSessionState();

            IsHost = false;
            IsClient = true;

            Client = new ClientController();
            Client.OnConnectionFailed += HandleClientConnectionFailed;
            Client.Initialise();
            Client.Connect(hostId);

            CurrentRole = Client;
            Debug.Log($"Connecting to host {hostId}...");
        }

        public void Shutdown()
        {
            bool hadSession = CurrentRole != null;

            CurrentRole?.Shutdown();
            CurrentRole = null;
            Host = null;
            Client = null;
            IsHost = false;
            IsClient = false;

            // Leaving "client mode" matters: while IsClient is true, EnemyPatches
            // destroys every locally spawned enemy. Clean up everything the
            // session owned so solo play afterwards is unaffected.
            if (hadSession) ResetSessionState();
        }

        private void HandleClientConnectionFailed(string reason)
        {
            Debug.LogWarning($"[NetworkManager] Could not join session: {reason}");
            Shutdown();
        }

        /// <summary>Drops all per-session state (avatars, synced stats, entities, level/world sync).</summary>
        private void ResetSessionState()
        {
            CoopBridge.Instance.ResetState();
            LevelCheckManager.Instance.ResetState();
            ElevatorVoteManager.Instance.ResetState();
            ProfileSyncManager.Instance.ResetState();
            EnemyBulletSync.Instance.ResetState();
            PlayerManager.Instance.ClearAll();
            PlayerSyncManager.Instance.ClearAll();
            EnemySyncManager.Instance.ResetState();
            WorldSyncManager.Instance.ResetState();
            LevelSyncManager.Instance.ResetState();
        }

        private void HandlePacket(ulong senderId, byte[] data)
        {
            try
            {
                Debug.Log($"[NetworkManager] HandlePacket from {senderId}, data length={data.Length}");
                INetworkPacket packet = PacketSerializer.Deserialize(data);
                if (packet == null)
                {
                    Debug.LogWarning($"[NetworkManager] Failed to deserialize packet from {senderId}");
                    return;
                }
                Debug.Log($"[NetworkManager] Received packet type: {packet.Type} from {senderId}");
                ProcessPacket(senderId, packet);
            }
            catch (Exception e)
            {
                Debug.LogError($"Error handling packet from {senderId}: {e}");
            }
        }

        private void ProcessPacket(ulong senderId, INetworkPacket packet)
        {
            // Route packet to appropriate controller or handle globally
            switch (packet.Type)
            {
                case PacketType.ConnectionRequest:
                    if (IsHost)
                    {
                        var req = (ConnectionRequestPacket)packet;
                        Debug.Log($"[NetworkManager] Host received ConnectionRequest from {senderId}, version={req.ProtocolVersion}");
                        Host.HandleJoinRequest(senderId, req.ClientId, req.ProtocolVersion);
                    }
                    break;
                case PacketType.ConnectionAccepted:
                    if (IsClient)
                    {
                        Client.HandleConnectionAccepted(senderId, (ConnectionAcceptedPacket)packet);
                    }
                    break;
                
                case PacketType.PlayerPosition:
                    var posPacket = (PlayerPositionPacket)packet;
                    if (IsClient && posPacket.PlayerId != SteamReflectionHelper.GetLocalSteamId())
                    {
                        PlayerManager.Instance.ReceivePosition(posPacket);
                    }
                    else if (IsHost)
                    {
                        Host.HandlePlayerPosition(senderId, posPacket);
                    }
                    break;
                case PacketType.ConnectionRejected:
                    if (IsClient && Client != null)
                    {
                        Client.HandleConnectionRejected(senderId, (ConnectionRejectedPacket)packet);
                    }
                    break;
                case PacketType.Disconnect:
                    if (IsHost)
                    {
                        Host.HandleClientDisconnect(senderId);
                    }
                    else if (IsClient && Client != null && senderId == Client.HostId)
                    {
                        Debug.Log("[NetworkManager] Host ended the session.");
                        Shutdown();
                    }
                    break;
                case PacketType.PlayerJoin:
                    var joinPacket = (PlayerJoinPacket)packet;
                    if (IsClient && joinPacket.PlayerId != SteamReflectionHelper.GetLocalSteamId())
                    {
                        PlayerManager.Instance.SpawnRemotePlayer(joinPacket.PlayerId, joinPacket.Position, joinPacket.Rotation);
                    }
                    break;

                case PacketType.PlayerLeave:
                    var leavePacket = (PlayerLeavePacket)packet;
                    if (IsClient)
                    {
                        PlayerManager.Instance.RemoveRemotePlayer(leavePacket.PlayerId);
                        PlayerSyncManager.Instance.ClearRemote(leavePacket.PlayerId);
                    }
                    else if (IsHost)
                    {
                        // Host should also remove from its list of connected clients
                        Host.HandleClientDisconnect(leavePacket.PlayerId);
                    }
                    break;
                case PacketType.RoomChange:
                    // Informational only. Do NOT clear puppet enemies here: the host's
                    // EnemySpawn packets for the new room can arrive before this packet,
                    // and clearing would destroy them. Puppets are cleaned up on scene
                    // change (EnemySyncManager) and on EnemyDeath packets.
                    break;

                case PacketType.EnemySpawn:
                    if (IsClient) EnemySyncManager.Instance.SpawnRemoteEnemy((EnemySpawnPacket)packet);
                    break;

                case PacketType.EnemyState:
                    if (IsClient) EnemySyncManager.Instance.ApplyEnemyState((EnemyStatePacket)packet);
                    break;

                case PacketType.EnemyDeath:
                    if (IsClient) EnemySyncManager.Instance.HandleEnemyDeath((EnemyDeathPacket)packet);
                    break;
                case PacketType.WorldState:
                    if (IsClient)
                    {
                        var world = (WorldStatePacket)packet;
                        Debug.Log($"[Client] Received WorldStatePacket: isFoyer={world.IsFoyer}, floor={world.FloorIndex}, pos={world.Position}");
                        WorldSyncManager.Instance.ApplyWorldState(world);
                    }
                    break;
                case PacketType.EnemyBullets:
                    if (IsClient) EnemyBulletSync.Instance.HandleBullets((EnemyBulletsPacket)packet);
                    break;
                case PacketType.ProfileChunk:
                    if (IsClient) ProfileSyncManager.Instance.OnChunk((ProfileChunkPacket)packet);
                    break;
                case PacketType.ElevatorReady:
                    if (IsHost) Host.HandleElevatorReady(senderId, (ElevatorReadyPacket)packet);
                    break;
                case PacketType.ElevatorStatus:
                    if (IsClient) ElevatorVoteManager.Instance.OnStatus((ElevatorStatusPacket)packet);
                    break;
                case PacketType.LevelFingerprint:
                    LevelCheckManager.Instance.OnPeerFingerprint((LevelFingerprintPacket)packet);
                    break;
                case PacketType.PlayerDamage:
                    if (IsClient) CoopBridge.ApplyDamageFromHost((PlayerDamagePacket)packet);
                    break;
                case PacketType.EnemyDamage:
                    if (IsHost) Host.HandleEnemyDamage(senderId, (EnemyDamagePacket)packet);
                    break;
                case PacketType.PlayerState:
                    var playerState = (PlayerStatePacket)packet;
                    if (IsClient) PlayerSyncManager.Instance.ApplyPlayerState(playerState);
                    else if (IsHost) Host.HandlePlayerState(senderId, playerState);
                    break;
                case PacketType.LoadingState:
                    var load = (LoadingStatePacket)packet;
                    if (IsClient) LoadingSyncManager.Instance.ApplyLoadingState(load.IsLoading);
                    break;
                case PacketType.LevelSync:
                    if (IsClient)
                    {
                        var levelSync = (LevelSyncPacket)packet;
                        Debug.Log($"[Client] Received LevelSyncPacket: scene={levelSync.SceneName}, seed={levelSync.Seed}, foyer={levelSync.IsFoyer}");
                        LevelSyncManager.Instance.ApplyLevelSync(levelSync);
                    }
                    break;
            }
        }

        public void SendPacket(ulong targetId, INetworkPacket packet, bool reliable = true)
        {
            CurrentRole?.SendPacket(targetId, packet, reliable);
        }
    }
}
