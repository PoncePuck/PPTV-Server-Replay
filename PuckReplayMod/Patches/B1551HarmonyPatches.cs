#if PUCK_B1551
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckReplayMod
{
    // B1551 versions of the patches in ReplayModHarmonyPatches whose targets B1360 or later moved.
    // Each class names the older patch it replaces. The older classes are not compiled into the
    // B1551 build. A target that a later Puck build moves again makes its class fail to patch,
    // which ApplyPatches logs; the other patches still apply.

    // Replaces UIMainMenuInitializePatch: Initialize() lost its rootVisualElement parameter; the
    // view's own element holds the menu.
    [HarmonyPatch(typeof(UIMainMenu), "Initialize")]
    public static class UIMainMenuInitializeB1551Patch
    {
        [HarmonyPostfix]
        public static void Postfix(UIMainMenu __instance)
        {
            ReplayModController instance = ReplayModController.Instance;
            if (instance != null && __instance != null)
            {
                instance.OnMainMenuInitialized(__instance, __instance.View);
            }
        }
    }

    // Replaces UIPauseMenuInitializePatch, for the same reason.
    [HarmonyPatch(typeof(UIPauseMenu), "Initialize")]
    public static class UIPauseMenuInitializeB1551Patch
    {
        [HarmonyPostfix]
        public static void Postfix(UIPauseMenu __instance)
        {
            ReplayModController instance = ReplayModController.Instance;
            if (instance != null && __instance != null)
            {
                instance.OnPauseMenuInitialized(__instance, __instance.View);
            }
        }
    }

    // Replaces ScoreboardAddObserverDuringReplayPatch and the hand-made scoreboard rows. B1551's
    // scoreboard renders PlayerRegistry.GetPlayers(), which never holds replay players and always
    // holds the local observer. During playback the rows are built again from the replay players.
    [HarmonyPatch(typeof(UIScoreboard), "Render")]
    public static class ScoreboardRenderDuringReplayPatch
    {
        private static readonly FieldInfo PlayerRowsField = AccessTools.Field(typeof(UIScoreboard), "playerRows");
        private static readonly FieldInfo ComparePlayersField = AccessTools.Field(typeof(UIScoreboard), "comparePlayers");

        public static bool Prepare()
        {
            if (PlayerRowsField == null)
            {
                ReplayModLog.Warning("UIScoreboard.playerRows is gone; the scoreboard does not show replay players.");
                return false;
            }

            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(UIScoreboard __instance)
        {
            if (!ReplayInputBlocker.IsPlaybackActive())
            {
                return;
            }

            try
            {
                TableRows<Player> rows = PlayerRowsField.GetValue(__instance) as TableRows<Player>;
                if (rows == null)
                {
                    return;
                }

                rows.Reconcile(GameAccess.GetReplayPlayers());
                Comparison<Player> comparison = ComparePlayersField != null ? ComparePlayersField.GetValue(__instance) as Comparison<Player> : null;
                if (comparison != null)
                {
                    rows.Sort(comparison);
                }
                else
                {
                    rows.Sort();
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Replay scoreboard rows failed: " + exception.Message);
            }
        }
    }

    // Replaces ReplaySelectionViewShowDuringReplayPatch. B1551 views have no Show(); each view
    // asks ShouldBeVisible every frame. Team and position selection stay closed during playback.
    [HarmonyPatch]
    public static class ReplaySelectionViewVisibleDuringReplayPatch
    {
        public static IEnumerable<MethodBase> TargetMethods()
        {
            MethodBase teamSelect = AccessTools.PropertyGetter(typeof(UITeamSelect), "ShouldBeVisible");
            if (teamSelect != null)
            {
                yield return teamSelect;
            }

            MethodBase positionSelect = AccessTools.PropertyGetter(typeof(UIPositionSelect), "ShouldBeVisible");
            if (positionSelect != null)
            {
                yield return positionSelect;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(ref bool __result)
        {
            if (__result && ReplayInputBlocker.IsPlaybackActive())
            {
                __result = false;
            }
        }
    }

    // Replaces ChatNotificationSoundDuringReplayPatch. B1551's UIChat asks UISoundPlayer for the
    // notification sound on each chat message; replayed chat must stay silent.
    [HarmonyPatch(typeof(UISoundPlayer), "OnUISoundPlayRequested")]
    public static class ChatNotificationSoundDuringReplayB1551Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(UISoundPlayRequested message)
        {
            return !(message.Sound == UISound.Notification && ReplayInputBlocker.IsPlaybackActive());
        }
    }

    // Replaces QuickChatActionDuringReplayPatch: ChatManager.SetQuickChatEnabled is gone; the
    // private CloseQuickChat closes an open quick-chat menu.
    [HarmonyPatch(typeof(ChatManager), "Client_QuickChatAction")]
    public static class QuickChatActionDuringReplayB1551Patch
    {
        private static readonly MethodInfo CloseQuickChatMethod = AccessTools.Method(typeof(ChatManager), "CloseQuickChat");

        [HarmonyPrefix]
        public static bool Prefix(ChatManager __instance)
        {
            if (!ReplayInputBlocker.ShouldBlockLiveChatDuringPlayback())
            {
                return true;
            }

            if (__instance != null && CloseQuickChatMethod != null && ChatRegistry.OpenQuickChatCategory.HasValue)
            {
                try
                {
                    CloseQuickChatMethod.Invoke(__instance, null);
                }
                catch (Exception exception)
                {
                    ReplayModLog.Warning("Could not close quick chat during playback: " + exception.Message);
                }
            }

            return false;
        }
    }

    // Replaces PuckManagerSpawnPucksForPhaseDuringReplayPatch: Server_SpawnPucksForPhase became
    // the PucksForPhaseSpawnRequested event handler.
    [HarmonyPatch(typeof(PuckManager), "OnPucksForPhaseSpawnRequested")]
    public static class PuckManagerSpawnPucksForPhaseDuringReplayB1551Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(PucksForPhaseSpawnRequested message)
        {
            if (!ReplayInputBlocker.IsPlaybackActive())
            {
                return true;
            }

            ReplayModLog.Info("Blocked normal phase puck spawning during replay playback: " + message.Phase);
            return false;
        }
    }

    // Replaces PuckManagerSpawnPuckDuringReplayPatch: Server_SpawnPuck became the private
    // SpawnPuck, with the same parameters.
    [HarmonyPatch(typeof(PuckManager), "SpawnPuck")]
    public static class PuckManagerSpawnPuckDuringReplayB1551Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(bool isReplay, ref Puck __result)
        {
            if (!ReplayInputBlocker.IsPlaybackActive() || isReplay)
            {
                return true;
            }

            __result = null;
            ReplayModLog.Info("Blocked normal puck spawn during replay playback.");
            return false;
        }
    }

    // B1551's request handler calls SpawnPuck and then Spawned(result). With SpawnPuck blocked,
    // Spawned would get null and a caller could fail on it; drop the request for a live puck here
    // instead, before SpawnPuck runs.
    [HarmonyPatch(typeof(PuckManager), "OnPuckSpawnRequested")]
    public static class PuckManagerSpawnRequestDuringReplayB1551Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(PuckSpawnRequested message)
        {
            if (!ReplayInputBlocker.IsPlaybackActive() || message.IsReplay)
            {
                return true;
            }

            ReplayModLog.Info("Blocked normal puck spawn request during replay playback.");
            return false;
        }
    }

#if PUCK_B1572
    // B1572 adds MUTE / UNMUTE to the scoreboard menu of each player that is not local and not a
    // bot. A replay player has the recorded Steam id, so the item changes the live mute list of
    // the local user. On the user's own replay row it mutes the user, and B1572 has no UI to undo
    // that (the menu of the local player has no mute item). Remove the item from replay rows.
    [HarmonyPatch(typeof(UIScoreboard), "GetPlayerContextMenuItems")]
    public static class ScoreboardReplayPlayerMuteItemB1572Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Player player, List<ContextMenuItem> __result)
        {
            if (__result == null || !GameAccess.IsReplayPlayer(player))
            {
                return;
            }

            try
            {
                string muteLabel = PlayerContextMenuUtils.CreateMuteItem(player.SteamId).Label;
                __result.RemoveAll(item => item.Label == muteLabel);
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Replay scoreboard menu filter failed: " + exception.Message);
            }
        }
    }
#endif

    // EventManagerGameStateDuringReplayPlaybackPatch has no B1551 patch. B1551 game modes are
    // generic classes, which Harmony does not patch safely; GameAccess.RunWithoutGameModeStateListeners
    // does the same filter without a patch.
}
#endif
