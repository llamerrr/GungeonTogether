using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using FullInspector;
using UnityEngine;
using GungeonTogether.Core;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Sends the host's progression profile to clients so both generate the same floors.
    ///
    /// Why: boss, room and item eligibility come from each player's save progression, so
    /// the same seed produced different floors on different saves (your log: the host's boss
    /// pool had Bullet King, the joiner's did not). The host serializes its whole
    /// GameStatsManager with the game's own serializer, compresses it and sends it in
    /// chunks; the client rebuilds it and uses it in memory (see GuestProfile).
    /// </summary>
    public class ProfileSyncManager : MonoBehaviour
    {
        private static ProfileSyncManager _instance;
        public static ProfileSyncManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("ProfileSyncManager");
                    _instance = go.AddComponent<ProfileSyncManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private const int ChunkSize = 48 * 1024;

        private int _nextTransferId = 1;
        private readonly ChunkAssembler _assembler = new ChunkAssembler();
        private GameStatsManager _pending;
        private bool _loggedWaiting;

        // ------------------------------------------------------------------
        // Host
        // ------------------------------------------------------------------

        /// <summary>Send the profile to one client (right after it joins).</summary>
        public void HostSendTo(ulong transportId)
        {
            List<ProfileChunkPacket> chunks = BuildChunks();
            HostController host = NetworkManager.Instance.Host;
            if (chunks == null || host == null) return;

            foreach (ProfileChunkPacket chunk in chunks) host.SendPacket(transportId, chunk, true);
        }

        /// <summary>Send the profile to everyone (start of a new run, so it is current).</summary>
        public void HostBroadcast()
        {
            List<ProfileChunkPacket> chunks = BuildChunks();
            HostController host = NetworkManager.Instance.Host;
            if (chunks == null || host == null) return;

            foreach (ProfileChunkPacket chunk in chunks) host.Broadcast(chunk, 0, true);
        }

        private List<ProfileChunkPacket> BuildChunks()
        {
            if (!ModConfig.ShareHostProgression) return null;

            try
            {
                GameStatsManager profile = GameStatsManager.Instance;
                if (profile == null) return null;

                string json = SerializationHelpers.SerializeToContent<GameStatsManager, FullSerializerSerializer>(profile);
                byte[] compressed = Compress(Encoding.UTF8.GetBytes(json));

                int transferId = _nextTransferId++;
                List<byte[]> parts = ChunkAssembler.Split(compressed, ChunkSize);
                List<ProfileChunkPacket> packets = new List<ProfileChunkPacket>(parts.Count);
                for (int i = 0; i < parts.Count; i++)
                    packets.Add(new ProfileChunkPacket { TransferId = transferId, Index = (ushort)i, Count = (ushort)parts.Count, Data = parts[i] });

                Debug.Log("[Profile] Host profile: " + json.Length + " chars -> " + compressed.Length + " bytes in " + parts.Count + " chunk(s)");
                return packets;
            }
            catch (Exception e)
            {
                Debug.LogError("[Profile] Could not serialize the host profile: " + e.Message);
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Client
        // ------------------------------------------------------------------

        public void OnChunk(ProfileChunkPacket packet)
        {
            if (!ModConfig.ShareHostProgression) return;

            byte[] whole;
            if (!_assembler.Add(packet.TransferId, packet.Index, packet.Count, packet.Data, out whole)) return;

            try
            {
                string json = Encoding.UTF8.GetString(Decompress(whole));
                _pending = SerializationHelpers.DeserializeFromContent<GameStatsManager, FullSerializerSerializer>(json);
                _loggedWaiting = false;
                Debug.Log("[Profile] Received the host's progression (" + json.Length + " chars)");
                TryApplyPending();
            }
            catch (Exception e)
            {
                Debug.LogError("[Profile] Could not read the host's profile: " + e.Message);
            }
        }

        private void Update()
        {
            if (_pending != null) TryApplyPending();
        }

        private void TryApplyPending()
        {
            if (_pending == null) return;

            // Only clients are guests; the host always uses its own profile.
            if (!NetworkManager.Instance.IsClient) { _pending = null; return; }

            if (GuestProfile.Enter(_pending))
            {
                Debug.Log("[Profile] Guest mode ON: using the host's progression for this session. "
                    + "Your own save is not modified while connected.");
                _pending = null;
            }
            else if (!_loggedWaiting)
            {
                _loggedWaiting = true;
                Debug.Log("[Profile] You're in a run; the host's progression will be used once you're back in the Breach.");
            }
        }

        /// <summary>Session over: forget transfers and give the player their own profile back.</summary>
        public void ResetState()
        {
            _pending = null;
            _loggedWaiting = false;
            _assembler.Reset();
            if (GuestProfile.Active)
            {
                GuestProfile.Leave();
                Debug.Log("[Profile] Guest mode OFF: your own progression is back.");
            }
        }

        // ------------------------------------------------------------------

        private static byte[] Compress(byte[] data)
        {
            using (MemoryStream output = new MemoryStream())
            {
                using (GZipStream gzip = new GZipStream(output, CompressionMode.Compress))
                    gzip.Write(data, 0, data.Length);
                return output.ToArray();
            }
        }

        private static byte[] Decompress(byte[] data)
        {
            using (MemoryStream input = new MemoryStream(data))
            using (GZipStream gzip = new GZipStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream())
            {
                byte[] buffer = new byte[16 * 1024];
                int read;
                while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, read);
                return output.ToArray();
            }
        }
    }
}
