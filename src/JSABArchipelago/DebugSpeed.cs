using System;
using System.Collections.Generic;
using UnityEngine;

namespace JSABArchipelago;

/// <summary>
/// Testing only: with Debug.Invincible on, the hero collects each level's last triangle on its own (it flees the
/// hero in some levels), and levels play Debug.Speed times faster. A level follows its music (attacks
/// spawn at points in the song), so raising the music's pitch speeds the whole level up. Time.timeScale and the game's
/// own GameSpeed don't: the music keeps its pace and the level with it. The map and menus are left alone.
/// </summary>
internal static class DebugSpeed
{
    private static float _sinceCheck;

    /// <summary>Per music source: the pitch the game set (before the speed-up) and the pitch the mod set.</summary>
    private static readonly Dictionary<IntPtr, (float Game, float Mine)> Pitches = new();

    public static float Speed =>
        Plugin.Instance.DebugInvincible.Value ? Math.Clamp(Plugin.Instance.DebugSpeed.Value, 1f, 10f) : 1f;

    private static LogicEndLevel? _endLevel;
    private static float _collectAt;

    /// <summary>
    /// A story level is over and its last triangle, the way out, has appeared. While invincible, the hero collects it a
    /// moment later. Not for the Playlist: its levels end on their own, and collecting there sends the game to the map.
    /// </summary>
    /// <summary>Whether the last triangle is collected on its own (debug command <c>autocollect on|off</c>).</summary>
    public static bool AutoCollect = true;

    public static void OnLastTriangle(LogicEndLevel endLevel)
    {
        if (!Plugin.Instance.DebugInvincible.Value || !AutoCollect) return;
        _endLevel = endLevel;
        _collectAt = Time.unscaledTime + 1.5f;
    }

    private static void CollectLastTriangle()
    {
        var endLevel = _endLevel!;
        _endLevel = null;
        var hero = endLevel._hero ?? GameScene.instance?.getRandomHero()?.TryCast<Hero>();
        if (hero == null) return;
        Plugin.Logger.LogInfo("[debug] collecting the last triangle");
        endLevel.onCollectTriangle1(hero);
    }

    public static void Update(float deltaTime)
    {
        if (_endLevel != null && Time.unscaledTime >= _collectAt)
        {
            try { CollectLastTriangle(); }
            catch (Exception e) { Plugin.Logger.LogError("[debug] could not collect the last triangle: " + e); }
        }

        _sinceCheck += deltaTime;
        if (_sinceCheck < 0.25f) return;
        _sinceCheck = 0f;
        var speed = Speed;
        if (speed == 1f && Pitches.Count == 0) return;
        var inLevel = GameScene.instance?.TryCast<GameplayScene>() != null;

        var seen = new HashSet<IntPtr>();
        foreach (var obj in UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<AudioSource>()))
        {
            var source = obj.TryCast<AudioSource>();
            // Music only: sound effects are short.
            if (source == null || !source.isPlaying || source.clip == null || source.clip.length < 20f) continue;
            seen.Add(source.Pointer);
            var gamePitch = Pitches.TryGetValue(source.Pointer, out var known) && Mathf.Approximately(source.pitch, known.Mine)
                ? known.Game
                : source.pitch; // new, or the game changed it since
            var pitch = inLevel ? gamePitch * speed : gamePitch;
            if (!Mathf.Approximately(source.pitch, pitch)) source.pitch = pitch;
            Pitches[source.Pointer] = (gamePitch, pitch);
        }
        foreach (var gone in new List<IntPtr>(Pitches.Keys))
            if (!seen.Contains(gone)) Pitches.Remove(gone);
    }
}
