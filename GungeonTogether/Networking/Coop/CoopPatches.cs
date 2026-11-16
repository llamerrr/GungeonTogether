using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using GungeonTogether.Networking;
using Debug = GungeonTogether.Systems.Logging.Debug;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Harmony patches for host-side co-op and client-side enemy damage routing.
    ///
    /// 1. Dungeon.GeneratePlayerIfNecessary (runs on every floor/scene load).
    ///    The game itself spawns the co-op partner there when
    ///    GameManager.CurrentGameType == COOP_2_PLAYER and fewer than two players
    ///    exist. So rather than spawning a second PlayerController ourselves we just
    ///    flip the game type to co-op on the host (when a client is connected) right
    ///    before that method reads it, and let the game build a proper partner,
    ///    HUD (GameUIRoot.Start converts itself) and AI targeting.
    ///
    /// 3. AIBulletBank.CreateProjectileFromBank (every enemy bullet, scripted or not).
    ///    On the host a postfix reports each new bullet to EnemyBulletSync so clients
    ///    can show it.
    ///
    /// 2. HealthHaver.ApplyDamageDirectional (every damage path funnels here;
    ///    HealthHaver.ApplyDamage is a thin wrapper). On a client, damage aimed at a
    ///    host-owned puppet enemy is not applied locally - it is queued and sent to
    ///    the host, which applies it to the real enemy.
    /// </summary>
    public static class CoopPatches
    {
        private static bool _applied;

        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            try
            {
                MethodInfo generate = AccessTools.Method(typeof(Dungeonator.Dungeon), "GeneratePlayerIfNecessary");
                if (generate != null)
                {
                    harmony.Patch(generate, prefix: new HarmonyMethod(typeof(CoopPatches), nameof(GeneratePlayerPrefix)));
                    Debug.Log("[CoopPatches] Patched Dungeon.GeneratePlayerIfNecessary");
                }
                else
                {
                    Debug.LogWarning("[CoopPatches] Dungeon.GeneratePlayerIfNecessary not found - host co-op partner will not spawn");
                }

                // GameManager.CoopPlayerPrefabForNewGame's GETTER ignores anything stored by the
                // setter and always loads "PlayerCoopCultist", so assigning the property can never
                // change which character the game spawns. Patch the getter's result instead.
                MethodInfo prefabGetter = AccessTools.PropertyGetter(typeof(GameManager), "CoopPlayerPrefabForNewGame");
                if (prefabGetter != null)
                {
                    harmony.Patch(prefabGetter, postfix: new HarmonyMethod(typeof(CoopPatches), nameof(CoopPrefabPostfix)));
                    Debug.Log("[CoopPatches] Patched GameManager.CoopPlayerPrefabForNewGame getter");
                }
                else
                {
                    Debug.LogWarning("[CoopPatches] CoopPlayerPrefabForNewGame getter not found - partner will be the default cultist");
                }

                MethodInfo damage = AccessTools.Method(typeof(HealthHaver), "ApplyDamageDirectional");
                if (damage != null)
                {
                    harmony.Patch(damage, prefix: new HarmonyMethod(typeof(CoopPatches), nameof(ApplyDamagePrefix)));
                    Debug.Log("[CoopPatches] Patched HealthHaver.ApplyDamageDirectional");
                }
                else
                {
                    Debug.LogWarning("[CoopPatches] HealthHaver.ApplyDamageDirectional not found - client hits will not reach the host");
                }

                MethodInfo bullet = AccessTools.Method(typeof(AIBulletBank), "CreateProjectileFromBank");
                if (bullet != null)
                {
                    harmony.Patch(bullet, postfix: new HarmonyMethod(typeof(CoopPatches), nameof(BulletCreatedPostfix)));
                    Debug.Log("[CoopPatches] Patched AIBulletBank.CreateProjectileFromBank");
                }
                else
                {
                    Debug.LogWarning("[CoopPatches] AIBulletBank.CreateProjectileFromBank not found - clients will not see enemy bullets");
                }

                _applied = true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[CoopPatches] Failed to apply patches: {e.Message}");
            }
        }

        // Swap the partner prefab for the client's own character when we have one.
        private static void CoopPrefabPostfix(ref GameObject __result)
        {
            GameObject chosen = CoopBridge.PartnerPrefabOverride;
            if (chosen != null) __result = chosen;
        }

        // Runs before the game decides whether to spawn the co-op partner.
        private static void GeneratePlayerPrefix()
        {
            try { CoopBridge.Instance.PrepareGameTypeForPlayerGeneration(); }
            catch (Exception e) { Debug.LogError($"[CoopPatches] GeneratePlayerPrefix: {e.Message}"); }
        }

        // Parameter names must match the original method's (bulletName).
        private static void BulletCreatedPostfix(AIBulletBank __instance, UnityEngine.GameObject __result, string bulletName)
        {
            try { EnemyBulletSync.Instance.OnBulletCreated(__instance, __result, bulletName); }
            catch (Exception e) { Debug.LogError($"[CoopPatches] BulletCreatedPostfix: {e.Message}"); }
        }

        // Parameter name 'damage' must match the original method's parameter name.
        private static bool ApplyDamagePrefix(HealthHaver __instance, float damage)
        {
            var net = NetworkManager.Instance;
            if (net == null || !net.IsClient || __instance == null) return true;

            // Puppets are host-owned: never apply damage locally, forward it instead.
            // (GetComponentInParent also matches the component on the same object.)
            var marker = __instance.GetComponentInParent<RemoteEnemyMarker>();
            if (marker == null) return true;

            if (damage > 0f) EnemySyncManager.Instance.QueueDamageToHost(marker.EnemyId, damage);
            return false;
        }
    }
}
