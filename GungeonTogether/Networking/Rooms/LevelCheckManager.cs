using System;
using System.Collections.Generic;
using Dungeonator;
using UnityEngine;
using GungeonTogether.Core;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Verifies that host and client ended up with the SAME floor.
    ///
    /// A shared run seed is not enough: floor generation also depends on each
    /// player's save progression (boss/room/item eligibility comes from unlock
    /// flags), so two players with different saves can get different floors from
    /// the same seed. After each floor loads, each side fingerprints its rooms and
    /// sends it to the other, and both log MATCH or MISMATCH once.
    /// </summary>
    public class LevelCheckManager : MonoBehaviour
    {
        private static LevelCheckManager _instance;
        public static LevelCheckManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("LevelCheckManager");
                    _instance = go.AddComponent<LevelCheckManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        // Shops, chests etc. are placed a little after the level loads; wait before fingerprinting.
        private const float SettleSeconds = 4f;
        private const float CheckInterval = 0.5f;
        private const float ResendInterval = 3f;
        private const int MaxResends = 10;

        private float _stableSince = -1f;
        private int _stableLevelId;
        private LevelFingerprintPacket _mine;
        private LevelFingerprintPacket _theirs;
        private bool _reported;
        private float _nextCheck;
        private float _nextResend;
        private int _resends;

        private void Update()
        {
            if (!ModConfig.Diagnostics) return;

            var net = NetworkManager.Instance;
            bool connected = (net.IsHost && net.Host != null && net.Host.ConnectedClientCount > 0)
                          || (net.IsClient && net.Client != null && net.Client.IsConnected);
            if (!connected)
            {
                if (_mine != null || _theirs != null) ResetState();
                return;
            }

            if (Time.realtimeSinceStartup < _nextCheck) return;
            _nextCheck = Time.realtimeSinceStartup + CheckInterval;

            if (!GungeonLevels.IsStableGameplayScene()) { _stableSince = -1f; return; }

            string scene = ETGReflectionHelper.GetCurrentSceneName();
            if (GungeonLevels.IsFoyerScene(scene)) return; // the Breach is the same for everyone

            int levelId = GungeonLevels.CurrentLevelId();
            float now = Time.realtimeSinceStartup;
            if (_stableSince < 0f || _stableLevelId != levelId) { _stableSince = now; _stableLevelId = levelId; }
            if (now - _stableSince < SettleSeconds) return;

            if (_mine == null || _mine.LevelId != levelId)
            {
                LevelFingerprintPacket fp = Compute(levelId);
                if (fp == null) return;

                _mine = fp;
                _reported = false;
                _resends = 0;
                _nextResend = Time.realtimeSinceStartup + ResendInterval;

                Debug.Log("[LevelCheck] my floor '" + scene + "': rooms=" + fp.RoomCount + " layout=" + fp.Hash.ToString("X8")
                    + " content(" + fp.ContentCount + ")=" + fp.ContentHash.ToString("X8"));
                Send(fp);
                TryCompare();
            }
            else if (!_reported && _resends < MaxResends && Time.realtimeSinceStartup >= _nextResend)
            {
                // The peer may still be loading (or a packet was lost): keep offering ours.
                _nextResend = Time.realtimeSinceStartup + ResendInterval;
                _resends++;
                Send(_mine);
            }
        }

        public void OnPeerFingerprint(LevelFingerprintPacket packet)
        {
            _theirs = packet;
            TryCompare();
        }

        public void ResetState()
        {
            _mine = null;
            _theirs = null;
            _reported = false;
            _resends = 0;
            _stableSince = -1f;
        }

        private void TryCompare()
        {
            if (_reported || _mine == null || _theirs == null) return;
            if (_mine.LevelId != _theirs.LevelId) return;

            _reported = true;
            bool layout = _mine.Hash == _theirs.Hash && _mine.RoomCount == _theirs.RoomCount;
            bool content = _mine.ContentHash == _theirs.ContentHash && _mine.ContentCount == _theirs.ContentCount;

            string detail = "mine: rooms=" + _mine.RoomCount + " layout=" + _mine.Hash.ToString("X8")
                          + " content(" + _mine.ContentCount + ")=" + _mine.ContentHash.ToString("X8")
                          + " | peer: rooms=" + _theirs.RoomCount + " layout=" + _theirs.Hash.ToString("X8")
                          + " content(" + _theirs.ContentCount + ")=" + _theirs.ContentHash.ToString("X8");

            if (layout && content)
                Debug.Log("[LevelCheck] MATCH - same layout AND same shop/chest content (" + detail + ")");
            else if (layout)
                Debug.LogWarning("[LevelCheck] LAYOUT MATCHES but CONTENT DIFFERS - same rooms, different items/chests (" + detail + "). "
                               + "Suspects: game type or character at population time.");
            else
                Debug.LogWarning("[LevelCheck] MISMATCH - the floors have a DIFFERENT LAYOUT (" + detail + "). "
                               + "Suspects: save progression, game type, character.");
        }

        private static void Send(LevelFingerprintPacket fp)
        {
            var net = NetworkManager.Instance;
            if (net.IsHost && net.Host != null) net.Host.Broadcast(fp, 0, true);
            else if (net.IsClient && net.Client != null && net.Client.IsConnected) net.Client.SendPacket(0, fp, true);
        }

        private static LevelFingerprintPacket Compute(int levelId)
        {
            GameManager gm = GameManager.Instance;
            Dungeon dungeon = gm != null ? gm.Dungeon : null;
            if (dungeon == null || dungeon.data == null || dungeon.data.rooms == null) return null;

            List<string> parts = new List<string>();
            foreach (RoomHandler room in dungeon.data.rooms)
            {
                if (room == null || room.area == null) continue;
                parts.Add(room.GetRoomName() + "@" + room.area.basePosition.x + "," + room.area.basePosition.y
                          + ":" + room.area.dimensions.x + "x" + room.area.dimensions.y);
            }
            if (parts.Count == 0) return null;

            List<string> content = CollectContent();

            return new LevelFingerprintPacket
            {
                LevelId = levelId,
                RoomCount = parts.Count,
                Hash = HashSorted(parts),
                ContentCount = content.Count,
                ContentHash = HashSorted(content)
            };
        }

        /// <summary>What the level's RNG/pools decided: shop stock, chests, reward pedestals.</summary>
        private static List<string> CollectContent()
        {
            List<string> content = new List<string>();

            foreach (ShopItemController shopItem in FindObjectsOfType<ShopItemController>())
            {
                if (shopItem == null || shopItem.item == null) continue;
                content.Add("shop:" + shopItem.item.PickupObjectId + "@" + Rounded(shopItem.transform.position));
            }
            foreach (Chest chest in FindObjectsOfType<Chest>())
            {
                if (chest == null) continue;
                content.Add("chest:" + chest.name.Replace("(Clone)", "").Trim() + "@" + Rounded(chest.transform.position));
            }
            foreach (RewardPedestal pedestal in FindObjectsOfType<RewardPedestal>())
            {
                if (pedestal == null) continue;
                content.Add("pedestal@" + Rounded(pedestal.transform.position));
            }
            return content;
        }

        private static string Rounded(Vector3 position)
        {
            return Mathf.Round(position.x * 2f) / 2f + "," + Mathf.Round(position.y * 2f) / 2f;
        }

        /// <summary>Order-independent FNV-1a hash of a list of strings.</summary>
        private static int HashSorted(List<string> items)
        {
            items.Sort(StringComparer.Ordinal);
            unchecked
            {
                uint hash = 2166136261u;
                foreach (string item in items)
                {
                    for (int i = 0; i < item.Length; i++) hash = (hash ^ item[i]) * 16777619u;
                    hash = (hash ^ '|') * 16777619u;
                }
                return (int)hash;
            }
        }
    }
}
