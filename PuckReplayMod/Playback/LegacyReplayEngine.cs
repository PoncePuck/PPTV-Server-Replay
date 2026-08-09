using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using DG.Tweening;
using DG.Tweening.Core;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PuckReplayMod
{
    // Playback on Puck builds up to B1153, driven through the game's own ReplayPlayer.
    //
    // The mod converts its stored events into the tick-keyed event map ReplayPlayer expects, hands
    // it over, then takes the playhead away from ReplayPlayer.Update (see
    // ReplayPlayerControlledPlaybackUpdatePatch) so it can pause, scrub and change speed.
    //
    // This is the behaviour that shipped, moved here unchanged rather than rewritten: it is the
    // path every current user is on, and playback is the one part of the mod that cannot be
    // exercised headlessly. B1213 deleted the types and members it depends on, so it is excluded
    // from the B1213 compile gate and only ever constructed via ReplayEngineFactory.CreateLegacy.
    internal sealed class LegacyReplayEngine : IReplayEngine
    {
        private static readonly FieldInfo ReplayPuckNetworkObjectIdMapField =
            AccessTools.Field(typeof(ReplayPlayer), "replayPuckNetworkObjectIdMap");

        private readonly ReplayModSettings settings;
        private readonly NativeReplayEventConverter converter = new NativeReplayEventConverter();
        // Boxed rather than typed on the move structs. A field whose type is missing poisons its
        // declaring class the moment anything initialises it, and Puck's plugin loader runs
        // Type.IsAssignableFrom over the assembly's types to find the entry point -- which
        // initialises them. Keeping every field in this file resolvable on newer builds means the
        // class only ever fails when something actually calls into it, which nothing does there.
        private readonly Dictionary<ulong, object> pausedBodySnapshots = new Dictionary<ulong, object>();
        private readonly Dictionary<ulong, object> pausedStickSnapshots = new Dictionary<ulong, object>();
        private readonly Dictionary<ulong, object> pausedPuckSnapshots = new Dictionary<ulong, object>();

        private ReplayPlayer replayPlayer;
        private SortedList<int, List<ValueTuple<string, object>>> fullEventMap;
        private SortedList<int, List<ValueTuple<string, object>>> currentEventMap;
        private int currentTickRate = 30;
        private float nextSlowMotionInterpolationDebugRealtime;

        public LegacyReplayEngine(ReplayModSettings settings)
        {
            this.settings = settings;
        }

        public bool IsAvailable
        {
            get
            {
                return MonoBehaviourSingleton<ReplayManager>.Instance != null &&
                    MonoBehaviourSingleton<ReplayManager>.Instance.ReplayPlayer != null;
            }
        }

        public string UnavailableReason
        {
            get { return "native ReplayPlayer is unavailable"; }
        }

        public bool IsRunning
        {
            get { return this.replayPlayer != null && this.replayPlayer.IsReplaying; }
        }

        public bool IsPaused
        {
            get { return ReplayPlaybackRuntime.IsPaused; }
        }

        public float PlaybackSpeed
        {
            get { return ReplayPlaybackRuntime.PlaybackSpeed; }
        }

        public int VisibleTick
        {
            get { return ReplayPlaybackRuntime.GetVisibleTick(this.replayPlayer); }
        }

        public int MapMinTick
        {
            get { return this.currentEventMap != null && this.currentEventMap.Count > 0 ? this.currentEventMap.Keys[0] : 0; }
        }

        public int MapMaxTick
        {
            get
            {
                return this.currentEventMap != null && this.currentEventMap.Count > 0
                    ? this.currentEventMap.Keys[this.currentEventMap.Count - 1]
                    : 0;
            }
        }

        // Converting the stored events into ReplayPlayer's tick-keyed map is the step that can
        // discover a recording has nothing playable in it, and it touches nothing outside the
        // engine -- which is why it happens here rather than in Begin.
        public bool TryLoad(ReplaySessionData session, int tickRate, bool isPrimary)
        {
            ReplayManager replayManager = MonoBehaviourSingleton<ReplayManager>.Instance;
            if (replayManager == null || replayManager.ReplayPlayer == null || session == null)
            {
                return false;
            }

            SortedList<int, List<ValueTuple<string, object>>> eventMap = this.converter.Convert(session);
            if (eventMap == null || eventMap.Count == 0)
            {
                return false;
            }

            this.replayPlayer = replayManager.ReplayPlayer;
            this.currentTickRate = tickRate;
            this.currentEventMap = eventMap;
            if (isPrimary)
            {
                this.fullEventMap = eventMap;
            }

            return true;
        }

        public void RestoreFullRecording()
        {
            if (this.fullEventMap != null)
            {
                this.currentEventMap = this.fullEventMap;
            }
        }

        public void Suspend()
        {
            if (this.replayPlayer != null && this.replayPlayer.IsReplaying)
            {
                this.replayPlayer.Server_StopReplay();
            }
        }

        // ReplayPlayer.Server_StartReplay consumes the map it is given -- it drops the ticks it
        // skips past and appends a synthetic survivor list -- so it always gets a copy and the
        // engine keeps the original for seeking and for the paused/interpolated pose paths.
        public bool Begin(int fromTick)
        {
            if (this.replayPlayer == null || this.currentEventMap == null)
            {
                return false;
            }

            this.Suspend();
            this.replayPlayer.Server_StartReplay(CloneEventMap(this.currentEventMap), this.currentTickRate, fromTick);
            if (!this.replayPlayer.IsReplaying)
            {
                return false;
            }

            ReplayPlaybackRuntime.Attach(this.replayPlayer);
            return true;
        }

        public void AppendSession(ReplaySessionData additional)
        {
            if (additional == null)
            {
                return;
            }

            SortedList<int, List<ValueTuple<string, object>>> additionalEventMap = this.converter.ConvertAdditional(additional);
            MergeEventMap(this.currentEventMap, additionalEventMap);

            // Outside a keyframe seek these two are the same instance, and merging twice into one
            // list would duplicate every lazily loaded event.
            if (!ReferenceEquals(this.currentEventMap, this.fullEventMap))
            {
                MergeEventMap(this.fullEventMap, additionalEventMap);
            }

            if (this.replayPlayer != null && this.replayPlayer.EventMap != null)
            {
                MergeEventMap(this.replayPlayer.EventMap, additionalEventMap);
            }
        }

        // The legacy playhead is driven by ReplayPlaybackRuntime against the event map itself, and
        // lazily loaded events are merged into that live map, so it needs no separate end tick.
        public void SetEndTick(int endTick)
        {
        }

        public void Stop()
        {
            if (this.replayPlayer != null && this.replayPlayer.IsReplaying && NetworkManager.Singleton != null && NetworkManager.Singleton.IsHost)
            {
                this.replayPlayer.Server_StopReplay();
            }

            ReplayPlaybackRuntime.Detach(this.replayPlayer);
            this.replayPlayer = null;
            this.fullEventMap = null;
            this.currentEventMap = null;
            this.currentTickRate = 30;
            this.pausedBodySnapshots.Clear();
            this.pausedStickSnapshots.Clear();
            this.pausedPuckSnapshots.Clear();
        }

        public void SetPaused(bool paused)
        {
            ReplayPlaybackRuntime.SetPaused(paused);
        }

        public void SetPlaybackSpeed(float speed)
        {
            ReplayPlaybackRuntime.SetPlaybackSpeed(speed);
        }

        public void SetVisibleTick(int tick)
        {
            ReplayPlaybackRuntime.SetVisibleTick(this.replayPlayer, tick);
        }

        public void RunImmediateThrough(int targetTick)
        {
            ReplayPlaybackRuntime.RunImmediateThrough(this.replayPlayer, targetTick);
        }

        public void RunImmediateThrough(int targetTick, int maxTicks)
        {
            ReplayPlaybackRuntime.RunImmediateThrough(this.replayPlayer, targetTick, maxTicks);
        }

        // Nothing to do per frame: the playhead is advanced from the ReplayPlayer.Update prefix,
        // which is where the game already ticks it.
        public void Advance()
        {
        }

        public void ApplyLatestTransformsThrough(int targetTick)
        {
            if (this.currentEventMap == null || this.currentEventMap.Count == 0)
            {
                return;
            }

            Dictionary<ulong, ReplayPlayerBodyMove> bodyMoves = new Dictionary<ulong, ReplayPlayerBodyMove>();
            Dictionary<ulong, ReplayStickMove> stickMoves = new Dictionary<ulong, ReplayStickMove>();
            Dictionary<ulong, ReplayPuckMove> puckMoves = new Dictionary<ulong, ReplayPuckMove>();
            Dictionary<ulong, ReplayPlayerInput> playerInputs = new Dictionary<ulong, ReplayPlayerInput>();

            foreach (KeyValuePair<int, List<ValueTuple<string, object>>> entry in this.currentEventMap)
            {
                if (entry.Key > targetTick)
                {
                    break;
                }

                foreach (ValueTuple<string, object> replayEvent in entry.Value)
                {
                    if (replayEvent.Item1 == "PlayerBodyMove" && replayEvent.Item2 is ReplayPlayerBodyMove)
                    {
                        ReplayPlayerBodyMove move = (ReplayPlayerBodyMove)replayEvent.Item2;
                        bodyMoves[move.OwnerClientId] = move;
                    }
                    else if (replayEvent.Item1 == "StickMove" && replayEvent.Item2 is ReplayStickMove)
                    {
                        ReplayStickMove move = (ReplayStickMove)replayEvent.Item2;
                        stickMoves[move.OwnerClientId] = move;
                    }
                    else if (replayEvent.Item1 == "PuckMove" && replayEvent.Item2 is ReplayPuckMove)
                    {
                        ReplayPuckMove move = (ReplayPuckMove)replayEvent.Item2;
                        puckMoves[move.NetworkObjectId] = move;
                    }
                    else if (replayEvent.Item1 == "PlayerInput" && replayEvent.Item2 is ReplayPlayerInput)
                    {
                        ReplayPlayerInput input = (ReplayPlayerInput)replayEvent.Item2;
                        playerInputs[input.OwnerClientId] = input;
                    }
                }
            }

            this.ApplyPlayerInputs(playerInputs);
            this.ApplyBodyMoves(bodyMoves);
            this.ApplyStickMoves(stickMoves);
            this.ApplyPuckMoves(puckMoves);
            this.StorePausedReplayObjectSnapshots(bodyMoves, stickMoves, puckMoves);
            NativeReplayPlaybackService.ForceReplayPlayerMeshPoses();
        }

        public bool HasLifecycleEventsBetween(int lowerExclusiveTick, int upperInclusiveTick)
        {
            if (this.currentEventMap == null)
            {
                return false;
            }

            foreach (KeyValuePair<int, List<ValueTuple<string, object>>> entry in this.currentEventMap)
            {
                if (entry.Key <= lowerExclusiveTick)
                {
                    continue;
                }

                if (entry.Key > upperInclusiveTick)
                {
                    break;
                }

                foreach (ValueTuple<string, object> replayEvent in entry.Value)
                {
                    if (IsLifecycleEvent(replayEvent.Item1))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsLifecycleEvent(string eventName)
        {
            return eventName == "PlayerSpawned" ||
                eventName == "PlayerDespawned" ||
                eventName == "PlayerBodySpawned" ||
                eventName == "PlayerBodyDespawned" ||
                eventName == "StickSpawned" ||
                eventName == "StickDespawned" ||
                eventName == "PuckSpawned" ||
                eventName == "PuckDespawned";
        }

        private static SortedList<int, List<ValueTuple<string, object>>> CloneEventMap(SortedList<int, List<ValueTuple<string, object>>> source)
        {
            SortedList<int, List<ValueTuple<string, object>>> clone = new SortedList<int, List<ValueTuple<string, object>>>();
            if (source == null)
            {
                return clone;
            }

            foreach (KeyValuePair<int, List<ValueTuple<string, object>>> entry in source)
            {
                clone.Add(entry.Key, new List<ValueTuple<string, object>>(entry.Value));
            }

            return clone;
        }

        private static void MergeEventMap(SortedList<int, List<ValueTuple<string, object>>> target, SortedList<int, List<ValueTuple<string, object>>> source)
        {
            if (target == null || source == null || source.Count == 0)
            {
                return;
            }

            foreach (KeyValuePair<int, List<ValueTuple<string, object>>> entry in source)
            {
                List<ValueTuple<string, object>> events;
                if (!target.TryGetValue(entry.Key, out events))
                {
                    target.Add(entry.Key, new List<ValueTuple<string, object>>(entry.Value));
                    continue;
                }

                events.AddRange(entry.Value);
            }
        }

        private void ApplyPlayerInputs(Dictionary<ulong, ReplayPlayerInput> inputs)
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null)
            {
                return;
            }

            foreach (ReplayPlayerInput input in inputs.Values)
            {
                Player player = playerManager.GetReplayPlayerByClientId(input.OwnerClientId);
                if (player == null || player.PlayerInput == null)
                {
                    continue;
                }

                ApplyPlayerInput(player.PlayerInput, input);
            }
        }

        internal static void ApplyPlayerInput(PlayerInput playerInput, ReplayPlayerInput input)
        {
            if (playerInput == null)
            {
                return;
            }

            playerInput.LookAngleInput.ClientValue = input.LookAngleInput;
            playerInput.LookAngleInput.ServerValue = input.LookAngleInput;
            playerInput.BladeAngleInput.ClientValue = input.BladeAngleInput;
            playerInput.BladeAngleInput.ServerValue = input.BladeAngleInput;
            playerInput.TrackInput.ClientValue = input.TrackInput;
            playerInput.TrackInput.ServerValue = input.TrackInput;
            playerInput.LookInput.ClientValue = input.LookInput;
            playerInput.LookInput.ServerValue = input.LookInput;
        }

        private void ApplyBodyMoves(Dictionary<ulong, ReplayPlayerBodyMove> moves)
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null)
            {
                return;
            }

            foreach (ReplayPlayerBodyMove move in moves.Values)
            {
                Player player = playerManager.GetReplayPlayerByClientId(move.OwnerClientId);
                if (player == null || player.PlayerBody == null)
                {
                    continue;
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
            }
        }

        private void ApplyStickMoves(Dictionary<ulong, ReplayStickMove> moves)
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null)
            {
                return;
            }

            foreach (ReplayStickMove move in moves.Values)
            {
                Player player = playerManager.GetReplayPlayerByClientId(move.OwnerClientId);
                if (player == null || player.Stick == null)
                {
                    continue;
                }

                player.Stick.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.Stick.transform, player.Stick.Rigidbody, move.Position, move.Rotation);
            }
        }

        private void ApplyPuckMoves(Dictionary<ulong, ReplayPuckMove> moves)
        {
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            Dictionary<ulong, ulong> puckIdMap = this.GetPuckIdMap();
            if (puckManager == null || puckIdMap == null)
            {
                return;
            }

            foreach (ReplayPuckMove move in moves.Values)
            {
                ulong replayNetworkObjectId;
                if (!puckIdMap.TryGetValue(move.NetworkObjectId, out replayNetworkObjectId))
                {
                    continue;
                }

                Puck puck = puckManager.GetReplayPuckByNetworkObjectId(replayNetworkObjectId);
                if (puck == null)
                {
                    continue;
                }

                puck.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(puck.transform, puck.Rigidbody, move.Position, move.Rotation);
            }
        }

        // ReplayPlayer keeps the recorded-to-live puck id mapping private, and nothing else exposes
        // it, so playback has to read the field directly to pose the right puck.
        private Dictionary<ulong, ulong> GetPuckIdMap()
        {
            if (this.replayPlayer == null || ReplayPuckNetworkObjectIdMapField == null)
            {
                return null;
            }

            return ReplayPuckNetworkObjectIdMapField.GetValue(this.replayPlayer) as Dictionary<ulong, ulong>;
        }

        public void ApplyInterFrameInterpolation()
        {
            if (this.settings == null ||
                !this.settings.EnableSlowMotionInterpolation ||
                ReplayPlaybackRuntime.IsPaused ||
                this.replayPlayer == null ||
                this.currentEventMap == null ||
                ReplayPlaybackRuntime.PlaybackSpeed >= 0.999f)
            {
                return;
            }

            float fraction = ReplayPlaybackRuntime.GetInterpolationFraction(this.replayPlayer);
            if (fraction <= 0.001f)
            {
                return;
            }

            int currentTick = this.VisibleTick;
            int nextTick = currentTick + 1;
            if (this.HasLifecycleEventsBetween(currentTick, nextTick))
            {
                this.LogSlowMotionInterpolationDebug(currentTick, nextTick, fraction, "skipped lifecycle event", 0, 0, 0, 0, 0, 0, 0, 0, 0);
                return;
            }

            Dictionary<ulong, ReplayPlayerBodyMove> currentBodyMoves;
            Dictionary<ulong, ReplayStickMove> currentStickMoves;
            Dictionary<ulong, ReplayPuckMove> currentPuckMoves;
            Dictionary<ulong, ReplayPlayerBodyMove> nextBodyMoves;
            Dictionary<ulong, ReplayStickMove> nextStickMoves;
            Dictionary<ulong, ReplayPuckMove> nextPuckMoves;
            this.GetTransformMovesAtTick(currentTick, out currentBodyMoves, out currentStickMoves, out currentPuckMoves);
            this.GetTransformMovesAtTick(nextTick, out nextBodyMoves, out nextStickMoves, out nextPuckMoves);

            int matchedBodies = CountMatchingKeys(currentBodyMoves, nextBodyMoves);
            int matchedSticks = CountMatchingKeys(currentStickMoves, nextStickMoves);
            int matchedPucks = CountMatchingKeys(currentPuckMoves, nextPuckMoves);
            int appliedBodies = this.ApplyInterpolatedBodyMoves(currentBodyMoves, nextBodyMoves, fraction);
            int appliedSticks = this.ApplyInterpolatedStickMoves(currentStickMoves, nextStickMoves, fraction);
            int appliedPucks = this.ApplyInterpolatedPuckMoves(currentPuckMoves, nextPuckMoves, fraction);
            NativeReplayPlaybackService.ForceReplayPlayerMeshPoses();
            this.LogSlowMotionInterpolationDebug(
                currentTick,
                nextTick,
                fraction,
                "applied",
                currentBodyMoves.Count,
                matchedBodies,
                appliedBodies,
                currentStickMoves.Count,
                matchedSticks,
                appliedSticks,
                currentPuckMoves.Count,
                matchedPucks,
                appliedPucks);
        }

        private void GetTransformMovesAtTick(
            int tick,
            out Dictionary<ulong, ReplayPlayerBodyMove> bodyMoves,
            out Dictionary<ulong, ReplayStickMove> stickMoves,
            out Dictionary<ulong, ReplayPuckMove> puckMoves)
        {
            bodyMoves = new Dictionary<ulong, ReplayPlayerBodyMove>();
            stickMoves = new Dictionary<ulong, ReplayStickMove>();
            puckMoves = new Dictionary<ulong, ReplayPuckMove>();
            if (this.currentEventMap == null)
            {
                return;
            }

            List<ValueTuple<string, object>> events;
            if (!this.currentEventMap.TryGetValue(tick, out events) || events == null)
            {
                return;
            }

            for (int i = 0; i < events.Count; i++)
            {
                ValueTuple<string, object> replayEvent = events[i];
                if (replayEvent.Item1 == "PlayerBodyMove" && replayEvent.Item2 is ReplayPlayerBodyMove)
                {
                    ReplayPlayerBodyMove move = (ReplayPlayerBodyMove)replayEvent.Item2;
                    bodyMoves[move.OwnerClientId] = move;
                }
                else if (replayEvent.Item1 == "StickMove" && replayEvent.Item2 is ReplayStickMove)
                {
                    ReplayStickMove move = (ReplayStickMove)replayEvent.Item2;
                    stickMoves[move.OwnerClientId] = move;
                }
                else if (replayEvent.Item1 == "PuckMove" && replayEvent.Item2 is ReplayPuckMove)
                {
                    ReplayPuckMove move = (ReplayPuckMove)replayEvent.Item2;
                    puckMoves[move.NetworkObjectId] = move;
                }
            }
        }

        private int ApplyInterpolatedBodyMoves(
            Dictionary<ulong, ReplayPlayerBodyMove> currentMoves,
            Dictionary<ulong, ReplayPlayerBodyMove> nextMoves,
            float fraction)
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null || currentMoves == null || nextMoves == null)
            {
                return 0;
            }

            int applied = 0;
            foreach (KeyValuePair<ulong, ReplayPlayerBodyMove> entry in currentMoves)
            {
                ReplayPlayerBodyMove nextMove;
                if (!nextMoves.TryGetValue(entry.Key, out nextMove))
                {
                    continue;
                }

                Player player = playerManager.GetReplayPlayerByClientId(entry.Key);
                if (player == null || player.PlayerBody == null)
                {
                    continue;
                }

                ReplayPlayerBodyMove currentMove = entry.Value;
                Vector3 position = Vector3.Lerp(currentMove.Position, nextMove.Position, fraction);
                Quaternion rotation = Quaternion.Slerp(currentMove.Rotation, nextMove.Rotation, fraction);
                player.PlayerBody.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.PlayerBody.transform, player.PlayerBody.Rigidbody, position, rotation);
                player.PlayerBody.Stamina.Value = Mathf.Lerp(currentMove.Stamina, nextMove.Stamina, fraction);
                player.PlayerBody.Speed.Value = Mathf.Lerp(currentMove.Speed, nextMove.Speed, fraction);
                player.PlayerBody.IsSprinting.Value = fraction < 0.5f ? currentMove.IsSprinting : nextMove.IsSprinting;
                player.PlayerBody.IsSliding.Value = fraction < 0.5f ? currentMove.IsSliding : nextMove.IsSliding;
                player.PlayerBody.IsStopping.Value = fraction < 0.5f ? currentMove.IsStopping : nextMove.IsStopping;
                player.PlayerBody.IsExtendedLeft.Value = fraction < 0.5f ? currentMove.IsExtendedLeft : nextMove.IsExtendedLeft;
                player.PlayerBody.IsExtendedRight.Value = fraction < 0.5f ? currentMove.IsExtendedRight : nextMove.IsExtendedRight;
                applied++;
            }

            return applied;
        }

        private int ApplyInterpolatedStickMoves(
            Dictionary<ulong, ReplayStickMove> currentMoves,
            Dictionary<ulong, ReplayStickMove> nextMoves,
            float fraction)
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null || currentMoves == null || nextMoves == null)
            {
                return 0;
            }

            int applied = 0;
            foreach (KeyValuePair<ulong, ReplayStickMove> entry in currentMoves)
            {
                ReplayStickMove nextMove;
                if (!nextMoves.TryGetValue(entry.Key, out nextMove))
                {
                    continue;
                }

                Player player = playerManager.GetReplayPlayerByClientId(entry.Key);
                if (player == null || player.Stick == null)
                {
                    continue;
                }

                ReplayStickMove currentMove = entry.Value;
                Vector3 position = Vector3.Lerp(currentMove.Position, nextMove.Position, fraction);
                Quaternion rotation = Quaternion.Slerp(currentMove.Rotation, nextMove.Rotation, fraction);
                player.Stick.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.Stick.transform, player.Stick.Rigidbody, position, rotation);
                applied++;
            }

            return applied;
        }

        private int ApplyInterpolatedPuckMoves(
            Dictionary<ulong, ReplayPuckMove> currentMoves,
            Dictionary<ulong, ReplayPuckMove> nextMoves,
            float fraction)
        {
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            Dictionary<ulong, ulong> puckIdMap = this.GetPuckIdMap();
            if (puckManager == null || puckIdMap == null || currentMoves == null || nextMoves == null)
            {
                return 0;
            }

            int applied = 0;
            foreach (KeyValuePair<ulong, ReplayPuckMove> entry in currentMoves)
            {
                ReplayPuckMove nextMove;
                if (!nextMoves.TryGetValue(entry.Key, out nextMove))
                {
                    continue;
                }

                ulong replayNetworkObjectId;
                if (!puckIdMap.TryGetValue(entry.Key, out replayNetworkObjectId))
                {
                    continue;
                }

                Puck puck = puckManager.GetReplayPuckByNetworkObjectId(replayNetworkObjectId);
                if (puck == null)
                {
                    continue;
                }

                ReplayPuckMove currentMove = entry.Value;
                Vector3 position = Vector3.Lerp(currentMove.Position, nextMove.Position, fraction);
                Quaternion rotation = Quaternion.Slerp(currentMove.Rotation, nextMove.Rotation, fraction);
                puck.transform.DOKill(false);
                NativeReplayPlaybackService.ApplyTransformAndRigidbody(puck.transform, puck.Rigidbody, position, rotation);
                applied++;
            }

            return applied;
        }

        private void LogSlowMotionInterpolationDebug(
            int currentTick,
            int nextTick,
            float fraction,
            string reason,
            int currentBodies,
            int matchedBodies,
            int appliedBodies,
            int currentSticks,
            int matchedSticks,
            int appliedSticks,
            int currentPucks,
            int matchedPucks,
            int appliedPucks)
        {
            if (this.settings == null || !this.settings.EnableDebugProfiling)
            {
                return;
            }

            float realtime = Time.realtimeSinceStartup;
            if (realtime < this.nextSlowMotionInterpolationDebugRealtime)
            {
                return;
            }

            this.nextSlowMotionInterpolationDebugRealtime = realtime + 1f;
            ReplayModLog.Info(
                "[Slow Motion Interpolation] " +
                "reason=" + reason +
                ", tick=" + currentTick + "->" + nextTick +
                ", fraction=" + fraction.ToString("0.000", CultureInfo.InvariantCulture) +
                ", speed=" + ReplayPlaybackRuntime.PlaybackSpeed.ToString("0.00", CultureInfo.InvariantCulture) +
                ", bodies=" + appliedBodies + "/" + matchedBodies + "/" + currentBodies +
                ", sticks=" + appliedSticks + "/" + matchedSticks + "/" + currentSticks +
                ", pucks=" + appliedPucks + "/" + matchedPucks + "/" + currentPucks);
        }

        private static int CountMatchingKeys<TValue>(Dictionary<ulong, TValue> currentMoves, Dictionary<ulong, TValue> nextMoves)
        {
            if (currentMoves == null || nextMoves == null)
            {
                return 0;
            }

            int count = 0;
            foreach (ulong key in currentMoves.Keys)
            {
                if (nextMoves.ContainsKey(key))
                {
                    count++;
                }
            }

            return count;
        }

        private void StorePausedReplayObjectSnapshots(
            Dictionary<ulong, ReplayPlayerBodyMove> bodyMoves,
            Dictionary<ulong, ReplayStickMove> stickMoves,
            Dictionary<ulong, ReplayPuckMove> puckMoves)
        {
            this.pausedBodySnapshots.Clear();
            foreach (KeyValuePair<ulong, ReplayPlayerBodyMove> entry in bodyMoves)
            {
                this.pausedBodySnapshots[entry.Key] = entry.Value;
            }

            this.pausedStickSnapshots.Clear();
            foreach (KeyValuePair<ulong, ReplayStickMove> entry in stickMoves)
            {
                this.pausedStickSnapshots[entry.Key] = entry.Value;
            }

            this.pausedPuckSnapshots.Clear();
            foreach (KeyValuePair<ulong, ReplayPuckMove> entry in puckMoves)
            {
                this.pausedPuckSnapshots[entry.Key] = entry.Value;
            }
        }

        public void EnforcePausedSnapshots()
        {
            if (!ReplayPlaybackRuntime.IsPaused)
            {
                return;
            }

            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager != null)
            {
                foreach (object boxed in this.pausedBodySnapshots.Values)
                {
                    ReplayPlayerBodyMove move = (ReplayPlayerBodyMove)boxed;
                    Player player = playerManager.GetReplayPlayerByClientId(move.OwnerClientId);
                    if (player != null && player.PlayerBody != null)
                    {
                        NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.PlayerBody.transform, player.PlayerBody.Rigidbody, move.Position, move.Rotation);
                    }
                }

                foreach (object boxed in this.pausedStickSnapshots.Values)
                {
                    ReplayStickMove move = (ReplayStickMove)boxed;
                    Player player = playerManager.GetReplayPlayerByClientId(move.OwnerClientId);
                    if (player != null && player.Stick != null)
                    {
                        NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.Stick.transform, player.Stick.Rigidbody, move.Position, move.Rotation);
                    }
                }
            }

            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            Dictionary<ulong, ulong> puckIdMap = this.GetPuckIdMap();
            if (puckManager != null && puckIdMap != null)
            {
                foreach (object boxed in this.pausedPuckSnapshots.Values)
                {
                    ReplayPuckMove move = (ReplayPuckMove)boxed;
                    ulong replayNetworkObjectId;
                    if (!puckIdMap.TryGetValue(move.NetworkObjectId, out replayNetworkObjectId))
                    {
                        continue;
                    }

                    Puck puck = puckManager.GetReplayPuckByNetworkObjectId(replayNetworkObjectId);
                    if (puck != null)
                    {
                        NativeReplayPlaybackService.ApplyTransformAndRigidbody(puck.transform, puck.Rigidbody, move.Position, move.Rotation);
                    }
                }
            }

            NativeReplayPlaybackService.ForceReplayPlayerMeshPoses();
        }
    }
}
