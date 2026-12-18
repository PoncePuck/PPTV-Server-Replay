# Resolves every type, field and method the *shipped* DLL references against a given set of Puck
# assemblies, and reports anything that no longer exists.
#
# This is a strictly stronger check than recompiling the sources against those assemblies, and it
# catches the one class of break a recompile cannot: a *changed signature*. The shipped DLL carries
# a reference to the old signature and fails at JIT, while the source recompiles happily against the
# new one and a compile gate goes green. ReplayPlayer.Server_StartReplay changed exactly that way
# between B1153 and B1213.
#
# What the categories mean on Mono, which is what Puck runs:
#
#   BASE/IFACE  A base class or interface that no longer resolves. These are resolved eagerly when
#               anything calls Assembly.GetTypes() -- which Puck's own plugin loader does to find
#               the entry point -- so even one of these takes the whole mod down at load. Must be 0.
#
#   FIELDS      A field whose type no longer resolves. Poisons its declaring class the moment
#               anything initialises it, and Type.IsAssignableFrom (again, used by Puck's plugin
#               loader) initialises every type it is handed. Must be 0.
#
#   METHOD      A signature or method body referencing something gone. Resolved lazily, per method,
#               when that method is first JIT-compiled -- so these are safe as long as the method is
#               never called on that build. Expected to be non-zero: the legacy playback engine is
#               written against pre-B1213 replay types on purpose.
#
# Usage:
#   pwsh ./check-references.ps1                       # shipped DLL vs libs_1213
#   pwsh ./check-references.ps1 -Libs libs_1153       # ...vs the build it was compiled against
#   pwsh ./check-references.ps1 -Detailed             # list every site, not just the summary
param(
  [string]$Libs = "libs_1213",
  [string]$Dll = "",
  [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
  [switch]$Detailed
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $Dll) { $Dll = "bin/$Configuration/net4.8/PuckReplayMod.dll" }
if (-not [System.IO.Path]::IsPathRooted($Libs)) { $Libs = Join-Path $root $Libs }
if (-not [System.IO.Path]::IsPathRooted($Dll)) { $Dll = Join-Path $root $Dll }

# Types whose method bodies are allowed to reference members a newer build removed. Each is
# unreachable on that build -- see ReplayEngineFactory for how, and the csproj for the matching
# compile-gate exclusions. Anything outside this list is a real break.
$legacyOnlyTypes = @(
  "PuckReplayMod.LegacyReplayEngine",
  "PuckReplayMod.NativeReplayEventConverter",
  "PuckReplayMod.ReplayPlaybackRuntime",
  "PuckReplayMod.ReplayPlayerControlledPlaybackUpdatePatch",
  "PuckReplayMod.ReplayPlayerInputReplayEventPatch"
)

Add-Type -Path (Join-Path $Libs "Mono.Cecil.dll")

$resolver = New-Object Mono.Cecil.DefaultAssemblyResolver
$resolver.AddSearchDirectory($Libs)
$rp = New-Object Mono.Cecil.ReaderParameters
$rp.AssemblyResolver = $resolver
$rp.ReadingMode = [Mono.Cecil.ReadingMode]::Immediate

$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($Dll, $rp)
$bad = New-Object System.Collections.Generic.HashSet[string]

function Test-TypeRef($tr) {
  if ($null -eq $tr) { return }
  if ($tr -is [Mono.Cecil.GenericInstanceType]) {
    Test-TypeRef $tr.ElementType
    foreach ($a in $tr.GenericArguments) { Test-TypeRef $a }
    return
  }
  if ($tr -is [Mono.Cecil.ArrayType] -or $tr -is [Mono.Cecil.ByReferenceType] -or $tr -is [Mono.Cecil.PointerType]) {
    Test-TypeRef $tr.ElementType; return
  }
  if ($tr -is [Mono.Cecil.GenericParameter]) { return }
  if ($tr.IsNested) { Test-TypeRef $tr.DeclaringType }
  try { $d = $tr.Resolve() } catch { $d = $null }
  if ($null -eq $d) { [void]$bad.Add("TYPE   " + $tr.FullName) }
}

function Test-MemberRef($mr, $kind) {
  if ($null -eq $mr) { return }
  try { $d = $mr.Resolve() } catch { $d = $null }
  if ($null -eq $d) { [void]$bad.Add($kind + " " + $mr.FullName) }
}

$findings = New-Object System.Collections.Generic.List[object]

function Test-AttributeArgument($argument) {
  Test-TypeRef $argument.Type
  if ($argument.Value -is [Mono.Cecil.TypeReference]) { Test-TypeRef $argument.Value }
  elseif ($argument.Value -is [Mono.Cecil.CustomAttributeArgument]) { Test-AttributeArgument $argument.Value }
  elseif ($argument.Value -is [Mono.Cecil.CustomAttributeArgument[]]) {
    foreach ($value in $argument.Value) { Test-AttributeArgument $value }
  }
}

function Test-Attributes($provider) {
  foreach ($attribute in $provider.CustomAttributes) {
    Test-MemberRef $attribute.Constructor 'ATTRIBUTE'
    foreach ($argument in $attribute.ConstructorArguments) { Test-AttributeArgument $argument }
    foreach ($argument in $attribute.Fields) { Test-AttributeArgument $argument.Argument }
    foreach ($argument in $attribute.Properties) { Test-AttributeArgument $argument.Argument }
  }
}

function Test-HarmonyTarget($type) {
  foreach ($attribute in $type.CustomAttributes) {
    if ($attribute.AttributeType.FullName -ne 'HarmonyLib.HarmonyPatch') { continue }
    $targetRef = $null
    $targetName = $null
    foreach ($argument in $attribute.ConstructorArguments) {
      if ($argument.Value -is [Mono.Cecil.TypeReference]) { $targetRef = $argument.Value }
      elseif ($argument.Type.FullName -eq 'System.String') { $targetName = [string]$argument.Value }
    }
    # TargetMethods supplies dynamic targets. This check covers fixed type/name attributes.
    if ($null -eq $targetRef -or -not $targetName) { continue }
    $target = $targetRef.Resolve()
    $candidates = @()
    while ($null -ne $target -and $candidates.Count -eq 0) {
      $candidates = @($target.Methods | Where-Object Name -eq $targetName)
      $target = if ($null -ne $target.BaseType) { $target.BaseType.Resolve() } else { $null }
    }
    if ($candidates.Count -eq 0) {
      [void]$bad.Add("PATCH $($targetRef.FullName)::$targetName")
      continue
    }
    foreach ($patch in $type.Methods) {
      if (-not @($patch.CustomAttributes | Where-Object { $_.AttributeType.Name -in @('HarmonyPrefix', 'HarmonyPostfix') }).Count) { continue }
      foreach ($parameter in $patch.Parameters) {
        if ($parameter.Name.StartsWith('__')) { continue }
        $matches = @($candidates | Where-Object {
          @($_.Parameters | Where-Object {
            $_.Name -eq $parameter.Name -and
            $_.ParameterType.FullName.TrimEnd('&') -eq $parameter.ParameterType.FullName.TrimEnd('&')
          }).Count -gt 0
        })
        if (-not $matches.Count) { [void]$bad.Add("PATCH binding $($targetRef.FullName)::$targetName -> $($parameter.Name)") }
      }
    }
  }
}

function Walk-Type($t) {
  $ctx = $t.FullName

  $bad.Clear()
  Test-TypeRef $t.BaseType
  foreach ($i in $t.Interfaces) { Test-TypeRef $i.InterfaceType }
  Test-Attributes $t
  if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = "BASE/IFACE"; Type = $ctx; Member = ""; Refs = @($bad | Sort-Object) }) }

  $bad.Clear()
  foreach ($f in $t.Fields) { Test-TypeRef $f.FieldType; Test-Attributes $f }
  if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = "FIELDS"; Type = $ctx; Member = ""; Refs = @($bad | Sort-Object) }) }

  foreach ($m in $t.Methods) {
    $bad.Clear()
    Test-Attributes $m
    Test-Attributes $m.MethodReturnType
    Test-TypeRef $m.ReturnType
    foreach ($p in $m.Parameters) { Test-TypeRef $p.ParameterType; Test-Attributes $p }
    if ($m.HasBody) {
      foreach ($v in $m.Body.Variables) { Test-TypeRef $v.VariableType }
      foreach ($ins in $m.Body.Instructions) {
        $op = $ins.Operand
        if ($op -is [Mono.Cecil.TypeReference]) { Test-TypeRef $op }
        elseif ($op -is [Mono.Cecil.MethodReference]) {
          if ($op -is [Mono.Cecil.GenericInstanceMethod]) {
            foreach ($a in $op.GenericArguments) { Test-TypeRef $a }
            Test-MemberRef $op.ElementMethod "METHOD"
          }
          else { Test-MemberRef $op "METHOD" }
          Test-TypeRef $op.DeclaringType
        }
        elseif ($op -is [Mono.Cecil.FieldReference]) {
          Test-MemberRef $op "FIELD "
          Test-TypeRef $op.DeclaringType
        }
      }
    }
    if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = "METHOD"; Type = $ctx; Member = $m.Name; Refs = @($bad | Sort-Object) }) }
  }

  $bad.Clear()
  foreach ($property in $t.Properties) { Test-Attributes $property }
  foreach ($event in $t.Events) { Test-Attributes $event }
  if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = 'ATTRIBUTE'; Type = $ctx; Member = ''; Refs = @($bad | Sort-Object) }) }

  $bad.Clear()
  Test-HarmonyTarget $t
  if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = 'METHOD'; Type = $ctx; Member = 'Harmony target'; Refs = @($bad | Sort-Object) }) }

  foreach ($n in $t.NestedTypes) { Walk-Type $n }
}

