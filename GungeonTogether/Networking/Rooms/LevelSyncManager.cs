using System;
using System.Collections;
using UnityEngine;
using GungeonTogether.Networking;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Forces every client onto the same level as the host.
    ///
    /// Host: ensures a non-zero run seed exists, then broadcasts a LevelSyncPacket
    /// whenever its active scene changes (and to every newly joined client).
    ///
    /// Client: stores the authoritative scene + seed, applies the seed BEFORE
    /// loading so dungeon generation is deterministic and identical to the host,
    /// then loads the host's scene. An enforcement loop periodically re-checks and
    /// drags the client back if their scene ever drifts from the host's (e.g. the
    /// client took an elevator on their own).
    /// </summary>
    public class LevelSyncManager : MonoBehaviour
    {
        private static LevelSyncManager _instance;
        public static LevelSyncManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("LevelSyncManager");
                    _instance = go.AddComponent<LevelSyncManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private const float ClientEnforceInterval = 3f;

        // ---- Host state ----
        private string _lastBroadcastScene = "";
        private int _hostSeed;

        // ---- Client state ----
        private string _authoritativeScene;
        private int _authoritativeSeed;
        private bool _authoritativeIsFoyer;
        private bool _isApplyingLevel;
        private float _nextEnforceTime;

        /// <summary>True while the client is loading the host's level.</summary>
        public bool IsApplyingLevel => _isApplyingLevel;

        private void Awake()
        {
            ETGReflectionHelper.Initialise();
        }

        private void Update()
        {
            var net = NetworkManager.Instance;
            if (net.IsHost) UpdateHost();
            else if (net.IsClient) UpdateClient();
        }

        // ------------------------------------------------------------------
        // Host
        // ------------------------------------------------------------------

        /// <summary>
        /// Makes sure the host has a non-zero run seed so that every floor it
        /// generates is reproducible on clients. Safe to call repeatedly.
        /// </summary>
        public void EnsureHostSeed()
        {
            _hostSeed = ETGReflectionHelper.GetCurrentRunSeed();
            if (_hostSeed == 0)
            {
                _hostSeed = new System.Random().Next(1, int.MaxValue);
                ETGReflectionHelper.SetCurrentRunSeed(_hostSeed);
                Debug.Log($"[LevelSync] Host generated run seed {_hostSeed}");
            }
        }

        private void UpdateHost()
        {
            if (ETGReflectionHelper.IsLoadingLevel()) return;

            string scene = ETGReflectionHelper.GetCurrentSceneName();
            if (string.IsNullOrEmpty(scene) || scene == _lastBroadcastScene) return;

            _lastBroadcastScene = scene;
            EnsureHostSeed();

            var packet = BuildCurrentLevelPacket();
            Debug.Log($"[LevelSync] Host level changed -> broadcasting scene={packet.SceneName}, seed={packet.Seed}");
            NetworkManager.Instance.Host?.Broadcast(packet, reliable: true);
        }

        /// <summary>Sends the authoritative level to a single (newly joined) client.</summary>
        public void SendCurrentLevelTo(ulong targetId)
        {
            if (!NetworkManager.Instance.IsHost || NetworkManager.Instance.Host == null) return;
            EnsureHostSeed();
            var packet = BuildCurrentLevelPacket();
            NetworkManager.Instance.Host.SendPacket(targetId, packet, reliable: true);
            Debug.Log($"[LevelSync] Sent level to {targetId}: scene={packet.SceneName}, seed={packet.Seed}");
        }

        private LevelSyncPacket BuildCurrentLevelPacket()
        {
            string scene = ETGReflectionHelper.GetCurrentSceneName();
            return new LevelSyncPacket
            {
                Seed = _hostSeed != 0 ? _hostSeed : ETGReflectionHelper.GetCurrentRunSeed(),
                SceneName = scene,
                IsFoyer = IsFoyerScene(scene),
                LevelIndex = ETGReflectionHelper.GetCurrentFloorIndex()
            };
        }

        // ------------------------------------------------------------------
        // Client
        // ------------------------------------------------------------------

        /// <summary>Called from NetworkManager when a LevelSyncPacket arrives.</summary>
        public void ApplyLevelSync(LevelSyncPacket packet)
        {
            _authoritativeScene = packet.SceneName;
            _authoritativeSeed = packet.Seed;
            _authoritativeIsFoyer = packet.IsFoyer;
            TryApplyAuthoritativeLevel();
        }

        private void UpdateClient()
        {
            // Enforcement loop: periodically make sure we are still on the
            // host's level, and force a reload if we drifted.
            if (string.IsNullOrEmpty(_authoritativeScene)) return;
            if (_isApplyingLevel || ETGReflectionHelper.IsLoadingLevel()) return;
            if (Time.realtimeSinceStartup < _nextEnforceTime) return;

            _nextEnforceTime = Time.realtimeSinceStartup + ClientEnforceInterval;
            TryApplyAuthoritativeLevel();
        }

        private void TryApplyAuthoritativeLevel()
        {
            if (_isApplyingLevel) return;

            string current = ETGReflectionHelper.GetCurrentSceneName();
            if (string.Equals(current, _authoritativeScene, StringComparison.OrdinalIgnoreCase)) return;

            StartCoroutine(ApplyLevelRoutine());
        }

        private IEnumerator ApplyLevelRoutine()
        {
            _isApplyingLevel = true;

            // Wait for any in-flight load to finish before starting our own.
            while (ETGReflectionHelper.IsLoadingLevel())
                yield return new WaitForSeconds(0.25f);

            // Seed MUST be applied before generation so the dungeon layout matches the host.
            if (_authoritativeSeed != 0)
                ETGReflectionHelper.SetCurrentRunSeed(_authoritativeSeed);

            Debug.Log($"[LevelSync] Client loading host level: scene={_authoritativeScene}, seed={_authoritativeSeed}, foyer={_authoritativeIsFoyer}");
            bool ok = ETGReflectionHelper.LoadLevelByName(_authoritativeScene);
            if (!ok)
            {
                Debug.LogWarning($"[LevelSync] Failed to load level '{_authoritativeScene}' - will retry on next enforcement pass");
                _isApplyingLevel = false;
                yield break;
            }

            // Give the load a moment to start, then wait for it to complete.
            yield return new WaitForSeconds(0.5f);
            while (ETGReflectionHelper.IsLoadingLevel())
                yield return new WaitForSeconds(0.25f);

            _isApplyingLevel = false;
            Debug.Log($"[LevelSync] Client finished loading {_authoritativeScene}");
        }

        /// <summary>Clears authoritative state (call on disconnect).</summary>
        public void ResetState()
        {
            _authoritativeScene = null;
            _authoritativeSeed = 0;
            _authoritativeIsFoyer = false;
            _lastBroadcastScene = "";
            _hostSeed = 0;
        }

        private static bool IsFoyerScene(string scene)
        {
            return scene != null && scene.ToLowerInvariant().Contains("foyer");
        }
    }
}
