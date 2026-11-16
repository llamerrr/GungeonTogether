using System;
using UnityEngine;
using GungeonTogether.Core;
using GungeonTogether.Networking.Packets;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Makes the remote client a REAL player on the host.
    ///
    /// Until now the host showed the client as a bare sprite (RemotePlayerAvatar):
    /// no collider, no health, invisible to enemy AI. Instead we use the game's
    /// own two-player co-op machinery:
    ///
    ///  * While a client is connected, the host forces GameManager.CurrentGameType
    ///    to COOP_2_PLAYER just before each floor loads (see CoopPatches). The game
    ///    then spawns its normal co-op partner (GameManager.SecondaryPlayer), the
    ///    two-player HUD, and enemy AI targets both players.
    ///  * This class takes control of that partner: its local input is switched
    ///    off and its position follows the client's network position, so it is a
    ///    puppet with a real collider/health that enemies and bullets can hit.
    ///  * Damage the partner takes on the host is forwarded to the client
    ///    (PlayerDamagePacket); the client's own reported health flows back and
    ///    keeps the partner's health in line (heals, pickups).
    ///
    /// Scope / limits (see README of the change): co-op starts at the next floor
    /// load after a client connects, only one client is supported, and the
    /// partner does not yet animate or fire visibly on the host.
    /// </summary>
    public class CoopBridge : MonoBehaviour
    {
        private static CoopBridge _instance;
        public static CoopBridge Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("CoopBridge");
                    _instance = go.AddComponent<CoopBridge>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private const string InputOverrideKey = "GungeonTogether.RemotePartner";
        private const float DamageGraceSeconds = 1.5f;  // don't overwrite health right after a hit
        private const float ReconcileInterval = 0.5f;
        private const float MaxStateAgeSeconds = 2f;
        private const float MaxIncomingDamage = 20f;    // sanity cap on a single PlayerDamagePacket

        /// <summary>
        /// Prefab the Harmony postfix on CoopPlayerPrefabForNewGame substitutes for the
        /// default cultist (the client's own character), or null for the default.
        /// </summary>
        public static GameObject PartnerPrefabOverride;

        private float _nextStatus;
        private int _statusCount;

        private bool _forcedCoop;                // true if WE switched the game to co-op
        private PlayerController _partner;       // the partner currently being driven
        private float _lastHealth;
        private float _lastArmor;
        private float _lastDamageTime = -100f;
        private float _nextReconcile;
        private bool _lastSameLevel;

        /// <summary>True while a real PlayerController stands in for the remote player.</summary>
        public bool PartnerActive { get { return _partner != null; } }

        private static bool HostHasClients()
        {
            var net = NetworkManager.Instance;
            return ModConfig.HostPartner && net != null && net.IsHost && net.Host != null && net.Host.ConnectedClientCount > 0;
        }

        // ------------------------------------------------------------------
        // Called from the Harmony prefix on Dungeon.GeneratePlayerIfNecessary
        // ------------------------------------------------------------------

        public void PrepareGameTypeForPlayerGeneration()
        {
            var gm = GameManager.Instance;
            if (gm == null) return;

            if (HostHasClients() && !gm.InTutorial)
            {
                ChooseClientCharacterForPartner();

                if (gm.CurrentGameType != GameManager.GameType.COOP_2_PLAYER)
                {
                    gm.CurrentGameType = GameManager.GameType.COOP_2_PLAYER;
                    _forcedCoop = true;
                    Debug.Log("[Coop] Client connected: switching this floor to 2-player co-op");
                }
            }
            else if (_forcedCoop && gm.CurrentGameType == GameManager.GameType.COOP_2_PLAYER)
            {
                PartnerPrefabOverride = null;
                gm.CurrentGameType = GameManager.GameType.SINGLE_PLAYER;
                _forcedCoop = false;
                Debug.Log("[Coop] No clients: back to single player");
            }
        }

        /// <summary>
        /// The game spawns the partner from GameManager.CoopPlayerPrefabForNewGame
        /// (falling back to "PlayerCoopCultist" when it is null). Point it at the
        /// character the client is actually playing so the partner looks right.
        /// </summary>
        private static void ChooseClientCharacterForPartner()
        {
            RemotePlayerInfo info;
            if (!PlayerManager.Instance.TryGetPrimaryRemote(out info)) return;
            if (string.IsNullOrEmpty(info.CharacterPrefab)) return;

            GameObject prefab = null;
            try { prefab = ResourceCache.Acquire(info.CharacterPrefab) as GameObject; }
            catch (Exception e) { Debug.LogWarning("[Coop] Could not load '" + info.CharacterPrefab + "': " + e.Message); }

            if (prefab == null || prefab.GetComponent<PlayerController>() == null)
            {
                Debug.LogWarning("[Coop] Client character '" + info.CharacterPrefab + "' not available here; using the default partner");
                return;
            }

            PartnerPrefabOverride = prefab;
            Debug.Log("[Coop] Partner will be the client's character: " + info.CharacterPrefab);
        }

        // ------------------------------------------------------------------
        // Per-frame control of the partner (host only)
        // ------------------------------------------------------------------

        private void Update()
        {
            using (Watchdog.Enter("CoopBridge.Update"))
            {
                UpdateBridge();
            }
        }

        private void UpdateBridge()
        {
            var gm = GameManager.Instance;
            if (gm == null) return;

            if (!HostHasClients())
            {
                if (_forcedCoop) TearDownPartner(gm);
                PartnerPrefabOverride = null;
                PlayerManager.Instance.SuppressAvatars = false;
                return;
            }

            PlayerController partner = null;
            if (gm.CurrentGameType == GameManager.GameType.COOP_2_PLAYER)
                partner = gm.SecondaryPlayer;

            if (partner == null)
            {
                _partner = null;
                PlayerManager.Instance.SuppressAvatars = false; // fall back to the sprite stand-in
                return;
            }

            if (partner != _partner) AdoptPartner(partner);

            PlayerManager.Instance.SuppressAvatars = true;

            // Something else (a cutscene ending, etc.) may clear input overrides.
            if (ModConfig.PartnerInputOverride && partner.AcceptingAnyInput) partner.SetInputOverride(InputOverrideKey);

            DrivePartner(partner);
            WatchPartnerHealth(partner);
            ReconcileHealthFromClient(partner);
            LogStatus(gm, partner);
        }

        /// <summary>A few periodic lines while the partner is active, to see what the host sees.</summary>
        private void LogStatus(GameManager gm, PlayerController partner)
        {
            if (!ModConfig.Diagnostics || _statusCount >= 24) return;
            if (Time.realtimeSinceStartup < _nextStatus) return;
            _nextStatus = Time.realtimeSinceStartup + 5f;
            _statusCount++;

            RemotePlayerInfo info;
            bool heard = PlayerManager.Instance.TryGetPrimaryRemote(out info);
            Camera cam = Camera.main;
            Vector2 host = gm.PrimaryPlayer != null ? (Vector2)gm.PrimaryPlayer.transform.position : Vector2.zero;

            Debug.Log("[Coop] status#" + _statusCount
                + " scene=" + ETGReflectionHelper.GetCurrentSceneName()
                + " loading=" + gm.IsLoadingLevel
                + " host=" + host
                + " partner=" + (Vector2)partner.transform.position
                + " camera=" + (cam != null ? (Vector2)cam.transform.position : Vector2.zero)
                + " partnerAcceptsInput=" + partner.AcceptingAnyInput
                + " clientHeard=" + heard
                + " clientSameLevel=" + (heard && PlayerManager.IsInSameLevel(info)));
        }

        private void AdoptPartner(PlayerController partner)
        {
            _partner = partner;
            _statusCount = 0;
            _nextStatus = 0f;
            if (ModConfig.PartnerInputOverride) partner.SetInputOverride(InputOverrideKey);

            var hh = partner.healthHaver;
            _lastHealth = hh != null ? hh.GetCurrentHealth() : 0f;
            _lastArmor = hh != null ? hh.Armor : 0f;

            // The sprite stand-in is redundant now.
            PlayerManager.Instance.DestroyAvatars();
            Debug.Log("[Coop] Adopted game co-op partner as the remote player: " + partner.gameObject.name);
        }

        private void DrivePartner(PlayerController partner)
        {
            RemotePlayerInfo info;
            bool sameLevel = PlayerManager.Instance.TryGetPrimaryRemote(out info) && PlayerManager.IsInSameLevel(info);

            // Until the client is actually standing in THIS level, leave the partner
            // where the game spawned it and make it untouchable. Previously it was
            // warped to the client's coordinates from the Breach, which on a floor
            // is somewhere off-map - and the co-op camera frames both players,
            // which is what produced the black screen on the host.
            var hh = partner.healthHaver;
            if (hh != null && hh.PreventAllDamage == sameLevel) hh.PreventAllDamage = !sameLevel;

            if (sameLevel != _lastSameLevel)
            {
                _lastSameLevel = sameLevel;
                Vector2 host = GameManager.Instance.PrimaryPlayer != null
                    ? (Vector2)GameManager.Instance.PrimaryPlayer.transform.position : Vector2.zero;
                Debug.Log("[Coop] client in same level as host: " + sameLevel
                    + " | scene=" + ETGReflectionHelper.GetCurrentSceneName()
                    + " | host=" + host + " | partner=" + (Vector2)partner.transform.position);
            }

            if (!sameLevel) return;

            Vector2 target;
            if (!info.Motion.TryEvaluate(Time.time, out target)) return;

            Vector2 current = partner.transform.position;
            if ((target - current).sqrMagnitude < 0.000025f) return;

            // The game's own warp: moves the transform and reinitialises the
            // SpeculativeRigidbody so collisions/triggers follow along. The target is
            // already smoothed (snapshot interpolation), so no extra easing here.
            partner.WarpToPoint(target, false, false);
        }

        // ------------------------------------------------------------------
        // Health: host -> client damage, client -> host reconciliation
        // ------------------------------------------------------------------

        private void WatchPartnerHealth(PlayerController partner)
        {
            var hh = partner.healthHaver;
            if (hh == null) return;

            float health = hh.GetCurrentHealth();
            float armor = hh.Armor;

            float lost = (_lastHealth + _lastArmor) - (health + armor);
            if (lost > 0.001f)
            {
                _lastDamageTime = Time.time;
                var net = NetworkManager.Instance;
                if (net.Host != null)
                    net.Host.Broadcast(new PlayerDamagePacket { Damage = lost }, 0, true);
            }

            _lastHealth = health;
            _lastArmor = armor;
        }

        private void ReconcileHealthFromClient(PlayerController partner)
        {
            if (Time.time < _nextReconcile) return;
            _nextReconcile = Time.time + ReconcileInterval;

            // Right after the partner was hit, the client's report is stale.
            if (Time.time - _lastDamageTime < DamageGraceSeconds) return;

            RemotePlayerInfo info;
            if (!PlayerManager.Instance.TryGetPrimaryRemote(out info) || !PlayerManager.IsInSameLevel(info)) return;

            PlayerStatePacket state;
            float age;
            if (!PlayerSyncManager.Instance.TryGetRemoteState(info.Id, out state, out age)) return;
            if (age > MaxStateAgeSeconds) return;

            // Never let a (possibly not-yet-initialised) report kill the partner.
            if (state.MaxHealth <= 0f || state.Health <= 0f) return;

            var hh = partner.healthHaver;
            if (hh == null) return;

            if (Mathf.Abs(hh.GetMaxHealth() - state.MaxHealth) > 0.01f)
                hh.SetHealthMaximum(state.MaxHealth, null, false);
            if (Mathf.Abs(hh.GetCurrentHealth() - state.Health) > 0.01f)
                hh.ForceSetCurrentHealth(state.Health);
            if (Mathf.Abs(hh.Armor - state.Armor) > 0.01f)
                hh.Armor = state.Armor;

            // What we just wrote is not "damage taken".
            _lastHealth = hh.GetCurrentHealth();
            _lastArmor = hh.Armor;
        }

        /// <summary>Client side: apply damage the host reports for our player.</summary>
        public static void ApplyDamageFromHost(PlayerDamagePacket packet)
        {
            if (packet == null || packet.Damage <= 0f || packet.Damage > MaxIncomingDamage) return;

            var gm = GameManager.Instance;
            PlayerController player = gm != null ? gm.PrimaryPlayer : null;
            if (player == null || player.healthHaver == null) return;

            // Real damage through the game's own path: hit flash, armor handling,
            // death flow. The host already decided the hit landed.
            player.healthHaver.ApplyDamage(
                packet.Damage, Vector2.zero, "Coop Partner",
                CoreDamageTypes.None, DamageCategory.Unstoppable, true, null, true);
        }

        // ------------------------------------------------------------------
        // Leaving co-op
        // ------------------------------------------------------------------

        /// <summary>Called when a session ends so a stale partner/game type never lingers.</summary>
        public void ResetState()
        {
            var gm = GameManager.Instance;
            if (gm != null && _forcedCoop) TearDownPartner(gm);
            _partner = null;
            _lastDamageTime = -100f;
            PartnerPrefabOverride = null;
            PlayerManager.Instance.SuppressAvatars = false;
        }

        /// <summary>
        /// Mirrors what the game does when co-op is switched off
        /// (ChangeCoopMode: input off, destroy partner, back to single player).
        /// </summary>
        private void TearDownPartner(GameManager gm)
        {
            try
            {
                if (gm.SecondaryPlayer != null)
                {
                    if (gm.SecondaryPlayer.healthHaver != null) gm.SecondaryPlayer.healthHaver.PreventAllDamage = false;
                    gm.SecondaryPlayer.SetInputOverride("getting deleted");
                    gm.ClearSecondaryPlayer(); // destroys it and clears the cached player array
                }

                if (gm.CurrentGameType == GameManager.GameType.COOP_2_PLAYER)
                    gm.CurrentGameType = GameManager.GameType.SINGLE_PLAYER;

                if (gm.PrimaryPlayer != null)
                    gm.PrimaryPlayer.ReinitializeMovementRestrictors();

                BraveInput.ReassignAllControllers(gm.LastUsedInputDeviceForConversation);

                var foyer = Foyer.Instance;
                if (foyer != null && foyer.OnCoopModeChanged != null) foyer.OnCoopModeChanged();

                Debug.Log("[Coop] Partner removed, single player restored");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Coop] Teardown hit an error: " + e.Message);
            }
            finally
            {
                _partner = null;
                _forcedCoop = false;
            }
        }
    }
}
