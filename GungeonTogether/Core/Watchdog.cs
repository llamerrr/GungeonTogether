using System;
using System.Threading;

namespace GungeonTogether.Core
{
    /// <summary>
    /// Tells "the game froze" apart from "the screen is black but the game is running".
    ///
    /// Mod update loops wrap themselves in <see cref="Enter"/>; a background thread
    /// watches for the main thread going quiet. If it does, the log says whether it
    /// went quiet INSIDE a mod step (then our code is the culprit) or outside one
    /// (the game's own code is stuck), and for how long.
    ///
    /// Note: legitimate long loads (a floor change can block the main thread for
    /// several seconds) also show up here as a stall that then "recovers" - that is
    /// expected and useful for timing, not an error.
    /// </summary>
    public static class Watchdog
    {
        private const int StallMilliseconds = 5000;
        private const int MaxReports = 20;

        private static Thread _thread;
        private static volatile bool _running;
        private static int _lastBeat = Environment.TickCount;
        private static volatile string _inside;       // mod step currently executing, null if none
        private static volatile string _lastStep = "";

        public struct Scope : IDisposable
        {
            public void Dispose() { Watchdog.Leave(); }
        }

        public static Scope Enter(string step)
        {
            _inside = step;
            _lastStep = step;
            _lastBeat = Environment.TickCount;
            return new Scope();
        }

        private static void Leave()
        {
            _inside = null;
            _lastBeat = Environment.TickCount;
        }

        public static void Start()
        {
            if (_running || !ModConfig.Diagnostics) return;
            _running = true;
            _lastBeat = Environment.TickCount;

            _thread = new Thread(Run);
            _thread.IsBackground = true;
            _thread.Name = "GungeonTogether.Watchdog";
            _thread.Start();
        }

        private static void Run()
        {
            bool stalled = false;
            int stallBegan = 0;
            int lastReport = 0;
            int reports = 0;

            while (_running)
            {
                Thread.Sleep(1000);

                int now = Environment.TickCount;
                int quietFor = now - _lastBeat;

                try
                {
                    if (quietFor >= StallMilliseconds)
                    {
                        if (!stalled) { stalled = true; stallBegan = _lastBeat; lastReport = now - StallMilliseconds; }

                        if (now - lastReport >= StallMilliseconds && reports < MaxReports)
                        {
                            lastReport = now;
                            reports++;
                            string where = _inside != null
                                ? "INSIDE mod code: " + _inside
                                : "outside mod code (game is busy/stuck); last mod step was: " + _lastStep;
                            UnityEngine.Debug.LogWarning("[Watchdog] main thread quiet for " + (quietFor / 1000) + "s - " + where);
                        }
                    }
                    else if (stalled)
                    {
                        stalled = false;
                        UnityEngine.Debug.Log("[Watchdog] main thread recovered after ~" + ((now - stallBegan) / 1000) + "s");
                    }
                }
                catch (Exception) { /* never let diagnostics hurt the game */ }
            }
        }
    }
}
