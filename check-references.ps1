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
  [string]$Dll = "bin/Debug/net4.8/PuckReplayMod.dll",
  [switch]$Detailed
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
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

function Walk-Type($t) {
  $ctx = $t.FullName

  $bad.Clear()
  Test-TypeRef $t.BaseType
  foreach ($i in $t.Interfaces) { Test-TypeRef $i.InterfaceType }
  if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = "BASE/IFACE"; Type = $ctx; Member = ""; Refs = @($bad | Sort-Object) }) }

  $bad.Clear()
  foreach ($f in $t.Fields) { Test-TypeRef $f.FieldType }
  if ($bad.Count) { $findings.Add([pscustomobject]@{ Kind = "FIELDS"; Type = $ctx; Member = ""; Refs = @($bad | Sort-Object) }) }

  foreach ($m in $t.Methods) {
    $bad.Clear()
    Test-TypeRef $m.ReturnType
    foreach ($p in $m.Parameters) { Test-TypeRef $p.ParameterType }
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

  foreach ($n in $t.NestedTypes) { Walk-Type $n }
}

foreach ($t in $asm.MainModule.Types) { if ($t.Name -ne "<Module>") { Walk-Type $t } }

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

if ($fatal.Count -eq 0 -and $unexpected.Count -eq 0) {
  "RESULT: OK"
  exit 0
}

foreach ($f in $fatal) { "FATAL  [$($f.Kind)] $($f.Type)" }
foreach ($f in $unexpected) { "UNEXPECTED  $($f.Type) :: $($f.Member) -> $($f.Refs -join ', ')" }
"RESULT: FAILED"
exit 1
