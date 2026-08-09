using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PuckReplayMod
{
    public class ReplayPlaybackService
    {
        private const int InitialPlaybackLoadSeconds = 120;

        private readonly ReplayModSettings settings;
        private readonly ReplayFileReader reader;
        private readonly ClientReplayRecorder recorder;
        private readonly NativeReplayPlaybackService nativePlayback;

        private ReplaySessionData session;
        private Task<ReplaySessionData> pendingLoadTask;
        private Exception pendingLoadException;
        private string currentFilePath;
        private bool isPreparingNativePlayback;
        private bool startedLocalSessionForPlayback;
        private bool localSessionHasStarted;
        private float nativePrepareStartRealtime;
        private float nextSpectatorEnforceRealtime;

        public ReplayPlaybackService(ReplayModSettings settings, ReplayFileReader reader, ClientReplayRecorder recorder)
        {
            this.settings = settings;
            this.reader = reader;
            this.recorder = recorder;
            this.nativePlayback = new NativeReplayPlaybackService(settings);
        }

        public bool IsPlaying { get; private set; }

        public bool IsPlaybackActive
        {
            get { return this.IsPlaying || this.isPreparingNativePlayback; }
        }

        public int CurrentTick
        {
            get { return this.nativePlayback.CurrentTick; }
        }

        public bool IsPaused
        {
            get { return this.nativePlayback.IsPaused; }
        }

        public float PlaybackSpeed
        {
            get { return this.nativePlayback.PlaybackSpeed; }
        }

        public string PlaybackMode
        {
            get
            {
                if (this.isPreparingNativePlayback)
                {
                    return "preparing-native";
                }

                return this.IsPlaying ? "native" : "idle";
            }
        }

        public int TotalTicks
        {
            get
            {
                return this.session != null && this.session.Header != null ? this.session.Header.TotalTicks : 0;
            }
        }

        public int TickRate
        {
            get
            {
                return this.session != null && this.session.Header != null ? Math.Max(1, this.session.Header.TickRate) : 30;
            }
        }

        public string CurrentFilePath
        {
            get { return this.currentFilePath; }
        }

        public ReplayPlaybackCameraMode CameraMode
        {
            get { return this.nativePlayback.CameraMode; }
        }

        public ulong? CameraTargetClientId
        {
            get { return this.nativePlayback.CameraTargetClientId; }
        }

        public List<ReplayPlaybackPlayerTarget> CameraTargets
        {
            get { return this.nativePlayback.GetCameraTargets(); }
        }

        public void Play(string filePath)
        {
            this.Close();
            // A duplicate copy of the mod re-installs its patches on every disconnect, and the one on
            // Server_SpawnSpectatorCamera stops the spectator camera ever being created -- which
            // looks exactly like this mod failing to play the replay.
            ForeignReplayModGuard.Sweep("replay playback start");
            this.currentFilePath = filePath;
            this.pendingLoadException = null;
            this.pendingLoadTask = Task.Run(delegate
            {
                return this.reader.LoadForPlaybackStart(filePath, InitialPlaybackLoadSeconds);
            });
            this.recorder.SetRecordingSuppressed(true, "replay playback");

            try
            {
                if (this.TryCompletePendingLoad() && this.IsNativePlaybackEnvironmentReady() && this.StartNativePlayback())
                {
                    return;
                }

                this.isPreparingNativePlayback = true;
                this.IsPlaying = true;
                this.nativePrepareStartRealtime = Time.realtimeSinceStartup;

                if (this.nativePlayback.TryStartLocalReplaySession())
                {
                    this.startedLocalSessionForPlayback = true;
                    ReplayModLog.Info("Preparing local native replay session while loading replay file: " + filePath);
                    return;
                }

                this.isPreparingNativePlayback = false;
                this.IsPlaying = false;
                throw new InvalidOperationException("Native replay playback is unavailable: " + this.nativePlayback.GetUnavailableReason());
            }
            catch
            {
                this.recorder.SetRecordingSuppressed(false, "replay playback failed");
                throw;
            }
        }

        public void Tick(float deltaTime)
        {
            if (!this.IsPlaybackActive)
            {
                return;
            }

            if (!this.TryCompletePendingLoad())
            {
                if (this.pendingLoadException != null)
                {
                    ReplayModLog.Warning("Replay file failed to load: " + this.pendingLoadException.Message);
                    this.Close();
                }

                return;
            }

            this.TrackLocalPlaybackSessionState();

            if (this.startedLocalSessionForPlayback && this.localSessionHasStarted && this.IsLocalPlaybackSessionStopped())
            {
                ReplayModLog.Info("Local replay playback session stopped; closing Replay Mod playback.");
                this.Close();
                return;
            }

            this.EnforceSpectatorMode();

            if (this.isPreparingNativePlayback)
            {
                if (this.IsNativePlaybackEnvironmentReady() && this.StartNativePlayback())
                {
                    this.isPreparingNativePlayback = false;
                    ReplayModLog.Info("Local native replay session is ready; playback started.");
                    return;
                }

                // The host start fails asynchronously, well after TryStartLocalReplaySession returns:
                // the bind only happens once the backend has authenticated. Without this the session
                // just never appears and the timeout below reports the symptom ("not in a local
                // host/practice session") half a minute after the actual cause.
                string sessionStartFailure = this.nativePlayback.SessionStartFailureReason;
                if (!string.IsNullOrEmpty(sessionStartFailure))
                {
                    ReplayModLog.Warning("Local native replay session failed to start: " + sessionStartFailure + ".");
                    this.Close();
                    return;
                }

                if (Time.realtimeSinceStartup - this.nativePrepareStartRealtime > 30f)
                {
                    ReplayModLog.Warning("Local native replay session did not become ready in time: " + this.nativePlayback.GetUnavailableReason());
                    this.Close();
                }

                return;
            }

            this.nativePlayback.Tick();
            if (!this.nativePlayback.IsPlaying)
            {
                ReplayModLog.Info("Native replay playback reached the end.");
                this.Close();
            }
        }

        public void TogglePause()
        {
            if (!this.IsPlaying || this.isPreparingNativePlayback)
            {
                return;
            }

            this.nativePlayback.SetPaused(!this.nativePlayback.IsPaused);
        }

        public void SetPlaybackSpeed(float speed)
        {
            this.nativePlayback.SetPlaybackSpeed(speed);
        }

        public void SetCameraMode(ReplayPlaybackCameraMode mode)
        {
            this.nativePlayback.SetCameraMode(mode);
        }

        public void SetCameraTarget(ulong? ownerClientId)
        {
            this.nativePlayback.SetCameraTarget(ownerClientId);
        }

        public bool TryApplyPovCamera(SpectatorCamera spectatorCamera, float deltaTime)
        {
            return this.nativePlayback.TryApplyPovCamera(spectatorCamera, deltaTime);
        }

        public void SeekToTick(int tick)
        {
            if (!this.IsPlaying || this.isPreparingNativePlayback)
            {
                return;
            }

            this.nativePlayback.SeekToTick(Mathf.Clamp(tick, 0, this.TotalTicks));
        }

        public void SeekRelativeTicks(int deltaTicks)
        {
            if (deltaTicks == 1 || deltaTicks == -1)
            {
                this.nativePlayback.SetPaused(true);
                if (this.nativePlayback.TryStepRelativeTicks(deltaTicks))
                {
                    return;
                }
            }

            this.SeekToTick(this.CurrentTick + deltaTicks);
        }

        public void SeekRelativeSeconds(float deltaSeconds)
        {
            int deltaTicks = Mathf.RoundToInt(deltaSeconds * this.TickRate);
            this.SeekRelativeTicks(deltaTicks);
        }

        public void Close()
        {
            this.IsPlaying = false;
            this.isPreparingNativePlayback = false;
            this.nativePlayback.Close();
            if (this.startedLocalSessionForPlayback)
            {
                this.StopLocalPlaybackSession();
            }

            this.recorder.SetRecordingSuppressed(false, "replay playback closed");
            this.startedLocalSessionForPlayback = false;
            this.localSessionHasStarted = false;
            this.nativePrepareStartRealtime = 0f;
            this.nextSpectatorEnforceRealtime = 0f;
            this.currentFilePath = null;
            this.session = null;
            this.pendingLoadTask = null;
            this.pendingLoadException = null;
        }

        private bool StartNativePlayback()
        {
            if (this.session == null)
            {
                return false;
            }

            if (!this.nativePlayback.TryPlay(this.session, this.currentFilePath))
            {
                return false;
            }

            this.IsPlaying = true;
            this.EnforceSpectatorMode();
            ReplayModLog.Info("Playing replay with native Puck replay actors: " + this.currentFilePath);
            return true;
        }

        private bool TryCompletePendingLoad()
        {
            if (this.session != null)
            {
                return true;
            }

            if (this.pendingLoadTask == null)
            {
                return false;
            }

            if (!this.pendingLoadTask.IsCompleted)
            {
                return false;
            }

            if (this.pendingLoadTask.IsFaulted)
            {
                this.pendingLoadException = this.pendingLoadTask.Exception != null
                    ? this.pendingLoadTask.Exception.GetBaseException()
                    : new InvalidOperationException("unknown replay load failure");
                this.pendingLoadTask = null;
                return false;
            }

            this.session = this.pendingLoadTask.Result;
            this.pendingLoadTask = null;
            ReplayModLog.Info("Replay file loaded: " + this.currentFilePath);
            return true;
        }

        private bool IsNativePlaybackEnvironmentReady()
        {
            if (!this.nativePlayback.CanPlay)
            {
                return false;
            }

            Scene activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (activeScene.name != "level_default")
            {
                return false;
            }

            if (global::SceneManager.IsSceneLoadInProgress || !global::SceneManager.IsInitialSceneLoaded)
            {
                return false;
            }

            return true;
        }

        private void EnforceSpectatorMode()
        {
            float realtime = Time.realtimeSinceStartup;
            if (realtime < this.nextSpectatorEnforceRealtime)
            {
                return;
            }

            this.nextSpectatorEnforceRealtime = realtime + 0.75f;
            this.nativePlayback.EnforceSpectatorMode();
        }

        private void StopLocalPlaybackSession()
        {
            try
            {
                if (Unity.Netcode.NetworkManager.Singleton != null && Unity.Netcode.NetworkManager.Singleton.IsClient)
                {
                    Unity.Netcode.NetworkManager.Singleton.Shutdown(true);
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Failed to stop local replay session: " + exception.Message);
            }
        }

        private void TrackLocalPlaybackSessionState()
        {
            if (!this.startedLocalSessionForPlayback || this.localSessionHasStarted)
            {
                return;
            }

            Unity.Netcode.NetworkManager networkManager = Unity.Netcode.NetworkManager.Singleton;
            if (networkManager != null && (networkManager.IsClient || networkManager.IsServer || networkManager.IsListening))
            {
                this.localSessionHasStarted = true;
                ReplayModLog.Info("Local replay playback session started.");
            }
        }

        private bool IsLocalPlaybackSessionStopped()
        {
            Unity.Netcode.NetworkManager networkManager = Unity.Netcode.NetworkManager.Singleton;
            if (networkManager == null)
            {
                return true;
            }

            return !networkManager.IsClient && !networkManager.IsServer && !networkManager.IsListening;
        }
    }
}
