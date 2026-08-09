using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckReplayMod
{
    // Playback from B1213 on, where the game's ReplayPlayer was rebuilt around sample tracks fed
    // from a live recording and no longer offers anything the mod can hand a stored replay to.
    //
    // Rather than reflecting into that new machinery, this engine spawns and poses the replay world
    // itself, straight from the mod's own stored payloads, using only APIs that are byte-identical
    // across every supported build (PlayerManager/PuckManager spawn calls, the PlayerBody state
    // NetworkVariables, and PlayerInput). The mod already owned the playhead, pausing, scrubbing
    // and speed, so this is the last piece it was still borrowing.
    //
    // The playhead is continuous rather than integral: motion is rendered every frame by
    // interpolating between the recorded transform frames on either side of it. A recording is
    // typically 30 Hz, so stepping straight from sample to sample would read as stutter at any
    // normal framerate, and slow motion would be a slideshow.
    internal sealed class ModernReplayEngine : IReplayEngine
    {
        private const int MaxEventsPerAdvance = 200000;

        private readonly ReplayModSettings settings;

        private readonly Dictionary<ulong, Player> playersByRecordedClientId = new Dictionary<ulong, Player>();
        private readonly Dictionary<ulong, Puck> pucksByRecordedNetworkObjectId = new Dictionary<ulong, Puck>();

        // Survivor accumulation while seeking: the state of the world implied by every event before
        // the target tick, so the seek can materialize it in one go instead of replaying the match.
        private readonly Dictionary<ulong, PlayerSnapshotPayload> seekPlayers = new Dictionary<ulong, PlayerSnapshotPayload>();
        private readonly Dictionary<ulong, BodyLifecyclePayload> seekBodies = new Dictionary<ulong, BodyLifecyclePayload>();
        private readonly Dictionary<ulong, StickSnapshotPayload> seekSticks = new Dictionary<ulong, StickSnapshotPayload>();
        private readonly Dictionary<ulong, PuckSnapshotPayload> seekPucks = new Dictionary<ulong, PuckSnapshotPayload>();

        private ReplaySessionData fullSession;
        private List<ReplayEventDto> events = new List<ReplayEventDto>();
        private readonly List<int> frameTicks = new List<int>();
        private readonly List<TransformFramePayload> frames = new List<TransformFramePayload>();
        // Ascending ticks that contain a spawn or despawn. Interpolation consults this every
        // frame, so it has to be a lookup rather than a scan of the whole event list.
        private readonly List<int> lifecycleTicks = new List<int>();

        private bool isRunning;
        private bool renderFailureLogged;
        private int endTick;
        private int eventCursor;
        private double playhead;
        private int tickRate = 30;
        private bool isPaused;
        private float playbackSpeed = 1f;

        public ModernReplayEngine(ReplayModSettings settings)
        {
            this.settings = settings;
        }

        // Nothing external has to exist: this engine is the replay player.
        public bool IsAvailable
        {
            get { return true; }
        }

        public string UnavailableReason
        {
            get { return "unknown"; }
        }

        public bool IsRunning
        {
            get { return this.isRunning; }
        }

        public bool IsPaused
        {
            get { return this.isPaused; }
        }

        public float PlaybackSpeed
        {
            get { return this.playbackSpeed; }
        }

        public int VisibleTick
        {
            get { return (int)Math.Floor(this.playhead); }
        }

        public int MapMinTick
        {
            get { return this.events.Count > 0 ? this.events[0].Tick : 0; }
        }

        public int MapMaxTick
        {
            get { return this.events.Count > 0 ? this.events[this.events.Count - 1].Tick : 0; }
        }

        public bool TryLoad(ReplaySessionData session, int tickRate, bool isPrimary)
        {
            if (session == null || session.Events == null || session.Events.Count == 0)
            {
                return false;
            }

            this.tickRate = Math.Max(1, tickRate);
            this.LoadEvents(session);
            if (this.events.Count == 0)
            {
                return false;
            }

            if (isPrimary)
            {
                this.fullSession = session;
            }

            return true;
        }

        public void RestoreFullRecording()
        {
            if (this.fullSession != null)
            {
                this.LoadEvents(this.fullSession);
            }
        }

        public void Suspend()
        {
            if (this.isRunning)
            {
                this.DespawnWorld();
                this.isRunning = false;
            }
        }

        public bool Begin(int fromTick)
        {
            return this.StartAt(fromTick);
        }

        // Sorted stably by (tick, in-tick priority, original order) so a seek and a straight play
        // reach identical world state; see ReplayPayloadConversions.GetEventPriority.
        private void LoadEvents(ReplaySessionData session)
        {
            List<ReplayEventDto> ordered = new List<ReplayEventDto>(session.Events.Count);
            for (int i = 0; i < session.Events.Count; i++)
            {
                if (session.Events[i] != null)
                {
                    ordered.Add(session.Events[i]);
                }
            }

            SortEvents(ordered);
            this.events = ordered;
            this.RebuildFrameIndex();
        }

        private static void SortEvents(List<ReplayEventDto> ordered)
        {
            ReplayEventDto[] items = ordered.ToArray();
            int[] priorities = new int[items.Length];
            bool alreadyOrdered = true;
            for (int i = 0; i < items.Length; i++)
            {
                // Computed once per event rather than twice per comparison: this is a switch over
                // event-type strings, and a full match is ~36,000 events, which is over a million
                // string comparisons if it is left inside the comparator.
                priorities[i] = ReplayPayloadConversions.GetEventPriority(items[i].Type);
                if (i > 0 && alreadyOrdered)
                {
                    alreadyOrdered = items[i - 1].Tick < items[i].Tick ||
                        (items[i - 1].Tick == items[i].Tick && priorities[i - 1] <= priorities[i]);
                }
            }

            // Chunks are written and read back in tick order, so a freshly loaded recording is
            // normally already sorted and the whole pass can be skipped.
            if (alreadyOrdered)
            {
                return;
            }

            // Array.Sort is unstable, so the original index is the final tiebreaker.
            int[] order = new int[items.Length];
            for (int i = 0; i < order.Length; i++)
            {
                order[i] = i;
            }

            Array.Sort(order, delegate(int left, int right)
            {
                int tickCompare = items[left].Tick.CompareTo(items[right].Tick);
                if (tickCompare != 0)
                {
                    return tickCompare;
                }

                int priorityCompare = priorities[left].CompareTo(priorities[right]);
                return priorityCompare != 0 ? priorityCompare : left.CompareTo(right);
            });

            ordered.Clear();
            for (int i = 0; i < order.Length; i++)
            {
                ordered.Add(items[order[i]]);
            }
        }

        private void RebuildFrameIndex()
        {
            this.frameTicks.Clear();
            this.frames.Clear();
            this.lifecycleTicks.Clear();
            this.IndexEventRange(0);
        }

        private void IndexEventRange(int firstIndex)
        {
            for (int i = firstIndex; i < this.events.Count; i++)
            {
                ReplayEventDto replayEvent = this.events[i];
                if (ReplayPayloadConversions.IsLifecycleEvent(replayEvent.Type) &&
                    (this.lifecycleTicks.Count == 0 || this.lifecycleTicks[this.lifecycleTicks.Count - 1] != replayEvent.Tick))
                {
                    this.lifecycleTicks.Add(replayEvent.Tick);
                }

                if (replayEvent.Type != "TransformFrame")
                {
                    continue;
                }

                TransformFramePayload frame = replayEvent.Payload as TransformFramePayload;
                if (frame == null)
                {
                    continue;
                }

                // One frame per tick; a duplicate would only come from a malformed file.
                if (this.frameTicks.Count > 0 && this.frameTicks[this.frameTicks.Count - 1] == replayEvent.Tick)
                {
                    this.frames[this.frames.Count - 1] = frame;
                    continue;
                }

                this.frameTicks.Add(replayEvent.Tick);
                this.frames.Add(frame);
            }
        }

        private bool StartAt(int fromTick)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer || this.events.Count == 0)
            {
                return false;
            }

            this.DespawnWorld();
            this.eventCursor = 0;
            fromTick = Mathf.Clamp(fromTick, this.MapMinTick, this.MapMaxTick);

            this.seekPlayers.Clear();
            this.seekBodies.Clear();
            this.seekSticks.Clear();
            this.seekPucks.Clear();
            while (this.eventCursor < this.events.Count && this.events[this.eventCursor].Tick < fromTick)
            {
                this.CollectSurvivors(this.events[this.eventCursor]);
                this.eventCursor++;
            }

            this.SpawnSurvivors();
            this.playhead = fromTick;
            this.isRunning = true;
            this.isPaused = false;
            this.ApplyEventsThrough(fromTick);
            this.ApplyLatestTransformsThrough(fromTick);
            return true;
        }

        public void AppendSession(ReplaySessionData additional)
        {
            if (additional == null || additional.Events == null || additional.Events.Count == 0)
            {
                return;
            }

            // Lazily loaded chunks only ever cover ticks later than everything already held, so
            // the new events are ordered on their own and appended -- re-sorting the whole list
            // on every chunk load would grow quadratically over a long replay.
            List<ReplayEventDto> appended = new List<ReplayEventDto>(additional.Events.Count);
            for (int i = 0; i < additional.Events.Count; i++)
            {
                if (additional.Events[i] != null)
                {
                    appended.Add(additional.Events[i]);
                }
            }

            if (appended.Count == 0)
            {
                return;
            }

            SortEvents(appended);
            int firstAppended = this.events.Count;
            this.events.AddRange(appended);

            // Only the tail is new, so the indexes are extended rather than rebuilt.
            this.IndexEventRange(firstAppended);
        }

        public void SetEndTick(int endTick)
        {
            this.endTick = endTick;
        }

        public void Stop()
        {
            if (this.isRunning)
            {
                this.DespawnWorld();
            }

            this.isRunning = false;
            this.isPaused = false;
            this.playbackSpeed = 1f;
            this.playhead = 0d;
            this.endTick = 0;
            this.eventCursor = 0;
            this.fullSession = null;
            this.events = new List<ReplayEventDto>();
            this.frameTicks.Clear();
            this.frames.Clear();
            this.lifecycleTicks.Clear();
            this.seekPlayers.Clear();
            this.seekBodies.Clear();
            this.seekSticks.Clear();
            this.seekPucks.Clear();
        }

        public void SetPaused(bool paused)
        {
            this.isPaused = paused;
        }

        public void SetPlaybackSpeed(float speed)
        {
            // Mathf.Clamp passes NaN straight through (both comparisons are false), and a NaN
            // playhead can never be clamped back into range, so playback would stop dead with no
            // error anywhere.
            this.playbackSpeed = float.IsNaN(speed) ? 1f : Mathf.Clamp(speed, 0.1f, 5f);
        }

        public void SetVisibleTick(int tick)
        {
            int clamped = Mathf.Clamp(tick, this.MapMinTick, this.MapMaxTick);

            // Going backwards has to take the event cursor with it, or the per-tick state carried
            // by the events in between -- stamina, speed, the sprint/slide flags, look input -- is
            // consumed once and never applied again when the playhead crosses those ticks a second
            // time, leaving the skater posed from whenever the last surviving write happened to be.
            if (clamped < this.VisibleTick)
            {
                this.eventCursor = this.FirstEventIndexAfterTick(clamped);
            }

            this.playhead = clamped;
        }

        private int FirstEventIndexAfterTick(int tick)
        {
            int low = 0;
            int high = this.events.Count - 1;
            int result = this.events.Count;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (this.events[mid].Tick > tick)
                {
                    result = mid;
                    high = mid - 1;
                }
                else
                {
                    low = mid + 1;
                }
            }

            return result;
        }

        public void RunImmediateThrough(int targetTick)
        {
            this.RunImmediateThrough(targetTick, int.MaxValue);
        }

        // maxTicks is the legacy engine's per-frame work cap; applying events here costs one pass
        // over the events in the range regardless of how many ticks that spans, so it is accepted
        // for interface compatibility and ignored.
        public void RunImmediateThrough(int targetTick, int maxTicks)
        {
            if (!this.isRunning)
            {
                return;
            }

            targetTick = Mathf.Clamp(targetTick, this.MapMinTick, this.MapMaxTick);
            if (targetTick < this.VisibleTick)
            {
                return;
            }

            this.ApplyEventsThrough(targetTick);
            this.playhead = targetTick;
        }

        public void Advance()
        {
            if (!this.isRunning)
            {
                return;
            }

            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
            {
                return;
            }

            // The playhead never goes past the newest tick that has data. Whether sitting there
            // means "the end" or "waiting for the next chunk" is the only thing endTick decides --
            // it is the header's total tick count, which is one past the last recorded tick, so it
            // is compared against rather than used as a destination.
            int loadedTick = this.MapMaxTick;
            bool moreToLoad = this.endTick > 0 && loadedTick < this.endTick - 1;
            if (!this.isPaused)
            {
                // Unscaled on purpose, matching how the mod drives its recorder and playback tick:
                // a replay's speed is the viewer's setting and should not follow Time.timeScale,
                // which the game moves for its own slow-motion goal replays.
                this.playhead += Time.unscaledDeltaTime * this.tickRate * this.playbackSpeed;
                if (this.playhead >= loadedTick)
                {
                    this.playhead = loadedTick;
                    if (!moreToLoad)
                    {
                        // Hold on the last tick rather than tearing the viewer down.
                        this.isPaused = true;
                    }
                }

                this.ApplyEventsThrough(this.VisibleTick);
            }

            try
            {
                this.RenderPlayhead(this.isPaused);
            }
            catch (Exception exception)
            {
                // Posing runs every frame, so letting it escape would also stop lazy chunk loading,
                // game-state playback and the cosmetics hook for as long as it kept failing.
                if (!this.renderFailureLogged)
                {
                    this.renderFailureLogged = true;
                    ReplayModLog.Warning("Replay pose update failed: " + exception);
                }
            }
        }

        private void ApplyEventsThrough(int targetTick)
        {
            int applied = 0;
            while (this.eventCursor < this.events.Count && this.events[this.eventCursor].Tick <= targetTick)
            {
                ReplayEventDto replayEvent = this.events[this.eventCursor];
                this.eventCursor++;
                this.ApplyEvent(replayEvent);
                if (++applied > MaxEventsPerAdvance)
                {
                    ReplayModLog.Warning("Replay event application hit its safety limit; stopping this batch early.");
                    break;
                }
            }
        }

        private void ApplyEvent(ReplayEventDto replayEvent)
        {
            try
            {
                switch (replayEvent.Type)
                {
                    case "InitialSnapshot":
                        this.ApplyInitialSnapshot(replayEvent.Payload as InitialSnapshotPayload);
                        break;
                    case "PlayerSpawned":
                        this.SpawnPlayer(GetLifecyclePlayer(replayEvent.Payload));
                        break;
                    case "PlayerDespawned":
                        this.DespawnPlayer(GetLifecyclePlayer(replayEvent.Payload));
                        break;
                    case "PlayerBodySpawned":
                        this.SpawnBody(replayEvent.Payload as BodyLifecyclePayload);
                        break;
                    case "PlayerBodyDespawned":
                        this.DespawnBody(replayEvent.Payload as BodyLifecyclePayload);
                        break;
                    case "StickSpawned":
                        this.SpawnStick(replayEvent.Payload as StickSnapshotPayload);
                        break;
                    case "StickDespawned":
                        this.DespawnStick(replayEvent.Payload as StickSnapshotPayload);
                        break;
                    case "PuckSpawned":
                        this.SpawnPuck(ToPuckSnapshot(replayEvent.Payload));
                        break;
                    case "PuckDespawned":
                        this.DespawnPuck(ToPuckSnapshot(replayEvent.Payload));
                        break;
                    case "TransformFrame":
                        this.ApplyBodyStateAndInput(replayEvent.Payload as TransformFramePayload);
                        break;

                    // "PlayerState" is deliberately absent. Identity and stats -- team, role,
                    // username, number, goals, customization -- are applied to the live replay
                    // players by ReplayGameStatePlaybackService every frame, on both engines, and
                    // handling it here as well would just write the same values twice. What this
                    // engine has to get right is the part that service cannot fix after the fact:
                    // the body and stick prefabs, which are chosen once at spawn. See SpawnBody.
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Replay event '" + replayEvent.Type + "' failed at tick " + replayEvent.Tick + ": " + exception.Message);
            }
        }

        private void ApplyInitialSnapshot(InitialSnapshotPayload snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            for (int i = 0; i < snapshot.Players.Count; i++)
            {
                this.SpawnPlayer(snapshot.Players[i]);
            }

            for (int i = 0; i < snapshot.PlayerBodies.Count; i++)
            {
                this.SpawnBody(snapshot.PlayerBodies[i]);
            }

            for (int i = 0; i < snapshot.Sticks.Count; i++)
            {
                this.SpawnStick(snapshot.Sticks[i]);
            }

            for (int i = 0; i < snapshot.Pucks.Count; i++)
            {
                this.SpawnPuck(snapshot.Pucks[i]);
            }

            for (int i = 0; i < snapshot.PlayerInputs.Count; i++)
            {
                this.ApplyPlayerInput(snapshot.PlayerInputs[i]);
            }
        }

        // ---- survivor collection (seeking) --------------------------------------------------

        private void CollectSurvivors(ReplayEventDto replayEvent)
        {
            switch (replayEvent.Type)
            {
                case "InitialSnapshot":
                {
                    InitialSnapshotPayload snapshot = replayEvent.Payload as InitialSnapshotPayload;
                    if (snapshot == null)
                    {
                        break;
                    }

                    for (int i = 0; i < snapshot.Players.Count; i++)
                    {
                        this.RememberPlayer(snapshot.Players[i]);
                    }

                    for (int i = 0; i < snapshot.PlayerBodies.Count; i++)
                    {
                        this.RememberBody(snapshot.PlayerBodies[i]);
                    }

                    for (int i = 0; i < snapshot.Sticks.Count; i++)
                    {
                        this.RememberStick(snapshot.Sticks[i]);
                    }

                    for (int i = 0; i < snapshot.Pucks.Count; i++)
                    {
                        this.RememberPuck(snapshot.Pucks[i]);
                    }

                    break;
                }

                case "PlayerSpawned":
                case "PlayerState":
                    this.RememberPlayer(GetLifecyclePlayer(replayEvent.Payload));
                    break;

                case "PlayerDespawned":
                {
                    PlayerSnapshotPayload player = GetLifecyclePlayer(replayEvent.Payload);
                    if (player != null)
                    {
                        this.seekPlayers.Remove(player.OwnerClientId);
                        this.seekBodies.Remove(player.OwnerClientId);
                        this.seekSticks.Remove(player.OwnerClientId);
                    }

                    break;
                }

                case "PlayerBodySpawned":
                    this.RememberBody(replayEvent.Payload as BodyLifecyclePayload);
                    break;

                case "PlayerBodyDespawned":
                {
                    BodyLifecyclePayload body = replayEvent.Payload as BodyLifecyclePayload;
                    if (body != null)
                    {
                        this.seekBodies.Remove(body.OwnerClientId);
                    }

                    break;
                }

                case "StickSpawned":
                    this.RememberStick(replayEvent.Payload as StickSnapshotPayload);
                    break;

                case "StickDespawned":
                {
                    StickSnapshotPayload stick = replayEvent.Payload as StickSnapshotPayload;
                    if (stick != null)
                    {
                        this.seekSticks.Remove(stick.OwnerClientId);
                    }

                    break;
                }

                case "PuckSpawned":
                    this.RememberPuck(ToPuckSnapshot(replayEvent.Payload));
                    break;

                case "PuckDespawned":
                {
                    PuckSnapshotPayload puck = ToPuckSnapshot(replayEvent.Payload);
                    if (puck != null)
                    {
                        this.seekPucks.Remove(puck.NetworkObjectId);
                    }

                    break;
                }
            }
        }

        private void RememberPlayer(PlayerSnapshotPayload player)
        {
            if (player != null)
            {
                this.seekPlayers[player.OwnerClientId] = player;
            }
        }

        private void RememberBody(BodyLifecyclePayload body)
        {
            if (body == null)
            {
                return;
            }

            this.RememberPlayer(body.Player);
            this.seekBodies[body.OwnerClientId] = body;
        }

        private void RememberStick(StickSnapshotPayload stick)
        {
            if (stick != null)
            {
                this.seekSticks[stick.OwnerClientId] = stick;
            }
        }

        private void RememberPuck(PuckSnapshotPayload puck)
        {
            if (puck != null)
            {
                this.seekPucks[puck.NetworkObjectId] = puck;
            }
        }

        private void SpawnSurvivors()
        {
            foreach (PlayerSnapshotPayload player in this.seekPlayers.Values)
            {
                this.SpawnPlayer(player);
            }

            foreach (BodyLifecyclePayload body in this.seekBodies.Values)
            {
                this.SpawnBody(body);
            }

            foreach (StickSnapshotPayload stick in this.seekSticks.Values)
            {
                this.SpawnStick(stick);
            }

            foreach (PuckSnapshotPayload puck in this.seekPucks.Values)
            {
                this.SpawnPuck(puck);
            }

            this.seekPlayers.Clear();
            this.seekBodies.Clear();
            this.seekSticks.Clear();
            this.seekPucks.Clear();
        }

        // ---- spawning ------------------------------------------------------------------------

        private void SpawnPlayer(PlayerSnapshotPayload snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            // A destroyed Unity object is not null by reference, so ContainsKey alone would leave a
            // dead entry blocking this player from ever coming back.
            Player existing;
            if (this.playersByRecordedClientId.TryGetValue(snapshot.OwnerClientId, out existing) && existing != null)
            {
                return;
            }

            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null)
            {
                return;
            }

            playerManager.Server_SpawnPlayer(
                snapshot.OwnerClientId,
                ReplayPayloadConversions.BuildGameState(snapshot),
                ReplayPayloadConversions.BuildCustomizationState(snapshot),
                ReplayPayloadConversions.ParseEnum(snapshot.Handedness, PlayerHandedness.Right),
                snapshot.SteamId ?? string.Empty,
                snapshot.Username ?? string.Empty,
                snapshot.Number,
                snapshot.PatreonLevel,
                snapshot.AdminLevel,
                snapshot.IsMuted,
                true);

            // Replay players are owned by recordedClientId + 1337; the manager's lookup is the only
            // way back to the instance, and it allocates, so the result is cached for the whole
            // playback rather than re-queried per entity per frame.
            Player player = playerManager.GetReplayPlayerByClientId(snapshot.OwnerClientId);
            if (player != null)
            {
                this.playersByRecordedClientId[snapshot.OwnerClientId] = player;
            }
        }

        private void DespawnPlayer(PlayerSnapshotPayload snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            Player player;
            if (!this.playersByRecordedClientId.TryGetValue(snapshot.OwnerClientId, out player))
            {
                return;
            }

            this.playersByRecordedClientId.Remove(snapshot.OwnerClientId);
            if (player == null)
            {
                return;
            }

            if (player.PlayerBody != null)
            {
                player.Server_DespawnPlayerBody();
            }

            if (player.Stick != null)
            {
                player.Server_DespawnStick();
            }

            if (player.NetworkObject != null && player.NetworkObject.IsSpawned)
            {
                player.NetworkObject.Despawn();
            }
        }

        private void SpawnBody(BodyLifecyclePayload body)
        {
            if (body == null)
            {
                return;
            }

            this.SpawnPlayer(body.Player);
            Player player = this.GetPlayer(body.OwnerClientId);
            if (player == null)
            {
                return;
            }

            if (player.PlayerBody != null)
            {
                player.Server_DespawnPlayerBody();
            }

            // The player's state is re-stamped from the body event before the body is spawned,
            // exactly as the game's own replay player does. It matters for more than tidiness:
            // Server_SpawnPlayerBody and Server_SpawnStick pick the attacker or goalie prefab from
            // player.Role, so a player whose PlayerSpawned event predates them picking a position
            // would otherwise be replayed as an attacker for the rest of the match, with no leg
            // pads and no jersey (customization is skipped while Team is None).
            if (body.Player != null)
            {
                player.GameState.Value = ReplayPayloadConversions.BuildGameState(body.Player);
                player.CustomizationState.Value = ReplayPayloadConversions.BuildCustomizationState(body.Player);
                player.Username.Value = new FixedString32Bytes(body.Player.Username ?? string.Empty);
                player.Number.Value = body.Player.Number;
            }

            player.Server_SpawnPlayerBody(
                ReplayPayloadConversions.ToVector3(body.Position),
                ReplayPayloadConversions.ToQuaternion(body.Rotation),
                player.Role);
            ReplayKinematicCompat.EnsureDrivenExternally(player.PlayerBody, "player body");
        }

        private void DespawnBody(BodyLifecyclePayload body)
        {
            if (body == null)
            {
                return;
            }

            Player player = this.GetPlayer(body.OwnerClientId);
            if (player != null && player.PlayerBody != null)
            {
                player.Server_DespawnPlayerBody();
            }
        }

        private void SpawnStick(StickSnapshotPayload stick)
        {
            if (stick == null)
            {
                return;
            }

            Player player = this.GetPlayer(stick.OwnerClientId);
            if (player == null)
            {
                return;
            }

            if (player.Stick != null)
            {
                player.Server_DespawnStick();
            }

            player.Server_SpawnStick(
                ReplayPayloadConversions.ToVector3(stick.Position),
                ReplayPayloadConversions.ToQuaternion(stick.Rotation),
                player.Role);
            ReplayKinematicCompat.EnsureDrivenExternally(player.Stick, "stick");
        }

        private void DespawnStick(StickSnapshotPayload stick)
        {
            if (stick == null)
            {
                return;
            }

            Player player = this.GetPlayer(stick.OwnerClientId);
            if (player != null && player.Stick != null)
            {
                player.Server_DespawnStick();
            }
        }

        private void SpawnPuck(PuckSnapshotPayload snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            Puck existing;
            if (this.pucksByRecordedNetworkObjectId.TryGetValue(snapshot.NetworkObjectId, out existing) && existing != null)
            {
                return;
            }

            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            if (puckManager == null)
            {
                return;
            }

            Vector3 position = ReplayPayloadConversions.ToVector3(snapshot.Position);
            Quaternion rotation = ReplayPayloadConversions.ToQuaternion(snapshot.Rotation);
            Puck puck = puckManager.Server_SpawnPuck(position, rotation, true);
            if (puck == null)
            {
                return;
            }

            // The recorded id is the mod's handle for this puck; the live one is whatever the
            // server just assigned, so the two are paired here rather than looked up later.
            this.pucksByRecordedNetworkObjectId[snapshot.NetworkObjectId] = puck;
            ReplayKinematicCompat.EnsureDrivenExternally(puck, "puck");
            NativeReplayPlaybackService.ApplyTransformAndRigidbody(puck.transform, puck.Rigidbody, position, rotation);
        }

        private void DespawnPuck(PuckSnapshotPayload snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            Puck puck;
            if (!this.pucksByRecordedNetworkObjectId.TryGetValue(snapshot.NetworkObjectId, out puck))
            {
                return;
            }

            this.pucksByRecordedNetworkObjectId.Remove(snapshot.NetworkObjectId);
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            if (puck != null && puckManager != null)
            {
                puckManager.Server_DespawnPuck(puck);
            }
        }

        private void DespawnWorld()
        {
            this.playersByRecordedClientId.Clear();
            this.pucksByRecordedNetworkObjectId.Clear();

            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager != null)
            {
                foreach (Player replayPlayer in playerManager.GetReplayPlayers())
                {
                    if (replayPlayer == null)
                    {
                        continue;
                    }

                    if (replayPlayer.PlayerBody != null)
                    {
                        replayPlayer.Server_DespawnPlayerBody();
                    }

                    if (replayPlayer.Stick != null)
                    {
                        replayPlayer.Server_DespawnStick();
                    }

                    if (replayPlayer.NetworkObject != null && replayPlayer.NetworkObject.IsSpawned)
                    {
                        replayPlayer.NetworkObject.Despawn();
                    }
                }
            }

            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            if (puckManager != null)
            {
                foreach (Puck replayPuck in puckManager.GetReplayPucks())
                {
                    if (replayPuck != null)
                    {
                        puckManager.Server_DespawnPuck(replayPuck);
                    }
                }
            }
        }

        private Player GetPlayer(ulong recordedClientId)
        {
            Player player;
            if (this.playersByRecordedClientId.TryGetValue(recordedClientId, out player) && player != null)
            {
                return player;
            }

            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            player = playerManager != null ? playerManager.GetReplayPlayerByClientId(recordedClientId) : null;
            if (player != null)
            {
                this.playersByRecordedClientId[recordedClientId] = player;
            }

            return player;
        }

        // ---- posing --------------------------------------------------------------------------

        // Body stamina/speed/flags and stick/look input are per-tick state, not motion, so they are
        // applied when their tick is crossed rather than interpolated with the transforms.
        private void ApplyBodyStateAndInput(TransformFramePayload frame)
        {
            if (frame == null)
            {
                return;
            }

            for (int i = 0; i < frame.PlayerBodies.Count; i++)
            {
                PlayerBodyTransformPayload body = frame.PlayerBodies[i];
                Player player = this.GetPlayer(body.OwnerClientId);
                if (player == null || player.PlayerBody == null)
                {
                    continue;
                }

                player.PlayerBody.Stamina.Value = body.Stamina;
                player.PlayerBody.Speed.Value = body.Speed;
                player.PlayerBody.IsSprinting.Value = body.IsSprinting;
                player.PlayerBody.IsSliding.Value = body.IsSliding;
                player.PlayerBody.IsStopping.Value = body.IsStopping;
                player.PlayerBody.IsExtendedLeft.Value = body.IsExtendedLeft;
                player.PlayerBody.IsExtendedRight.Value = body.IsExtendedRight;
            }

            for (int i = 0; i < frame.PlayerInputs.Count; i++)
            {
                this.ApplyPlayerInput(frame.PlayerInputs[i]);
            }
        }

        private void ApplyPlayerInput(PlayerInputPayload input)
        {
            if (input == null)
            {
                return;
            }

            Player player = this.GetPlayer(input.OwnerClientId);
            PlayerInput playerInput = player != null ? player.PlayerInput : null;
            if (playerInput == null)
            {
                return;
            }

            Vector2 lookAngle = ReplayPayloadConversions.ToVector2(input.LookAngleInput);
            playerInput.LookAngleInput.ClientValue = lookAngle;
            playerInput.LookAngleInput.ServerValue = lookAngle;
            playerInput.BladeAngleInput.ClientValue = input.BladeAngleInput;
            playerInput.BladeAngleInput.ServerValue = input.BladeAngleInput;
            playerInput.TrackInput.ClientValue = input.TrackInput;
            playerInput.TrackInput.ServerValue = input.TrackInput;
            playerInput.LookInput.ClientValue = input.LookInput;
            playerInput.LookInput.ServerValue = input.LookInput;
        }

        // Pose everything for the current continuous playhead, blending between the recorded frames
        // either side of it.
        private void RenderPlayhead(bool forceMeshPoses)
        {
            int index = this.FrameIndexAtOrBefore(this.VisibleTick);
            if (index < 0)
            {
                return;
            }

            TransformFramePayload current = this.frames[index];
            TransformFramePayload next = null;
            float fraction = 0f;

            if (index + 1 < this.frames.Count)
            {
                int fromTick = this.frameTicks[index];
                int toTick = this.frameTicks[index + 1];
                // Blending across a spawn or despawn would mix poses of objects that do not both
                // exist for the whole span, so those spans are stepped instead.
                if (toTick > fromTick && !this.HasLifecycleEventsBetween(fromTick, toTick))
                {
                    next = this.frames[index + 1];
                    fraction = Mathf.Clamp01((float)((this.playhead - fromTick) / (toTick - fromTick)));
                }
            }

            this.ApplyFrame(current, next, fraction, forceMeshPoses);
        }

        private int FrameIndexAtOrBefore(int tick)
        {
            int low = 0;
            int high = this.frameTicks.Count - 1;
            int result = -1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (this.frameTicks[mid] <= tick)
                {
                    result = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            return result;
        }

        private void ApplyFrame(TransformFramePayload current, TransformFramePayload next, float fraction, bool forceMeshPoses)
        {
            if (current == null)
            {
                return;
            }

            for (int i = 0; i < current.PlayerBodies.Count; i++)
            {
                PlayerBodyTransformPayload body = current.PlayerBodies[i];
                Player player = this.GetPlayer(body.OwnerClientId);
                if (player == null || player.PlayerBody == null)
                {
                    continue;
                }

                Vector3 position = ReplayPayloadConversions.ToVector3(body.Position);
                Quaternion rotation = ReplayPayloadConversions.ToQuaternion(body.Rotation);
                PlayerBodyTransformPayload nextBody = FindBody(next, body.OwnerClientId);
                if (nextBody != null)
                {
                    position = Vector3.Lerp(position, ReplayPayloadConversions.ToVector3(nextBody.Position), fraction);
                    rotation = Quaternion.Slerp(rotation, ReplayPayloadConversions.ToQuaternion(nextBody.Rotation), fraction);
                }

                NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.PlayerBody.transform, player.PlayerBody.Rigidbody, position, rotation);
            }

            for (int i = 0; i < current.Sticks.Count; i++)
            {
                StickTransformPayload stick = current.Sticks[i];
                Player player = this.GetPlayer(stick.OwnerClientId);
                if (player == null || player.Stick == null)
                {
                    continue;
                }

                Vector3 position = ReplayPayloadConversions.ToVector3(stick.Position);
                Quaternion rotation = ReplayPayloadConversions.ToQuaternion(stick.Rotation);
                StickTransformPayload nextStick = FindStick(next, stick.OwnerClientId);
                if (nextStick != null)
                {
                    position = Vector3.Lerp(position, ReplayPayloadConversions.ToVector3(nextStick.Position), fraction);
                    rotation = Quaternion.Slerp(rotation, ReplayPayloadConversions.ToQuaternion(nextStick.Rotation), fraction);
                }

                NativeReplayPlaybackService.ApplyTransformAndRigidbody(player.Stick.transform, player.Stick.Rigidbody, position, rotation);
            }

            for (int i = 0; i < current.Pucks.Count; i++)
            {
                PuckTransformPayload puckMove = current.Pucks[i];
                Puck puck;
                if (!this.pucksByRecordedNetworkObjectId.TryGetValue(puckMove.NetworkObjectId, out puck) || puck == null)
                {
                    continue;
                }

                Vector3 position = ReplayPayloadConversions.ToVector3(puckMove.Position);
                Quaternion rotation = ReplayPayloadConversions.ToQuaternion(puckMove.Rotation);
                PuckTransformPayload nextPuck = FindPuck(next, puckMove.NetworkObjectId);
                if (nextPuck != null)
                {
                    position = Vector3.Lerp(position, ReplayPayloadConversions.ToVector3(nextPuck.Position), fraction);
                    rotation = Quaternion.Slerp(rotation, ReplayPayloadConversions.ToQuaternion(nextPuck.Rotation), fraction);
                }

                NativeReplayPlaybackService.ApplyTransformAndRigidbody(puck.transform, puck.Rigidbody, position, rotation);
            }

            // While playing, PlayerBody.FixedUpdate keeps the mesh following the body on its own;
            // it only has to be forced when the mod has moved everything without the game having
            // a chance to react -- a paused frame or a seek.
            if (forceMeshPoses)
            {
                NativeReplayPlaybackService.ForceReplayPlayerMeshPoses();
            }
        }

        private static PlayerBodyTransformPayload FindBody(TransformFramePayload frame, ulong ownerClientId)
        {
            if (frame == null)
            {
                return null;
            }

            for (int i = 0; i < frame.PlayerBodies.Count; i++)
            {
                if (frame.PlayerBodies[i].OwnerClientId == ownerClientId)
                {
                    return frame.PlayerBodies[i];
                }
            }

            return null;
        }

        private static StickTransformPayload FindStick(TransformFramePayload frame, ulong ownerClientId)
        {
            if (frame == null)
            {
                return null;
            }

            for (int i = 0; i < frame.Sticks.Count; i++)
            {
                if (frame.Sticks[i].OwnerClientId == ownerClientId)
                {
                    return frame.Sticks[i];
                }
            }

            return null;
        }

        private static PuckTransformPayload FindPuck(TransformFramePayload frame, ulong networkObjectId)
        {
            if (frame == null)
            {
                return null;
            }

            for (int i = 0; i < frame.Pucks.Count; i++)
            {
                if (frame.Pucks[i].NetworkObjectId == networkObjectId)
                {
                    return frame.Pucks[i];
                }
            }

            return null;
        }

        public void ApplyLatestTransformsThrough(int targetTick)
        {
            int index = this.FrameIndexAtOrBefore(targetTick);
            if (index < 0)
            {
                return;
            }

            this.ApplyFrame(this.frames[index], null, 0f, true);
        }

        // Nothing to enforce: Advance() re-poses every replay object from the recording on every
        // frame, paused included, so a paused object is already being held in place.
        public void EnforcePausedSnapshots()
        {
        }

        // Interpolation is inherent to this engine -- see RenderPlayhead -- rather than a separate
        // pass bolted on for slow motion.
        public void ApplyInterFrameInterpolation()
        {
        }

        public bool HasLifecycleEventsBetween(int lowerExclusiveTick, int upperInclusiveTick)
        {
            int index = this.FirstLifecycleIndexAfter(lowerExclusiveTick);
            return index < this.lifecycleTicks.Count && this.lifecycleTicks[index] <= upperInclusiveTick;
        }

        private int FirstLifecycleIndexAfter(int tick)
        {
            int low = 0;
            int high = this.lifecycleTicks.Count - 1;
            int result = this.lifecycleTicks.Count;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (this.lifecycleTicks[mid] > tick)
                {
                    result = mid;
                    high = mid - 1;
                }
                else
                {
                    low = mid + 1;
                }
            }

            return result;
        }

        private static PlayerSnapshotPayload GetLifecyclePlayer(object payload)
        {
            PlayerLifecyclePayload lifecycle = payload as PlayerLifecyclePayload;
            if (lifecycle != null)
            {
                return lifecycle.Player;
            }

            return payload as PlayerSnapshotPayload;
        }

        // PuckSpawned/PuckDespawned are written as PuckLifecyclePayload during a match and as
        // PuckSnapshotPayload inside a snapshot; both carry the same three fields.
        private static PuckSnapshotPayload ToPuckSnapshot(object payload)
        {
            PuckSnapshotPayload snapshot = payload as PuckSnapshotPayload;
            if (snapshot != null)
            {
                return snapshot;
            }

            PuckLifecyclePayload lifecycle = payload as PuckLifecyclePayload;
            if (lifecycle == null)
            {
                return null;
            }

            return new PuckSnapshotPayload
            {
                NetworkObjectId = lifecycle.NetworkObjectId,
                Position = lifecycle.Position,
                Rotation = lifecycle.Rotation
            };
        }
    }
}