foreach ($t in $asm.MainModule.Types) { if ($t.Name -ne "<Module>") { Walk-Type $t } }

$bad.Clear()
Test-Attributes $asm
Test-Attributes $asm.MainModule
if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = 'ATTRIBUTE'; Type = '<assembly>'; Member = ''; Refs = @($bad | Sort-Object) }) }

# Check the game signatures used by the replay physics and B1551 host helpers.
$game = $resolver.Resolve([Mono.Cecil.AssemblyNameReference]::new('Puck', [version]'0.0.0.0'))
if ((Split-Path $Libs -Leaf) -eq 'libs_1213') {
  $drive = @($game.MainModule.GetType('SynchronizedObject').Methods | Where-Object {
    $_.Name -eq 'DriveExternally' -and -not $_.IsStatic -and $_.ReturnType.FullName -eq 'System.Void' -and $_.Parameters.Count -eq 0
  })
  if (-not $drive.Count) {
    $findings.Add([pscustomobject]@{ Kind = 'CONTRACT'; Type = 'SynchronizedObject'; Member = ''; Refs = @('DriveExternally()') })
  }
}
elseif ((Split-Path $Libs -Leaf) -ne 'libs_1153') {
  $sync = $game.MainModule.GetType('SynchronizedObject')
  $drive = @($sync.Methods | Where-Object {
    $_.Name -eq 'DriveExternally' -and -not $_.IsStatic -and $_.ReturnType.FullName -eq 'System.Void' -and
    $_.Parameters.Count -eq 1 -and $_.Parameters[0].ParameterType.FullName -eq 'SynchronizedObjectDriveCadence'
  })
  $cadence = $game.MainModule.GetType('SynchronizedObjectDriveCadence')
  if (-not $drive.Count -or $null -eq $cadence -or -not @($cadence.Fields | Where-Object Name -eq 'PerFrame').Count) {
    $findings.Add([pscustomobject]@{ Kind = 'CONTRACT'; Type = 'SynchronizedObject'; Member = ''; Refs = @('DriveExternally(SynchronizedObjectDriveCadence.PerFrame)') })
  }
}
# Members that the mod finds by name (reflection or a dynamic Harmony target). A rename or a type
# change stops that feature at run time without a compile error, so check the name and the type.
# For a field the expected value is the field type; for a method it is the full method name.
function Test-NamedMember($assembly, $typeName, $memberName, $expected) {
  $type = if ($null -ne $assembly) { $assembly.MainModule.GetType($typeName) } else { $null }
  $actual = 'missing'
  if ($null -ne $type) {
    $field = @($type.Fields | Where-Object Name -eq $memberName)
    $methods = @($type.Methods | Where-Object Name -eq $memberName)
    if ($field.Count) { $actual = $field[0].FieldType.FullName }
    elseif ($methods.Count) { $actual = ($methods | ForEach-Object FullName) -join '; ' }
  }
  if ($actual -ne $expected) {
    $findings.Add([pscustomobject]@{ Kind = 'CONTRACT'; Type = $typeName; Member = $memberName; Refs = @("expected $expected, found $actual") })
  }
}

