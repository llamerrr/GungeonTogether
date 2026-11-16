using System.Collections.Generic;
using UnityEngine;

public class NetworkEntityManager
{
    private static NetworkEntityManager _instance;
    public static NetworkEntityManager Instance
    {
        get
        {
            if (_instance == null) _instance = new NetworkEntityManager();
            return _instance;
        }
    }

    // IDs are monotonic for the whole session. They are NOT reset on scene change:
    // the host and client change scenes at slightly different times, and reusing
    // IDs would let a stale puppet from the old floor collide with a new enemy.
    private int _nextId = 1;
    private Dictionary<int, object> _entities = new Dictionary<int, object>();           // host side: id -> enemy object
    private Dictionary<int, GameObject> _remoteEntities = new Dictionary<int, GameObject>(); // client side: id -> remote object

    public int AssignId(object entity) { int id = _nextId++; _entities[id] = entity; return id; }

    public object GetEntity(int id)
    {
        object e;
        return _entities.TryGetValue(id, out e) ? e : null;
    }

    public void AddRemote(int id, GameObject go) { _remoteEntities[id] = go; }

    public GameObject GetRemote(int id)
    {
        GameObject go;
        return _remoteEntities.TryGetValue(id, out go) ? go : null;
    }

    public void RemoveRemote(int id)
    {
        GameObject go;
        if (_remoteEntities.TryGetValue(id, out go) && go != null) Object.Destroy(go);
        _remoteEntities.Remove(id);
    }

    /// <summary>Drops all tracked entities (call on scene change). Does not reset IDs.</summary>
    public void Clear()
    {
        foreach (var kv in _remoteEntities)
            if (kv.Value != null) Object.Destroy(kv.Value);
        _remoteEntities.Clear();
        _entities.Clear();
    }

    /// <summary>Full reset for the end of a session (disconnect / new host / new join).</summary>
    public void ResetSession()
    {
        Clear();
        _nextId = 1;
    }
}
