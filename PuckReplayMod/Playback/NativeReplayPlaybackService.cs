using System;
using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using Unity.Netcode;
using UnityEngine;

namespace PuckReplayMod
{
    public class NativeReplayPlaybackService
    {
        private const ulong ReplayOwnerClientIdOffset = 1337UL;
        private const int MaxFastForwardSeekTicks = 3000;
        private const int LazyLoadAheadSeconds = 30;
        private const int LazyLoadWindowSeconds = 120;
        internal static readonly Vector3 ReplaySpectatorSpawnPosition = new Vector3(0f, 6f, 0f);
        internal static readonly Quaternion ReplaySpectatorSpawnRotation = Quaternion.Euler(22f, 0f, 0f);

        private readonly IReplayEngine engine;
        private readonly ReplayModSettings settings;
        private readonly ReplayGameStatePlaybackService gameStatePlayback;
        private readonly ToasterReskinCompatibility toasterReskinCompatibility = new ToasterReskinCompatibility();
        private readonly List<CameraTargetTimelineEvent> cameraTargetTimeline = new List<CameraTargetTimelineEvent>();

        private ReplaySessionData currentSession;
        private string currentFilePath;
        private ReplayChunkedFileIndex currentChunkedIndex;
        private bool isLazyChunkPlayback;
        private int lazyLoadedThroughTick;
        private int currentTickRate = 30;
        private bool replaySpectatorCameraAdjusted;
        private ReplayPlaybackCameraMode cameraMode = ReplayPlaybackCameraMode.Free;
        private ulong? cameraTargetClientId;
        private ulong? hiddenFirstPersonTargetClientId;
        private PlayerBody hiddenFirstPersonTargetBody;
        private readonly List<RendererVisibilityState> hiddenFirstPersonRenderers = new List<RendererVisibilityState>();
        private bool firstPersonCameraSmoothingInitialized;
        private ulong? firstPersonCameraSmoothingTargetClientId;
        private Quaternion firstPersonCameraSmoothedRotation = Quaternion.identity;
        private Mod compAdjustEnabledForSession;
        private ushort activeSessionPort;
        private bool sessionFailureListenersRegistered;
        private bool sessionStartPending;
        private int sessionStartFrame;
        private string sessionStartFailureReason;
        private Action<Dictionary<string, object>> transportFailureListener;
        private Action<Dictionary<string, object>> serverStartFailedListener;

        public NativeReplayPlaybackService(ReplayModSettings settings)
        {
            this.settings = settings;
            this.engine = ReplayEngineFactory.Create(settings);
            this.gameStatePlayback = new ReplayGameStatePlaybackService(settings);
        }

        public bool IsPlaying { get; private set; }

        public string CurrentFilePath
        {
            get { return this.currentFilePath; }
        }

        public int CurrentTick
        {
            get { return this.engine.VisibleTick; }
        }

        public bool IsPaused
        {
            get { return this.IsPlaying && this.engine.IsPaused; }
        }

        public float PlaybackSpeed
        {
            get { return this.engine.PlaybackSpeed; }
        }

        public ReplayPlaybackCameraMode CameraMode
        {
            get { return this.cameraMode; }
        }

        public ulong? CameraTargetClientId
        {
            get { return this.cameraTargetClientId; }
        }

        public bool CanPlay
        {
            get
            {
                return NetworkManager.Singleton != null &&
                    NetworkManager.Singleton.IsHost &&
                    NetworkManager.Singleton.ConnectedClientsList != null &&
                    NetworkManager.Singleton.ConnectedClientsList.Count <= 1 &&
                    this.engine.IsAvailable;
            }
        }

        public bool CanStartLocalReplaySession
        {
            get
            {
                return NetworkManager.Singleton != null &&
                    !NetworkManager.Singleton.IsClient &&
                    !NetworkManager.Singleton.IsServer &&
                    NetworkBehaviourSingleton<ServerManager>.Instance != null;
            }
        }

        // Set by the game's own failure events once the practice host fails to come up. Nothing else
        // tells the mod: the transport failure handler clears the client/server role before shutting
        // down, so OnClientStopped/OnServerStopped never fire and the session simply never appears.
        public string SessionStartFailureReason
        {
            get { return this.sessionStartFailureReason; }
        }

        public bool TryStartLocalReplaySession()
        {
            if (!this.CanStartLocalReplaySession)
            {
                return false;
            }

            this.replaySpectatorCameraAdjusted = false;
            this.sessionStartFailureReason = null;

            ServerManager serverManager = NetworkBehaviourSingleton<ServerManager>.Instance;
            if (serverManager == null)
            {
                this.sessionStartFailureReason = "the game's server manager is unavailable";
                return false;
            }

            EnableCompetitiveAdjustmentsForSession();

            ushort port = ReplaySessionPortPicker.PickPort();
            this.activeSessionPort = port;
            this.RegisterSessionFailureListeners();
            this.sessionStartPending = true;
            this.sessionStartFrame = Time.frameCount;

            // StartHost rather than Event_OnPlayClickPractice: the game's practice handler passes the
            // hardcoded 30609, and StartHost overwrites ServerConfig with a fresh object, so the port
            // cannot be injected any earlier. ServerManagerController is the event's only listener on
            // both builds and its handler body is exactly this call, so nothing else is skipped, and
            // ServerManager.StartHost is identical on B1153 and B1213.
            try
            {
                ReplayModLog.Info(port == ReplaySessionPortPicker.DefaultPracticePort
                    ? "Starting local practice session for native replay playback on port " + port + "."
                    : "Practice port " + ReplaySessionPortPicker.DefaultPracticePort +
                        " is not bindable on this machine; starting the local replay session on port " + port + ".");
                serverManager.StartHost(port, "PRACTICE", 1, null, isPublic: false, useVoip: false);
                return true;
            }
            catch (Exception exception)
            {
                // Deliberately no retry through Event_OnPlayClickPractice: that re-enters this same
                // StartHost on the hardcoded port, so it would fail again for the same reason -- and
                // if the first call got as far as Authenticate() before throwing, it would emit a
                // second authentication request and leave the transport pointed at 30609.
                this.sessionStartPending = false;
                this.sessionStartFailureReason = "the practice host could not be started (" + exception.Message + ")";
                ReplayModLog.Warning("Direct practice host start failed: " + exception);
                return false;
            }
        }

        // Competitive Adjustments' Workshop id. Enabling it is what lets CompAdjustDimsApplier put the
        // rink back the size the replay was recorded at.
        private const string CompetitiveAdjustmentsModId = "3689734278";

