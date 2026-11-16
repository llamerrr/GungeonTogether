using UnityEngine;

namespace GungeonTogether.Networking
{
    /// <summary>
    /// Sprite stand-in for a remote player.
    ///
    /// Shows the REMOTE player's own character (built from that character's prefab
    /// sprite collection + animation library, looked up by the prefab name they sent)
    /// and plays their current animation clip. Previously every avatar copied the
    /// LOCAL player's sprite, so everyone looked like you.
    ///
    /// Position comes from the shared SnapshotBuffer in PlayerManager, so it moves
    /// smoothly between packets.
    /// </summary>
    public class RemotePlayerAvatar : MonoBehaviour
    {
        private ulong _id;
        private tk2dSprite _sprite;
        private tk2dSpriteAnimator _animator;
        private GameObject _spriteObject;

        private string _builtForPrefab;      // prefab name the current visuals were built from
        private bool _builtFromLocalFallback;
        private float _nextBuildAttempt;
        private string _currentClip = "";
        private string _failedPrefab;        // don't keep retrying a prefab that isn't installed here

        public static RemotePlayerAvatar Create(ulong steamId)
        {
            GameObject go = new GameObject("RemotePlayer_" + steamId);
            RemotePlayerAvatar avatar = go.AddComponent<RemotePlayerAvatar>();
            avatar._id = steamId;
            return avatar;
        }

        private void Update()
        {
            RemotePlayerInfo info;
            if (!PlayerManager.Instance.TryGetInfo(_id, out info)) return;

            Vector2 p;
            if (info.Motion.TryEvaluate(Time.time, out p))
                transform.position = new Vector3(p.x, p.y, 0f);

            EnsureVisuals(info.CharacterPrefab);

            if (_sprite != null)
            {
                _sprite.FlipX = info.FlipX;
                PlayClip(info.AnimationClip);
            }
        }

        // ------------------------------------------------------------------

        private void EnsureVisuals(string prefabName)
        {
            // Already built for this character from the real prefab.
            if (_sprite != null && !_builtFromLocalFallback && _builtForPrefab == prefabName) return;
            // Built from the fallback and still waiting for a character name: nothing to do yet.
            if (_sprite != null && _builtFromLocalFallback && string.IsNullOrEmpty(prefabName)) return;

            if (Time.realtimeSinceStartup < _nextBuildAttempt) return;
            _nextBuildAttempt = Time.realtimeSinceStartup + 1f;

            if (prefabName != _failedPrefab)
            {
                if (BuildFromPrefab(prefabName)) return;
                if (!string.IsNullOrEmpty(prefabName)) _failedPrefab = prefabName;
            }

            // Unknown / not-installed character (or no name yet): fall back to our own
            // look rather than showing nothing.
            if (_sprite == null) BuildFromLocalPlayer();
        }

        private bool BuildFromPrefab(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return false;

            GameObject prefab = null;
            try { prefab = ResourceCache.Acquire(prefabName) as GameObject; }
            catch (System.Exception e) { Debug.LogWarning("[RemotePlayer] Could not load prefab '" + prefabName + "': " + e.Message); }
            if (prefab == null) return false;

            tk2dSprite source = prefab.GetComponentInChildren<tk2dSprite>();
            if (source == null || source.Collection == null) return false;
            tk2dSpriteAnimator sourceAnimator = prefab.GetComponentInChildren<tk2dSpriteAnimator>();

            DestroyVisuals();
            CreateSpriteObject(source.Collection, source.spriteId, source.transform.localPosition,
                source.transform.localScale, source.HeightOffGround, source.SortingOrder, source.scale);

            if (sourceAnimator != null && sourceAnimator.Library != null)
            {
                _animator = _spriteObject.AddComponent<tk2dSpriteAnimator>();
                _animator.Library = sourceAnimator.Library;
            }

            _builtForPrefab = prefabName;
            _builtFromLocalFallback = false;
            _currentClip = "";
            Debug.Log("[RemotePlayer] Built avatar for " + _id + " from prefab '" + prefabName + "'");
            return true;
        }

        private void BuildFromLocalPlayer()
        {
            GameManager gm = GameManager.Instance;
            PlayerController local = gm != null ? gm.PrimaryPlayer : null;
            tk2dBaseSprite source = local != null ? local.sprite : null;
            if (source == null) return; // try again later (retry timer)

            DestroyVisuals();
            CreateSpriteObject(source.Collection, source.spriteId, source.transform.localPosition,
                source.transform.localScale, source.HeightOffGround, source.SortingOrder, source.scale);

            _builtForPrefab = "";
            _builtFromLocalFallback = true;
            Debug.LogWarning("[RemotePlayer] Using local player's look as a stand-in for " + _id);
        }

        private void CreateSpriteObject(tk2dSpriteCollectionData collection, int spriteId, Vector3 localPos,
            Vector3 localScale, float heightOffGround, int sortingOrder, Vector3 spriteScale)
        {
            _spriteObject = new GameObject("Sprite");
            _spriteObject.transform.parent = transform;
            _spriteObject.transform.localPosition = localPos;
            _spriteObject.transform.localScale = localScale;

            _sprite = _spriteObject.AddComponent<tk2dSprite>();
            _sprite.SetSprite(collection, spriteId);
            _sprite.HeightOffGround = heightOffGround;
            _sprite.SortingOrder = sortingOrder;
            _sprite.scale = spriteScale;
        }

        private void DestroyVisuals()
        {
            if (_spriteObject != null) Destroy(_spriteObject);
            _spriteObject = null;
            _sprite = null;
            _animator = null;
        }

        private void PlayClip(string clip)
        {
            if (_animator == null || _animator.Library == null) return;
            if (string.IsNullOrEmpty(clip) || clip == _currentClip) return;

            if (_animator.Library.GetClipByName(clip) == null) return; // different library / mod char
            _animator.Play(clip);
            _currentClip = clip;
        }
    }
}
