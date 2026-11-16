using System;
using System.Collections.Generic;
using UnityEngine;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Lets the client SEE enemy fire (so it can dodge), without simulating it.
    ///
    /// Every enemy bullet - scripted patterns included - is created through
    /// AIBulletBank.CreateProjectileFromBank (BulletSpawnedHandler calls it), so a
    /// single Harmony postfix on the host sees them all.
    ///
    ///  Host:   remember each new bullet, and a frame later measure its real
    ///          velocity (works however the game moves it), then send small
    ///          unreliable batches: (enemy, bank, bullet name, position, velocity).
    ///  Client: ask the matching puppet's own bullet bank to create the same bullet
    ///          (correct sprite/trail), strip its collisions and damage, and set its
    ///          velocity. Walls still stop it, so it looks right.
    ///
    /// The bullets on the client are decoration only. The host still decides what
    /// actually hits the client's player (see CoopBridge / PlayerDamagePacket), so
    /// there is ~latency of disagreement between what is dodged and what hits.
    /// Scripted bullets that later curve or accelerate fly straight on the client.
    /// </summary>
    public class EnemyBulletSync : MonoBehaviour
    {
        private static EnemyBulletSync _instance;
        public static EnemyBulletSync Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("EnemyBulletSync");
                    _instance = go.AddComponent<EnemyBulletSync>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private const int MaxEventsPerFrame = 120;   // bandwidth guard for bullet hell
        private const int MaxPending = 600;
        private const int MaxMeasureFrames = 3;      // give up measuring after this many frames
        private const float MinMeasureDistance = 0.002f;

        private struct Pending
        {
            public Projectile Projectile;
            public int EnemyId;
            public byte BankIndex;
            public int NameHash;
            public Vector2 SpawnPosition;
            public float SpawnTime;
            public int Frames;
        }

        // ---- host ----
        private readonly List<Pending> _pending = new List<Pending>();
        private readonly List<Pending> _stillMeasuring = new List<Pending>();
        private readonly Dictionary<AIActor, AIBulletBank[]> _bankCache = new Dictionary<AIActor, AIBulletBank[]>();
        private readonly EnemyBulletsPacket _outgoing = new EnemyBulletsPacket();

        // ---- client ----
        private readonly Dictionary<long, string> _nameCache = new Dictionary<long, string>();
        private int _spawnErrors;

        // ------------------------------------------------------------------
        // Host: called by the Harmony postfix on CreateProjectileFromBank
        // ------------------------------------------------------------------

        public void OnBulletCreated(AIBulletBank bank, GameObject projectileObject, string bulletName)
        {
            var net = NetworkManager.Instance;
            if (net == null || !net.IsHost || net.Host == null || net.Host.ConnectedClientCount == 0) return;
            if (bank == null || projectileObject == null || string.IsNullOrEmpty(bulletName)) return;
            if (_pending.Count >= MaxPending) return;

            // Only enemy-owned banks that the clients know about are mirrored
            // (player items such as spaceship/boots have no registered enemy).
            AIActor actor = bank.aiActor;
            if (actor == null) actor = bank.GetComponentInParent<AIActor>();
            int enemyId;
            if (actor == null || !EnemySyncManager.Instance.TryGetHostEnemyId(actor, out enemyId)) return;

            AIBulletBank[] banks;
            if (!_bankCache.TryGetValue(actor, out banks) || banks == null)
            {
                banks = actor.GetComponentsInChildren<AIBulletBank>(true);
                _bankCache[actor] = banks;
            }

            int bankIndex = Array.IndexOf(banks, bank);
            if (bankIndex < 0 || bankIndex > 255) return;

            var projectile = projectileObject.GetComponent<Projectile>();
            if (projectile == null) return;

            _pending.Add(new Pending
            {
                Projectile = projectile,
                EnemyId = enemyId,
                BankIndex = (byte)bankIndex,
                NameHash = Fnv1a(bulletName),
                SpawnPosition = projectileObject.transform.position,
                SpawnTime = Time.time,
                Frames = 0
            });
        }

        private void LateUpdate()
        {
            var net = NetworkManager.Instance;
            if (net == null || !net.IsHost || net.Host == null)
            {
                _pending.Clear();
                return;
            }
            if (_pending.Count == 0) return;

            int sentThisFrame = 0;
            _stillMeasuring.Clear();
            _outgoing.Events.Clear();

            for (int i = 0; i < _pending.Count; i++)
            {
                Pending p = _pending[i];

                // Bullet already gone (hit a wall instantly, etc.)
                if (p.Projectile == null) continue;

                // Need at least one frame of travel to measure velocity.
                if (Time.time <= p.SpawnTime)
                {
                    _stillMeasuring.Add(p);
                    continue;
                }

                Vector2 now = p.Projectile.transform.position;
                Vector2 delta = now - p.SpawnPosition;
                float dt = Time.time - p.SpawnTime;

                if (delta.magnitude < MinMeasureDistance && p.Frames < MaxMeasureFrames)
                {
                    // Hasn't visibly moved yet (script still starting): try again next frame.
                    p.Frames++;
                    _stillMeasuring.Add(p);
                    continue;
                }

                if (sentThisFrame >= MaxEventsPerFrame) continue; // drop under extreme load

                _outgoing.Events.Add(new EnemyBulletEvent
                {
                    EnemyId = p.EnemyId,
                    BankIndex = p.BankIndex,
                    NameHash = p.NameHash,
                    Position = p.SpawnPosition,
                    Velocity = dt > 0.0001f ? delta / dt : Vector2.zero
                });
                sentThisFrame++;

                if (_outgoing.Events.Count >= EnemyBulletsPacket.MaxEvents)
                    SendBatch(net);
            }

            if (_outgoing.Events.Count > 0) SendBatch(net);

            _pending.Clear();
            _pending.AddRange(_stillMeasuring);
        }

        private void SendBatch(NetworkManager net)
        {
            net.Host.Broadcast(_outgoing, 0, false);
            _outgoing.Events.Clear();
        }

        // ------------------------------------------------------------------
        // Client: show the bullets
        // ------------------------------------------------------------------

        public void HandleBullets(EnemyBulletsPacket packet)
        {
            var net = NetworkManager.Instance;
            if (net == null || !net.IsClient) return;

            // Don't spawn into a scene that is about to be replaced.
            if (!LevelSyncManager.Instance.IsReadyForEntities) return;

            for (int i = 0; i < packet.Events.Count; i++)
            {
                try { SpawnVisualBullet(packet.Events[i]); }
                catch (Exception e)
                {
                    // Don't let one odd bullet spam the log.
                    if (_spawnErrors++ < 5) Debug.LogWarning("[BulletSync] Could not spawn bullet: " + e.Message);
                }
            }
        }

        private void SpawnVisualBullet(EnemyBulletEvent e)
        {
            GameObject puppet = NetworkEntityManager.Instance.GetRemote(e.EnemyId);
            if (puppet == null) return; // enemy not spawned here (yet)

            var banks = puppet.GetComponentsInChildren<AIBulletBank>(true);
            if (e.BankIndex >= banks.Length) return;
            AIBulletBank bank = banks[e.BankIndex];
            if (bank == null) return;

            string bulletName = ResolveBulletName(bank, e.NameHash);
            if (bulletName == null) return;

            float angle = e.Velocity.sqrMagnitude > 0.0001f
                ? Mathf.Atan2(e.Velocity.y, e.Velocity.x) * Mathf.Rad2Deg
                : 0f;

            // suppressVfx: no muzzle flash / shell casings / audio spam for mirrored shots.
            GameObject go = bank.CreateProjectileFromBank(e.Position, angle, bulletName, null, true, false, false);
            if (go == null) return;

            Projectile p = go.GetComponent<Projectile>();
            if (p == null) return;

            MakeVisualOnly(p);

            float speed = e.Velocity.magnitude;
            if (speed > 0.01f && p.baseData != null)
            {
                p.baseData.speed = speed;
                p.SendInDirection(e.Velocity / speed, true, true);
                p.UpdateSpeed();
            }
        }

        /// <summary>Decoration only: can't hurt anyone and doesn't collide with other projectiles.</summary>
        private static void MakeVisualOnly(Projectile p)
        {
            p.collidesWithPlayer = false;
            p.collidesWithEnemies = false;
            p.collidesWithProjectiles = false;
            if (p.baseData != null) p.baseData.damage = 0f;
        }

        private string ResolveBulletName(AIBulletBank bank, int hash)
        {
            long key = ((long)bank.GetInstanceID() << 32) ^ (uint)hash;
            string name;
            if (_nameCache.TryGetValue(key, out name)) return name;

            if (bank.Bullets != null)
            {
                for (int i = 0; i < bank.Bullets.Count; i++)
                {
                    var entry = bank.Bullets[i];
                    if (entry != null && !string.IsNullOrEmpty(entry.Name) && Fnv1a(entry.Name) == hash)
                    {
                        _nameCache[key] = entry.Name;
                        return entry.Name;
                    }
                }
            }
            return null;
        }

        // ------------------------------------------------------------------

        /// <summary>Stable cross-machine string hash (string.GetHashCode is not guaranteed stable).</summary>
        private static int Fnv1a(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= s[i];
                    h *= 16777619;
                }
                return (int)h;
            }
        }

        /// <summary>Old-scene objects are gone: drop references to them.</summary>
        public void OnSceneChanged()
        {
            _pending.Clear();
            _stillMeasuring.Clear();
            _bankCache.Clear();
        }

        /// <summary>Clears all per-session state (connect / disconnect).</summary>
        public void ResetState()
        {
            _pending.Clear();
            _stillMeasuring.Clear();
            _bankCache.Clear();
            _nameCache.Clear();
            _outgoing.Events.Clear();
            _spawnErrors = 0;
        }
    }
}