        // Turns CA on for this playback session only, the same way the game turns a mod on ad-hoc when
        // a server requires it: Enable() without ModManager.SetModStatus, so nothing is written to the
        // user's saved mod status. It reverts by itself -- playback ends with NetworkManager.Shutdown,
        // and ModManagerController re-applies the persisted status on Disconnected.
        //
        // It has to happen before the host starts, not when the first dims event is applied: CA's
        // server-side init is a Harmony postfix on NetworkManager.StartHost, and enabling it after
        // that leaves CA inert for the whole session. The replay is still loading at this point, so
        // whether it actually carries a resize is not yet known -- CompAdjustDimsApplier decides that
        // later, and collapses the rink to vanilla when the recording has no geometry.
        //
        // The server-declares/client-enables route (ServerConfig.mods + ClientRequiredModIds) cannot
        // be used here: a listen host is its own client, so requiring a mod rejects client 0 with
        // MissingMods, and the reconnect state machine that would normally follow has no host-restart
        // path.
        private void EnableCompetitiveAdjustmentsForSession()
        {
            try
            {
                // Asking the domain whether CA's assembly is loaded, rather than checking for a
                // plugin folder called "CompetitiveAdjustments": a local build in a folder named
                // anything else is invisible to GetPluginById, and enabling the Workshop copy
                // alongside it would load CA twice, with two sets of statics and Harmony patches.
                if (CompAdjustDimsApplier.IsCompetitiveAdjustmentsLoaded())
                {
                    return;
                }

                Mod mod = ModManager.GetModById(CompetitiveAdjustmentsModId);
                if (mod == null)
                {
                    // Not installed. Deliberately not subscribed on the user's behalf: the game only
                    // ever does that after they accept a popup warning about executable code, and a
                    // replay file is not a good enough reason to bypass it.
                    return;
                }

                if (mod.IsEnabled)
                {
                    return;
                }

                if (!mod.IsReady)
                {
                    ReplayModLog.Info("Competitive Adjustments is installed but not ready yet; this replay will play on a vanilla rink.");
                    return;
                }

                if (mod.Enable())
                {
                    this.compAdjustEnabledForSession = mod;
                    ReplayModLog.Info("Enabled Competitive Adjustments for this replay session; it is turned off again when playback ends.");
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not enable Competitive Adjustments for the replay session: " + exception.Message);
            }
        }

        // The game's own ad-hoc revert (ModManagerController re-applying the persisted status on
        // Disconnected) only fires if a client actually started and stopped. A practice host that
        // never comes up -- a bind failure, or StartHost quietly doing nothing because the transport
        // was already listening -- would otherwise leave CA enabled and patched in the main menu.
        private void DisableCompetitiveAdjustmentsForSession()
        {
            Mod mod = this.compAdjustEnabledForSession;
            this.compAdjustEnabledForSession = null;
            if (mod == null)
            {
                return;
            }

            try
            {
                if (mod.IsEnabled)
                {
                    mod.Disable();
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not disable Competitive Adjustments after the replay session: " + exception.Message);
            }
        }

        private void RegisterSessionFailureListeners()
        {
            if (this.sessionFailureListenersRegistered)
            {
                return;
            }

            // Cached in fields because RemoveEventListener matches on delegate identity.
            if (this.transportFailureListener == null)
            {
                this.transportFailureListener = this.HandleSessionTransportFailure;
                this.serverStartFailedListener = this.HandleSessionServerStartFailed;
            }

            EventManager.AddEventListener("Event_OnTransportFailure", this.transportFailureListener);
            EventManager.AddEventListener("Event_OnServerStartFailed", this.serverStartFailedListener);
            this.sessionFailureListenersRegistered = true;
        }

        private void UnregisterSessionFailureListeners()
        {
            if (!this.sessionFailureListenersRegistered)
            {
                return;
            }

            // The flag is cleared last: dropping it first would mark the listeners detached even if a
            // removal threw, and EventManager does not de-duplicate, so the next playback would append
            // a second copy that nothing ever removes.
            try
            {
                EventManager.RemoveEventListener("Event_OnTransportFailure", this.transportFailureListener);
                EventManager.RemoveEventListener("Event_OnServerStartFailed", this.serverStartFailedListener);
                this.sessionFailureListenersRegistered = false;
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Failed to detach replay session failure listeners: " + exception.Message);
            }
        }

        // Both events are process-wide and carry no session identity, so they are only believed inside
        // the window between requesting the host and playback actually starting. Without that gate a
        // failure belonging to the previous replay's teardown -- or a genuine mid-playback transport
        // drop much later -- would be reported as this session failing to start.
        private bool IsOurSessionStartFailure()
        {
            // The bind cannot fail in the same frame as the request: StartHost only sets the transport
            // address and then waits on a backend authentication round trip. Anything arriving this
            // frame therefore belongs to the session being torn down, not the one being started.
            return this.sessionStartPending && Time.frameCount != this.sessionStartFrame;
        }

        private void HandleSessionTransportFailure(Dictionary<string, object> message)
        {
            if (!this.IsOurSessionStartFailure() || !string.IsNullOrEmpty(this.sessionStartFailureReason))
            {
                return;
            }

            this.sessionStartFailureReason = "the network transport failed while starting the local replay session on port " + this.activeSessionPort;
        }

        private void HandleSessionServerStartFailed(Dictionary<string, object> message)
        {
            if (!this.IsOurSessionStartFailure())
            {
                return;
            }

            object portValue;
            if (message == null || !message.TryGetValue("port", out portValue) || !(portValue is ushort))
            {
                return;
            }

            ushort port = (ushort)portValue;
            if (port != this.activeSessionPort)
            {
                // Some other host start failed. The port is what identifies ours.
                return;
            }

            // More precise than a bare transport failure, and it names the port, so it overwrites.
            this.sessionStartFailureReason = "the local replay session could not bind port " + port +
                " (the port is in use, or reserved on this machine)";
        }

        public string GetUnavailableReason()
        {
            if (!string.IsNullOrEmpty(this.sessionStartFailureReason))
            {
                return this.sessionStartFailureReason;
            }

            if (NetworkManager.Singleton == null)
            {
                return "network manager is unavailable";
            }

            if (!NetworkManager.Singleton.IsHost)
            {
                return "not in a local host/practice session";
            }

            if (NetworkManager.Singleton.ConnectedClientsList != null && NetworkManager.Singleton.ConnectedClientsList.Count > 1)
            {
                return "local host has connected clients";
            }

            if (!this.engine.IsAvailable)
            {
                return this.engine.UnavailableReason;
            }

            return "unknown";
        }

        public bool TryPlay(ReplaySessionData session, string filePath)
        {
            if (!this.CanPlay)
            {
                return false;
            }

            // CanPlay requires IsHost, so the practice host is up: anything that fails from here on is
            // a mid-session problem, not a failed start, and must not be reported as one.
            this.sessionStartPending = false;
            this.currentSession = session;
            this.currentChunkedIndex = this.TryLoadChunkedIndex(filePath);
            this.isLazyChunkPlayback = session != null && session.IsLazyChunkRange && this.currentChunkedIndex != null;
            this.lazyLoadedThroughTick = this.isLazyChunkPlayback ? Math.Max(0, session.LazyLoadedThroughTick) : this.GetSessionTotalTicks(session);
            this.currentTickRate = session != null && session.Header != null ? Math.Max(1, session.Header.TickRate) : 30;
            this.BuildCameraTargetRoster(session);
            this.EnsureCameraTarget();

            // Loaded and validated before the practice session is torn down: a recording with
            // nothing playable in it has to fail with the scene still intact.
            if (!this.engine.TryLoad(session, this.currentTickRate, true))
            {
                throw new InvalidOperationException("Replay has no native events to play.");
            }

            this.replaySpectatorCameraAdjusted = false;
            this.engine.Suspend();
            this.PrepareSceneForReplay();
            this.currentFilePath = filePath;
            this.IsPlaying = this.engine.Begin(0);
            this.engine.SetEndTick(this.GetPlayableMaxTick());
            if (this.IsPlaying)
            {
                this.gameStatePlayback.Start(session);
                this.gameStatePlayback.ApplyThrough(this.CurrentTick);
                ReplayGameStatePlaybackService.EnsureReplayObjectsOnMinimap();
                this.toasterReskinCompatibility.StartPlayback();
            }

            return this.IsPlaying;
        }

        public void Tick()
        {
            if (!this.IsPlaying)
            {
                return;
            }

            this.engine.Advance();
            if (!this.engine.IsRunning)
            {
                this.IsPlaying = false;
                this.gameStatePlayback.Close();
                return;
            }

            this.EnsureLazyEventsLoadedAhead();
            this.engine.EnforcePausedSnapshots();
            this.gameStatePlayback.ApplyThrough(this.CurrentTick);
            this.engine.ApplyInterFrameInterpolation();
            this.toasterReskinCompatibility.Tick();
        }

        public void SetPaused(bool paused)
        {
            if (!this.IsPlaying)
            {
                return;
            }

            this.engine.SetPaused(paused);
            if (paused)
            {
                this.engine.ApplyLatestTransformsThrough(this.CurrentTick);
                this.engine.EnforcePausedSnapshots();
            }
        }

        public void SetPlaybackSpeed(float speed)
        {
            this.engine.SetPlaybackSpeed(speed);
        }

        public void SetCameraMode(ReplayPlaybackCameraMode mode)
        {
            if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson && mode != ReplayPlaybackCameraMode.FirstPerson)
            {
                this.RestoreFirstPersonTargetRenderers();
            }

            this.cameraMode = mode;
            this.ResetFirstPersonCameraSmoothing();
            this.EnsureCameraTarget();
            if (this.cameraMode == ReplayPlaybackCameraMode.Free)
            {
                this.RestoreLocalSpectatorFieldOfView();
            }
        }

        public void SetCameraTarget(ulong? ownerClientId)
        {
            if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson && this.cameraTargetClientId != ownerClientId)
            {
                this.RestoreFirstPersonTargetRenderers();
            }

            this.cameraTargetClientId = ownerClientId;
            this.ResetFirstPersonCameraSmoothing();
            this.EnsureCameraTarget();
        }

