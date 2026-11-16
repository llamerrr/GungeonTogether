using BepInEx;
using UnityEngine;
using GungeonTogether.Networking;
using GungeonTogether.Systems.Logging;
using GungeonTogether.UI;
using GungeonTogether.Networking.Sync;

namespace GungeonTogether.Core
{
    [BepInPlugin("com.llamerrr.gungeontogether", "Gungeon Together", "1.0.0")]
    [BepInDependency("etgmodding.etg.mtgapi")]
    public class GungeonTogetherMod : BaseUnityPlugin
    {
        public static GungeonTogetherMod Instance { get; private set; }

        private void Awake()
        {
            Instance = this;
            
            try
            {
                // Initialise Logging
                GungeonTogether.Systems.Logging.Logger.Initialise(base.Logger);
                Logger.LogInfo("Gungeon Together starting...");

                ModConfig.Init(Config);
                Watchdog.Start();

                // Initialise Networking
                NetworkManager.Instance.Initialise();

                // Initialise UI
                UIManager.Initialise();
                
                //initialise room sync
                RoomSyncManager.Instance.gameObject.SetActive(true);
                WorldSyncManager.Instance.gameObject.SetActive(true);
                PlayerSyncManager.Instance.gameObject.SetActive(true);
                LoadingSyncManager.Instance.gameObject.SetActive(true);           

                LevelSyncManager.Instance.gameObject.SetActive(true);
                EnemySyncManager.Instance.gameObject.SetActive(true);
                CoopBridge.Instance.gameObject.SetActive(true);
                EnemyBulletSync.Instance.gameObject.SetActive(true);
                LevelCheckManager.Instance.gameObject.SetActive(true);
                ElevatorVoteManager.Instance.gameObject.SetActive(true);
                ProfileSyncManager.Instance.gameObject.SetActive(true);
                ScreenHealthMonitor.Instance.gameObject.SetActive(true);

                // Apply Harmony patches (host-authoritative enemy loading)
                var harmony = new HarmonyLib.Harmony("com.llamerrr.gungeontogether");
                EnemyPatches.Apply(harmony);
                CoopPatches.Apply(harmony);
                ElevatorPatches.Apply(harmony);
                ProfilePatches.Apply(harmony);

                Logger.LogInfo("Gungeon Together ready.");
            }
            catch (System.Exception ex)
            {
                Logger.LogError($"Exception during initialization: {ex.GetType().Name}: {ex.Message}");
                Logger.LogError($"Stack trace: {ex.StackTrace}");
                throw;
            }
        }

        private void Update()
        {
            try
            {
                using (Watchdog.Enter("NetworkManager.Update"))
                {
                    NetworkManager.Instance.Update();
                }
                UIManager.Update();
            }
            catch (System.Exception ex)
            {
                Logger.LogError($"Error in Update: {ex.Message}");
            }
        }
    }
}
