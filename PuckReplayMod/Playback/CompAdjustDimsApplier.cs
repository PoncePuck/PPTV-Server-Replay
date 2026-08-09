using System;
using System.Reflection;

namespace PuckReplayMod
{
    // Puts the rink back the size it was when the replay was recorded.
    //
    // The recorder already captures Competitive Adjustments' geometry (CompAdjustDimsSource ->
    // CompAdjustDimsCodec -> the CompAdjustDims event) and playback already tracks it; this is the
    // half that actually applies it. Without it a replay of a resized rink plays on a vanilla one:
    // the recorded positions are true world positions, so players skate through the boards and the
    // puck crosses a goal line that is not where the net is.
    //
    // It drives CA's own config and refresh rather than writing transforms directly, for two reasons:
    // CA re-applies from its config once a second and on every body spawn, so a direct transform
    // write is undone within a second; and the goal maths (arena-scale division, goal-line pin, back
    // offset in local space) is exactly what CA already gets right.
    //
    // Everything is reflection: the mod keeps no compile-time dependency on CA and must load fine
    // without it. If any single target is missing the applier disables itself -- a half-applied
    // resize is worse than none.
    internal sealed class CompAdjustDimsApplier
    {
        private const string ConfigManagerTypeName = "CompetitiveAdjustments.ConfigManager";
        private const string GoalNetTweaksTypeName = "DashFallMod.GoalNetTweaks";

        private static bool resolved;
        private static bool available;
        private static PropertyInfo configProperty;
        private static FieldInfo enableCompAdjustField;
        private static FieldInfo compAdjustField;
        private static FieldInfo enableArenaTweaksField;
        private static FieldInfo enableGoalNetTweaksField;
        private static FieldInfo arenaScaleXField;
        private static FieldInfo arenaScaleYField;
        private static FieldInfo arenaScaleZField;
        private static FieldInfo arenaOffsetXField;
        private static FieldInfo arenaOffsetYField;
        private static FieldInfo arenaOffsetZField;
        private static FieldInfo goalSizeScaleXField;
        private static FieldInfo goalSizeScaleYField;
        private static FieldInfo goalSizeScaleZField;
        private static FieldInfo goalThicknessScaleField;
        private static FieldInfo goalBackOffsetField;
        private static MethodInfo refreshAllMethod;

        private bool captured;
        // The exact ServerConfig instance the snapshot came from. CA's ReloadConfig replaces the
        // object rather than mutating it, so identity is how Restore tells "still mine" from
        // "reloaded underneath me".
        private object capturedConfig;
        private CapturedConfig snapshot;
        private bool hasAppliedDims;
        private CompAdjustDimsPayload appliedDims;

        // Called once when playback starts, before any dims are applied.
        public void Capture()
        {
            if (this.captured || !Resolve())
            {
                return;
            }

            try
            {
                // RefreshAll lazily calls ReloadConfig() the first time it runs as a server and only
                // then sets its own guard flag. Running it here burns that one-shot reload, so the
                // values written below are not silently replaced by whatever is on disk.
                InvokeRefreshAll(false);

                object config = configProperty.GetValue(null, null);
                object compAdjust = config != null ? compAdjustField.GetValue(config) : null;
                if (config == null || compAdjust == null)
                {
                    ReplayModLog.Warning("Competitive Adjustments has no live config yet; this replay will play on the rink as currently configured.");
                    return;
                }

                this.snapshot = new CapturedConfig
                {
                    EnableCompAdjust = (bool)enableCompAdjustField.GetValue(config),
                    EnableArenaTweaks = (bool)enableArenaTweaksField.GetValue(compAdjust),
                    EnableGoalNetTweaks = (bool)enableGoalNetTweaksField.GetValue(compAdjust),
                    ArenaScaleX = (float)arenaScaleXField.GetValue(compAdjust),
                    ArenaScaleY = (float)arenaScaleYField.GetValue(compAdjust),
                    ArenaScaleZ = (float)arenaScaleZField.GetValue(compAdjust),
                    ArenaOffsetX = (float)arenaOffsetXField.GetValue(compAdjust),
                    ArenaOffsetY = (float)arenaOffsetYField.GetValue(compAdjust),
                    ArenaOffsetZ = (float)arenaOffsetZField.GetValue(compAdjust),
                    GoalSizeScaleX = (float)goalSizeScaleXField.GetValue(compAdjust),
                    GoalSizeScaleY = (float)goalSizeScaleYField.GetValue(compAdjust),
                    GoalSizeScaleZ = (float)goalSizeScaleZField.GetValue(compAdjust),
                    GoalThicknessScale = (float)goalThicknessScaleField.GetValue(compAdjust),
                    GoalBackOffset = (float)goalBackOffsetField.GetValue(compAdjust)
                };
                this.capturedConfig = config;
                this.captured = true;
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not read the Competitive Adjustments config; the replay rink will not be resized: " + exception.Message);
                available = false;
            }
        }

