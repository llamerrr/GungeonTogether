using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Knows which scenes are real, stable gameplay levels.
///
/// Why this exists: every floor change in Enter the Gungeon passes through a
/// scene literally named "LoadingDungeon" (GameManager.LoadNextLevelAsync_CR calls
/// SceneManager.LoadScene("LoadingDungeon") first). Treating that as a destination
/// was the cause of the black screens: GameManager.LoadCustomLevel sets
/// m_loadingLevel = true and calls ClearPerLevelData() BEFORE it checks that the
/// name matches anything in dungeonFloors/customFloors, so an unknown name leaves
/// the game "loading" forever (black screen, UI still drawn).
///
/// Rule: only ever sync to, or load, a scene this class says is a known level.
/// </summary>
public static class GungeonLevels
{
    public const string FoyerScene = "tt_foyer";

    private static readonly HashSet<string> _loggedUnknown = new HashSet<string>();
    private static bool _loggedLists;

    /// <summary>Loading screens / menus that every level change passes through.</summary>
    public static bool IsTransitionScene(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return true;
        string s = scene.ToLowerInvariant();
        return s.Contains("loading") || s == "mainmenu" || s == "main_menu" || s.Contains("splash") || s.Contains("boot");
    }

    /// <summary>
    /// A scene we can sync positions/levels in: not a transition scene and either on
    /// the game's own level lists or hosting a live Dungeon. This is deliberately
    /// tolerant (the strict list check is only needed to LOAD a level) so that an
    /// unexpected scene name can never silently switch all syncing off.
    /// </summary>
    public static bool IsGameplayScene(string scene)
    {
        if (IsTransitionScene(scene)) return false;
        if (IsKnownLevel(scene)) return true;

        GameManager gm = GameManager.Instance;
        bool hasDungeon = gm != null && gm.Dungeon != null;
        if (hasDungeon && _loggedUnknown.Add(scene))
            UnityEngine.Debug.LogWarning("[Levels] Scene '" + scene + "' is not in the game's level lists but has a live Dungeon; treating it as gameplay. " + DescribeLists());
        return hasDungeon;
    }

    private static string DescribeLists()
    {
        GameManager gm = GameManager.Instance;
        if (gm == null) return "";
        return "dungeonFloors=[" + Names(gm.dungeonFloors) + "] customFloors=[" + Names(gm.customFloors) + "]";
    }

    private static string Names(List<GameLevelDefinition> list)
    {
        if (list == null) return "";
        List<string> names = new List<string>();
        foreach (GameLevelDefinition d in list) if (d != null) names.Add(d.dungeonSceneName);
        return string.Join(", ", names.ToArray());
    }

    public static bool IsFoyerScene(string scene)
    {
        return !string.IsNullOrEmpty(scene) && scene.ToLowerInvariant().Contains("foyer");
    }

    /// <summary>True for the Breach or any floor the game itself lists as a level.</summary>
    public static bool IsKnownLevel(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return false;
        if (string.Equals(scene, FoyerScene, StringComparison.OrdinalIgnoreCase)) return true;

        GameManager gm = GameManager.Instance;
        if (gm == null) return false;

        if (!_loggedLists)
        {
            _loggedLists = true;
            UnityEngine.Debug.Log("[Levels] Game level lists: " + DescribeLists());
        }
        return ListHasScene(gm.dungeonFloors, scene) || ListHasScene(gm.customFloors, scene);
    }

    private static bool ListHasScene(List<GameLevelDefinition> list, string scene)
    {
        if (list == null) return false;
        for (int i = 0; i < list.Count; i++)
        {
            GameLevelDefinition def = list[i];
            if (def != null && string.Equals(def.dungeonSceneName, scene, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when the local game is sitting in a fully loaded, known level with a
    /// player in it: not on a loading screen, not on the title screen, not mid-load.
    /// </summary>
    public static bool IsStableGameplayScene()
    {
        GameManager gm = GameManager.Instance;
        if (gm == null || gm.IsLoadingLevel || gm.PrimaryPlayer == null) return false;
        return IsGameplayScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
    }

    /// <summary>
    /// Stable id for the current level (0 when not in a stable level). Sent with
    /// every position packet so peers only show/drive each other when they are
    /// really in the same level - positions from the Breach mean nothing on a floor.
    /// </summary>
    public static int CurrentLevelId()
    {
        return IsStableGameplayScene() ? LevelId(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name) : 0;
    }

    public static int LevelId(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return 0;
        unchecked
        {
            uint hash = 2166136261u;                       // FNV-1a over the lowercase name
            string s = scene.ToLowerInvariant();
            for (int i = 0; i < s.Length; i++) hash = (hash ^ s[i]) * 16777619u;
            int id = (int)hash;
            return id == 0 ? 1 : id;
        }
    }

    /// <summary>
    /// Moves the local game to a level, but ONLY if it is a known one.
    /// Returns false (and does nothing) for anything else, so we can never
    /// wedge the game in a permanent loading state.
    /// </summary>
    public static bool FollowTo(string scene)
    {
        GameManager gm = GameManager.Instance;
        if (gm == null) return false;

        if (!IsKnownLevel(scene))
        {
            UnityEngine.Debug.LogWarning("[Levels] Refusing to load unknown scene '" + scene + "'");
            return false;
        }

        if (IsFoyerScene(scene)) gm.ReturnToFoyer();
        else gm.LoadCustomLevel(scene);
        return true;
    }
}
