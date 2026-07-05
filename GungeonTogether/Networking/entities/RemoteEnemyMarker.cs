using UnityEngine;

namespace GungeonTogether.Networking.Sync
{
    /// <summary>
    /// Marks an enemy GameObject as remotely controlled (spawned from a host
    /// EnemySpawnPacket). Its presence exempts the enemy from client-side
    /// suppression in EnemyPatches, and it smoothly moves the enemy towards
    /// the latest host-authoritative position.
    /// </summary>
    public class RemoteEnemyMarker : MonoBehaviour
    {
        public int EnemyId;
        public Vector3 TargetPosition;
        public bool HasTarget;

        private const float LerpSpeed = 12f;

        private void Update()
        {
            if (!HasTarget) return;
            transform.position = Vector3.Lerp(transform.position, TargetPosition, Time.deltaTime * LerpSpeed);
        }
    }
}
