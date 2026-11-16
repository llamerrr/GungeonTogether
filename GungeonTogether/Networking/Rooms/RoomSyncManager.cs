using UnityEngine;
using GungeonTogether.Networking;
using GungeonTogether.Networking.Packets;
using Dungeonator;

/// <summary>
/// Host-side room change notifier.
///
/// Enemy spawn/state replication is owned entirely by EnemySyncManager. This
/// class used to ALSO broadcast EnemySpawn/EnemyState (with its own IDs and a
/// GameObject name instead of an enemy GUID), which duplicated every enemy on
/// the client and spammed unresolvable prefab names. That code has been removed.
/// </summary>
public class RoomSyncManager : MonoBehaviour
{
    private static RoomSyncManager _instance;
    public static RoomSyncManager Instance
    {
        get
        {
            if (_instance == null) _instance = new GameObject("RoomSyncManager").AddComponent<RoomSyncManager>();
            return _instance;
        }
    }

    private string _currentRoomName = "";

    private void Awake() { DontDestroyOnLoad(gameObject); }

    private void Start()
    {
        ETGReflectionHelper.Initialise();
    }

    private void Update()
    {
        var net = NetworkManager.Instance;
        if (!net.IsHost || net.Host == null)
        {
            _currentRoomName = "";
            return;
        }

        var room = ETGReflectionHelper.GetCurrentRoomHandler();
        if (room == null) return;

        var roomHandler = room as RoomHandler;
        if (roomHandler == null) return;

        string roomName = roomHandler.GetRoomName();
        if (roomName == _currentRoomName) return;

        _currentRoomName = roomName;
        net.Host.Broadcast(new RoomChangePacket { RoomName = roomName });
    }
}
