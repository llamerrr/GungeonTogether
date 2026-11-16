using System;
using System.Collections;
using UnityEngine;
using GungeonTogether.Core;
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

        // The client only drags itself to the host's level after it has been in the
        // WRONG level for this long. This avoids racing the client's own transitions
        // (elevator rides, loading screens) and the host's still-loading floor.
        private const float MismatchGraceSeconds = 4f;
        // Only act on an announcement the host made recently. The host re-announces its level
        // every few seconds while it is in a stable level, so silence means "host is loading /
        // not in a level", and an old announcement must never drag a client anywhere.
        private const float FreshnessSeconds = 10f;
        private const float RebroadcastSeconds = 3f;
        private const float RetryBackoffSeconds = 10f;
        private const float LoadTimeoutSeconds = 90f;

        // ---- Host state ----
        private string _lastBroadcastScene = "";
        private int _hostSeed;

        // True if WE put the current run seed on the game. GameManager.IsSeeded is
        // just "CurrentRunSeed != 0", and the game treats seeded runs differently in
        // ~16 places (reward/shop generation etc.), so we must clear it when the
        // multiplayer session ends or the player's next solo run would stay seeded.
        private bool _seedSetByMod;

        // ---- Client state ----
        private string _authoritativeScene;
        private int _authoritativeSeed;
        private bool _authoritativeIsFoyer;
        private bool _isApplyingLevel;
        private float _mismatchSince = -1f;
        private float _nextAttemptTime;
        private float _authoritativeAt;      // when the host last announced its level
        private bool _loggedFoyerHint;
        private float _nextRebroadcast;      // host

        /// <summary>The level the host last announced (client side), or null.</summary>
        public string AuthoritativeScene { get { return _authoritativeScene; } }

        /// <summary>Seconds since the host last announced its level (client side).</summary>
        public float AuthoritativeAgeSeconds
        {
            get { return string.IsNullOrEmpty(_authoritativeScene) ? -1f : Time.realtimeSinceStartup - _authoritativeAt; }
        }

        /// <summary>True while the client is loading the host's level.</summary>
        public bool IsApplyingLevel => _isApplyingLevel;

        /// <summary>
        /// True when networked entities (enemy puppets) may be spawned right now:
        /// always on the host; on a client only once it is sitting in the host's
        /// scene and nothing is loading.
        /// </summary>
        public bool IsReadyForEntities
        {
            get
            {
                if (!NetworkManager.Instance.IsClient) return true;
                if (_isApplyingLevel || ETGReflectionHelper.IsLoadingLevel()) return false;
                if (string.IsNullOrEmpty(_authoritativeScene)) return true;
                return string.Equals(ETGReflectionHelper.GetCurrentSceneName(), _authoritativeScene, StringComparison.OrdinalIgnoreCase);
            }
        }

        private void Awake()
        {
            ETGReflectionHelper.Initialise();
        }

        private void Update()
        {
            using (GungeonTogether.Core.Watchdog.Enter("LevelSyncManager.Update"))
            {
                var net = NetworkManager.Instance;
                if (net.IsHost) UpdateHost();
                else if (net.IsClient) UpdateClient();
            }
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
                _seedSetByMod = true;
                Debug.Log($"[LevelSync] Host generated run seed {_hostSeed}");
            }
        }

        private void UpdateHost()
        {
            // Only ever announce a fully loaded, known level. In particular never the
            // "LoadingDungeon" scene every floor change passes through.
            if (!GungeonLevels.IsStableGameplayScene()) return;

            string scene = ETGReflectionHelper.GetCurrentSceneName();
            float now = Time.realtimeSinceStartup;
            bool changed = scene != _lastBroadcastScene;
            if (!changed && now < _nextRebroadcast) return;

            _lastBroadcastScene = scene;
            _nextRebroadcast = now + RebroadcastSeconds; // keeps announcements "fresh" for clients
            EnsureHostSeed();

            var packet = BuildCurrentLevelPacket();
            if (changed) Debug.Log($"[LevelSync] Host level changed -> broadcasting scene={packet.SceneName}, seed={packet.Seed}");
            NetworkManager.Instance.Host?.Broadcast(packet, reliable: true);
        }

        /// <summary>
        /// Host: start of a NEW run. Every run needs its own seed; otherwise every run in a
        /// session would produce the same floors. Called just before the Breach elevator leaves.
        /// </summary>
        public void HostRollNewRunSeed()
        {
            var net = NetworkManager.Instance;
            if (!net.IsHost) return;

            int seed = new System.Random().Next(1, int.MaxValue);
            _hostSeed = seed;
            ETGReflectionHelper.SetCurrentRunSeed(seed);
            _seedSetByMod = true;
            Debug.Log("[LevelSync] New run: rolled seed " + seed);

            if (net.Host != null && GungeonLevels.IsStableGameplayScene())
                net.Host.Broadcast(BuildCurrentLevelPacket(), reliable: true);
        }

        /// <summary>Sends the authoritative level to a single (newly joined) client.</summary>
        public void SendCurrentLevelTo(ulong targetId)
        {
            if (!NetworkManager.Instance.IsHost || NetworkManager.Instance.Host == null) return;
            EnsureHostSeed();

            if (!GungeonLevels.IsStableGameplayScene())
            {
                // Host is mid-load (e.g. still starting up). Don't send a transient
                // scene name; force UpdateHost to broadcast once the level is stable.
                _lastBroadcastScene = "";
                Debug.Log($"[LevelSync] Host not in a stable level yet; will send level to {targetId} when ready");
                return;
            }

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
            if (GungeonLevels.IsTransitionScene(packet.SceneName))
            {
                Debug.LogWarning($"[LevelSync] Ignoring level '{packet.SceneName}' from host: a loading/menu scene, not a level");
                return;
            }

            if (!string.Equals(_authoritativeScene, packet.SceneName, StringComparison.OrdinalIgnoreCase)) _loggedFoyerHint = false;
            _authoritativeAt = Time.realtimeSinceStartup;
            _authoritativeScene = packet.SceneName;
            _authoritativeSeed = packet.Seed;
            _authoritativeIsFoyer = packet.IsFoyer;
            _mismatchSince = -1f;

            // Apply the seed right away (not only when we load): the Breach and every
            // later floor must be generated from the host's seed.
            if (packet.Seed != 0 && ETGReflectionHelper.GetCurrentRunSeed() != packet.Seed)
            {
                ETGReflectionHelper.SetCurrentRunSeed(packet.Seed);
                _seedSetByMod = true;
            }
        }

        private void UpdateClient()
        {
            if (!ModConfig.AutoFollowHost) return;
            if (string.IsNullOrEmpty(_authoritativeScene) || _isApplyingLevel) return;

            // While the elevator vote is running, the vote decides when everyone moves.
            if (ElevatorVoteManager.Instance.IsBusy) { _mismatchSince = -1f; return; }

            // An old announcement (host loading, or not in a level) must never move us.
            if (Time.realtimeSinceStartup - _authoritativeAt > FreshnessSeconds) { _mismatchSince = -1f; return; }

            // Only act when we are sitting in a real, loaded level. During loading
            // screens / title / our own transitions we leave everything alone.
            if (!GungeonLevels.IsStableGameplayScene())
            {
                _mismatchSince = -1f;
                return;
            }

            string current = ETGReflectionHelper.GetCurrentSceneName();
            if (string.Equals(current, _authoritativeScene, StringComparison.OrdinalIgnoreCase))
            {
                _mismatchSince = -1f;
                return;
            }

            // Never drag a client back to the Breach automatically: that ends their run. The
            // host leaving a floor for the Breach is something players do together.
            if (GungeonLevels.IsFoyerScene(_authoritativeScene) && !GungeonLevels.IsFoyerScene(current))
            {
                if (!_loggedFoyerHint)
                {
                    _loggedFoyerHint = true;
                    Debug.Log("[LevelSync] Host is in the Breach; not returning you automatically.");
                }
                _mismatchSince = -1f;
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (_mismatchSince < 0f) { _mismatchSince = now; return; }
            if (now - _mismatchSince < MismatchGraceSeconds) return;
            if (now < _nextAttemptTime) return;

            _nextAttemptTime = now + RetryBackoffSeconds;
            StartCoroutine(ApplyLevelRoutine());
        }

        private IEnumerator ApplyLevelRoutine()
        {
            _isApplyingLevel = true;

            // Wait for any in-flight load to finish before starting our own.
            while (ETGReflectionHelper.IsLoadingLevel())
                yield return new WaitForSeconds(0.25f);

            if (_seedSetByMod || _authoritativeSeed != 0)
            {
                if (_authoritativeSeed != 0)
                {
                    ETGReflectionHelper.SetCurrentRunSeed(_authoritativeSeed);
                    _seedSetByMod = true;
                }
            }

            Debug.Log($"[LevelSync] Client following host: scene={_authoritativeScene}, seed={_authoritativeSeed}, foyer={_authoritativeIsFoyer}");

            // FollowTo refuses unknown scenes, so this can't wedge the game in a
            // permanent "loading" state.
            if (!GungeonLevels.FollowTo(_authoritativeScene))
            {
                Debug.LogWarning($"[LevelSync] Could not follow host to '{_authoritativeScene}'");
                _isApplyingLevel = false;
                yield break;
            }

            // Give the load a moment to start, then wait for it to complete.
            yield return new WaitForSeconds(0.5f);
            float started = Time.realtimeSinceStartup;
            while (ETGReflectionHelper.IsLoadingLevel() || !GungeonLevels.IsStableGameplayScene())
            {
                if (Time.realtimeSinceStartup - started > LoadTimeoutSeconds)
                {
                    Debug.LogWarning("[LevelSync] Timed out waiting for the level to finish loading");
                    break;
                }
                yield return new WaitForSeconds(0.25f);
            }

            _isApplyingLevel = false;
            _mismatchSince = -1f;
            Debug.Log($"[LevelSync] Client finished loading {ETGReflectionHelper.GetCurrentSceneName()}");

            // Now that we're on the host's floor, place the player near the host (once).
            WorldSyncManager.Instance.RequestPlacement();
        }

        /// <summary>Clears authoritative state (call on disconnect).</summary>
        public void ResetState()
        {
            if (_seedSetByMod)
            {
                ETGReflectionHelper.SetCurrentRunSeed(0);
                _seedSetByMod = false;
            }

            _authoritativeScene = null;
            _authoritativeSeed = 0;
            _authoritativeIsFoyer = false;
            _mismatchSince = -1f;
            _nextAttemptTime = 0f;
            _lastBroadcastScene = "";
            _hostSeed = 0;
        }

        private static bool IsFoyerScene(string scene)
        {
            return scene != null && scene.ToLowerInvariant().Contains("foyer");
        }
    }
}