        // dims == null means the recording carries no geometry, i.e. it was played on a vanilla rink.
        // That is applied too: leaving the viewer's own rink settings in place would distort a replay
        // just as badly as ignoring a recorded resize.
        public void Apply(CompAdjustDimsPayload dims)
        {
            if (!this.captured || !available)
            {
                return;
            }

            if (this.hasAppliedDims && DimsEqual(this.appliedDims, dims))
            {
                return;
            }

            try
            {
                object config = configProperty.GetValue(null, null);
                object compAdjust = config != null ? compAdjustField.GetValue(config) : null;
                if (config == null || compAdjust == null)
                {
                    return;
                }

                if (dims == null)
                {
                    // Only the two geometry sub-flags. EnableCompAdjust is CA's whole-section master:
                    // clearing it would also switch off unrelated gameplay features the viewer has
                    // on (sprint trail, stick spin fatigue, free blade, ...), which has nothing to do
                    // with the rink being vanilla.
                    enableArenaTweaksField.SetValue(compAdjust, false);
                    enableGoalNetTweaksField.SetValue(compAdjust, false);
                }
                else
                {
                    // The master flag has to be on for CompAdjustEffective to return the live config
                    // at all, so there is no way to apply geometry without it; it is restored after.
                    // The sub-flags are forced on even for all-default dims, because CA already
                    // collapses a disabled section to vanilla defaults on the recording side and
                    // re-gating here would apply that collapse a second time.
                    enableCompAdjustField.SetValue(config, true);
                    enableArenaTweaksField.SetValue(compAdjust, true);
                    enableGoalNetTweaksField.SetValue(compAdjust, true);
                    arenaScaleXField.SetValue(compAdjust, Scale(dims.ArenaScaleX));
                    arenaScaleYField.SetValue(compAdjust, Scale(dims.ArenaScaleY));
                    arenaScaleZField.SetValue(compAdjust, Scale(dims.ArenaScaleZ));
                    arenaOffsetXField.SetValue(compAdjust, Offset(dims.ArenaOffsetX));
                    arenaOffsetYField.SetValue(compAdjust, Offset(dims.ArenaOffsetY));
                    arenaOffsetZField.SetValue(compAdjust, Offset(dims.ArenaOffsetZ));
                    goalSizeScaleXField.SetValue(compAdjust, Scale(dims.GoalSizeX));
                    goalSizeScaleYField.SetValue(compAdjust, Scale(dims.GoalSizeY));
                    goalSizeScaleZField.SetValue(compAdjust, Scale(dims.GoalSizeZ));
                    goalThicknessScaleField.SetValue(compAdjust, Scale(dims.GoalThickness));
                    goalBackOffsetField.SetValue(compAdjust, Offset(dims.GoalBackOffset));
                }

                InvokeRefreshAll(true);
                this.hasAppliedDims = true;
                this.appliedDims = dims;
                ReplayModLog.Info(dims == null
                    ? "Replay rink set to vanilla dimensions."
                    : "Replay rink resized to the recorded dimensions (arena " +
                        dims.ArenaScaleX + "/" + dims.ArenaScaleY + "/" + dims.ArenaScaleZ + ").");
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Failed to apply the recorded rink dimensions: " + exception.Message);
                available = false;
            }
        }

