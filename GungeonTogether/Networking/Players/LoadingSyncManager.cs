using UnityEngine;
using GungeonTogether.Networking;
using GungeonTogether.Networking.Packets;
using System.Reflection;

namespace GungeonTogether.Networking.Sync
{
    public class LoadingSyncManager : MonoBehaviour
    {
        private static LoadingSyncManager _instance;
        public static LoadingSyncManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("LoadingSyncManager");
                    _instance = go.AddComponent<LoadingSyncManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        private bool _wasLoading = false;
        private bool _isLoading = false;

        private void Update()
        {
            if (!NetworkManager.Instance.IsHost) return;

            // GameManager.IsLoadingLevel is the game's real flag. (This used to look for
            // a property called "IsLoading", which doesn't exist, and fell back to
            // SceneManager.GetActiveScene().isLoaded - true whenever ANY scene is loaded -
            // so the host reported "loading" permanently.)
            _isLoading = ETGReflectionHelper.IsLoadingLevel();

            if (_isLoading != _wasLoading)
            {
                _wasLoading = _isLoading;
                var packet = new LoadingStatePacket { IsLoading = _isLoading };
                NetworkManager.Instance.Host.Broadcast(packet, reliable: true);
                Debug.Log($"[LoadingSync] Host loading state changed: {_isLoading}");
            }
        }

        // Client apply (handled in NetworkManager)
        public void ApplyLoadingState(bool isLoading)
        {
            // If client is loading, we could show a message; but for now, we just wait.
            // We'll also delay position sync until loading finishes.
            _isClientLoading = isLoading;
        }

        private bool _isClientLoading = false;
        public bool IsClientLoading => _isClientLoading;
    }
}