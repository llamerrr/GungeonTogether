using System.Text;
using UnityEngine;
using GungeonTogether.Core;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Diagnoses and (if possible) repairs a stuck black screen.
    ///
    /// Press F9 when the screen is black: a full state dump goes to the log and the screen
    /// fade is cleared. The same happens automatically if the game's black fade overlay
    /// stays fully opaque for several seconds inside a loaded, stable level (which is never
    /// legitimate for that long). The dump records exactly what the game thinks is going on
    /// (loading/paused flags, fade, camera, both players' input state), so the next black
    /// screen comes with evidence instead of guesses.
    /// </summary>
    public class ScreenHealthMonitor : MonoBehaviour
    {
        private static ScreenHealthMonitor _instance;
        public static ScreenHealthMonitor Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("ScreenHealthMonitor");
                    _instance = go.AddComponent<ScreenHealthMonitor>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        public const KeyCode DumpKey = KeyCode.F9;
        private const float CheckInterval = 0.5f;
        private const float BlackSecondsBeforeRecovery = 8f;

        private float _nextCheck;
        private float _blackSince = -1f;
        private bool _recoveredThisEpisode;

        private void Update()
        {
            using (Watchdog.Enter("ScreenHealthMonitor.Update"))
            {
                if (!ModConfig.Diagnostics) return;

                if (Input.GetKeyDown(DumpKey))
                {
                    DumpAndRecover("manual (" + DumpKey + ")");
                    return;
                }

                float now = Time.realtimeSinceStartup;
                if (now < _nextCheck) return;
                _nextCheck = now + CheckInterval;

                GameManager gm = GameManager.Instance;
                bool eligible = gm != null && !gm.IsPaused && GungeonLevels.IsStableGameplayScene()
                                && !ElevatorVoteManager.Instance.IsBusy;

                if (!eligible || !IsFadeOpaque())
                {
                    _blackSince = -1f;
                    _recoveredThisEpisode = false;
                    return;
                }

                if (_blackSince < 0f) _blackSince = now;
                if (!_recoveredThisEpisode && now - _blackSince >= BlackSecondsBeforeRecovery)
                {
                    _recoveredThisEpisode = true;
                    DumpAndRecover("automatic: black fade for " + Mathf.RoundToInt(now - _blackSince) + "s in a stable level");
                }
            }
        }

        private static bool IsFadeOpaque()
        {
            Pixelator p = Pixelator.Instance;
            return p != null && p.FadeColor.a > 0.95f;
        }

        public void DumpAndRecover(string reason)
        {
            Debug.LogWarning("[ScreenHealth] " + reason + "\n" + Describe());

            Pixelator p = Pixelator.Instance;
            GameManager gm = GameManager.Instance;
            bool changed = false;

            if (p != null)
            {
                Color c = p.FadeColor;
                if (c.a > 0.01f) { p.SetFadeColor(new Color(c.r, c.g, c.b, 0f)); changed = true; }
                if (p.fade < 1f) { p.fade = 1f; changed = true; }
            }
            if (gm != null && !gm.IsPaused && Time.timeScale == 0f) { Time.timeScale = 1f; changed = true; }

            Debug.LogWarning("[ScreenHealth] " + (changed ? "Cleared the screen fade / time scale." : "Nothing to clear.")
                + " If the screen is STILL black, the cause is not the fade: send this log.");
        }

        private static string Describe()
        {
            StringBuilder sb = new StringBuilder();
            GameManager gm = GameManager.Instance;
            var net = NetworkManager.Instance;

            sb.AppendLine("  scene=" + ETGReflectionHelper.GetCurrentSceneName()
                + " loading=" + (gm != null && gm.IsLoadingLevel)
                + " paused=" + (gm != null && gm.IsPaused)
                + " timeScale=" + Time.timeScale
                + " gameType=" + (gm != null ? gm.CurrentGameType.ToString() : "?")
                + " seed=" + ETGReflectionHelper.GetCurrentRunSeed());
            sb.AppendLine("  role=" + (net.IsHost ? "host" : net.IsClient ? "client" : "solo")
                + " stable=" + GungeonLevels.IsStableGameplayScene()
                + " elevatorBusy=" + ElevatorVoteManager.Instance.IsBusy
                + " guestProfile=" + GuestProfile.Active
                + " authScene=" + LevelSyncManager.Instance.AuthoritativeScene
                + " authAge=" + LevelSyncManager.Instance.AuthoritativeAgeSeconds.ToString("0.0") + "s");

            Pixelator p = Pixelator.Instance;
            sb.AppendLine("  pixelator=" + (p == null ? "null"
                : "fade=" + p.fade + " fadeColor=" + p.FadeColor + " saturation=" + p.saturation + " enabled=" + p.enabled));

            Camera cam = Camera.main;
            sb.AppendLine("  camera=" + (cam == null ? "null"
                : "enabled=" + cam.enabled + " pos=" + cam.transform.position + " ortho=" + cam.orthographicSize)
                + " cameras=" + Camera.allCamerasCount);

            sb.AppendLine("  primary=" + DescribePlayer(gm != null ? gm.PrimaryPlayer : null));
            sb.AppendLine("  secondary=" + DescribePlayer(gm != null ? gm.SecondaryPlayer : null));
            return sb.ToString();
        }

        private static string DescribePlayer(PlayerController player)
        {
            if (player == null) return "none";
            return player.gameObject.name + " active=" + player.gameObject.activeInHierarchy
                + " pos=" + (Vector2)player.transform.position
                + " input=" + player.CurrentInputState
                + " acceptsInput=" + player.AcceptingAnyInput
                + " dead=" + (player.healthHaver != null && player.healthHaver.IsDead);
        }
    }
}