        public List<ReplayPlaybackPlayerTarget> GetCameraTargets()
        {
            int currentTick = this.CurrentTick;
            Dictionary<ulong, string> labelsByClientId = new Dictionary<ulong, string>();
            Dictionary<ulong, PlayerSnapshotPayload> availableTargets = this.GetAvailableCameraTargetSnapshots(currentTick);
            foreach (PlayerSnapshotPayload playerSnapshot in availableTargets.Values)
            {
                if (playerSnapshot == null)
                {
                    continue;
                }

                labelsByClientId[playerSnapshot.OwnerClientId] = FormatCameraTargetLabel(playerSnapshot);
            }

            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager != null)
            {
                foreach (Player player in playerManager.GetReplayPlayers())
                {
                    if (player == null)
                    {
                        continue;
                    }

                    ulong originalOwnerClientId = ToOriginalReplayOwnerClientId(player.OwnerClientId);
                    if (availableTargets.ContainsKey(originalOwnerClientId))
                    {
                        labelsByClientId[originalOwnerClientId] = FormatCameraTargetLabel(player, originalOwnerClientId);
                    }
                }
            }

            List<ReplayPlaybackPlayerTarget> targets = new List<ReplayPlaybackPlayerTarget>(labelsByClientId.Count);
            foreach (KeyValuePair<ulong, string> entry in labelsByClientId)
            {
                targets.Add(new ReplayPlaybackPlayerTarget(entry.Key, entry.Value));
            }

            targets.Sort((left, right) => string.Compare(left.DisplayName, right.DisplayName, StringComparison.OrdinalIgnoreCase));
            return targets;
        }

        public bool TryApplyPovCamera(SpectatorCamera spectatorCamera, float deltaTime)
        {
            if (!this.IsPlaying || this.cameraMode == ReplayPlaybackCameraMode.Free || spectatorCamera == null || !spectatorCamera.IsOwner)
            {
                if (this.cameraMode != ReplayPlaybackCameraMode.FirstPerson)
                {
                    this.RestoreFirstPersonTargetRenderers();
                }

                return false;
            }

            this.engine.EnforcePausedSnapshots();
            this.EnsureCameraTarget();
            Player target = this.GetCameraTargetPlayer();
            if (target == null || target.PlayerBody == null)
            {
                this.RestoreFirstPersonTargetRenderers();
                this.ApplyDefaultFieldOfView(spectatorCamera);
                return false;
            }

            if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson)
            {
                if (target.PlayerCamera == null)
                {
                    this.RestoreFirstPersonTargetRenderers();
                    this.ApplyDefaultFieldOfView(spectatorCamera);
                    return false;
                }

                this.ApplyFirstPersonFieldOfView(spectatorCamera);
                this.HideFirstPersonTargetRenderers(target);
                this.ApplyFirstPersonPovCamera(spectatorCamera, target, deltaTime);
                return true;
            }

            this.RestoreFirstPersonTargetRenderers();
            this.ApplyDefaultFieldOfView(spectatorCamera);
            Vector3 forward = target.PlayerBody.transform.forward;
            Vector3 position = target.PlayerBody.transform.position - forward * this.GetThirdPersonCameraDistance() + Vector3.up * 2.35f;
            Vector3 lookTarget = target.PlayerBody.transform.position + Vector3.up * 1.25f + forward * 1.5f;
            Quaternion rotation = Quaternion.LookRotation(lookTarget - position);
            if (this.engine.IsPaused)
            {
                spectatorCamera.transform.position = position;
                spectatorCamera.transform.rotation = rotation;
                return true;
            }