function Resolve-Game($name) {
  try { $resolver.Resolve([Mono.Cecil.AssemblyNameReference]::new($name, [version]'0.0.0.0')) } catch { $null }
}

# Every build: the stick blade patch and the spectator camera patches.
$libsName = Split-Path $Libs -Leaf
Test-NamedMember $game 'Stick' 'bladeAngleStep' 'System.Single'
Test-NamedMember $game 'Stick' 'rotationContainer' 'UnityEngine.GameObject'
foreach ($name in 'movementSpeed', 'positionSmoothTime', 'lookSmoothing', 'pitchMin', 'pitchMax', 'pitch', 'yaw', 'targetPitch', 'targetYaw') {
  Test-NamedMember $game 'SpectatorCamera' $name 'System.Single'
}
Test-NamedMember $game 'SpectatorCamera' 'position' 'UnityEngine.Vector3'
Test-NamedMember $game 'SpectatorCamera' 'positionVelocity' 'UnityEngine.Vector3'
if ($libsName -eq 'libs_1153') { Test-NamedMember $game 'SpectatorCamera' 'OnTick' 'System.Void SpectatorCamera::OnTick(System.Single)' }
else { Test-NamedMember $game 'SpectatorCamera' 'Update' 'System.Void SpectatorCamera::Update()' }

