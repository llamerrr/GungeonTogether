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

        // Host-side: live tracked enemies (id -> actor)
        private readonly Dictionary<int, AIActor> _hostEnemies = new Dictionary<int, AIActor>();
        private readonly List<int> _removedIds = new List<int>();

        // ------------------------------------------------------------------
        // Host
        // ------------------------------------------------------------------

        /// <summary>Called by EnemyPatches whenever an enemy activates on the host.</summary>
        public void RegisterHostEnemy(AIActor actor)
        {
            if (actor == null || !NetworkManager.Instance.IsHost) return;

            foreach (var kv in _hostEnemies)
                if (ReferenceEquals(kv.Value, actor)) return; // already tracked

            int id = NetworkEntityManager.Instance.AssignId(actor);
            _hostEnemies[id] = actor;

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
            // Reset tracking whenever the scene changes (old references die with it).
            string scene = ETGReflectionHelper.GetCurrentSceneName();
            if (scene != _lastScene)
            {
                _lastScene = scene;
                _hostEnemies.Clear();
                if (NetworkManager.Instance.IsClient) NetworkEntityManager.Instance.Clear();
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

        public void HandleEnemyDeath(EnemyDeathPacket packet)
        {
            NetworkEntityManager.Instance.RemoveRemote(packet.EnemyId);
        }
    }
}
