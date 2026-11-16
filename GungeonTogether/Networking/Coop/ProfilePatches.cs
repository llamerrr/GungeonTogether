using System;
using System.Reflection;
using HarmonyLib;
using Debug = GungeonTogether.Systems.Logging.Debug;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// What must NOT happen while a guest is using the host's progression:
    ///  * GameStatsManager.Save()  - would write the host's profile over the guest's save file.
    ///  * GameStatsManager.Load()  - would replace the in-memory profile from disk.
    ///  * Achievement unlocks      - the host's stats could unlock Steam achievements the guest
    ///                               has not earned.
    /// </summary>
    public static class ProfilePatches
    {
        private static bool _applied;

        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            try
            {
                Patch(harmony, AccessTools.Method(typeof(GameStatsManager), "Save"), nameof(SavePrefix), "GameStatsManager.Save");
                Patch(harmony, AccessTools.Method(typeof(GameStatsManager), "Load"), nameof(LoadPrefix), "GameStatsManager.Load");

                // The unlock is declared on the base class and overridden per platform (Steam, GOG, ...).
                int patched = 0;
                foreach (Type type in typeof(PlatformInterface).Assembly.GetTypes())
                {
                    if (type != typeof(PlatformInterface) && !type.IsSubclassOf(typeof(PlatformInterface))) continue;

                    MethodInfo unlock = type.GetMethod("AchievementUnlock",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (unlock == null) continue;

                    harmony.Patch(unlock, prefix: new HarmonyMethod(typeof(ProfilePatches), nameof(AchievementPrefix)));
                    patched++;
                }
                Debug.Log("[ProfilePatches] Guarded " + patched + " achievement-unlock method(s)");

                _applied = true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[ProfilePatches] Failed to apply patches: {e.Message}");
            }
        }

        private static void Patch(Harmony harmony, MethodBase target, string prefixName, string label)
        {
            if (target == null)
            {
                Debug.LogWarning("[ProfilePatches] " + label + " not found - guest mode could not protect the save file");
                return;
            }
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(ProfilePatches), prefixName));
            Debug.Log("[ProfilePatches] Patched " + label);
        }

        // Pretend the save succeeded while a guest profile is active, but write nothing.
        private static bool SavePrefix(ref bool __result)
        {
            if (!GuestProfile.Active) return true;
            __result = true;
            return false;
        }

        private static bool LoadPrefix() { return !GuestProfile.Active; }

        private static bool AchievementPrefix() { return !GuestProfile.Active; }
    }
}
