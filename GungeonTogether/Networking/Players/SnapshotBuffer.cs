using System.Collections.Generic;
using UnityEngine;

namespace GungeonTogether.Networking
{
    /// <summary>
    /// Snapshot interpolation for a remote player's position.
    ///
    /// The old approach lerped towards the latest packet, so with packets arriving
    /// a few times a second the character visibly hopped. Here we keep the last
    /// few snapshots and RENDER SLIGHTLY IN THE PAST (<see cref="InterpolationDelay"/>),
    /// interpolating between two real snapshots, which is smooth as long as
    /// packets arrive a bit faster than that delay. If we run out of snapshots we
    /// extrapolate briefly using the sender's velocity.
    /// </summary>
    public class SnapshotBuffer
    {
        private struct Snapshot
        {
            public float Time;
            public Vector2 Position;
            public Vector2 Velocity;
        }

        public const float InterpolationDelay = 0.10f;  // ~2 packets at 20 Hz
        public const float MaxExtrapolation = 0.25f;
        private const float TeleportDistance = 4f;      // bigger jump than this = teleport, don't glide
        private const int MaxSnapshots = 24;

        private readonly List<Snapshot> _snapshots = new List<Snapshot>(MaxSnapshots);

        public int Count { get { return _snapshots.Count; } }

        public void Clear() { _snapshots.Clear(); }

        public void Add(float receiveTime, Vector2 position, Vector2 velocity)
        {
            if (_snapshots.Count > 0)
            {
                Snapshot last = _snapshots[_snapshots.Count - 1];
                if ((position - last.Position).magnitude > TeleportDistance)
                    _snapshots.Clear(); // level change / warp: snap, don't slide across the map
            }

            _snapshots.Add(new Snapshot { Time = receiveTime, Position = position, Velocity = velocity });
            if (_snapshots.Count > MaxSnapshots) _snapshots.RemoveAt(0);
        }

        /// <summary>Where the player should be drawn at local time <paramref name="now"/>.</summary>
        public bool TryEvaluate(float now, out Vector2 position)
        {
            position = Vector2.zero;
            if (_snapshots.Count == 0) return false;

            float t = now - InterpolationDelay;

            Snapshot first = _snapshots[0];
            if (_snapshots.Count == 1 || t <= first.Time)
            {
                position = first.Position;
                return true;
            }

            Snapshot last = _snapshots[_snapshots.Count - 1];
            if (t >= last.Time)
            {
                float ahead = Mathf.Min(t - last.Time, MaxExtrapolation);
                position = last.Position + last.Velocity * ahead;
                return true;
            }

            for (int i = _snapshots.Count - 1; i > 0; i--)
            {
                Snapshot a = _snapshots[i - 1];
                Snapshot b = _snapshots[i];
                if (a.Time <= t)
                {
                    float span = b.Time - a.Time;
                    float u = span > 0.0001f ? Mathf.Clamp01((t - a.Time) / span) : 1f;
                    position = Vector2.Lerp(a.Position, b.Position, u);
                    return true;
                }
            }

            position = first.Position;
            return true;
        }
    }
}
