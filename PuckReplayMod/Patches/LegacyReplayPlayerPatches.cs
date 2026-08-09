using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;

namespace PuckReplayMod
{
    // Patches against the pre-B1213 native replay player.
    //
    // Both are gated on GameVersionCompat.HasLegacyReplayPlayer rather than merely on the target
    // method existing. ReplayPlayer.Update is genuinely gone on B1213, but Server_ReplayEvent is
    // still there with the same signature -- and patching it would be worse than useless, because
    // the prefix below names ReplayPlayerBodyMove / ReplayStickMove / ReplayPuckMove /
    // ReplayPlayerInput, four structs B1213 deleted. The prefix would throw TypeLoadException the
    // first time it was JIT-compiled, i.e. the first time the game ran one of its own goal
    // replays. On B1213 the mod drives playback itself and needs neither patch.
    //
    // This file is excluded from the B1213 compile gate for the same reason.
    [HarmonyPatch(typeof(ReplayPlayer), "Update")]
    public static class ReplayPlayerControlledPlaybackUpdatePatch
    {
        public static bool Prepare()
        {
            return GameVersionCompat.HasLegacyReplayPlayer;
        }

        [HarmonyPrefix]
        public static bool Prefix(ReplayPlayer __instance)
        {
            return !ReplayPlaybackRuntime.TryUpdateControlledReplay(__instance);
        }
    }

    [HarmonyPatch(typeof(ReplayPlayer), "Server_ReplayEvent")]
    public static class ReplayPlayerInputReplayEventPatch
    {
        private static readonly FieldInfo ReplayPuckNetworkObjectIdMapField = AccessTools.Field(typeof(ReplayPlayer), "replayPuckNetworkObjectIdMap");

        public static bool Prepare()
        {
            return GameVersionCompat.HasLegacyReplayPlayer;
        }

        [HarmonyPrefix]
        public static bool Prefix(ReplayPlayer __instance, string eventName, object eventData)
        {
            if (ReplayPlaybackRuntime.ShouldApplyEventsInstantly(__instance) && TryApplyMoveEventInstantly(__instance, eventName, eventData))
            {
                return false;
            }

            if (eventName != "PlayerInput" || !(eventData is ReplayPlayerInput))
            {
                return true;
            }

            ReplayPlayerInput replayPlayerInput = (ReplayPlayerInput)eventData;
            Player replayPlayer = MonoBehaviourSingleton<PlayerManager>.Instance != null
                ? MonoBehaviourSingleton<PlayerManager>.Instance.GetReplayPlayerByClientId(replayPlayerInput.OwnerClientId)
                : null;
            if (replayPlayer != null && replayPlayer.PlayerInput != null)
            {
                LegacyReplayEngine.ApplyPlayerInput(replayPlayer.PlayerInput, replayPlayerInput);
            }

            return false;
        }

        private static bool TryApplyMoveEventInstantly(ReplayPlayer replayPlayer, string eventName, object eventData)
        {
            if (eventName == "PlayerBodyMove" && eventData is ReplayPlayerBodyMove)
            {
                ReplayPlayerBodyMove move = (ReplayPlayerBodyMove)eventData;
                Player player = MonoBehaviourSingleton<PlayerManager>.Instance != null
                    ? MonoBehaviourSingleton<PlayerManager>.Instance.GetReplayPlayerByClientId(move.OwnerClientId)
                    : null;
                if (player == null || player.PlayerBody == null)
                {
                    return true;
                }

                player.PlayerBody.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.PlayerBody.transform, player.PlayerBody.Rigidbody, move.Position, move.Rotation);
                player.PlayerBody.Stamina.Value = move.Stamina;
                player.PlayerBody.Speed.Value = move.Speed;
                player.PlayerBody.IsSprinting.Value = move.IsSprinting;
                player.PlayerBody.IsSliding.Value = move.IsSliding;
                player.PlayerBody.IsStopping.Value = move.IsStopping;
                player.PlayerBody.IsExtendedLeft.Value = move.IsExtendedLeft;
                player.PlayerBody.IsExtendedRight.Value = move.IsExtendedRight;
                return true;
            }

            if (eventName == "StickMove" && eventData is ReplayStickMove)
            {
                ReplayStickMove move = (ReplayStickMove)eventData;
                Player player = MonoBehaviourSingleton<PlayerManager>.Instance != null
                    ? MonoBehaviourSingleton<PlayerManager>.Instance.GetReplayPlayerByClientId(move.OwnerClientId)
                    : null;
                if (player == null || player.Stick == null)
                {
                    return true;
                }

                player.Stick.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.Stick.transform, player.Stick.Rigidbody, move.Position, move.Rotation);
                return true;
            }

            if (eventName == "PuckMove" && eventData is ReplayPuckMove)
            {
                ReplayPuckMove move = (ReplayPuckMove)eventData;
                Puck puck = GetReplayPuck(replayPlayer, move.NetworkObjectId);
                if (puck == null)
                {
                    return true;
                }

                puck.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(puck.transform, puck.Rigidbody, move.Position, move.Rotation);
                return true;
            }

            return false;
        }

        private static Puck GetReplayPuck(ReplayPlayer replayPlayer, ulong originalNetworkObjectId)
        {
            if (replayPlayer == null || ReplayPuckNetworkObjectIdMapField == null || MonoBehaviourSingleton<PuckManager>.Instance == null)
            {
                return null;
            }

            Dictionary<ulong, ulong> puckIdMap = ReplayPuckNetworkObjectIdMapField.GetValue(replayPlayer) as Dictionary<ulong, ulong>;
            if (puckIdMap == null)
            {
                return null;
            }

            ulong replayNetworkObjectId;
            return puckIdMap.TryGetValue(originalNetworkObjectId, out replayNetworkObjectId)
                ? MonoBehaviourSingleton<PuckManager>.Instance.GetReplayPuckByNetworkObjectId(replayNetworkObjectId)
                : null;
        }
    }
}
