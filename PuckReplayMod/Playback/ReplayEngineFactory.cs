using System.Runtime.CompilerServices;

namespace PuckReplayMod
{
    internal static class ReplayEngineFactory
    {
        public static IReplayEngine Create(ReplayModSettings settings)
        {
#if PUCK_LEGACY_REPLAY
            if (GameVersionCompat.HasLegacyReplayPlayer)
            {
                return CreateLegacy(settings);
            }
#endif
            return CreateModern(settings);
        }

#if PUCK_LEGACY_REPLAY
        // Kept in its own non-inlined method on purpose. Mono resolves a newobj's target class when
        // the *containing* method is JIT-compiled, so constructing LegacyReplayEngine from the
        // shared Create above would load that class -- and the replay structs its fields are typed
        // on, which B1213 deleted -- even on a build where the branch is never taken. Isolated like
        // this, the class is only ever loaded on a build that has those types.
        //
        // The #if is for the B1213 compile gate, which drops the legacy sources; the shipping build
        // always defines PUCK_LEGACY_REPLAY and contains both engines.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IReplayEngine CreateLegacy(ReplayModSettings settings)
        {
            return new LegacyReplayEngine(settings);
        }
#endif

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IReplayEngine CreateModern(ReplayModSettings settings)
        {
            return new ModernReplayEngine(settings);
        }
    }
}
