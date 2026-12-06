param([ValidateSet('Modern', 'B1213', 'SignatureMismatch', 'Legacy')][string]$Mode = 'Modern')

$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '../PuckReplayMod/Playback/ReplayKinematicCompat.cs') -Raw
$stubs = @'
namespace UnityEngine {
    public class Component {
        public Component Synchronized;
        public Component GetComponent(System.Type type) { return Synchronized; }
    }
}
namespace HarmonyLib {
    public static class AccessTools {
        public static System.Type TypeByName(string name) { return typeof(SynchronizedObject).Assembly.GetType(name); }
        public static System.Reflection.PropertyInfo Property(System.Type type, string name) { return type.GetProperty(name); }
        public static System.Reflection.MethodInfo Method(System.Type type, string name, System.Type[] args = null) {
            return args == null ? type.GetMethod(name) : type.GetMethod(name, args);
        }
    }
}
public enum SynchronizedObjectDriveCadence { PerFrame, PerTick }
public class SynchronizedObject : UnityEngine.Component {
    public bool IsDrivenExternally { get; private set; }
    public SynchronizedObjectDriveCadence Cadence;
    public void DriveExternally(SynchronizedObjectDriveCadence cadence) { Cadence = cadence; IsDrivenExternally = true; }
}
namespace PuckReplayMod {
    internal static class GameVersionCompat { public static bool HasLegacyReplayPlayer = false; }
    internal static class ReplayModLog { public static int Warnings; public static void Warning(string text) { Warnings++; System.Console.WriteLine(text); } }
    public static class KinematicTest {
        public static string Mode;
        public static void Run() {
            var synchronized = new SynchronizedObject();
            var body = new UnityEngine.Component { Synchronized = synchronized };
            if (Mode != "Modern" && Mode != "B1213") {
                GameVersionCompat.HasLegacyReplayPlayer = Mode == "Legacy";
                ReplayKinematicCompat.EnsureDrivenExternally(body, "body");
                ReplayKinematicCompat.EnsureDrivenExternally(body, "stick");
                int expectedWarnings = Mode == "Legacy" ? 0 : 1;
                if (ReplayKinematicCompat.IsSupported || ReplayModLog.Warnings != expectedWarnings)
                    throw new System.Exception("FAIL: The unsupported API warning count is incorrect.");
                System.Console.WriteLine("PASS: The unsupported API warning count is " + expectedWarnings + ".");
                return;
            }
            ReplayKinematicCompat.EnsureDrivenExternally(body, "body");
            if (!synchronized.IsDrivenExternally) throw new System.Exception("FAIL: The replay body is dynamic.");
            if (synchronized.Cadence != SynchronizedObjectDriveCadence.PerFrame) throw new System.Exception("FAIL: The cadence is not PerFrame.");
            ReplayKinematicCompat.EnsureDrivenExternally(body, "body");
            System.Console.WriteLine("PASS: The replay body is kinematic with PerFrame cadence.");
        }
    }
}
'@
if ($Mode -ne 'Modern') {
    $stubs = $stubs.Replace('void DriveExternally(SynchronizedObjectDriveCadence cadence) { Cadence = cadence;', 'void DriveExternally() {')
}
if ($Mode -eq 'B1213') {
    $stubs = $stubs.Replace('return typeof(SynchronizedObject).Assembly.GetType(name);', 'return name == "SynchronizedObjectDriveCadence" ? null : typeof(SynchronizedObject).Assembly.GetType(name);')
}
Add-Type -TypeDefinition ($source + $stubs)
[PuckReplayMod.KinematicTest]::Mode = $Mode
[PuckReplayMod.KinematicTest]::Run()