# The B1551 API set (B1551, B1572 and B1692 builds). The names match the PuckLibs prefixes of the csproj.
if ($libsName -like 'libs_1551*' -or $libsName -like 'libs_1572*' -or $libsName -like 'libs_1692*') {
  $signature = 'System.UInt16,System.String,System.Int32,System.String,System.Boolean,System.Boolean,System.Boolean,System.String'
  $start = @($game.MainModule.GetType('ServerManager').Methods | Where-Object {
    $_.Name -eq 'StartHost' -and ($_.Parameters.ParameterType.FullName -join ',') -eq $signature
  })
  $core = Resolve-Game 'Puck.Core'
  $ui = Resolve-Game 'Puck.UI'
  $channel = $core.MainModule.GetType('EventManager').NestedTypes | Where-Object Name -eq 'Channel`1'
  $listeners = @($channel.Fields | Where-Object { $_.Name -eq 'Listeners' -and $_.IsStatic -and $_.FieldType.FullName -eq 'System.Action`1<T>[]' })
  if (-not $start.Count -or -not $listeners.Count) {
    $findings.Add([pscustomobject]@{ Kind = 'CONTRACT'; Type = 'GameAccess'; Member = ''; Refs = @('StartHost signature or Channel<T>.Listeners') })
  }

  Test-NamedMember $core 'MonoBehaviourSingleton`1' 'instance' 'T'
  Test-NamedMember $core 'NetworkBehaviourSingleton`1' 'instance' 'T'

  # The supporter-level field name comes from the DLL (GameAccess.PlayerSupporterLevelField), so
  # a wrong name in the DLL fails here and not only at run time. B1572 renamed the field from
  # patreonLevel to supporterLevel.
  $levelField = @($asm.MainModule.GetType('PuckReplayMod.GameAccess').Fields | Where-Object { $_.Name -eq 'PlayerSupporterLevelField' -and $_.HasConstant })
  if ($levelField.Count) { Test-NamedMember $game 'Player' ([string]$levelField[0].Constant) 'Unity.Netcode.NetworkVariable`1<System.Int32>' }
  else { $findings.Add([pscustomobject]@{ Kind = 'CONTRACT'; Type = 'PuckReplayMod.GameAccess'; Member = 'PlayerSupporterLevelField'; Refs = @('constant missing in the DLL') }) }
  foreach ($name in 'number', 'adminLevel') { Test-NamedMember $game 'Player' $name 'Unity.Netcode.NetworkVariable`1<System.Int32>' }
  foreach ($name in 'steamId', 'username') { Test-NamedMember $game 'Player' $name 'Unity.Netcode.NetworkVariable`1<Unity.Collections.FixedString32Bytes>' }
  Test-NamedMember $game 'Player' 'customizationState' 'Unity.Netcode.NetworkVariable`1<PlayerCustomizationState>'
  # The replay body state goes through PlayerBody.Server_ApplyReplayState, not the private fields.
  # B1692 changed the private stamina and speed fields from network variables to plain floats.
  Test-NamedMember $game 'PlayerBody' 'Server_ApplyReplayState' 'System.Void PlayerBody::Server_ApplyReplayState(ReplayPlayerBodyStateSample&)'
  Test-NamedMember $game 'GameSceneManager' 'isInitialSceneLoaded' 'System.Boolean'
  Test-NamedMember $game 'ChatManager' 'CloseQuickChat' 'System.Void ChatManager::CloseQuickChat()'
  Test-NamedMember $ui 'UIScoreboard' 'playerRows' 'TableRows`1<Player>'
  Test-NamedMember $ui 'UIScoreboard' 'comparePlayers' 'System.Comparison`1<Player>'
  # Dynamic Harmony targets (TargetMethods), which Test-HarmonyTarget does not see.
  Test-NamedMember $ui 'UITeamSelect' 'get_ShouldBeVisible' 'System.Boolean UITeamSelect::get_ShouldBeVisible()'
  Test-NamedMember $ui 'UIPositionSelect' 'get_ShouldBeVisible' 'System.Boolean UIPositionSelect::get_ShouldBeVisible()'
}

