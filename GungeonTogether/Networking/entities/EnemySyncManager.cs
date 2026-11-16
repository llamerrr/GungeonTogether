using System.Collections.Generic;
using UnityEngine;
using GungeonTogether.Networking;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Host-authoritative enemy synchronisation.
    ///
    /// Host: enemies registered by EnemyPatches are broadcast as spawns, their
    /// position/health streamed at a fixed rate, and deaths broadcast reliably.
    ///
    /// Client: never simulates enemies. Spawns AI-disabled puppet copies from
    /// EnemyDatabase and interpolates them to the host's positions.
    /// </summary>
    public class EnemySyncManager : MonoBehaviour
    {
        private static EnemySyncManager _instance;
        public static EnemySyncManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("EnemySyncManager");
                    _instance = go.AddComponent<EnemySyncManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private const float StateSendInterval = 0.15f;
        private float _nextStateSendTime;
        private string _lastScene = "";

        // Client: spawn packets that arrived while we were still loading the host's
        // level. They are spawned once we are actually in the right scene.
        private struct PendingSpawn
        {
            public EnemySpawnPacket Packet;
            public float QueuedAt;
        }
        private readonly List<PendingSpawn> _pendingSpawns = new List<PendingSpawn>();
        private const int MaxPendingSpawns = 256;

        // Client: damage dealt to puppet enemies, batched and sent to the host.
        private readonly Dictionary<int, float> _damageBuffer = new Dictionary<int, float>();
        private float _nextDamageFlush;
        private const float DamageFlushInterval = 0.05f;
        private const float MaxRemoteDamagePerPacket = 2000f;
        private const float PendingSpawnMaxAge = 30f;

        /// <summary>
        /// Drops tracking state when the active scene changes (old references die
        /// with the old scene). Safe to call often; it is a no-op unless the scene
        /// name actually changed.
        /// </summary>
        private void CheckSceneChange()
        {
            string scene = ETGReflectionHelper.GetCurrentSceneName();
            if (scene == _lastScene) return;

            _lastScene = scene;
            _hostEnemies.Clear();
            _hostEnemyIds.Clear();
            NetworkEntityManager.Instance.Clear();
            EnemyBulletSync.Instance.OnSceneChanged();
        }

        /// <summary>Clears everything (call on connect / disconnect).</summary>
        public void ResetState()
        {
            _hostEnemies.Clear();
            _hostEnemyIds.Clear();
            _removedIds.Clear();
            _pendingSpawns.Clear();
            _damageBuffer.Clear();
            _lastScene = "";
            NetworkEntityManager.Instance.ResetSession();
        }

        // Host-side: live tracked enemies (id -> actor)
        private readonly Dictionary<int, AIActor> _hostEnemies = new Dictionary<int, AIActor>();
        private readonly Dictionary<AIActor, int> _hostEnemyIds = new Dictionary<AIActor, int>();
        private readonly List<int> _removedIds = new List<int>();

        /// <summary>Host: the network ID of a tracked enemy (used by bullet sync).</summary>
        public bool TryGetHostEnemyId(AIActor actor, out int id)
        {
            id = 0;
            return actor != null && _hostEnemyIds.TryGetValue(actor, out id);
        }

        // ------------------------------------------------------------------
        // Host
        // ------------------------------------------------------------------

        /// <summary>Called by EnemyPatches whenever an enemy activates on the host.</summary>
        public void RegisterHostEnemy(AIActor actor)
        {
            if (actor == null || !NetworkManager.Instance.IsHost) return;

            // An enemy can start before our first Update on a new scene; make sure
            // the scene-change clear happens BEFORE we register it, not after.
            CheckSceneChange();

            if (_hostEnemyIds.ContainsKey(actor)) return; // already tracked

            int id = NetworkEntityManager.Instance.AssignId(actor);
            _hostEnemies[id] = actor;
            _hostEnemyIds[actor] = id;

            var packet = new EnemySpawnPacket
            {
                EnemyId = id,
                PrefabName = actor.EnemyGuid,
                Position = actor.transform.position,
                Rotation = 0f,
                Health = actor.healthHaver != null ? (int)actor.healthHaver.GetCurrentHealth() : 0
            };
            NetworkManager.Instance.Host?.Broadcast(packet, reliable: true);
            Debug.Log($"[EnemySync] Host registered enemy {id} ({actor.EnemyGuid})");
        }

        private void Update()
        {
            CheckSceneChange();

            if (NetworkManager.Instance.IsClient)
            {
                FlushPendingSpawns();
                FlushDamageToHost();
            }

            if (!NetworkManager.Instance.IsHost || _hostEnemies.Count == 0) return;
            if (Time.realtimeSinceStartup < _nextStateSendTime) return;
            _nextStateSendTime = Time.realtimeSinceStartup + StateSendInterval;

            _removedIds.Clear();
            foreach (var kv in _hostEnemies)
            {
                var actor = kv.Value;
                if (actor == null || actor.healthHaver == null || actor.healthHaver.IsDead)
                {
                    _removedIds.Add(kv.Key);
                    continue;
                }

                var state = new EnemyStatePacket
                {
                    EnemyId = kv.Key,
                    Position = actor.transform.position,
                    Rotation = 0f,
                    Health = (int)actor.healthHaver.GetCurrentHealth(),
                    AIState = 0
                };
                NetworkManager.Instance.Host?.Broadcast(state, reliable: false);
            }

            foreach (int id in _removedIds)
            {
                AIActor removed;
                // ReferenceEquals: a destroyed Unity object == null, but is still a valid dictionary key.
                if (_hostEnemies.TryGetValue(id, out removed) && !ReferenceEquals(removed, null)) _hostEnemyIds.Remove(removed);
                _hostEnemies.Remove(id);
                NetworkManager.Instance.Host?.Broadcast(new EnemyDeathPacket { EnemyId = id }, reliable: true);
                Debug.Log($"[EnemySync] Host enemy {id} died/removed");
            }
        }

        // ------------------------------------------------------------------
        // Client
        // ------------------------------------------------------------------

        public void SpawnRemoteEnemy(EnemySpawnPacket packet)
        {
            CheckSceneChange();

            // Don't spawn into a scene that is about to be replaced; hold the packet
            // until the client is actually on the host's level.
            if (!LevelSyncManager.Instance.IsReadyForEntities)
            {
                if (_pendingSpawns.Count < MaxPendingSpawns)
                    _pendingSpawns.Add(new PendingSpawn { Packet = packet, QueuedAt = Time.realtimeSinceStartup });
                return;
            }

            SpawnRemoteEnemyNow(packet);
        }

        private void FlushPendingSpawns()
        {
            if (_pendingSpawns.Count == 0) return;
            if (!LevelSyncManager.Instance.IsReadyForEntities) return;

            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < _pendingSpawns.Count; i++)
            {
                var pending = _pendingSpawns[i];
                if (now - pending.QueuedAt > PendingSpawnMaxAge) continue; // stale: host has likely moved on
                SpawnRemoteEnemyNow(pending.Packet);
            }
            _pendingSpawns.Clear();
        }

        private void SpawnRemoteEnemyNow(EnemySpawnPacket packet)
        {
            if (NetworkEntityManager.Instance.GetRemote(packet.EnemyId) != null) return;

            AIActor prefab = null;
            try
            {
                prefab = EnemyDatabase.GetOrLoadByGuid(packet.PrefabName);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[EnemySync] EnemyDatabase lookup failed for '{packet.PrefabName}': {e.Message}");
            }
            if (prefab == null)
            {
                Debug.LogWarning($"[EnemySync] No enemy prefab found for guid '{packet.PrefabName}'");
                return;
            }

            try
            {
                AIActor actor = Instantiate(prefab, new Vector3(packet.Position.x, packet.Position.y, 0f), Quaternion.identity);

                // Marker must exist before Start runs so EnemyPatches lets it live.
                var marker = actor.gameObject.AddComponent<RemoteEnemyMarker>();
                marker.EnemyId = packet.EnemyId;

                MakePuppet(actor);
                NetworkEntityManager.Instance.AddRemote(packet.EnemyId, actor.gameObject);
                Debug.Log($"[EnemySync] Client spawned remote enemy {packet.EnemyId} ({packet.PrefabName})");
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[EnemySync] Failed to spawn remote enemy {packet.EnemyId}: {e.Message}");
            }
        }

        /// <summary>Disables local simulation so the enemy is a pure visual puppet.</summary>
        private static void MakePuppet(AIActor actor)
        {
            try
            {
                var speculator = actor.GetComponent<BehaviorSpeculator>();
                if (speculator != null) speculator.enabled = false;

                if (actor.healthHaver != null) actor.healthHaver.PreventAllDamage = true;
                actor.CollisionDamage = 0f;
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[EnemySync] Could not fully neutralise puppet AI: {e.Message}");
            }
        }

        public void ApplyEnemyState(EnemyStatePacket packet)
        {
            var go = NetworkEntityManager.Instance.GetRemote(packet.EnemyId);
            if (go == null) return;

            // Mirror the host's health so health bars/boss bars on the client are right.
            var hh = go.GetComponent<HealthHaver>();
            if (hh != null && packet.Health > 0 && !hh.IsDead)
                hh.ForceSetCurrentHealth(packet.Health);

            var marker = go.GetComponent<RemoteEnemyMarker>();
            if (marker != null)
            {
                marker.TargetPosition = new Vector3(packet.Position.x, packet.Position.y, go.transform.position.z);
                marker.HasTarget = true;
            }
            else
            {
                go.transform.position = new Vector3(packet.Position.x, packet.Position.y, go.transform.position.z);
            }
        }

        // ------------------------------------------------------------------
        // Client -> host damage
        // ------------------------------------------------------------------

        /// <summary>Client: remember damage dealt to a puppet; sent in small batches.</summary>
        public void QueueDamageToHost(int enemyId, float damage)
        {
            float total;
            _damageBuffer.TryGetValue(enemyId, out total);
            _damageBuffer[enemyId] = total + damage;
        }

        private void FlushDamageToHost()
        {
            if (_damageBuffer.Count == 0) return;
            if (Time.realtimeSinceStartup < _nextDamageFlush) return;
            _nextDamageFlush = Time.realtimeSinceStartup + DamageFlushInterval;

            var client = NetworkManager.Instance.Client;
            if (client != null && client.IsConnected)
            {
                foreach (var kv in _damageBuffer)
                    client.SendPacket(0, new EnemyDamagePacket { EnemyId = kv.Key, Damage = kv.Value }, true);
            }
            _damageBuffer.Clear();
        }

        /// <summary>Host: a client's bullets hit enemy <c>EnemyId</c>; apply it to the real enemy.</summary>
        public void ApplyRemoteEnemyDamage(EnemyDamagePacket packet)
        {
            AIActor actor;
            if (!_hostEnemies.TryGetValue(packet.EnemyId, out actor)) return;
            if (actor == null || actor.healthHaver == null || actor.healthHaver.IsDead) return;

            float damage = Mathf.Clamp(packet.Damage, 0f, MaxRemoteDamagePerPacket);
            if (damage <= 0f) return;

            actor.healthHaver.ApplyDamage(
                damage, Vector2.zero, "Coop Partner",
                CoreDamageTypes.None, DamageCategory.Normal, false, null, false);
        }

        public void HandleEnemyDeath(EnemyDeathPacket packet)
        {
            _pendingSpawns.RemoveAll(p => p.Packet.EnemyId == packet.EnemyId);
            NetworkEntityManager.Instance.RemoveRemote(packet.EnemyId);
        }
    }
}
