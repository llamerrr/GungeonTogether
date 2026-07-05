using System;
using System.Collections.Generic;
using UnityEngine;
using GungeonTogether.Networking.Interfaces;
using GungeonTogether.Networking.Steam;
using GungeonTogether.Networking.Packets;
using GungeonTogether.Systems.Logging;
using Debug = GungeonTogether.Systems.Logging.Debug;

namespace GungeonTogether.Networking
{
    public class HostController : IHost
    {
        private List<ulong> _connectedClients = new List<ulong>();
        private Dictionary<ulong, ulong> _clientPlayerIds = new Dictionary<ulong, ulong>();
        private SteamP2PManager _p2p;
        private float _nextPositionSendTime;
        private const float PositionSendInterval = 0.25f;

        public void Initialise()
        {
            _p2p = SteamP2PManager.Instance;
            _p2p.OnP2PSessionFailed += HandleP2PSessionFailed;
            Debug.Log("HostController Initialised.");
        }

        public void StartSession()
        {
            // Initialise game state for hosting
            Debug.Log("Session Started.");
        }

        public void Update()
        {
            if (_connectedClients.Count == 0) return;
            if (Time.realtimeSinceStartup < _nextPositionSendTime) return;

            _nextPositionSendTime = Time.realtimeSinceStartup + PositionSendInterval;
            ulong localId = _p2p.LocalSteamID != 0 ? _p2p.LocalSteamID : SteamReflectionHelper.GetLocalSteamId();
            var packet = PlayerManager.Instance.CreateLocalPositionPacket(localId);
            if (packet != null)
            {
                Broadcast(packet, reliable: false);
            }
        }

        public void Shutdown()
        {
            if (_p2p != null)
            {
                _p2p.OnP2PSessionFailed -= HandleP2PSessionFailed;
            }

            foreach (var client in _connectedClients)
            {
                // Send disconnect packet
            }
            _connectedClients.Clear();
            _clientPlayerIds.Clear();
        }

        private void HandleP2PSessionFailed(ulong clientId)
        {
            HandleClientDisconnect(clientId);
        }

        private void AcceptP2PSession(ulong playerId)
        {
            try
            {
                if (SteamReflectionHelper.AcceptP2PSessionMethod != null)
                {
                    object steamIdObj = SteamReflectionHelper.CreateCSteamID(playerId);
                    SteamReflectionHelper.AcceptP2PSessionMethod.Invoke(null, new object[] { steamIdObj });
                    Debug.Log($"[Host] Accepted P2P session with {playerId}.");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Host] Failed to accept P2P session with {playerId}: {e.Message}");
            }
        }

        public void HandleJoinRequest(ulong playerId)
        {
            HandleJoinRequest(playerId, playerId, NetworkManager.ProtocolVersion);
        }

        public void HandleJoinRequest(ulong playerId, int protocolVersion)
        {
            HandleJoinRequest(playerId, playerId, protocolVersion);
        }

        public void HandleJoinRequest(ulong transportId, ulong playerId, int protocolVersion)
        {
            Debug.Log($"[Host] HandleJoinRequest from {playerId}, version={protocolVersion}, expected={NetworkManager.ProtocolVersion}");

            if (protocolVersion != NetworkManager.ProtocolVersion)
            {
                var reject = new ConnectionRejectedPacket { ProtocolVersion = NetworkManager.ProtocolVersion };
                SendPacket(transportId, reject, reliable: true);
                Debug.Log($"[Host] Rejected {playerId} – protocol mismatch");
                return;
            }

            if (_connectedClients.Contains(transportId))
            {
                Debug.Log($"[Host] Player {playerId} already connected");
                return;
            }

            _connectedClients.Add(transportId);
            _clientPlayerIds[transportId] = playerId != 0 ? playerId : transportId;
            Debug.Log($"[Host] Player {playerId} added to connected clients (total {_connectedClients.Count})");

            // Accept the P2P session (already accepted via callback, but ensure it)
            AcceptP2PSession(transportId);

            // Send ConnectionAcceptedPacket
            var accept = new ConnectionAcceptedPacket
            {
                HostId = SteamReflectionHelper.GetLocalSteamId(),
                ProtocolVersion = NetworkManager.ProtocolVersion
            };
            SendPacket(transportId, accept, reliable: true);

            // Now broadcast current world state to the new client
            SendCurrentWorldState(transportId);

            // Send the authoritative level + dungeon seed so the client generates
            // an identical dungeon and is forced onto the host's level.
            Sync.LevelSyncManager.Instance.SendCurrentLevelTo(transportId);
        }

        private void SendCurrentWorldState(ulong targetId)
        {
            var gm = ETGReflectionHelper.GetGameManager();
            if (gm == null) return;

            bool isFoyer = ETGReflectionHelper.IsInFoyer();
            int floorIndex = ETGReflectionHelper.GetCurrentFloorIndex();
            string roomId = ETGReflectionHelper.GetCurrentRoomIdentifier();
            Vector3 pos = ETGReflectionHelper.GetPlayerPosition();
            float rot = ETGReflectionHelper.GetPlayerRotation();

            var packet = new WorldStatePacket
            {
                IsFoyer = isFoyer,
                FloorIndex = floorIndex,
                RoomIdentifier = roomId,
                Position = new Vector2(pos.x, pos.y),
                Rotation = rot
            };
            SendPacket(targetId, packet, reliable: true);
            Debug.Log($"[Host] Sent initial world state to {targetId}: isFoyer={isFoyer}, floor={floorIndex}");
        }

        public void HandlePlayerPosition(ulong senderId, PlayerPositionPacket packet)
        {
            ulong playerId = packet.PlayerId != 0 ? packet.PlayerId : senderId;
            ulong registeredPlayerId;
            if (_clientPlayerIds.TryGetValue(senderId, out registeredPlayerId) && registeredPlayerId != 0)
            {
                playerId = registeredPlayerId;
            }

            if (!_connectedClients.Contains(senderId) && !_connectedClients.Contains(playerId))
            {
                // Don't auto-join on a bare position packet - that bypasses the
                // ConnectionRequest/ConnectionAccepted handshake (and its protocol
                // version check). Drop it and wait for a real handshake instead.
                Debug.LogWarning($"[Host] Ignored position packet from unrecognised sender {senderId} / player {playerId} (no active connection).");
                return;
            }

            Debug.Log($"[Host] Position from {playerId}: ({packet.Position.x:0.00}, {packet.Position.y:0.00})");
            PlayerManager.Instance.UpdateRemotePlayer(playerId, packet.Position, packet.Rotation, packet.FlipX);

            // Relay this player's position to every other connected client.
            Broadcast(packet, senderId, reliable: false);
        }

        public void SendPacket(ulong targetId, INetworkPacket packet, bool reliable = true)
        {
            byte[] data = Serialization.PacketSerializer.Serialize(packet);
            _p2p.SendPacket(targetId, data, reliable);
        }

        public void Broadcast(INetworkPacket packet, ulong excludeId = 0, bool reliable = true)
        {
            byte[] data = Serialization.PacketSerializer.Serialize(packet);
            int count = 0;
            foreach (var client in _connectedClients)
            {
                if (client != excludeId)
                {
                    _p2p.SendPacket(client, data, reliable);
                    count++;
                }
            }
            Debug.Log($"[Host] Broadcasted {packet.Type} to {count} clients (excluded {excludeId})");
        }
        public void HandleClientDisconnect(ulong clientId)
        {
            if (_connectedClients.Remove(clientId))
            {
                _clientPlayerIds.Remove(clientId);
                Debug.Log($"Client {clientId} disconnected.");
            }
        }
    }

}