"=== {0} resolved against {1} ===" -f (Split-Path $Dll -Leaf), (Split-Path $Libs -Leaf)

if ($Detailed) {
  foreach ($f in $findings) {
    $head = if ($f.Member) { "[$($f.Kind)] $($f.Type) :: $($f.Member)" } else { "[$($f.Kind)] $($f.Type)" }
    $head
    $f.Refs | ForEach-Object { "    $_" }
    ""
  }
}

$fatal = @($findings | Where-Object { $_.Kind -ne "METHOD" })
$lazy = @($findings | Where-Object { $_.Kind -eq "METHOD" })
$unexpected = @($lazy | Where-Object { $legacyOnlyTypes -notcontains $_.Type })

"BASE/IFACE (breaks Assembly.GetTypes)      : {0}" -f $fatal.Where({ $_.Kind -eq "BASE/IFACE" }).Count
"FIELDS     (breaks class initialisation)   : {0}" -f $fatal.Where({ $_.Kind -eq "FIELDS" }).Count
"METHOD     (lazy; legacy-only types)       : {0}" -f ($lazy.Count - $unexpected.Count)
"METHOD     (lazy; UNEXPECTED types)        : {0}" -f $unexpected.Count
"ATTRIBUTES / CONTRACTS                    : {0}" -f $fatal.Where({ $_.Kind -in @('ATTRIBUTE', 'CONTRACT') }).Count

if ($fatal.Count -eq 0 -and $unexpected.Count -eq 0) {
  "RESULT: OK"
  exit 0
}

foreach ($f in $fatal) { "FATAL  [$($f.Kind)] $($f.Type) $($f.Member) -> $($f.Refs -join ', ')" }
foreach ($f in $unexpected) { "UNEXPECTED  $($f.Type) :: $($f.Member) -> $($f.Refs -join ', ')" }
"RESULT: FAILED"
exit 1
