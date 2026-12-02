using System;
using HarmonyLib;

namespace JSABArchipelago;

/// <summary>
/// Hooks into the game. Applied a moment after the game starts (see <see cref="ArchipelagoBehaviour"/>): resolving
/// these classes runs their native static constructors, and some of those crash if that happens during plugin load.
/// </summary>
[HarmonyPatch]
internal static class Patches
{
    private static void Guard(Action action, string where)
    {
        try { action(); }
        catch (Exception e) { Plugin.Logger.LogError($"{where}: {e}"); }
    }

    // ---- save isolation: while a slot is loaded, the game's own save is never touched ----------------------------

    [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.Save)), HarmonyPrefix]
    private static bool SaveGame()
    {
        if (!ArchipelagoController.SaveRedirected) return true;
        ArchipelagoController.WriteSave();
        return false;
    }

    [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.Delete)), HarmonyPrefix]
    private static bool DeleteSave() => !ArchipelagoController.SaveRedirected;

    [HarmonyPatch(typeof(SaveGameManager), nameof(SaveGameManager.Load)), HarmonyPrefix]
    private static bool LoadSave(Callback LoadCompleteCallback)
    {
        if (!ArchipelagoController.SaveRedirected) return true;
        // The slot's progress is already in memory; loading the normal save would overwrite it.
        Plugin.Logger.LogInfo("Skipped a reload of the normal save while a slot is loaded");
        LoadCompleteCallback?.call();
        return false;
    }

    // ---- title screen waits until the player connects or chooses to play offline ------------------------------------

    [HarmonyPatch(typeof(UI_MainMenu_Intro), nameof(UI_MainMenu_Intro.checkForInputNext)), HarmonyPrefix]
    private static bool TitleInput()
    {
        ArchipelagoController.OnTitleScreen();
        return ArchipelagoController.TitleMayContinue;
    }

    // ---- menu music: loading a slot on the title screen must not start a second track -------------------------------

    [HarmonyPatch(typeof(UI_MainMenuBase), nameof(UI_MainMenuBase.getMusicToPlay)), HarmonyPostfix]
    private static void MenuMusic(ref ModelStoryCheckpoint __result)
    {
        try
        {
            var keep = ArchipelagoController.MenuMusic(__result);
            if (keep != null) __result = keep;
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError("MenuMusic: " + e);
        }
    }

    [HarmonyPatch(typeof(LogicMap_Music), nameof(LogicMap_Music.destroy)), HarmonyPrefix]
    private static void MusicDestroyed(LogicMap_Music __instance) =>
        Guard(() => ArchipelagoController.OnMusicDestroyed(GameBridge.IdOf(__instance.modelSong)), "MusicDestroyed");

    // ---- checks -----------------------------------------------------------------------------------------------------

    // Every story level is cleared through MetaGameResult.triggerComplete: from LogicEndLevel.onCompleteLastCheckpoint
    // (the last triangle collected) for most, but New Game ends with its cannon (LogicBossNewGamePipe.HandleCannonAnimEnd),
    // Annihilate with its own fade (BossFinal2.onEndFade, which then opens the fake game over) and Till It's Over with
    // LogicItllItsOverEndLevel.onFadeOut. MetaSongProgress.complete is not hooked: jumping to a chapter from the chapter
    // select calls it for every earlier level, which would count levels that weren't played.

    // Before the game records a story clear: after a shuffled song, it has to record it for the map spot the player
    // entered, and take them back there. __state carries the song that was actually played to the postfix.
    [HarmonyPatch(typeof(MetaGameResult), nameof(MetaGameResult.triggerComplete)), HarmonyPrefix]
    private static void StoryLevelCompleting(MetaGameResult __instance, out string? __state)
    {
        __state = null;
        try
        {
            __state = ArchipelagoController.BeforeStoryLevelComplete(__instance, GameBridge.CurrentLevelLogic());
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError("StoryLevelCompleting: " + e);
        }
    }

    [HarmonyPatch(typeof(MetaGameResult), nameof(MetaGameResult.triggerComplete)), HarmonyPostfix]
    private static void StoryLevelCompleted(string? __state) =>
        Guard(() => ArchipelagoController.OnLevelEnd(nameof(MetaGameResult.triggerComplete), __state),
            "StoryLevelCompleted");

    // The usual end of a story level: point a shuffled level at its spot already here, before anything in the level's end
    // reads the song (the triggerComplete hook above then finds it done).
    [HarmonyPatch(typeof(LogicEndLevel), nameof(LogicEndLevel.onCompleteLastCheckpoint)), HarmonyPrefix]
    private static void LevelEnding(LogicEndLevel __instance)
    {
        try
        {
            var level = __instance.actorNormalLevel;
            if (level != null) ArchipelagoController.BeforeStoryLevelComplete(level.metaGameResult, level);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError("LevelEnding: " + e);
        }
    }

    [HarmonyPatch(typeof(LogicEndLevel), nameof(LogicEndLevel.onCompleteLastCheckpoint)), HarmonyPostfix]
    private static void LevelEnd(LogicEndLevel __instance) =>
        Guard(() => DebugSpeed.OnLastTriangle(__instance), "LevelEnd (debug)");

    // Annihilate's end opens a fake game over (UI_GameOver_FakeTillItsOver): the player mashes a button to get back up,
    // and that starts Till It's Over directly (TillItsOverScene.startLevel), not from the map. Story > continue after
    // Annihilate also comes back to this screen. Getting back up is entering Till It's Over, so it waits for that spot.
    [HarmonyPatch(typeof(UI_GameOver_FakeTillItsOver), nameof(UI_GameOver_FakeTillItsOver.startNotOverAnim)), HarmonyPrefix]
    private static bool GetBackUp()
    {
        try
        {
            Plugin.Logger.LogInfo("Story node action: getting back up after Annihilate");
            return ArchipelagoController.MayEnterFinale();
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError("GetBackUp: " + e);
            return true;
        }
    }

    [HarmonyPatch(typeof(LogicArcadeEndLevel), nameof(LogicArcadeEndLevel.onCompleteLastCheckpoint)), HarmonyPostfix]
    private static void PlaylistLevelEnd(LogicArcadeEndLevel __instance) =>
        Guard(() => ArchipelagoController.OnLevelEnd(nameof(LogicArcadeEndLevel),
            GameBridge.IdOf(__instance.actorNormalLevel?.modelSong)), "PlaylistLevelEnd");

    // The game records Playlist ranks through this when it isn't inlined; the resync after each level covers the rest.
    [HarmonyPatch(typeof(MetaArcadeSongProgress), nameof(MetaArcadeSongProgress.complete)), HarmonyPostfix]
    private static void PlaylistComplete(MetaArcadeSongProgress __instance, ModelRank pModelCompletion) =>
        Guard(() => ArchipelagoController.OnPlaylistCompleted(__instance, pModelCompletion), "PlaylistComplete");

    // ---- Playlist screen: songs open by items (Playlist mode) or by story clears (Story mode) -------------------------

    [HarmonyPatch(typeof(MetaArcadeSongProgress), nameof(MetaArcadeSongProgress.isUnlocked)), HarmonyPostfix]
    private static void SongUnlocked(MetaArcadeSongProgress __instance, ref bool __result)
    {
        if (!ArchipelagoController.Active) return;
        var gameId = GameBridge.IdOf(__instance.modelSong);
        if (gameId != null && ArchipelagoController.IsPlaylistSongOpen(gameId) is bool open) __result = open;
    }

    [HarmonyPatch(typeof(MetaArcadeSongProgress), nameof(MetaArcadeSongProgress.isrequirementSatisfied)), HarmonyPostfix]
    private static void SongRequirement(MetaArcadeSongProgress __instance, ref bool __result)
    {
        if (!ArchipelagoController.Active) return;
        var gameId = GameBridge.IdOf(__instance.modelSong);
        if (gameId != null && ArchipelagoController.IsPlaylistSongOpen(gameId) is bool open) __result = open;
    }

    // ---- Story mode: each level spot opens with an item, and may play a shuffled song --------------------------------

    [HarmonyPatch(typeof(LogicEnterSong), nameof(LogicEnterSong.onAction)), HarmonyPrefix]
    private static bool EnterStoryNode(LogicEnterSong __instance)
    {
        try
        {
            var gameId = GameBridge.IdOf(__instance.metaLevelProgress?.modelSong);
            Plugin.Logger.LogInfo($"Story node action: LogicEnterSong.onAction {gameId}");
            return ArchipelagoController.MayEnterStoryNode(gameId);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError("EnterStoryNode: " + e);
            return true;
        }
    }

    // The Art of War has no level node: from the island's left node the hero jumps onto a floating node, and the
    // landing fades out and starts the level (LogicMapVolcan_Entry_Level1Bridge). When the spot is locked, the hero
    // doesn't jump. LogicJumpFromNodes is every map jump; only the island's jump to that level is stopped.
    [HarmonyPatch(typeof(LogicJumpFromNodes), nameof(LogicJumpFromNodes.onExit)), HarmonyPrefix]
    private static bool MapJump(LogicJumpFromNodes __instance)
    {
        try
        {
            var island = __instance.getLogicMap()?.TryCast<LogicMapVolcan_Entry>();
            if (island?.jumpToLevel1 == null || island.jumpToLevel1.Pointer != __instance.Pointer) return true;
            Plugin.Logger.LogInfo("Story node action: island jump to " + GameBridge.ArtOfWarSpot);
            return ArchipelagoController.MayEnterStoryNode(GameBridge.ArtOfWarSpot);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError("MapJump: " + e);
            return true;
        }
    }

    private static bool _enteringShuffledLevel;

    // Not every map node is a LogicEnterSong (boats, helicopters and cutscenes have their own), but entering any
    // level from the map goes through here. With Shuffle Story Songs, the spot's level is swapped for the song the
    // spot plays in this seed by calling this again with that song's progress.
    [HarmonyPatch(typeof(UI_Map), nameof(UI_Map.toIngame)), HarmonyPrefix]
    private static bool MapToLevel(UI_Map __instance, MetaSongProgress metaLevel)
    {
        if (_enteringShuffledLevel) return true;
        try
        {
            var gameId = GameBridge.IdOf(metaLevel?.modelSong);
            Plugin.Logger.LogInfo($"Story node action: UI_Map.toIngame {gameId}");
            if (!ArchipelagoController.MayEnterStoryNode(gameId))
            {
                // Map scripts (the Paradise portal, the helicopter to Close to Me) fade out before they get here, and
                // stopping the level then leaves the screen black. Load the map again instead: the hero starts from
                // the last level cleared, as after leaving a level.
                Plugin.Logger.LogWarning($"Locked spot {gameId} was only stopped at UI_Map.toIngame; reloading the map");
                var modelMap = __instance.mapScene?.modelMap;
                if (modelMap != null)
                    ArchipelagoController.MainThread.Enqueue(() =>
                        Guard(() => __instance.SwitchMap(modelMap), "Reload map after a locked level"));
                return false;
            }
            var shuffled = metaLevel == null ? null : ArchipelagoController.SongToPlayAt(metaLevel);
            if (shuffled == null) return true;
            _enteringShuffledLevel = true;
            try { __instance.toIngame(shuffled); }
            finally { _enteringShuffledLevel = false; }
            return false;
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError("MapToLevel: " + e);
            return true;
        }
    }

    // Leaving a level from the pause menu: to the map, or to the title (Story then continues from the level entered).
    [HarmonyPatch(typeof(UI_PauseNew), nameof(UI_PauseNew.toMap)), HarmonyPrefix]
    private static void PauseToMap(UI_PauseNew __instance) =>
        Guard(() => ArchipelagoController.OnLeavingStoryLevel(__instance), "PauseToMap");

    [HarmonyPatch(typeof(UI_PauseNew), nameof(UI_PauseNew.leaveStory)), HarmonyPrefix]
    private static void PauseLeaveStory(UI_PauseNew __instance) =>
        Guard(() => ArchipelagoController.OnLeavingStoryLevel(__instance), "PauseLeaveStory");

    [HarmonyPatch(typeof(UI_PauseNew), nameof(UI_PauseNew.leaveToTitleScreen)), HarmonyPrefix]
    private static void PauseLeaveToTitle(UI_PauseNew __instance) =>
        Guard(() => ArchipelagoController.OnLeavingStoryLevel(__instance), "PauseLeaveToTitle");

    [HarmonyPatch(typeof(UI_PauseNew), nameof(UI_PauseNew.toTitleScreen)), HarmonyPrefix]
    private static void PauseToTitle(UI_PauseNew __instance) =>
        Guard(() => ArchipelagoController.OnLeavingStoryLevel(__instance), "PauseToTitle");

    // The spot's name and artist on the map show the song it plays in this seed.
    private static MetaSongProgress? _detailsSpotLevel;

    [HarmonyPatch(typeof(LogicEnterSong), nameof(LogicEnterSong.showLevelDetails)), HarmonyPrefix]
    private static void ShowDetails(LogicEnterSong __instance) => Guard(() =>
    {
        _detailsSpotLevel = null;
        var song = ArchipelagoController.ShuffledSongAt(GameBridge.IdOf(__instance.metaLevelProgress?.modelSong));
        var level = song == null ? null : GameBridge.StoryLevel(song);
        if (level == null) return;
        _detailsSpotLevel = __instance.metaLevelProgress;
        __instance.metaLevelProgress = level;
    }, "ShowDetails");

    [HarmonyPatch(typeof(LogicEnterSong), nameof(LogicEnterSong.showLevelDetails)), HarmonyPostfix]
    private static void ShowDetailsDone(LogicEnterSong __instance) => Guard(() =>
    {
        if (_detailsSpotLevel == null) return;
        __instance.metaLevelProgress = _detailsSpotLevel;
        _detailsSpotLevel = null;
    }, "ShowDetailsDone");

    // The chapter select: a locked chapter is refused when the player picks it (onOk). StartFromSelectedChapter runs
    // after the screen has faded out, so stopping it there left the screen black; it stays as the backstop.
    [HarmonyPatch(typeof(UI_MainMenu_StorySelect), nameof(UI_MainMenu_StorySelect.onOk)), HarmonyPrefix]
    private static bool PickChapter(UI_MainMenu_StorySelect __instance) => MayStartChapter(__instance, "PickChapter");

    [HarmonyPatch(typeof(UI_MainMenu_StorySelect), nameof(UI_MainMenu_StorySelect.StartFromSelectedChapter)), HarmonyPrefix]
    private static bool StartChapter(UI_MainMenu_StorySelect __instance) => MayStartChapter(__instance, "StartChapter");

    private static bool MayStartChapter(UI_MainMenu_StorySelect select, string where)
    {
        try
        {
            var chapter = select.getModelChapterSelected();
            Plugin.Logger.LogInfo($"Story node action: chapter select ({where}) {GameBridge.IdOf(chapter?.modelSong)}");
            return ArchipelagoController.MayEnterStoryNode(GameBridge.IdOf(chapter?.modelSong));
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(where + ": " + e);
            return true;
        }
    }

    // ---- tutorial checkpoints: each triangle collected in the tutorial moves it to the next scene ------------------

    [HarmonyPatch(typeof(ActorTutorialLevelLogic), nameof(ActorTutorialLevelLogic.playScene)), HarmonyPrefix]
    private static void TutorialScene(int numTriangleCollected) =>
        Guard(() => ArchipelagoController.OnTutorialScene(numTriangleCollected), "TutorialScene");

    // ---- Dash item: without it, the hero can't dash -----------------------------------------------------------------

    [HarmonyPatch(typeof(HeroDashComponent), nameof(HeroDashComponent.canDash)), HarmonyPostfix]
    private static void CanDash(ref bool __result)
    {
        if (__result && !ArchipelagoController.MayDash) __result = false;
    }

    [HarmonyPatch(typeof(HeroDashComponent), nameof(HeroDashComponent.inputForDash)), HarmonyPostfix]
    private static void DashInput(ref bool __result)
    {
        if (!__result || ArchipelagoController.MayDash) return;
        __result = false;
        ArchipelagoController.OnDashBlocked();
    }

    // canDash and inputForDash are small enough that the game's own calls can be inlined past the hooks above, so
    // the dash is also refused where it starts and where the button is read.
    [HarmonyPatch(typeof(HeroDashComponent), nameof(HeroDashComponent.startDash)), HarmonyPrefix]
    private static bool StartDash()
    {
        if (ArchipelagoController.MayDash) return true;
        ArchipelagoController.OnDashBlocked();
        return false;
    }

    [HarmonyPatch(typeof(HeroInputLocal), nameof(HeroInputLocal.isDashingInput)), HarmonyPostfix]
    private static void DashButton(ref bool __result)
    {
        if (!__result || ArchipelagoController.MayDash) return;
        __result = false;
        ArchipelagoController.OnDashBlocked();
    }

    // ---- testing -----------------------------------------------------------------------------------------------------

    [HarmonyPatch(typeof(HeroCooldown), nameof(HeroCooldown.isInvincible)), HarmonyPostfix]
    private static void Invincible(ref bool __result)
    {
        if (Plugin.Instance.DebugInvincible.Value) __result = true;
    }
}
