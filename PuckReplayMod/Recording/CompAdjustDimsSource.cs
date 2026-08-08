using System;
using System.Reflection;

namespace PuckReplayMod
{
    // Reads Competitive Adjustments' current rink/goal geometry (a raw float[]) by reflection,
    // so the Replay Mod keeps NO compile-time dependency on CA and loads fine on machines
    // without it. Resolves CompetitiveAdjustments.ReplayDims.CurrentDims() once; if CA is
    // absent (or the method is gone) it stays disabled and every read returns false -- which
    // the recorder treats as "no dims", i.e. a vanilla rink.
    //
    // The value follows the machine that is recording: authoritative on a server, the synced
    // value on a client. A client recording on a CA server WITHOUT CA installed locally has
    // nothing to read here and so captures no dims -- the accepted trade of the quiet (no-chat)
    // path. Dedicated-server recording always has CA loaded, so it always captures.
    internal static class CompAdjustDimsSource
    {
        private static bool resolved;
        private static MethodInfo method; // null after resolving means CA is not present

        public static bool TryRead(out float[] values)
        {
            values = null;

            if (!resolved)
            {
                resolved = true;
                method = ResolveMethod();
            }

            if (method == null)
            {
                return false;
            }

            try
            {
                values = method.Invoke(null, null) as float[];
                return values != null;
            }
            catch
            {
                // A throw out of CA's accessor must never disturb recording. Drop it for the
                // rest of the session instead of re-throwing on every poll.
                method = null;
                return false;
            }
        }

        private static MethodInfo ResolveMethod()
        {
            try
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type type = assembly.GetType("CompetitiveAdjustments.ReplayDims", false);
                    if (type != null)
                    {
                        return type.GetMethod(
                            "CurrentDims",
                            BindingFlags.Public | BindingFlags.Static,
                            null,
                            Type.EmptyTypes,
                            null);
                    }
                }
            }
            catch
            {
                // A failure scanning the domain just means we treat CA as absent.
            }

            return null;
        }
    }
}
