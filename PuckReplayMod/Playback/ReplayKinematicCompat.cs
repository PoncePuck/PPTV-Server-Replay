using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckReplayMod
{
    // Safety net for the rigidbody handling of replay objects.
    //
    // Up to B1153, spawning a puck/body/stick with IsReplay set froze its rigidbody
    // (RigidbodyConstraints.FreezeAll), so nothing the physics engine did could move it between
    // the mod's pose writes. B1213 removed that and instead makes replay objects kinematic through
    // SynchronizedObject.DriveExternally(), driven off the spawn events. If that ever fails to
    // fire, a replay body is a *fully dynamic* rigidbody with no constraints -- it falls under
    // gravity and gets shoved by collisions between pose writes, which looks like a physics bug
    // rather than a missing hook. This turns that into one warning and a fix.
    //
    // Everything here is reflection: SynchronizedObject exists on B1153 but its DriveExternally /
    // IsDrivenExternally members do not, so binding to them at compile time would stop this file
    // loading on the older build.
    internal static class ReplayKinematicCompat
    {
        private static readonly Type SynchronizedObjectType = AccessTools.TypeByName("SynchronizedObject");
        private static readonly PropertyInfo IsDrivenExternallyProperty =
            SynchronizedObjectType != null ? AccessTools.Property(SynchronizedObjectType, "IsDrivenExternally") : null;
        private static readonly MethodInfo DriveExternallyMethod =
            SynchronizedObjectType != null ? AccessTools.Method(SynchronizedObjectType, "DriveExternally") : null;

        private static bool warned;

        public static bool IsSupported
        {
            get { return SynchronizedObjectType != null && IsDrivenExternallyProperty != null && DriveExternallyMethod != null; }
        }

        public static void EnsureDrivenExternally(Component replayObject, string description)
        {
            if (!IsSupported || replayObject == null)
            {
                return;
            }

            try
            {
                Component synchronizedObject = replayObject.GetComponent(SynchronizedObjectType);
                if (synchronizedObject == null)
                {
                    return;
                }

                object isDriven = IsDrivenExternallyProperty.GetValue(synchronizedObject, null);
                if (isDriven is bool && (bool)isDriven)
                {
                    return;
                }

                DriveExternallyMethod.Invoke(synchronizedObject, null);
                if (!warned)
                {
                    warned = true;
                    ReplayModLog.Warning(
                        "Replay " + description + " spawned without being handed over to external control; " +
                        "forced it kinematic so physics cannot move it. Playback should still look right, " +
                        "but this means Puck changed how replay objects are set up.");
                }
            }
            catch (Exception exception)
            {
                if (!warned)
                {
                    warned = true;
                    ReplayModLog.Warning("Could not verify replay object physics handover: " + exception.Message);
                }
            }
        }
    }
}
