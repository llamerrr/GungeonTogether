using BepInEx.Configuration;

namespace GungeonTogether.Core
{
    /// <summary>
    /// User-editable switches (BepInEx/config/com.llamerrr.gungeontogether.cfg).
    /// They exist so a problem can be bisected by flipping a setting and restarting,
    /// without needing a new build.
    /// </summary>
    public static class ModConfig
    {
        /// <summary>
        /// Use the game's real co-op partner for the remote player on the host.
        /// Set to false to keep the host in single player and show the client as a sprite.
        /// </summary>
        public static bool HostPartner = true;

        /// <summary>Block the partner's own input so it only moves from network data.</summary>
        public static bool PartnerInputOverride = true;

        /// <summary>Extra logging: co-op status lines, level fingerprints, stall watchdog.</summary>
        public static bool Diagnostics = true;

        /// <summary>
        /// Everyone must be in the elevator before it leaves (Breach and end-of-floor
        /// elevators). When false the elevator behaves like the base game.
        /// </summary>
        public static bool ElevatorVote = true;

        /// <summary>Length of the host's "start without everyone" countdown.</summary>
        public static int ForcedCountdownSeconds = 60;

        /// <summary>Short countdown once everyone is in; stepping out cancels it.</summary>
        public static float LockInSeconds = 3f;

        /// <summary>
        /// Clients may be moved into the host's level automatically when they have been in a
        /// different level for a while. Never used to return anyone to the Breach.
        /// </summary>
        public static bool AutoFollowHost = true;

        /// <summary>
        /// Guest mode: while connected to a host, use the HOST'S progression (unlocks, stats)
        /// in memory so both players generate the same floors. The guest's own save file is
        /// never written while this is active and is restored when the session ends.
        /// </summary>
        public static bool ShareHostProgression = true;

        public static void Init(ConfigFile config)
        {
            AutoFollowHost = config.Bind("Levels", "AutoFollowHost", true,
                "Move a client into the host's level if it has been in a different one for a while.").Value;

            ShareHostProgression = config.Bind("Progression", "ShareHostProgression", true,
                "Guest mode: use the host's unlocks/stats in memory so both players get the same floors. " +
                "Your own save file is not modified while connected.").Value;

            ElevatorVote = config.Bind("Elevator", "RequireEveryoneIn", true,
                "All players must be inside the elevator before it departs. False = base-game behaviour.").Value;

            ForcedCountdownSeconds = config.Bind("Elevator", "ForcedCountdownSeconds", 60,
                "How long the host's 'start without everyone' countdown runs.").Value;

            LockInSeconds = config.Bind("Elevator", "LockInSeconds", 3f,
                "Delay once everyone is in; anyone stepping out during it cancels the departure.").Value;

            HostPartner = config.Bind("Coop", "HostPartner", true,
                "Use the game's real co-op partner as the remote player on the host. " +
                "If the host gets a black screen, try false to see whether this feature is the cause.").Value;

            PartnerInputOverride = config.Bind("Coop", "PartnerInputOverride", true,
                "Disable the partner's own input so it is driven only by the remote player.").Value;

            Diagnostics = config.Bind("Debug", "Diagnostics", true,
                "Log co-op status lines, level fingerprints and main-thread stalls.").Value;
        }
    }
}
