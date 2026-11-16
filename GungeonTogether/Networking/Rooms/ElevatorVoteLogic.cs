namespace GungeonTogether.Networking.Sync
{
    public enum ElevatorPhase : byte
    {
        Idle = 0,        // nobody is in the elevator
        Gathering = 1,   // some players are in, waiting for the rest
        LockIn = 2,      // everyone is in: short countdown, stepping out cancels
        Forced = 3,      // the host started a countdown without everyone
        Departing = 4    // go: every machine runs its own departure
    }

    /// <summary>
    /// The host's decision logic for the elevator vote, with no Unity dependencies so
    /// it can be unit tested. ElevatorVoteManager feeds it the current head count and
    /// acts on what it reports (broadcasting, departing).
    /// </summary>
    public class ElevatorVoteLogic
    {
        public const float DepartResetSeconds = 20f;

        public ElevatorPhase Phase = ElevatorPhase.Idle;
        public float PhaseEndsAt;
        public float DepartStartedAt;

        public float LockInSeconds = 3f;
        public float ForcedSeconds = 60f;

        private bool _suppressLockIn;   // host cancelled: don't re-lock until the head count changes
        private int _lastReady = -1;

        /// <summary>What happened during a Tick.</summary>
        public struct Result
        {
            public bool PhaseChanged;
            public bool Depart;      // the host must depart now (Phase is already Departing)
        }

        /// <param name="hostReady">the host's own player is in the elevator</param>
        /// <param name="ready">how many players (including the host) are in</param>
        /// <param name="total">how many players are connected (including the host)</param>
        public Result Tick(bool hostReady, int ready, int total, float now)
        {
            Result r = new Result();

            if (ready != _lastReady)
            {
                _lastReady = ready;
                _suppressLockIn = false; // the head count changed: an earlier cancel no longer applies
            }

            ElevatorPhase before = Phase;

            // Idle is only a waiting room: as soon as anyone is in, evaluate the
            // Gathering rules in the same tick (so 2/2 goes straight to LockIn).
            if (Phase == ElevatorPhase.Idle && ready > 0) Phase = ElevatorPhase.Gathering;

            switch (Phase)
            {
                case ElevatorPhase.Idle:
                    break;

                case ElevatorPhase.Gathering:
                    if (ready == 0) Phase = ElevatorPhase.Idle;
                    else if (ready >= total && !_suppressLockIn) EnterLockIn(now);
                    break;

                case ElevatorPhase.LockIn:
                    // Anyone stepping out cancels the departure.
                    if (ready < total) Phase = ready > 0 ? ElevatorPhase.Gathering : ElevatorPhase.Idle;
                    else if (now >= PhaseEndsAt) { BeginDeparting(now); r.Depart = true; }
                    break;

                case ElevatorPhase.Forced:
                    if (!hostReady) Phase = ready > 0 ? ElevatorPhase.Gathering : ElevatorPhase.Idle; // host walked out
                    else if (ready >= total) EnterLockIn(now);
                    else if (now >= PhaseEndsAt) { BeginDeparting(now); r.Depart = true; }
                    break;

                case ElevatorPhase.Departing:
                    if (now - DepartStartedAt > DepartResetSeconds) Phase = ElevatorPhase.Idle;
                    break;
            }

            r.PhaseChanged = Phase != before;
            return r;
        }

        /// <summary>Host pressed "Start in N s". Only valid while gathering with the host in the elevator.</summary>
        public bool StartForced(bool hostReady, float now)
        {
            if (Phase != ElevatorPhase.Gathering || !hostReady) return false;
            PhaseEndsAt = now + ForcedSeconds;
            Phase = ElevatorPhase.Forced;
            return true;
        }

        /// <summary>Host pressed "Cancel". Valid during LockIn or Forced.</summary>
        public bool Cancel(int ready)
        {
            if (Phase != ElevatorPhase.Forced && Phase != ElevatorPhase.LockIn) return false;
            _suppressLockIn = true; // otherwise "everyone is in" would instantly re-lock
            Phase = ready > 0 ? ElevatorPhase.Gathering : ElevatorPhase.Idle;
            return true;
        }

        public float SecondsLeft(float now)
        {
            if (Phase != ElevatorPhase.LockIn && Phase != ElevatorPhase.Forced) return 0f;
            float left = PhaseEndsAt - now;
            return left > 0f ? left : 0f;
        }

        public void Reset()
        {
            Phase = ElevatorPhase.Idle;
            _suppressLockIn = false;
            _lastReady = -1;
        }

        private void EnterLockIn(float now)
        {
            PhaseEndsAt = now + (LockInSeconds < 0.5f ? 0.5f : LockInSeconds);
            Phase = ElevatorPhase.LockIn;
        }

        private void BeginDeparting(float now)
        {
            DepartStartedAt = now;
            Phase = ElevatorPhase.Departing;
        }
    }
}