        // Non-negotiable: ConfigManager.Config is the operator's live config and CA can persist it,
        // and leaving arena tweaks on would leave CA's global patches installed.
        public void Restore()
        {
            if (!this.captured)
            {
                this.hasAppliedDims = false;
                this.appliedDims = null;
                this.capturedConfig = null;
                return;
            }

            bool didApply = this.hasAppliedDims;
            object capturedConfigObject = this.capturedConfig;
            this.captured = false;
            this.hasAppliedDims = false;
            this.appliedDims = null;
            this.capturedConfig = null;
            if (!didApply)
            {
                // Nothing was ever written, so there is nothing to put back -- and refreshing anyway
                // would force CA to announce an arena change that never happened.
                return;
            }

            // Deliberately NOT gated on `available`. Apply() writes the config before calling CA's
            // refresh, so a throw from that refresh clears `available` with the replay's geometry
            // already installed in the operator's live config -- exactly the state that most needs
            // putting back. Restoring depends only on having a snapshot.
            try
            {
                object config = configProperty.GetValue(null, null);
                object compAdjust = config != null ? compAdjustField.GetValue(config) : null;
                if (config == null || compAdjust == null)
                {
                    return;
                }

                if (!ReferenceEquals(config, capturedConfigObject))
                {
                    // CA reloaded its config from disk during playback (an admin save, a /reload),
                    // which replaces the whole object. The values captured belong to an object nobody
                    // reads any more, and the freshly loaded ones are what the operator wants --
                    // stamping the snapshot over them would undo their reload.
                    ReplayModLog.Info("Competitive Adjustments reloaded its config during playback; leaving the reloaded values in place.");
                    return;
                }

                enableCompAdjustField.SetValue(config, this.snapshot.EnableCompAdjust);
                enableArenaTweaksField.SetValue(compAdjust, this.snapshot.EnableArenaTweaks);
                enableGoalNetTweaksField.SetValue(compAdjust, this.snapshot.EnableGoalNetTweaks);
                arenaScaleXField.SetValue(compAdjust, this.snapshot.ArenaScaleX);
                arenaScaleYField.SetValue(compAdjust, this.snapshot.ArenaScaleY);
                arenaScaleZField.SetValue(compAdjust, this.snapshot.ArenaScaleZ);
                arenaOffsetXField.SetValue(compAdjust, this.snapshot.ArenaOffsetX);
                arenaOffsetYField.SetValue(compAdjust, this.snapshot.ArenaOffsetY);
                arenaOffsetZField.SetValue(compAdjust, this.snapshot.ArenaOffsetZ);
                goalSizeScaleXField.SetValue(compAdjust, this.snapshot.GoalSizeScaleX);
                goalSizeScaleYField.SetValue(compAdjust, this.snapshot.GoalSizeScaleY);
                goalSizeScaleZField.SetValue(compAdjust, this.snapshot.GoalSizeScaleZ);
                goalThicknessScaleField.SetValue(compAdjust, this.snapshot.GoalThicknessScale);
                goalBackOffsetField.SetValue(compAdjust, this.snapshot.GoalBackOffset);
                InvokeRefreshAll(true);
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Failed to restore the Competitive Adjustments config after playback: " + exception.Message);
            }
        }

        // A replay file is untrusted input, so its geometry gets the same treatment CA gives values
        // that arrive over the wire: non-finite becomes the default, and the range is clamped. CA
        // deliberately does NOT clamp on the host path -- it trusts the operator's own config file --
        // so a corrupt or hand-edited replay would otherwise put 1e9 straight onto a Transform.
        private const float MinScale = 0.05f;
        private const float MaxScale = 20f;
        private const float MaxOffset = 500f;

        private static float Scale(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                return 1f;
            }

            return value < MinScale ? MinScale : (value > MaxScale ? MaxScale : value);
        }

        private static float Offset(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                return 0f;
            }

