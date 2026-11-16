using System;
using System.Reflection;
using HarmonyLib;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// "Guest mode": while connected to a host, the game's progression object
    /// (GameStatsManager: unlock flags, stats, ...) is replaced IN MEMORY by a copy of the
    /// HOST's, so both players evaluate boss/room/item eligibility identically and so
    /// generate the same floors from the same seed.
    ///
    /// Safety properties:
    ///  * The guest's own GameStatsManager object is never modified and is put back when the
    ///    session ends.
    ///  * GameStatsManager.Save() is blocked while active (see ProfilePatches), so nothing the
    ///    host's profile contains - or anything earned during the session - is written to the
    ///    guest's save file.
    ///  * It is only entered while the guest is NOT in a run, because swapping the object
    ///    mid-run would drop that run's live session statistics.
    /// </summary>
    public static class GuestProfile
    {
        private static readonly FieldInfo InstanceField = AccessTools.Field(typeof(GameStatsManager), "m_instance");

        // Live-run state that belongs to the PLAYER, not to the profile being shared.
        private static readonly string[] SessionFields =
        {
            "m_sessionStats", "m_savedSessionStats", "m_sessionSynergies", "m_sessionCharacter"
        };

        private static GameStatsManager _original;
        private static GameStatsManager _guest;

        public static bool Active { get { return _guest != null; } }

        private static GameStatsManager Current()
        {
            return InstanceField != null ? InstanceField.GetValue(null) as GameStatsManager : null;
        }

        /// <summary>Starts (or refreshes) guest mode. Returns false if it can't be done right now.</summary>
        public static bool Enter(GameStatsManager hostProfile)
        {
            if (hostProfile == null || InstanceField == null) return false;

            GameStatsManager current = Current();
            if (current == null || current.IsInSession) return false; // mid-run: try again later

            // First time: remember the player's real profile. Refresh: keep the original we have.
            if (_guest == null) _original = current;

            // The host's profile must not claim a run is in progress.
            CopySession(current, hostProfile);

            // Same post-load step the game performs on a freshly loaded profile.
            if (hostProfile.huntProgress == null) hostProfile.huntProgress = new MonsterHuntProgress();
            hostProfile.huntProgress.OnLoaded();

            _guest = hostProfile;
            InstanceField.SetValue(null, hostProfile);
            return true;
        }

        /// <summary>Ends guest mode and puts the player's own profile back.</summary>
        public static void Leave()
        {
            if (_guest == null) return;

            GameStatsManager guest = _guest;
            GameStatsManager original = _original;
            _guest = null;
            _original = null;

            if (original == null) return;

            // If a run is in progress, carry its live session back so the run isn't corrupted.
            if (guest.IsInSession) CopySession(guest, original);

            InstanceField.SetValue(null, original);
        }

        private static void CopySession(GameStatsManager from, GameStatsManager to)
        {
            for (int i = 0; i < SessionFields.Length; i++)
            {
                FieldInfo field = typeof(GameStatsManager).GetField(SessionFields[i],
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null) continue;
                try { field.SetValue(to, field.GetValue(from)); }
                catch (Exception) { /* a missing/renamed field must not break joining */ }
            }
        }
    }
}
