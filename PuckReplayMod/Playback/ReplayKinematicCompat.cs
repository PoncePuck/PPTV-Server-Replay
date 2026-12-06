using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckReplayMod
{
    // Make modern replay bodies kinematic. B1153 freezes them at spawn and has no drive API.
    // Use reflection so the root DLL can load on B1153.
    internal static class ReplayKinematicCompat
    {
        private static readonly Type SynchronizedObjectType = AccessTools.TypeByName("SynchronizedObject");
        private static readonly PropertyInfo IsDrivenExternallyProperty =
            SynchronizedObjectType != null ? AccessTools.Property(SynchronizedObjectType, "IsDrivenExternally") : null;
        private static readonly Type DriveCadenceType = AccessTools.TypeByName("SynchronizedObjectDriveCadence");
        private static readonly MethodInfo DriveExternallyMethod =
            SynchronizedObjectType != null && DriveCadenceType != null
                ? AccessTools.Method(SynchronizedObjectType, "DriveExternally", new[] { DriveCadenceType }) : null;
        private static readonly object[] DriveArguments =
            DriveCadenceType != null && DriveCadenceType.IsEnum && Enum.IsDefined(DriveCadenceType, "PerFrame")
                ? new[] { Enum.Parse(DriveCadenceType, "PerFrame") } : null;

        private static bool warned;

        public static bool IsSupported
        {
            get
            {
                return IsDrivenExternallyProperty != null && IsDrivenExternallyProperty.PropertyType == typeof(bool) &&
                    IsDrivenExternallyProperty.CanRead && DriveExternallyMethod != null &&
                    !DriveExternallyMethod.IsStatic && DriveExternallyMethod.ReturnType == typeof(void) && DriveArguments != null;
            }
        }

        public static void EnsureDrivenExternally(Component replayObject, string description)
        {
            if (replayObject == null)
            {
                return;
            }

            if (!IsSupported)
            {
                if (!GameVersionCompat.HasLegacyReplayPlayer && !warned)
                {
                    warned = true;
                    ReplayModLog.Warning("Replay physics API signature does not match: expected DriveExternally(SynchronizedObjectDriveCadence) and PerFrame.");
                }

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

                DriveExternallyMethod.Invoke(synchronizedObject, DriveArguments);
            }
            catch (Exception exception)
            {
                if (!warned)
                {
                    warned = true;
                    ReplayModLog.Warning("Cannot set replay " + description + " to external control: " + exception.Message);
                }
            }
        }
    }
}