            return value < -MaxOffset ? -MaxOffset : (value > MaxOffset ? MaxOffset : value);
        }

        private static void InvokeRefreshAll(bool sendOnArenaSyncEvent)
        {
            refreshAllMethod.Invoke(null, new object[] { sendOnArenaSyncEvent });
        }

        private static bool DimsEqual(CompAdjustDimsPayload left, CompAdjustDimsPayload right)
        {
            if (left == null || right == null)
            {
                return ReferenceEquals(left, right);
            }

            // float.Equals, not ==, so a NaN slot compares equal to itself -- matching the recorder's
            // own comparison. With == a single NaN would make this false forever, and Apply would run
            // a full CA refresh (FindObjectsByType, collider work, a proxy-visual rebuild) on every
            // playback tick.
            return left.ArenaScaleX.Equals(right.ArenaScaleX) &&
                left.ArenaScaleY.Equals(right.ArenaScaleY) &&
                left.ArenaScaleZ.Equals(right.ArenaScaleZ) &&
                left.ArenaOffsetX.Equals(right.ArenaOffsetX) &&
                left.ArenaOffsetY.Equals(right.ArenaOffsetY) &&
                left.ArenaOffsetZ.Equals(right.ArenaOffsetZ) &&
                left.GoalSizeX.Equals(right.GoalSizeX) &&
                left.GoalSizeY.Equals(right.GoalSizeY) &&
                left.GoalSizeZ.Equals(right.GoalSizeZ) &&
                left.GoalThickness.Equals(right.GoalThickness) &&
                left.GoalBackOffset.Equals(right.GoalBackOffset);
        }

        private static bool Resolve()
        {
            if (resolved)
            {
                return available;
            }

            try
            {
                Type configManagerType = FindType(ConfigManagerTypeName);
                Type goalNetTweaksType = FindType(GoalNetTweaksTypeName);
                if (configManagerType == null || goalNetTweaksType == null)
                {
                    // Deliberately not latched: CA is enabled per playback session, and its assembly
                    // is only loaded on the first Enable(). A replay opened while already in a host
                    // session skips that enable entirely, so "not found" here must stay retryable or
                    // one such replay would disable rink resizing for the rest of the process.
                    return false;
                }

                resolved = true;

                configProperty = configManagerType.GetProperty("Config", BindingFlags.Public | BindingFlags.Static);
                refreshAllMethod = goalNetTweaksType.GetMethod(
                    "RefreshAll",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new Type[] { typeof(bool) },
                    null);
                if (configProperty == null || refreshAllMethod == null)
                {
                    ReplayModLog.Warning("Competitive Adjustments is present but its config/refresh entry points moved; replay rink resizing is disabled.");
                    return false;
                }

                Type serverConfigType = configProperty.PropertyType;
                enableCompAdjustField = serverConfigType.GetField("EnableCompAdjust");
                compAdjustField = serverConfigType.GetField("CompAdjust");
                if (enableCompAdjustField == null || compAdjustField == null)
                {
                    ReplayModLog.Warning("Competitive Adjustments config layout changed; replay rink resizing is disabled.");
                    return false;
                }

                Type compAdjustType = compAdjustField.FieldType;
                enableArenaTweaksField = compAdjustType.GetField("EnableArenaTweaks");
                enableGoalNetTweaksField = compAdjustType.GetField("EnableGoalNetTweaks");
                arenaScaleXField = compAdjustType.GetField("ArenaScaleX");
                arenaScaleYField = compAdjustType.GetField("ArenaScaleY");
                arenaScaleZField = compAdjustType.GetField("ArenaScaleZ");
                arenaOffsetXField = compAdjustType.GetField("ArenaOffsetX");
                arenaOffsetYField = compAdjustType.GetField("ArenaOffsetY");
                arenaOffsetZField = compAdjustType.GetField("ArenaOffsetZ");
                goalSizeScaleXField = compAdjustType.GetField("GoalSizeScaleX");
                goalSizeScaleYField = compAdjustType.GetField("GoalSizeScaleY");
                goalSizeScaleZField = compAdjustType.GetField("GoalSizeScaleZ");
                goalThicknessScaleField = compAdjustType.GetField("GoalThicknessScale");
                goalBackOffsetField = compAdjustType.GetField("GoalBackOffset");

                // All or nothing: a partially resized rink is more misleading than an unresized one.
                available = enableArenaTweaksField != null && enableGoalNetTweaksField != null &&
                    arenaScaleXField != null && arenaScaleYField != null && arenaScaleZField != null &&
                    arenaOffsetXField != null && arenaOffsetYField != null && arenaOffsetZField != null &&
                    goalSizeScaleXField != null && goalSizeScaleYField != null && goalSizeScaleZField != null &&
                    goalThicknessScaleField != null && goalBackOffsetField != null;
                if (!available)
                {
                    ReplayModLog.Warning("Competitive Adjustments config layout changed; replay rink resizing is disabled.");
                }

                return available;
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not bind to Competitive Adjustments; replay rink resizing is disabled: " + exception.Message);
                available = false;
                return false;
            }
        }

        // Whether CA's assembly is in the domain at all, however it was installed -- a Workshop
        // subscription, or a local Plugins folder under any name. A better test than the folder name
        // for "is CA already here", which is what decides whether the mod needs enabling.
        internal static bool IsCompetitiveAdjustmentsLoaded()
        {
            return FindType(ConfigManagerTypeName) != null;
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(fullName, false);
                if (type != null)
                {
                    return type;
                }
            }

            return null;
        }

        private struct CapturedConfig
        {
            public bool EnableCompAdjust;
            public bool EnableArenaTweaks;
            public bool EnableGoalNetTweaks;
            public float ArenaScaleX;
            public float ArenaScaleY;
            public float ArenaScaleZ;
            public float ArenaOffsetX;
            public float ArenaOffsetY;
            public float ArenaOffsetZ;
            public float GoalSizeScaleX;
            public float GoalSizeScaleY;
            public float GoalSizeScaleZ;
            public float GoalThicknessScale;
            public float GoalBackOffset;
        }
    }
}
