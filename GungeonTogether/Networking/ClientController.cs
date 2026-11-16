using System;
using GungeonTogether.Networking.Interfaces;
using GungeonTogether.Networking.Steam;
using GungeonTogether.Networking.Packets;
using GungeonTogether.Systems.Logging;
using UnityEngine;
using Debug = GungeonTogether.Systems.Logging.Debug;

namespace GungeonTogether.Networking
{
    public class ClientController : IClient
    {
        private ulong _hostId;
        private SteamP2PManager _p2p;
        public bool IsConnected { get; private set; }

        /// <summary>Steam ID of the host this client is (or was) connecting to.</summary>
        public ulong HostId { get { return _hostId; } }

        /// <summary>Raised once when connecting fails (rejected, timed out, protocol mismatch).</summary>
        public event Action<string> OnConnectionFailed;

        private const float ConnectTimeout = 15f;
        private float _connectStartTime;
        private bool _failed;

        private float _nextPositionSendTime;
        private const float PositionSendInterval = 0.05f; // 20 Hz

        public void Initialise()
        {
            _p2p = SteamP2PManager.Instance;
            Debug.Log("ClientController Initialised.");
        }

        private bool _connectPending = false;
        private float _connectRetryTimer = 0f;
        private const float ConnectRetryInterval = 1f;

        public void Connect(ulong hostId)
        {
            _hostId = hostId;
            IsConnected = false;
            _connectPending = true;
            _failed = false;
            _connectRetryTimer = 0f;
            _connectStartTime = Time.realtimeSinceStartup;
            Debug.Log($"[Client] Connect called to {hostId}, sending initial connection request...");
        }

        public void Update()
        {
            if (_connectPending && Time.realtimeSinceStartup - _connectStartTime > ConnectTimeout)
            {
                Fail($"Timed out after {ConnectTimeout:0}s waiting for host {_hostId} to accept the connection");
                return;
            }

            if (_connectPending && Time.realtimeSinceStartup >= _connectRetryTimer)
            {
                _connectRetryTimer = Time.realtimeSinceStartup + ConnectRetryInterval;
                Debug.Log($"Sending connection request to {_hostId}...");
                SendPacket(_hostId, new ConnectionRequestPacket
                {
                    ClientId = _p2p.LocalSteamID,
                    ProtocolVersion = NetworkManager.ProtocolVersion
                }, reliable: true);
            }
            if (!IsConnected) return;

            if (Time.realtimeSinceStartup < _nextPositionSendTime) return;
            _nextPositionSendTime = Time.realtimeSinceStartup + PositionSendInterval;

            ulong localId = _p2p.LocalSteamID != 0 ? _p2p.LocalSteamID : SteamReflectionHelper.GetLocalSteamId();
            if (localId == 0) return;

            var packet = PlayerManager.Instance.CreateLocalPositionPacket(localId);
            if (packet == null) return;

            SendPacket(_hostId, packet, reliable: false);
            Debug.Log($"[Client] Sent position packet: ({packet.Position.x:0.00}, {packet.Position.y:0.00})");
        }

        public void HandleConnectionAccepted(ulong senderId, ConnectionAcceptedPacket packet)
        {
            if (senderId != _hostId) return;

            if (packet.ProtocolVersion != NetworkManager.ProtocolVersion)
            {
                Fail($"Protocol mismatch. Host={packet.ProtocolVersion} Local={NetworkManager.ProtocolVersion}");
                return;
            }

            IsConnected = true;
            _connectPending = false;
            _nextPositionSendTime = 0;
            Debug.Log($"[Client] Connection accepted by host {senderId}.");
        }

        /// <summary>The host refused our ConnectionRequest (e.g. protocol version mismatch).</summary>
        public void HandleConnectionRejected(ulong senderId, ConnectionRejectedPacket packet)
        {
            if (senderId != _hostId) return;
            Fail($"Host rejected the connection (host protocol={packet.ProtocolVersion}, ours={NetworkManager.ProtocolVersion}). Make sure both players run the same mod version.");
        }

        private void Fail(string reason)
        {
            if (_failed) return;
            _failed = true;
            _connectPending = false;
            IsConnected = false;
            Debug.LogWarning("[Client] Connection failed: " + reason);

            var handler = OnConnectionFailed;
            if (handler != null) handler(reason);
        }

        public void Shutdown()
        {
            Disconnect();
        }

        public void Disconnect()
        {
            _connectPending = false;
            if (IsConnected)
            {
                SendPacket(_hostId, new DisconnectPacket(), reliable: true);
                IsConnected = false;
                Debug.Log("Disconnected from host.");
            }
        }

        public void SendPacket(ulong targetId, INetworkPacket packet, bool reliable = true)
        {
            // Clients usually only send to host
            if (targetId == 0) targetId = _hostId;
            
            byte[] data = Serialization.PacketSerializer.Serialize(packet);
            _p2p.SendPacket(targetId, data, reliable);
        }
    }
}
