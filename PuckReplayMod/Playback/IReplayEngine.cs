namespace PuckReplayMod
{
    // The part of playback that differs between Puck builds: spawning the replay world, posing it
    // each tick, and moving the playhead. Everything else in NativeReplayPlaybackService --
    // cameras, renderer hiding, scene preparation, the camera-target timeline, lazy chunk loading
    // -- is build-independent and talks to whichever engine was selected at load.
    //
    // Ticks throughout are replay ticks at the recording's own capture rate, not game ticks.
    internal interface IReplayEngine
    {
        // Whether this engine can drive a replay right now, and if not, why (surfaced in the UI).
        bool IsAvailable { get; }
        string UnavailableReason { get; }

        bool IsRunning { get; }
        bool IsPaused { get; }
        float PlaybackSpeed { get; }

        // The tick currently shown. Distinct from the engine's internal playhead, which may have
        // run one tick further while applying events.
        int VisibleTick { get; }

        // Bounds of the events the engine currently holds. Used as a fallback when the header has
        // no total-tick count, and to clamp single-tick stepping.
        int MapMinTick { get; }
        int MapMaxTick { get; }

        // Starting and seeking are split into three steps so that nothing touches the world until
        // the recording is known to be playable. The caller tears the practice session down between
        // TryLoad and Begin, and an unplayable file must not leave it torn down.
        //
        //   TryLoad  - read and validate a recording; no side effects outside the engine.
        //   Suspend  - stop whatever is currently playing, keeping the loaded recording.
        //   Begin    - spawn the world and start at fromTick.
        //
        // `isPrimary` marks the recording as the whole thing rather than a slice, so a later seek
        // can go back to it via RestoreFullRecording.
        bool TryLoad(ReplaySessionData session, int tickRate, bool isPrimary);
        void RestoreFullRecording();
        void Suspend();
        bool Begin(int fromTick);

        // Extra events arriving from lazy chunk loading, always for ticks after everything held.
        void AppendSession(ReplaySessionData additional);

        // The recording's true final tick, which on a lazily loaded replay is further out than the
        // events currently held. Without it an engine cannot tell "waiting for the next chunk" from
        // "this is the end", and would stop partway through a long replay.
        void SetEndTick(int endTick);

        void Stop();

        void SetPaused(bool paused);
        void SetPlaybackSpeed(float speed);
        void SetVisibleTick(int tick);
        void RunImmediateThrough(int targetTick);
        void RunImmediateThrough(int targetTick, int maxTicks);

        // Called once per frame while a replay is playing.
        void Advance();

        // Pose every replay object as of targetTick. Needed after any restart, and after any jump
        // the playhead did not walk through.
        //
        // This relies on the recorder emitting every live body, stick and puck in every transform
        // frame (ClientReplayRecorder.RecordTransformFrame), so the newest frame at or before the
        // target is a complete picture. If frames ever become sparse or delta-encoded, this has to
        // start walking backwards per entity instead.
        void ApplyLatestTransformsThrough(int targetTick);

        // Hold paused objects in place against anything the game still simulates on them.
        void EnforcePausedSnapshots();

        // Smooth between recorded ticks while playing below 1x, where the gap between samples is
        // long enough to read as stutter.
        void ApplyInterFrameInterpolation();

        // Whether any spawn/despawn happens in (lowerExclusiveTick, upperInclusiveTick]. Stepping
        // backwards across one is refused, and interpolating across one would blend poses of
        // objects that do not both exist.
        bool HasLifecycleEventsBetween(int lowerExclusiveTick, int upperInclusiveTick);
    }
}
