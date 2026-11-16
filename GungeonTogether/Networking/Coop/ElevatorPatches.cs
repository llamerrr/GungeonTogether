using System;
using System.Reflection;
using HarmonyLib;
using GungeonTogether.Networking.Sync;
using Debug = GungeonTogether.Systems.Logging.Debug;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Holds the game's elevator departure while a multiplayer session is active, so
    /// that the vote in <see cref="ElevatorVoteManager"/> decides when it leaves.
    ///
    /// ElevatorDepartureController.DoDeparture() is the single commit point: it flips
    /// the elevator to "Complete", locks every player's input and starts the door
    /// animation. Skipping it (prefix returns false) leaves the elevator open and
    /// untouched, and we call it ourselves later when everyone has agreed. The same
    /// controller is used by the Breach elevator and the end-of-floor elevators.
    /// </summary>
    public static class ElevatorPatches
    {
        private static bool _applied;

        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            try
            {
                MethodInfo depart = AccessTools.Method(typeof(ElevatorDepartureController), "DoDeparture");
                if (depart == null)
                {
                    Debug.LogWarning("[ElevatorPatches] ElevatorDepartureController.DoDeparture not found - elevator vote disabled");
                    return;
                }

                harmony.Patch(depart, prefix: new HarmonyMethod(typeof(ElevatorPatches), nameof(DoDeparturePrefix)));
                _applied = true;
                Debug.Log("[ElevatorPatches] Patched ElevatorDepartureController.DoDeparture");
            }
            catch (Exception e)
            {
                Debug.LogError($"[ElevatorPatches] Failed to apply patches: {e.Message}");
            }
        }

        private static bool DoDeparturePrefix(ElevatorDepartureController __instance)
        {
            try { return ElevatorVoteManager.Instance.AllowDeparture(__instance); }
            catch (Exception e)
            {
                // Never trap players in an elevator because of a bug in the vote.
                Debug.LogError($"[ElevatorPatches] DoDeparturePrefix: {e.Message}");
                return true;
            }
        }
    }
}
