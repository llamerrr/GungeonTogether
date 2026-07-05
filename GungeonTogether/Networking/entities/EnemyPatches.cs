using System;
using System.Reflection;
using HarmonyLib;
using GungeonTogether.Networking;
using Debug = GungeonTogether.Systems.Logging.Debug;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Harmony patches that make enemy loading host-authoritative:
    /// - Clients: locally-generated enemies are destroyed before they activate.
    ///   Only host-spawned puppets (carrying RemoteEnemyMarker) survive.
    /// - Host: every enemy that activates is registered with EnemySyncManager
    ///   and broadcast to clients.
    /// Singleplayer and hosting are unaffected by the suppression path.
    /// </summary>
    public static class EnemyPatches
    {
        private static bool _applied;

        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            try
            {
                MethodInfo target = AccessTools.Method(typeof(AIActor), "Start")
                                    ?? AccessTools.Method(typeof(AIActor), "Awake");
                if (target == null)
                {
                    Debug.LogWarning("[EnemyPatches] Could not find AIActor.Start/Awake to patch - client enemy suppression inactive");
                    return;
                }

                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(EnemyPatches), nameof(AIActorStartPrefix)),
                    postfix: new HarmonyMethod(typeof(EnemyPatches), nameof(AIActorStartPostfix)));

                _applied = true;
                Debug.Log($"[EnemyPatches] Patched AIActor.{target.Name}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[EnemyPatches] Failed to apply patches: {e.Message}");
            }
        }

        private static bool AIActorStartPrefix(AIActor __instance)
        {
            var net = NetworkManager.Instance;
            if (!net.IsClient) return true; // host & singleplayer run normally

            // Puppets spawned from host packets are allowed through.
            if (__instance.GetComponent<RemoteEnemyMarker>() != null) return true;

            // Clients never load their own enemies - the host owns all of them.
            Debug.Log($"[EnemyPatches] Suppressed local enemy '{__instance.name}' on client");
            UnityEngine.Object.Destroy(__instance.gameObject);
            return false; // skip original Start
        }

        private static void AIActorStartPostfix(AIActor __instance)
        {
            var net = NetworkManager.Instance;
            if (!net.IsHost || __instance == null) return;
            EnemySyncManager.Instance.RegisterHostEnemy(__instance);
        }
    }
}