            float lerp = Mathf.Clamp01(deltaTime * 18f);
            spectatorCamera.transform.position = Vector3.Lerp(spectatorCamera.transform.position, position, lerp);
            spectatorCamera.transform.rotation = Quaternion.Slerp(spectatorCamera.transform.rotation, rotation, lerp);
            return true;
        }

        public bool SeekToTick(int targetTick)
        {
            if (!this.IsPlaying || !this.engine.IsRunning)
            {
                return false;
            }

            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
            {
                return false;
            }

            bool wasPaused = this.engine.IsPaused;
            float speed = this.engine.PlaybackSpeed;
            int minTick = this.GetPlayableMinTick();
            int maxTick = this.GetPlayableMaxTick();
            targetTick = Mathf.Clamp(targetTick, minTick, maxTick);
            if (this.TrySeekForwardWithoutRestart(targetTick, wasPaused, speed, maxTick))
            {
                return true;
            }

            if ((this.settings == null || this.settings.EnableKeyframeSeeking) && this.TrySeekFromKeyframe(targetTick, wasPaused, speed, maxTick))
            {
                return true;
            }

            this.EnsureLazyEventsLoadedThrough(maxTick);
            this.RestoreFirstPersonTargetRenderers();
            this.engine.RestoreFullRecording();
            this.engine.Suspend();
            this.PrepareSceneForReplay();
            this.IsPlaying = this.engine.Begin(targetTick);
            this.engine.SetEndTick(maxTick);
            if (!this.IsPlaying)
            {
                return false;
            }

            this.engine.SetPlaybackSpeed(speed);
            this.engine.SetPaused(wasPaused);
            this.engine.RunImmediateThrough(targetTick);
            this.engine.ApplyLatestTransformsThrough(targetTick);
            this.engine.SetPaused(targetTick >= maxTick || wasPaused);
            this.gameStatePlayback.ApplyThrough(this.CurrentTick);
            ReplayGameStatePlaybackService.EnsureReplayObjectsOnMinimap();
            this.toasterReskinCompatibility.RequestApply();
            this.ResetFirstPersonCameraSmoothing();
            if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson)
            {
                this.HideFirstPersonTargetRenderers(this.GetCameraTargetPlayer());
            }

            return true;
        }

        private bool TrySeekFromKeyframe(int targetTick, bool wasPaused, float speed, int maxTick)
        {
            ReplayKeyframeDto keyframe = this.GetBestKeyframe(targetTick);
            if (keyframe == null || keyframe.Snapshot == null)
            {
                return false;
            }

            if (!this.TryLoadKeyframeSession(keyframe, maxTick))
            {
                return false;
            }

            this.RestoreFirstPersonTargetRenderers();
            this.engine.Suspend();
            this.PrepareSceneForReplay();
            this.IsPlaying = this.engine.Begin(targetTick);
            this.engine.SetEndTick(maxTick);
            if (!this.IsPlaying)
            {
                return false;
            }

            this.engine.SetPlaybackSpeed(speed);
            this.engine.SetPaused(wasPaused);
            this.engine.RunImmediateThrough(targetTick, Math.Max(1, targetTick - keyframe.Tick + 2));
            this.engine.ApplyLatestTransformsThrough(targetTick);
            this.engine.SetPaused(targetTick >= maxTick || wasPaused);
            this.gameStatePlayback.ApplyThrough(this.CurrentTick);
            ReplayGameStatePlaybackService.EnsureReplayObjectsOnMinimap();
            this.toasterReskinCompatibility.RequestApply();
            this.ResetFirstPersonCameraSmoothing();
            if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson)
            {
                this.HideFirstPersonTargetRenderers(this.GetCameraTargetPlayer());
            }

            return true;
        }

        // Loads the keyframe slice into the engine without touching the world, preferring the
        // chunk-backed range and falling back to the events already in memory. Returning false here
        // costs nothing: the caller drops through to a full restart with the scene still intact.
        private bool TryLoadKeyframeSession(ReplayKeyframeDto keyframe, int maxTick)
        {
            ReplaySessionData chunkedSession = null;
            try
            {
                chunkedSession = this.BuildKeyframeSessionFromChunks(keyframe, maxTick);
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Chunk range seek load failed; falling back to in-memory replay events: " + exception.Message);
            }

            if (chunkedSession != null && this.engine.TryLoad(chunkedSession, this.currentTickRate, false))
            {
                return true;
            }

            ReplaySessionData inMemorySession = this.BuildKeyframeSession(keyframe, maxTick);
            return inMemorySession != null && this.engine.TryLoad(inMemorySession, this.currentTickRate, false);
        }

        // A seek far from the playhead restarts from the nearest keyframe instead of replaying
        // the match from the beginning: the snapshot rebuilds the world in one step, and only
        // the events after it have to be applied. Reading that tail straight from the file
        // avoids holding the whole recording in memory; the in-memory path below is the
        // fallback for replays without a usable chunk index.
        private ReplaySessionData BuildKeyframeSession(ReplayKeyframeDto keyframe, int maxTick)
        {
            if (keyframe == null || this.currentSession == null)
            {
                return null;
            }

            if (this.currentSession.Events == null)
            {
                return null;
            }

            ReplaySessionData partialSession = new ReplaySessionData
            {
                Header = this.currentSession.Header,
                Events = new List<ReplayEventDto>()
            };
            partialSession.Events.Add(new ReplayEventDto
            {
                Tick = keyframe.Tick,
                Type = "InitialSnapshot",
                Payload = keyframe.Snapshot
            });

            for (int i = 0; i < this.currentSession.Events.Count; i++)
            {
                ReplayEventDto replayEvent = this.currentSession.Events[i];
                if (replayEvent != null && replayEvent.Tick > keyframe.Tick)
                {
                    partialSession.Events.Add(replayEvent);
                }
            }

            return partialSession;
        }

        private ReplayChunkedFileIndex TryLoadChunkedIndex(string filePath)
        {
            try
            {
                ReplayChunkedFileIndex index;
                return ReplayBinarySerializer.TryReadChunkedIndex(filePath, out index) ? index : null;
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Chunked replay index unavailable; using full replay event data for seeks: " + exception.Message);
                return null;
            }
        }

        private void EnsureLazyEventsLoadedAhead()
        {
            if (!this.isLazyChunkPlayback || this.currentSession == null || this.currentChunkedIndex == null)
            {
                return;
            }

            int totalTicks = this.GetSessionTotalTicks(this.currentSession);
            if (this.lazyLoadedThroughTick >= totalTicks)
            {
                return;
            }

            int lookAheadTicks = Math.Max(1, this.currentTickRate * LazyLoadAheadSeconds);
            if (this.CurrentTick + lookAheadTicks < this.lazyLoadedThroughTick)
            {
                return;
            }

            int desiredEndTick = Math.Min(totalTicks, this.lazyLoadedThroughTick + Math.Max(1, this.currentTickRate * LazyLoadWindowSeconds));
            this.EnsureLazyEventsLoadedThrough(desiredEndTick);
        }

        private void EnsureLazyEventsLoadedThrough(int targetTick)
        {
            if (!this.isLazyChunkPlayback || this.currentSession == null || this.currentChunkedIndex == null || string.IsNullOrEmpty(this.currentFilePath))
            {
                return;
            }

            int totalTicks = this.GetSessionTotalTicks(this.currentSession);
            targetTick = Mathf.Clamp(targetTick, 0, totalTicks);
            if (targetTick <= this.lazyLoadedThroughTick)
            {
                return;
            }

            int startTick = this.lazyLoadedThroughTick + 1;
            try
            {
                ReplaySessionData rangeSession = ReplayBinarySerializer.LoadChunkRange(this.currentFilePath, this.currentChunkedIndex, startTick, targetTick);
                if (rangeSession == null || rangeSession.Events == null || rangeSession.Events.Count == 0)
                {
                    this.lazyLoadedThroughTick = targetTick;
                    this.currentSession.LazyLoadedThroughTick = this.lazyLoadedThroughTick;
                    return;
                }

                this.engine.AppendSession(rangeSession);
                this.engine.SetEndTick(this.GetPlayableMaxTick());
                this.AddLazyEventsToLoadedSession(rangeSession.Events, targetTick);
                if (this.settings != null && this.settings.EnableDebugProfiling)
                {
                    ReplayModLog.Info(
                        "Lazy-loaded replay chunks: start=" + startTick +
                        ", end=" + targetTick +
                        ", events=" + rangeSession.Events.Count + ".");
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Lazy replay chunk load failed: " + exception.Message);
            }
        }

        private void AddLazyEventsToLoadedSession(List<ReplayEventDto> events, int loadedThroughTick)
        {
            if (this.currentSession == null)
            {
                return;
            }

            if (this.currentSession.Events == null)
            {
                this.currentSession.Events = new List<ReplayEventDto>();
            }

            int previousLoadedThroughTick = this.lazyLoadedThroughTick;
            List<ReplayEventDto> newlyLoadedEvents = new List<ReplayEventDto>();
            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    ReplayEventDto replayEvent = events[i];
                    if (replayEvent != null && replayEvent.Tick > previousLoadedThroughTick)
                    {
                        this.currentSession.Events.Add(replayEvent);
                        newlyLoadedEvents.Add(replayEvent);
                    }
                }

                this.gameStatePlayback.AddEvents(newlyLoadedEvents);
                this.AppendCameraTargetRoster(newlyLoadedEvents);
            }

            this.lazyLoadedThroughTick = Math.Max(this.lazyLoadedThroughTick, loadedThroughTick);
            this.currentSession.LazyLoadedThroughTick = this.lazyLoadedThroughTick;
        }

        private void AppendCameraTargetRoster(List<ReplayEventDto> events)
        {
            if (events == null || events.Count == 0)
            {
                return;
            }

            int sequenceOffset = this.cameraTargetTimeline.Count;
            for (int i = 0; i < events.Count; i++)
            {
                ReplayEventDto replayEvent = events[i];
                if (replayEvent != null)
                {
                    this.TrackCameraTargetPayload(replayEvent.Type, replayEvent.Tick, sequenceOffset + i, replayEvent.Payload);
                }
            }

            this.cameraTargetTimeline.Sort(delegate(CameraTargetTimelineEvent left, CameraTargetTimelineEvent right)
            {
                int tickCompare = left.Tick.CompareTo(right.Tick);
                return tickCompare != 0 ? tickCompare : left.Sequence.CompareTo(right.Sequence);
            });
        }

        private int GetSessionTotalTicks(ReplaySessionData session)
        {
            return session != null && session.Header != null ? Math.Max(0, session.Header.TotalTicks) : 0;
        }

        private ReplaySessionData BuildKeyframeSessionFromChunks(ReplayKeyframeDto keyframe, int maxTick)
        {
            if (keyframe == null || keyframe.Snapshot == null || this.currentChunkedIndex == null || string.IsNullOrEmpty(this.currentFilePath))
            {
                return null;
            }

            try
            {
                this.EnsureLazyEventsLoadedThrough(maxTick);
                ReplaySessionData rangeSession = ReplayBinarySerializer.LoadChunkRange(this.currentFilePath, this.currentChunkedIndex, keyframe.Tick + 1, maxTick);
                ReplaySessionData partialSession = new ReplaySessionData
                {
                    Header = this.currentSession.Header,
                    Events = new List<ReplayEventDto>(),
                    Keyframes = this.currentSession.Keyframes
                };
                partialSession.Events.Add(new ReplayEventDto
                {
                    Tick = keyframe.Tick,
                    Type = "InitialSnapshot",
                    Payload = keyframe.Snapshot
                });

                if (rangeSession.Events != null)
                {
                    partialSession.Events.AddRange(rangeSession.Events);
                }

                if (this.settings != null && this.settings.EnableDebugProfiling)
                {
                    ReplayModLog.Info(
                        "Loaded replay seek range from chunks: keyframe=" + keyframe.Tick +
                        ", end=" + maxTick +
                        ", events=" + partialSession.Events.Count + ".");
                }

                return partialSession;
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Chunk range seek load failed; falling back to in-memory replay events: " + exception.Message);
                return null;
            }
        }

        private ReplayKeyframeDto GetBestKeyframe(int targetTick)
        {
            if (this.currentSession == null || this.currentSession.Keyframes == null || this.currentSession.Keyframes.Count == 0)
            {
                return null;
            }

            ReplayKeyframeDto best = null;
            for (int i = 0; i < this.currentSession.Keyframes.Count; i++)
            {
                ReplayKeyframeDto keyframe = this.currentSession.Keyframes[i];
                if (keyframe == null || keyframe.Snapshot == null || keyframe.Tick > targetTick)
                {
                    continue;
                }

                if (best == null || keyframe.Tick > best.Tick)
                {
                    best = keyframe;
                }
            }

            return best;
        }

        private int GetPlayableMinTick()
        {
            if (this.currentSession != null && this.currentSession.Events != null && this.currentSession.Events.Count > 0)
            {
                int minTick = int.MaxValue;
                for (int i = 0; i < this.currentSession.Events.Count; i++)
                {
                    ReplayEventDto replayEvent = this.currentSession.Events[i];
                    if (replayEvent != null && replayEvent.Tick < minTick)
                    {
                        minTick = replayEvent.Tick;
                    }
                }

                return minTick == int.MaxValue ? 0 : minTick;
            }

            return this.engine.MapMinTick;
        }

        private int GetPlayableMaxTick()
        {
            if (this.currentSession != null && this.currentSession.Header != null && this.currentSession.Header.TotalTicks > 0)
            {
                return this.currentSession.Header.TotalTicks;
            }

            return this.engine.MapMaxTick;
        }

        private bool TrySeekForwardWithoutRestart(int targetTick, bool wasPaused, float speed, int maxTick)
        {
            int currentTick = this.CurrentTick;
            int deltaTicks = targetTick - currentTick;
            if (deltaTicks < 0 || deltaTicks > MaxFastForwardSeekTicks)
            {
                return false;
            }

            this.engine.SetPlaybackSpeed(speed);
            this.engine.RunImmediateThrough(targetTick, deltaTicks + 2);
            if (this.CurrentTick < targetTick)
            {
                return false;
            }

            this.engine.ApplyLatestTransformsThrough(targetTick);
            this.engine.SetVisibleTick(targetTick);
            this.engine.SetPaused(targetTick >= maxTick || wasPaused);
            this.gameStatePlayback.ApplyThrough(this.CurrentTick);
            ReplayGameStatePlaybackService.EnsureReplayObjectsOnMinimap();
            this.toasterReskinCompatibility.RequestApply();
            this.ResetFirstPersonCameraSmoothing();
            if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson)
            {
                this.HideFirstPersonTargetRenderers(this.GetCameraTargetPlayer());
            }

            return true;
        }

        public bool TryStepRelativeTicks(int deltaTicks)
        {
            if (!this.IsPlaying || !this.engine.IsRunning)
            {
                return false;
            }

            if (deltaTicks != 1 && deltaTicks != -1)
            {
                return false;
            }

            int minTick = this.engine.MapMinTick;
            int maxTick = this.engine.MapMaxTick;
            int currentTick = this.CurrentTick;
            int targetTick = Mathf.Clamp(currentTick + deltaTicks, minTick, maxTick);
            if (targetTick == currentTick)
            {
                return true;
            }

            if (deltaTicks < 0 && this.engine.HasLifecycleEventsBetween(targetTick, currentTick))
            {
                return false;
            }

            this.engine.SetPaused(true);
            if (deltaTicks > 0)
            {
                this.engine.RunImmediateThrough(targetTick);
            }

            this.engine.ApplyLatestTransformsThrough(targetTick);
            this.engine.SetVisibleTick(targetTick);
            this.gameStatePlayback.ApplyThrough(this.CurrentTick);
            ReplayGameStatePlaybackService.EnsureReplayObjectsOnMinimap();
            this.toasterReskinCompatibility.RequestApply();
            this.ResetFirstPersonCameraSmoothing();
            if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson)
            {
                this.HideFirstPersonTargetRenderers(this.GetCameraTargetPlayer());
            }

            return true;
        }

        public void Close()
        {
            this.UnregisterSessionFailureListeners();
            this.sessionStartFailureReason = null;
            this.sessionStartPending = false;
            this.sessionStartFrame = 0;
            this.activeSessionPort = 0;
            this.gameStatePlayback.Close();
            // Strictly after gameStatePlayback.Close(), which is what puts CA's config back:
            // disabling CA first would leave the replay's geometry sitting in the operator's file.
            this.DisableCompetitiveAdjustmentsForSession();
            this.engine.Stop();
            this.IsPlaying = false;
            this.currentSession = null;
            this.currentFilePath = null;
            this.currentChunkedIndex = null;
            this.isLazyChunkPlayback = false;
            this.lazyLoadedThroughTick = 0;
            this.cameraTargetTimeline.Clear();
            this.currentTickRate = 30;
            this.replaySpectatorCameraAdjusted = false;
            this.toasterReskinCompatibility.StopPlayback();
            this.cameraMode = ReplayPlaybackCameraMode.Free;
            this.cameraTargetClientId = null;
            this.ResetFirstPersonCameraSmoothing();
            this.RestoreFirstPersonTargetRenderers();
            this.RestoreLocalSpectatorFieldOfView();
        }

        private void EnsureCameraTarget()
        {
            if (this.cameraMode == ReplayPlaybackCameraMode.Free)
            {
                return;
            }

            int currentTick = this.CurrentTick;
            if (this.cameraTargetClientId.HasValue && this.IsAvailableCameraTarget(this.cameraTargetClientId.Value, currentTick))
            {
                return;
            }

            ulong activeClientId;
            if (this.TryGetFirstAvailableCameraTarget(currentTick, out activeClientId))
            {
                if (this.cameraMode == ReplayPlaybackCameraMode.FirstPerson && this.cameraTargetClientId != activeClientId)
                {
                    this.RestoreFirstPersonTargetRenderers();
                }

                this.cameraTargetClientId = activeClientId;
                this.ResetFirstPersonCameraSmoothing();
                return;
            }

            this.cameraTargetClientId = null;
            this.cameraMode = ReplayPlaybackCameraMode.Free;
            this.ResetFirstPersonCameraSmoothing();
            this.RestoreFirstPersonTargetRenderers();
            this.RestoreLocalSpectatorFieldOfView();
        }

        private Player GetCameraTargetPlayer()
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null)
            {
                return null;
            }

            if (this.cameraTargetClientId.HasValue)
            {
                return playerManager.GetReplayPlayerByClientId(this.cameraTargetClientId.Value);
            }

            foreach (Player player in playerManager.GetReplayPlayers())
            {
                if (player != null)
                {
                    return player;
                }
            }

            return null;
        }

        private void BuildCameraTargetRoster(ReplaySessionData session)
        {
            this.cameraTargetTimeline.Clear();
            if (session == null || session.Events == null)
            {
                return;
            }

            for (int i = 0; i < session.Events.Count; i++)
            {
                ReplayEventDto replayEvent = session.Events[i];
                if (replayEvent == null)
                {
                    continue;
                }

                this.TrackCameraTargetPayload(replayEvent.Type, replayEvent.Tick, i, replayEvent.Payload);
            }

            this.cameraTargetTimeline.Sort(delegate(CameraTargetTimelineEvent left, CameraTargetTimelineEvent right)
            {
                int tickCompare = left.Tick.CompareTo(right.Tick);
                return tickCompare != 0 ? tickCompare : left.Sequence.CompareTo(right.Sequence);
            });
        }

        private void TrackCameraTargetPayload(string eventName, int tick, int sequence, object payload)
        {
            InitialSnapshotPayload initialSnapshot = payload as InitialSnapshotPayload;
            if (initialSnapshot != null)
            {
                this.TrackCameraTargetPlayers(initialSnapshot.Players, tick, sequence, true);
                if (initialSnapshot.PlayerBodies != null)
                {
                    for (int i = 0; i < initialSnapshot.PlayerBodies.Count; i++)
                    {
                        BodyLifecyclePayload body = initialSnapshot.PlayerBodies[i];
                        if (body != null)
                        {
                            this.AddCameraTargetTimelineEvent(tick, sequence, body.Player, null);
                        }
                    }
                }

                return;
            }

            PlayerSnapshotPayload playerSnapshot = payload as PlayerSnapshotPayload;
            if (playerSnapshot != null)
            {
                this.AddCameraTargetTimelineEvent(tick, sequence, playerSnapshot, null);
                return;
            }

            PlayerLifecyclePayload playerLifecycle = payload as PlayerLifecyclePayload;
            if (playerLifecycle != null)
            {
                bool? isAvailable = null;
                if (string.Equals(eventName, "PlayerSpawned", StringComparison.Ordinal))
                {
                    isAvailable = true;
                }
                else if (string.Equals(eventName, "PlayerDespawned", StringComparison.Ordinal))
                {
                    isAvailable = false;
                }

                this.AddCameraTargetTimelineEvent(tick, sequence, playerLifecycle.Player, isAvailable);
                return;
            }

            BodyLifecyclePayload bodyLifecycle = payload as BodyLifecyclePayload;
            if (bodyLifecycle != null)
            {
                this.AddCameraTargetTimelineEvent(tick, sequence, bodyLifecycle.Player, null);
                return;
            }

            ScoreboardSnapshotPayload scoreboard = payload as ScoreboardSnapshotPayload;
            if (scoreboard != null)
            {
                this.TrackCameraTargetPlayers(scoreboard.Players, tick, sequence, null);
            }
        }

        private void TrackCameraTargetPlayers(List<PlayerSnapshotPayload> players, int tick, int sequence, bool? isAvailable)
        {
            if (players == null)
            {
                return;
            }

            for (int i = 0; i < players.Count; i++)
            {
                this.AddCameraTargetTimelineEvent(tick, sequence, players[i], isAvailable);
            }
        }

        private void AddCameraTargetTimelineEvent(int tick, int sequence, PlayerSnapshotPayload player, bool? isAvailable)
        {
            if (player == null)
            {
                return;
            }

            this.cameraTargetTimeline.Add(new CameraTargetTimelineEvent(tick, sequence, player.OwnerClientId, isAvailable, player));
        }

        private Dictionary<ulong, PlayerSnapshotPayload> GetAvailableCameraTargetSnapshots(int currentTick)
        {
            Dictionary<ulong, PlayerSnapshotPayload> availableTargets = new Dictionary<ulong, PlayerSnapshotPayload>();
            for (int i = 0; i < this.cameraTargetTimeline.Count; i++)
            {
                CameraTargetTimelineEvent timelineEvent = this.cameraTargetTimeline[i];
                if (timelineEvent.Tick > currentTick)
                {
                    break;
                }

                if (timelineEvent.IsAvailable.HasValue)
                {
                    if (timelineEvent.IsAvailable.Value)
                    {
                        availableTargets[timelineEvent.OwnerClientId] = timelineEvent.Player;
                    }
                    else
                    {
                        availableTargets.Remove(timelineEvent.OwnerClientId);
                    }

                    continue;
                }

                if (availableTargets.ContainsKey(timelineEvent.OwnerClientId))
                {
                    availableTargets[timelineEvent.OwnerClientId] = timelineEvent.Player;
                }
            }

            return availableTargets;
        }

        private bool IsAvailableCameraTarget(ulong ownerClientId, int currentTick)
        {
            return this.GetAvailableCameraTargetSnapshots(currentTick).ContainsKey(ownerClientId);
        }

        private bool TryGetFirstAvailableCameraTarget(int currentTick, out ulong ownerClientId)
        {
            ownerClientId = 0UL;
            Dictionary<ulong, PlayerSnapshotPayload> availableTargets = this.GetAvailableCameraTargetSnapshots(currentTick);
            List<ReplayPlaybackPlayerTarget> targets = new List<ReplayPlaybackPlayerTarget>(availableTargets.Count);
            foreach (PlayerSnapshotPayload playerSnapshot in availableTargets.Values)
            {
                targets.Add(new ReplayPlaybackPlayerTarget(playerSnapshot.OwnerClientId, FormatCameraTargetLabel(playerSnapshot)));
            }

            targets.Sort((left, right) => string.Compare(left.DisplayName, right.DisplayName, StringComparison.OrdinalIgnoreCase));
            if (targets.Count == 0)
            {
                return false;
            }

            ownerClientId = targets[0].OwnerClientId;
            return true;
        }

        private static ulong ToOriginalReplayOwnerClientId(ulong ownerClientId)
        {
            return ownerClientId >= ReplayOwnerClientIdOffset ? ownerClientId - ReplayOwnerClientIdOffset : ownerClientId;
        }

        private static string FormatCameraTargetLabel(PlayerSnapshotPayload player)
        {
            string username = player != null ? player.Username : null;
            string label = string.IsNullOrEmpty(username) ? "Replay Player " + (player != null ? player.OwnerClientId.ToString() : "Unknown") : username;
            if (player != null && player.Number > 0)
            {
                label = "#" + player.Number + " " + label;
            }

            return label;
        }

        private static string FormatCameraTargetLabel(Player player, ulong originalOwnerClientId)
        {
            string username = player.Username.Value.ToString();
            string label = string.IsNullOrEmpty(username) ? "Replay Player " + originalOwnerClientId : username;
            if (player.Number.Value > 0)
            {
                label = "#" + player.Number.Value + " " + label;
            }

            return label;
        }

        private float GetThirdPersonCameraDistance()
        {
            float distance = this.settings != null ? this.settings.PlaybackThirdPersonCameraDistance : 4.25f;
            return Mathf.Clamp(distance, 1.5f, 12f);
        }

        private void ApplyFirstPersonPovCamera(SpectatorCamera spectatorCamera, Player target, float deltaTime)
        {
            Vector3 cameraOrigin = target.PlayerCamera.transform.position;
            Quaternion targetRotation = target.PlayerCamera.transform.rotation;
            if (!this.ShouldSmoothFirstPersonCamera(target, deltaTime))
            {
                spectatorCamera.transform.rotation = targetRotation;
                spectatorCamera.transform.position = cameraOrigin + targetRotation * Vector3.forward * 0.06f;
                this.firstPersonCameraSmoothedRotation = targetRotation;
                this.firstPersonCameraSmoothingInitialized = true;
                this.firstPersonCameraSmoothingTargetClientId = target.OwnerClientId;
                return;
            }

            if (!this.firstPersonCameraSmoothingInitialized ||
                !this.firstPersonCameraSmoothingTargetClientId.HasValue ||
                this.firstPersonCameraSmoothingTargetClientId.Value != target.OwnerClientId)
            {
                this.firstPersonCameraSmoothedRotation = targetRotation;
                this.firstPersonCameraSmoothingInitialized = true;
                this.firstPersonCameraSmoothingTargetClientId = target.OwnerClientId;
            }

            float speed = this.settings != null ? this.settings.FirstPersonCameraSmoothingSpeed : 18f;
            float lerp = 1f - Mathf.Exp(-Mathf.Clamp(speed, 1f, 60f) * Mathf.Max(0f, deltaTime));
            this.firstPersonCameraSmoothedRotation = Quaternion.Slerp(this.firstPersonCameraSmoothedRotation, targetRotation, lerp);
            spectatorCamera.transform.rotation = this.firstPersonCameraSmoothedRotation;
            spectatorCamera.transform.position = cameraOrigin + this.firstPersonCameraSmoothedRotation * Vector3.forward * 0.06f;
        }

        private bool ShouldSmoothFirstPersonCamera(Player target, float deltaTime)
        {
            return this.settings != null &&
                this.settings.EnableFirstPersonCameraSmoothing &&
                !this.engine.IsPaused &&
                deltaTime > 0f &&
                target != null &&
                target.PlayerCamera != null;
        }

        private void ResetFirstPersonCameraSmoothing()
        {
            this.firstPersonCameraSmoothingInitialized = false;
            this.firstPersonCameraSmoothingTargetClientId = null;
            this.firstPersonCameraSmoothedRotation = Quaternion.identity;
        }

        private void ApplyFirstPersonFieldOfView(SpectatorCamera spectatorCamera)
        {
            if (spectatorCamera == null || spectatorCamera.UnityCamera == null)
            {
                return;
            }

            float fov = this.settings != null ? this.settings.PlaybackFirstPersonFov : SettingsManager.Fov;
            spectatorCamera.UnityCamera.fieldOfView = Mathf.Clamp(fov, 60f, 120f);
        }

        private void ApplyDefaultFieldOfView(SpectatorCamera spectatorCamera)
        {
            if (spectatorCamera != null && spectatorCamera.UnityCamera != null)
            {
                spectatorCamera.UnityCamera.fieldOfView = SettingsManager.Fov;
            }
        }

        private void HideFirstPersonTargetRenderers(Player target)
        {
            if (target == null || target.PlayerBody == null)
            {
                return;
            }

            if (this.hiddenFirstPersonTargetClientId.HasValue &&
                this.hiddenFirstPersonTargetClientId.Value == target.OwnerClientId &&
                this.hiddenFirstPersonTargetBody == target.PlayerBody &&
                this.AreFirstPersonRenderersStillHidden())
            {
                return;
            }

            this.RestoreFirstPersonTargetRenderers();
            Renderer[] renderers = target.PlayerBody.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null || this.ShouldKeepRendererVisibleInFirstPerson(target.PlayerBody, renderer))
                {
                    continue;
                }

                this.hiddenFirstPersonRenderers.Add(new RendererVisibilityState(renderer, renderer.enabled));
                renderer.enabled = false;
            }

            this.hiddenFirstPersonTargetClientId = target.OwnerClientId;
            this.hiddenFirstPersonTargetBody = target.PlayerBody;
        }

        private bool ShouldKeepRendererVisibleInFirstPerson(PlayerBody playerBody, Renderer renderer)
        {
            if (playerBody == null || renderer == null || playerBody.Player == null || playerBody.Player.Role != PlayerRole.Goalie)
            {
                return false;
            }

            PlayerMesh mesh = playerBody.PlayerMesh;
            if (mesh == null)
            {
                return false;
            }

            return IsRendererUnder(mesh.PlayerLegPadLeft, renderer) || IsRendererUnder(mesh.PlayerLegPadRight, renderer);
        }

        private static bool IsRendererUnder(Component parent, Renderer renderer)
        {
            return parent != null && renderer != null && renderer.transform.IsChildOf(parent.transform);
        }

        private void RestoreFirstPersonTargetRenderers()
        {
            if (!this.hiddenFirstPersonTargetClientId.HasValue && this.hiddenFirstPersonRenderers.Count == 0)
            {
                return;
            }

            for (int i = 0; i < this.hiddenFirstPersonRenderers.Count; i++)
            {
                RendererVisibilityState state = this.hiddenFirstPersonRenderers[i];
                if (state.Renderer != null)
                {
                    state.Renderer.enabled = state.WasEnabled;
                }
            }

            this.hiddenFirstPersonRenderers.Clear();
            this.hiddenFirstPersonTargetClientId = null;
            this.hiddenFirstPersonTargetBody = null;
        }

        private bool AreFirstPersonRenderersStillHidden()
        {
            if (this.hiddenFirstPersonRenderers.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < this.hiddenFirstPersonRenderers.Count; i++)
            {
                Renderer renderer = this.hiddenFirstPersonRenderers[i].Renderer;
                if (renderer != null && renderer.enabled)
                {
                    return false;
                }
            }

            return true;
        }

        private struct RendererVisibilityState
        {
            public RendererVisibilityState(Renderer renderer, bool wasEnabled)
            {
                this.Renderer = renderer;
                this.WasEnabled = wasEnabled;
            }

            public Renderer Renderer;
            public bool WasEnabled;
        }

        private sealed class CameraTargetTimelineEvent
        {
            public CameraTargetTimelineEvent(int tick, int sequence, ulong ownerClientId, bool? isAvailable, PlayerSnapshotPayload player)
            {
                this.Tick = tick;
                this.Sequence = sequence;
                this.OwnerClientId = ownerClientId;
                this.IsAvailable = isAvailable;
                this.Player = player;
            }

            public int Tick;
            public int Sequence;
            public ulong OwnerClientId;
            public bool? IsAvailable;
            public PlayerSnapshotPayload Player;
        }

        private void RestoreLocalSpectatorFieldOfView()
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player localPlayer = playerManager != null ? playerManager.GetLocalPlayer() : null;
            SpectatorCamera spectatorCamera = localPlayer != null ? localPlayer.SpectatorCamera : null;
            if (spectatorCamera != null && spectatorCamera.UnityCamera != null)
            {
                spectatorCamera.UnityCamera.fieldOfView = SettingsManager.Fov;
            }
        }

        public void EnforceSpectatorMode()
        {
            try
            {
                HideReplaySelectionViews();

                PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
                Player localPlayer = playerManager != null ? playerManager.GetLocalPlayer() : null;
                if (localPlayer == null || NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                {
                    return;
                }

                if (localPlayer.IsCharacterSpawned)
                {
                    localPlayer.Server_DespawnCharacter();
                }

                localPlayer.Server_SetGameState(PlayerPhase.Spectate, PlayerTeam.Spectator, PlayerRole.None, null);
                this.EnsureReplaySpectatorCameraRaised(localPlayer);
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Failed to enforce replay spectator mode: " + exception.Message);
            }
        }

        private void EnsureReplaySpectatorCameraRaised(Player localPlayer)
        {
            if (this.replaySpectatorCameraAdjusted || localPlayer == null || !localPlayer.IsSpectatorCameraSpawned || localPlayer.SpectatorCamera == null)
            {
                return;
            }

            if (localPlayer.SpectatorCamera.transform.position.y < 2f)
            {
                localPlayer.Server_DespawnSpectatorCamera();
                localPlayer.Server_SpawnSpectatorCamera(ReplaySpectatorSpawnPosition, ReplaySpectatorSpawnRotation);
            }

            this.replaySpectatorCameraAdjusted = true;
        }

        private static void HideReplaySelectionViews()
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            if (uiManager == null)
            {
                return;
            }

            if (uiManager.TeamSelect != null && uiManager.TeamSelect.IsVisible)
            {
                uiManager.TeamSelect.Hide();
            }

            if (uiManager.PositionSelect != null && uiManager.PositionSelect.IsVisible)
            {
                uiManager.PositionSelect.Hide();
            }
        }

        // B1213 only, and gated so B1153 is untouched.
        //
        // B1213's ReplayPlayer runs off PhysicsManager.OnBeforeSimulate, independent of game ticking,
        // and when it reaches the end of its recording it calls Server_DespawnReplayObjects -- which
        // despawns by a GLOBAL IsReplay query and so takes this mod's actors with it. A goal replay
        // that was still running when playback started therefore empties the rink a few seconds in,
        // while the scrubber and the UI carry on as if nothing happened.
        //
        // Nothing else stops it: Server_DespawnPucks(false) skips replay pucks, Server_StopTicking is
        // unrelated, and Server_StopRecording is the recorder, not the player. On B1153 it is already
        // handled, because there the mod's playback IS the native player and LegacyReplayEngine
        // .Suspend() stops it -- hence the gate.
        //
        // Deliberately ReplayPlayer.Server_StopReplay and not ReplayManager.Server_StopReplaying: this
        // mod's own ReplayManagerStopGameReplayDuringPlaybackPatch blocks the manager-level stop for
        // the whole of playback, and this call has to get past it.
        private void StopNativeGoalReplay()
        {
            if (GameVersionCompat.HasLegacyReplayPlayer)
            {
                return;
            }

            try
            {
                ReplayManager replayManager = MonoBehaviourSingleton<ReplayManager>.Instance;
                ReplayPlayer replayPlayer = replayManager != null ? replayManager.ReplayPlayer : null;
                if (replayPlayer != null && replayPlayer.IsReplaying)
                {
                    replayPlayer.Server_StopReplay();
                    ReplayModLog.Info("Stopped the game's own goal replay before starting Replay Mod playback.");
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not stop the game's goal replay: " + exception.Message);
            }
        }

        private void PrepareSceneForReplay()
        {
            // First, and in its own try/catch: everything below shares one catch, so a throw in the
            // spectator/puck/tick work would otherwise silently skip the one step whose omission
            // destroys the replay a few seconds later.
            this.StopNativeGoalReplay();

            try
            {
                this.EnforceSpectatorMode();

                if (MonoBehaviourSingleton<PuckManager>.Instance != null)
                {
                    MonoBehaviourSingleton<PuckManager>.Instance.Server_DespawnPucks(false);
                }

                if (NetworkBehaviourSingleton<GameManager>.Instance != null)
                {
                    NetworkBehaviourSingleton<GameManager>.Instance.Server_StopTicking();
                }

                if (MonoBehaviourSingleton<ReplayManager>.Instance != null)
                {
                    MonoBehaviourSingleton<ReplayManager>.Instance.Server_StopRecording();
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Native replay scene preparation failed: " + exception.Message);
            }
        }

        internal static void ApplyTransformAndRigidbody(Transform transform, Rigidbody rigidbody, Vector3 position, Quaternion rotation)
        {
            if (transform != null)
            {
                transform.position = position;
                transform.rotation = rotation;
            }

            if (rigidbody == null)
            {
                return;
            }

            // Both the transform and the rigidbody are written: Physics.autoSyncTransforms is
            // off, so Rigidbody.position -- which is what the server reads back when it
            // synchronizes the object -- would otherwise trail the transform by a step.
            rigidbody.position = position;
            rigidbody.rotation = rotation;
            if (!rigidbody.isKinematic)
            {
                rigidbody.linearVelocity = Vector3.zero;
                rigidbody.angularVelocity = Vector3.zero;
            }
        }

        // The replay body's mesh normally follows along from PlayerBody.FixedUpdate; when the
        // mod has just moved everything by hand -- a seek, a paused frame, an interpolated frame
        // -- it has to be pointed at the recorded look direction explicitly or the head and arms
        // lag a frame behind the body.
        internal static void ForceReplayPlayerMeshPoses()
        {
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null)
            {
                return;
            }

            foreach (Player player in playerManager.GetReplayPlayers())
            {
                if (player == null || player.PlayerBody == null || player.PlayerBody.PlayerMesh == null)
                {
                    continue;
                }

                PlayerInput input = player.PlayerInput;
                player.PlayerBody.PlayerMesh.SetLegsPadsActive(player.Role == PlayerRole.Goalie);
                if (input != null && (input.LookInput.ServerValue || input.TrackInput.ServerValue) && player.PlayerCamera != null)
                {
                    player.PlayerCamera.transform.localRotation = Quaternion.Euler(input.LookAngleInput.ServerValue);
                    player.PlayerBody.PlayerMesh.LookAt(player.PlayerCamera.transform.position + player.PlayerCamera.transform.forward * 10f, 1f, true, true);
                }
                else if (player.Stick != null)
                {
                    player.PlayerBody.PlayerMesh.LookAt(player.Stick.BladeHandlePosition, 1f, true, true);
                }
            }
        }

    }
}
