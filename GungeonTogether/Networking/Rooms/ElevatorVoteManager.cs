using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using GungeonTogether.Core;
using GungeonTogether.Networking.Packets;
using GungeonTogether.Networking.Steam;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// "Everyone in the elevator" vote for starting a run (and for each end-of-floor
    /// elevator).
    ///
    ///  * A player is READY while their own player is physically inside the elevator
    ///    (the same ContainsPoint test the game uses). Walking out un-readies them.
    ///  * The host tallies the votes and drives a small state machine:
    ///      Gathering -> LockIn (all in, a few seconds, anyone stepping out cancels)
    ///                -> Departing
    ///      Gathering -> Forced (host presses the button/F6: 60 s countdown even if
    ///                   players are missing) -> Departing. Cancel returns to Gathering.
    ///  * On "Departing" every machine calls the game's own DoDeparture(), so each
    ///    one loads the next level through the normal path. Players who are not in
    ///    the elevator when a forced countdown ends are moved into it first.
    ///
    /// The game's DoDeparture is held by ElevatorPatches while a session is active; this
    /// class lets it through only when it calls it itself.
    /// </summary>
    public class ElevatorVoteManager : MonoBehaviour
    {
        private static ElevatorVoteManager _instance;
        public static ElevatorVoteManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("ElevatorVoteManager");
                    _instance = go.AddComponent<ElevatorVoteManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        public const KeyCode ForceKey = KeyCode.F6;

        /// <summary>True while a vote/countdown is in progress (anything but Idle).</summary>
        public bool IsBusy { get { return _phase != ElevatorPhase.Idle; } }

        private const float PresenceInterval = 0.1f;
        private const float LeaveGraceSeconds = 0.3f;   // ignore a one-frame step across the edge
        private const float FindInterval = 1f;
        private const float StatusInterval = 0.5f;
        private const float StatusTimeoutSeconds = 3f;
        private const float DepartResetSeconds = 20f;   // safety: don't stay "Departing" forever

        private static readonly FieldInfo ArrivedField =
            AccessTools.Field(typeof(ElevatorDepartureController), "m_isArrived");

        // ---- local state (every peer) ----
        private ElevatorDepartureController _elevator;
        private bool _localReady;
        private float _outsideSince = -1f;
        private float _nextFind;
        private float _nextPresence;
        private string _lastScene = "";
        private bool _approved;          // true only while WE call DoDeparture
        private bool _departedLocal;     // already departed for the current "Departing"

        // ---- shared state (host computes it, clients mirror it) ----
        private ElevatorPhase _phase = ElevatorPhase.Idle;
        private byte _readyCount;
        private byte _totalCount;
        private float _phaseEndsAt;      // client: when the mirrored countdown ends
        private float _lastStatusAt;

        // Host decision logic (pure; unit tested).
        private readonly ElevatorVoteLogic _logic = new ElevatorVoteLogic();

        // ---- host only ----
        private readonly Dictionary<ulong, int> _readyLevels = new Dictionary<ulong, int>(); // client id -> level they are ready in
        private float _nextStatusBroadcast;
        private byte _lastBroadcastReady = 255;
        private byte _lastBroadcastTotal = 255;

        // ---- overlay ----
        private GUIStyle _titleStyle, _subStyle, _buttonStyle;
        private int _styleHeight;

        // ------------------------------------------------------------------
        // Gate used by the Harmony prefix
        // ------------------------------------------------------------------

        /// <summary>
        /// Should the game's own DoDeparture run right now? In single player, always.
        /// In a session, only when the vote has approved it (we are calling it).
        /// </summary>
        public bool AllowDeparture(ElevatorDepartureController instance)
        {
            bool isHost;
            if (!ModConfig.ElevatorVote || !InSession(out isHost)) return true;
            if (_approved) return true;

            _elevator = instance; // remember which elevator the game is talking about
            return false;         // hold it: the vote decides
        }

        private static bool InSession(out bool isHost)
        {
            var net = NetworkManager.Instance;
            if (net != null && net.IsHost && net.Host != null && net.Host.ConnectedClientCount > 0)
            {
                isHost = true;
                return true;
            }
            if (net != null && net.IsClient && net.Client != null && net.Client.IsConnected)
            {
                isHost = false;
                return true;
            }
            isHost = false;
            return false;
        }

        // ------------------------------------------------------------------
        // Update
        // ------------------------------------------------------------------

        private void Update()
        {
            using (Watchdog.Enter("ElevatorVoteManager.Update"))
            {
                bool isHost;
                if (!ModConfig.ElevatorVote || !InSession(out isHost))
                {
                    if (_phase != ElevatorPhase.Idle || _localReady) ResetState();
                    return;
                }

                CheckSceneChange(isHost);
                TrackLocalPresence(isHost);

                if (isHost) UpdateHost();
                else UpdateClient();

                HandleHotkey(isHost);
            }
        }

        private void CheckSceneChange(bool isHost)
        {
            string scene = ETGReflectionHelper.GetCurrentSceneName();
            if (scene == _lastScene) return;
            _lastScene = scene;

            // New scene = new elevator, new vote. Tell the host we are no longer ready.
            bool wasReady = _localReady;
            _elevator = null;
            _localReady = false;
            _outsideSince = -1f;
            _departedLocal = false;
            _readyLevels.Clear();
            _logic.Reset();
            _phase = ElevatorPhase.Idle;
            _readyCount = 0;

            if (!isHost && wasReady) SendReady(false);
            if (isHost) BroadcastStatus();
        }

        // ------------------------------------------------------------------
        // Is the local player in the elevator?
        // ------------------------------------------------------------------

        private static bool IsOpen(ElevatorDepartureController e)
        {
            if (e == null || ArrivedField == null) return false;
            try { return (Tribool)ArrivedField.GetValue(e) == Tribool.Ready; }
            catch (Exception) { return false; }
        }

        private static ElevatorDepartureController FindOpenElevator()
        {
            ElevatorDepartureController[] all = FindObjectsOfType<ElevatorDepartureController>();
            for (int i = 0; i < all.Length; i++)
                if (IsOpen(all[i])) return all[i];
            return null;
        }

        private static bool LocalPlayerInside(ElevatorDepartureController e)
        {
            GameManager gm = GameManager.Instance;
            PlayerController player = gm != null ? gm.PrimaryPlayer : null;
            if (player == null || player.healthHaver == null || player.healthHaver.IsDead) return false;
            if (e == null || e.specRigidbody == null) return false;

            // The same test the game's own OnElevatorTriggerEnter uses.
            Vector3 bottom = player.SpriteBottomCenter;
            return e.specRigidbody.ContainsPoint(new Vector2(bottom.x, bottom.y), int.MaxValue, true);
        }

        private void TrackLocalPresence(bool isHost)
        {
            float now = Time.realtimeSinceStartup;

            if (now >= _nextFind && (_elevator == null || !IsOpen(_elevator)))
            {
                _nextFind = now + FindInterval;
                _elevator = FindOpenElevator();
            }

            if (now < _nextPresence) return;
            _nextPresence = now + PresenceInterval;

            if (_phase == ElevatorPhase.Departing) return; // committed

            bool inside = _elevator != null && IsOpen(_elevator) && LocalPlayerInside(_elevator);
            bool desired = _localReady;

            if (inside)
            {
                _outsideSince = -1f;
                desired = true;
            }
            else if (_localReady)
            {
                if (_outsideSince < 0f) _outsideSince = now;
                if (now - _outsideSince >= LeaveGraceSeconds) desired = false;
            }

            if (desired == _localReady) return;

            _localReady = desired;
            if (!desired) _outsideSince = -1f;
            Debug.Log("[Elevator] You " + (desired ? "entered" : "left") + " the elevator");

            if (!isHost) SendReady(desired);
        }

        private void SendReady(bool ready)
        {
            var net = NetworkManager.Instance;
            if (net.Client == null || !net.Client.IsConnected) return;
            net.Client.SendPacket(0, new ElevatorReadyPacket { Ready = ready, LevelId = GungeonLevels.CurrentLevelId() }, true);
        }

        // ------------------------------------------------------------------
        // Host: tally + phase machine
        // ------------------------------------------------------------------

        /// <summary>Host: a client entered or left the elevator.</summary>
        public void OnReadyPacket(ulong playerId, ElevatorReadyPacket packet)
        {
            if (packet.Ready) _readyLevels[playerId] = packet.LevelId;
            else _readyLevels.Remove(playerId);
        }

        private void UpdateHost()
        {
            HostController host = NetworkManager.Instance.Host;
            if (host == null) return;

            float now = Time.realtimeSinceStartup;
            int hostLevel = GungeonLevels.CurrentLevelId();

            List<ulong> clients = host.ConnectedPlayerIds();
            int total = 1 + clients.Count;

            // Forget players who left; count only those ready in OUR level.
            List<ulong> stale = new List<ulong>();
            foreach (ulong id in _readyLevels.Keys) if (!clients.Contains(id)) stale.Add(id);
            foreach (ulong id in stale) _readyLevels.Remove(id);

            int ready = (_localReady && hostLevel != 0) ? 1 : 0;
            foreach (ulong id in clients)
            {
                int level;
                if (hostLevel != 0 && _readyLevels.TryGetValue(id, out level) && level == hostLevel) ready++;
            }

            _readyCount = (byte)Mathf.Clamp(ready, 0, 255);
            _totalCount = (byte)Mathf.Clamp(total, 0, 255);

            _logic.LockInSeconds = ModConfig.LockInSeconds;
            _logic.ForcedSeconds = Mathf.Max(5, ModConfig.ForcedCountdownSeconds);

            ElevatorVoteLogic.Result result = _logic.Tick(_localReady && hostLevel != 0, ready, total, now);
            if (result.PhaseChanged) OnHostPhaseChanged(result.Depart);

            // Keep clients current: on any change, and periodically while active.
            if (_readyCount != _lastBroadcastReady || _totalCount != _lastBroadcastTotal
                || (_phase != ElevatorPhase.Idle && now >= _nextStatusBroadcast))
            {
                BroadcastStatus();
            }
        }

        private void OnHostPhaseChanged(bool depart)
        {
            Debug.Log("[Elevator] " + _phase + " -> " + _logic.Phase + " (" + _readyCount + "/" + _totalCount + " in)");
            _phase = _logic.Phase;
            _phaseEndsAt = _logic.PhaseEndsAt;

            // Leaving the Breach = a NEW run. Give it its own seed and make sure clients have the
            // host's current progression BEFORE the go signal (messages are delivered in order).
            if (depart && GungeonLevels.IsFoyerScene(ETGReflectionHelper.GetCurrentSceneName()))
            {
                ProfileSyncManager.Instance.HostBroadcast();
                LevelSyncManager.Instance.HostRollNewRunSeed();
            }

            BroadcastStatus(); // clients see the new phase; Departing is the "go"

            if (depart)
            {
                _departedLocal = true;
                DepartLocal();
            }
        }

        /// <summary>Host: start the "go even if players are missing" countdown.</summary>
        public void HostStartForcedCountdown()
        {
            if (!IsHostInSession()) return;

            _logic.ForcedSeconds = Mathf.Max(5, ModConfig.ForcedCountdownSeconds);
            if (_logic.StartForced(_localReady, Time.realtimeSinceStartup)) OnHostPhaseChanged(false);
        }

        /// <summary>Host: cancel a forced or lock-in countdown.</summary>
        public void HostCancelCountdown()
        {
            if (!IsHostInSession()) return;
            if (_logic.Cancel(_readyCount)) OnHostPhaseChanged(false);
        }

        private static bool IsHostInSession()
        {
            bool isHost;
            return InSession(out isHost) && isHost;
        }

        private void BroadcastStatus()
        {
            var host = NetworkManager.Instance.Host;
            if (host == null) return;

            _nextStatusBroadcast = Time.realtimeSinceStartup + StatusInterval;
            _lastBroadcastReady = _readyCount;
            _lastBroadcastTotal = _totalCount;

            host.Broadcast(new ElevatorStatusPacket
            {
                Phase = (byte)_phase,
                ReadyCount = _readyCount,
                TotalCount = _totalCount,
                SecondsLeft = SecondsLeft()
            }, 0, true);
        }

        private float SecondsLeft()
        {
            if (_phase != ElevatorPhase.LockIn && _phase != ElevatorPhase.Forced) return 0f;
            return Mathf.Max(0f, _phaseEndsAt - Time.realtimeSinceStartup);
        }

        // ------------------------------------------------------------------
        // Client: mirror the host, depart on "go"
        // ------------------------------------------------------------------

        public void OnStatus(ElevatorStatusPacket packet)
        {
            _phase = (ElevatorPhase)packet.Phase;
            _readyCount = packet.ReadyCount;
            _totalCount = packet.TotalCount;
            _phaseEndsAt = Time.realtimeSinceStartup + packet.SecondsLeft;
            _lastStatusAt = Time.realtimeSinceStartup;

            if (_phase == ElevatorPhase.Departing)
            {
                if (!_departedLocal)
                {
                    _departedLocal = true;
                    DepartLocal();
                }
            }
            else
            {
                _departedLocal = false;
            }
        }

        private void UpdateClient()
        {
            // If the host goes quiet, don't leave a stale overlay up.
            if (_phase != ElevatorPhase.Idle && Time.realtimeSinceStartup - _lastStatusAt > StatusTimeoutSeconds)
                _phase = ElevatorPhase.Idle;
        }

        // ------------------------------------------------------------------
        // Departing (every peer)
        // ------------------------------------------------------------------

        private void DepartLocal()
        {
            ElevatorDepartureController e = IsOpen(_elevator) ? _elevator : FindOpenElevator();
            if (e == null)
            {
                Debug.LogWarning("[Elevator] Told to depart, but there is no open elevator in this level. "
                    + "Level sync will bring this player along instead.");
                return;
            }

            // A forced countdown can end with players still outside: bring them in so the
            // elevator doesn't leave without them.
            if (!LocalPlayerInside(e)) PullLocalPlayerIn(e);

            _approved = true;
            try { e.DoDeparture(); }
            catch (Exception ex) { Debug.LogError("[Elevator] DoDeparture failed: " + ex.Message); }
            finally { _approved = false; }

            Debug.Log("[Elevator] Departing");
        }

        private static void PullLocalPlayerIn(ElevatorDepartureController e)
        {
            GameManager gm = GameManager.Instance;
            PlayerController player = gm != null ? gm.PrimaryPlayer : null;
            if (player == null || e.specRigidbody == null) return;

            Vector2 center = e.specRigidbody.UnitCenter;
            Vector3 bottom = player.SpriteBottomCenter;
            Vector2 offset = new Vector2(bottom.x - player.transform.position.x, bottom.y - player.transform.position.y);
            player.WarpToPoint(center - offset, false, false);
            Debug.Log("[Elevator] Moved your player into the elevator");
        }

        // ------------------------------------------------------------------
        // Reset
        // ------------------------------------------------------------------

        public void ResetState()
        {
            _phase = ElevatorPhase.Idle;
            _localReady = false;
            _outsideSince = -1f;
            _departedLocal = false;
            _approved = false;
            _elevator = null;
            _readyCount = 0;
            _totalCount = 0;
            _readyLevels.Clear();
            _logic.Reset();
            _lastBroadcastReady = 255;
            _lastBroadcastTotal = 255;
            _lastScene = "";
        }

        // ------------------------------------------------------------------
        // Host hotkey + on-screen overlay
        // ------------------------------------------------------------------

        private void HandleHotkey(bool isHost)
        {
            if (!isHost || !Input.GetKeyDown(ForceKey)) return;

            if (_phase == ElevatorPhase.Gathering && _localReady) HostStartForcedCountdown();
            else if (_phase == ElevatorPhase.LockIn || _phase == ElevatorPhase.Forced) HostCancelCountdown();
        }

        private void BuildStyles()
        {
            if (_titleStyle != null && _styleHeight == Screen.height) return;
            _styleHeight = Screen.height;
            float scale = Mathf.Max(0.75f, Screen.height / 1080f);

            _titleStyle = new GUIStyle(GUI.skin.label);
            _titleStyle.fontSize = Mathf.RoundToInt(30 * scale);
            _titleStyle.fontStyle = FontStyle.Bold;
            _titleStyle.alignment = TextAnchor.MiddleCenter;
            _titleStyle.wordWrap = true;
            _titleStyle.normal.textColor = Color.white;

            _subStyle = new GUIStyle(GUI.skin.label);
            _subStyle.fontSize = Mathf.RoundToInt(20 * scale);
            _subStyle.alignment = TextAnchor.MiddleCenter;
            _subStyle.wordWrap = true;
            _subStyle.normal.textColor = new Color(0.85f, 0.85f, 0.85f);

            _buttonStyle = new GUIStyle(GUI.skin.button);
            _buttonStyle.fontSize = Mathf.RoundToInt(22 * scale);
            _buttonStyle.fontStyle = FontStyle.Bold;
        }

        private void OnGUI()
        {
            bool isHost;
            if (!ModConfig.ElevatorVote || !InSession(out isHost)) return;
            if (_phase == ElevatorPhase.Idle) return;

            GameManager gm = GameManager.Instance;
            if (gm == null || gm.IsLoadingLevel) return;

            BuildStyles();
            float scale = Mathf.Max(0.75f, Screen.height / 1080f);

            string title, sub;
            string buttonLabel = null;
            Action buttonAction = null;

            switch (_phase)
            {
                case ElevatorPhase.Gathering:
                    title = _readyCount + "/" + _totalCount + " players in the elevator";
                    sub = _localReady
                        ? "Waiting for everyone else. Step out of the elevator to cancel your vote."
                        : "Walk into the elevator to vote to descend.";
                    if (isHost && _localReady)
                    {
                        buttonLabel = "Start in " + ModConfig.ForcedCountdownSeconds + "s  [" + ForceKey + "]";
                        buttonAction = HostStartForcedCountdown;
                    }
                    break;

                case ElevatorPhase.LockIn:
                    title = "Everyone's in!  Descending in " + Mathf.CeilToInt(SecondsLeft()) + "...";
                    sub = "Step out of the elevator to cancel.";
                    if (isHost) { buttonLabel = "Cancel  [" + ForceKey + "]"; buttonAction = HostCancelCountdown; }
                    break;

                case ElevatorPhase.Forced:
                    title = "Descending in " + Mathf.CeilToInt(SecondsLeft()) + "s  (" + _readyCount + "/" + _totalCount + " in)";
                    sub = "Players who aren't in the elevator will be brought along.";
                    if (isHost) { buttonLabel = "Cancel  [" + ForceKey + "]"; buttonAction = HostCancelCountdown; }
                    break;

                default: // Departing
                    title = "Descending...";
                    sub = "";
                    break;
            }

            float width = 620f * scale;
            float titleH = 48f * scale;
            float subH = string.IsNullOrEmpty(sub) ? 0f : 56f * scale;
            float buttonH = buttonLabel != null ? 58f * scale : 0f;
            float pad = 14f * scale;
            float height = pad + titleH + subH + buttonH + pad;

            Rect box = new Rect((Screen.width - width) / 2f, 28f * scale, width, height);

            Color previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.72f);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = previous;

            float y = box.y + pad;
            GUI.Label(new Rect(box.x + pad, y, width - 2 * pad, titleH), title, _titleStyle);
            y += titleH;
            if (subH > 0f)
            {
                GUI.Label(new Rect(box.x + pad, y, width - 2 * pad, subH), sub, _subStyle);
                y += subH;
            }
            if (buttonLabel != null)
            {
                float bw = 300f * scale;
                if (GUI.Button(new Rect(box.x + (width - bw) / 2f, y + 4f * scale, bw, buttonH - 8f * scale), buttonLabel, _buttonStyle))
                    buttonAction();
            }
        }
    }
}
