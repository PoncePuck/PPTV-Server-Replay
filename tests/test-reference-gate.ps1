param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$libs = Join-Path $root 'libs_1153'
Add-Type -Path (Join-Path $libs 'Mono.Cecil.dll')
$resolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory($libs)
$parameters = [Mono.Cecil.ReaderParameters]::new()
$parameters.AssemblyResolver = $resolver
$parameters.ReadingMode = [Mono.Cecil.ReadingMode]::Immediate
$dll = Join-Path $root "bin/$Configuration/net4.8/PuckReplayMod.dll"
$testDirectory = Join-Path $root 'obj_gate_tests'
New-Item -ItemType Directory -Path $testDirectory -Force | Out-Null

foreach ($mode in @('Target', 'Binding', 'Attribute')) {
    $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($dll, $parameters)
    try {
        $patch = $assembly.MainModule.GetType('PuckReplayMod.GoalDuringReplayPatch')
        $attribute = $patch.CustomAttributes | Where-Object { $_.AttributeType.Name -eq 'HarmonyPatch' }
        switch ($mode) {
            'Target' {
                $argument = $attribute.ConstructorArguments[1]
                $attribute.ConstructorArguments[1] = [Mono.Cecil.CustomAttributeArgument]::new($argument.Type, 'MissingGoalMethod')
            }
            'Binding' { ($patch.Methods | Where-Object Name -eq 'Prefix').Parameters[0].Name = 'missingPuckParameter' }
            'Attribute' {
                # Add an unresolved type argument to a method attribute.
                $method = $patch.Methods | Where-Object Name -eq 'Prefix'
                $missing = [Mono.Cecil.TypeReference]::new('', 'MissingGoalType', $assembly.MainModule, $attribute.ConstructorArguments[0].Value.Scope)
                $copy = [Mono.Cecil.CustomAttribute]::new($attribute.Constructor)
                $copy.ConstructorArguments.Add([Mono.Cecil.CustomAttributeArgument]::new($attribute.ConstructorArguments[0].Type, $missing))
                $copy.ConstructorArguments.Add($attribute.ConstructorArguments[1])
                $method.CustomAttributes.Add($copy)
            }
        }
        $testDll = Join-Path $testDirectory "invalid-$mode.dll"
        $assembly.Write($testDll)
    }
    finally { $assembly.Dispose() }

    $output = & pwsh -NoProfile -File (Join-Path $root 'check-references.ps1') -Libs $libs -Dll $testDll 2>&1
    if ($LASTEXITCODE -ne 1 -or -not ($output -match '^RESULT: FAILED$')) {
        throw "The gate did not reject the $mode defect: $output"
    }
    "PASS: The reference gate rejects the $mode defect."
    Remove-Item -LiteralPath $testDll
}
$resolver.Dispose()

# The B1551 and B1572 contracts: the supporter-level field name of the DLL must name an int
# NetworkVariable of Player on the game build. Run only when the B1551 DLL was built.
$modernDll = Join-Path $root "bin_1551_1/$Configuration/net4.8/PuckReplayMod.dll"
if (-not (Test-Path -LiteralPath $modernDll)) {
    "SKIP: The B1551 DLL is not built; the contract defect tests did not run."
    return
}

# A B1551 DLL in the B1572 folder: its name "patreonLevel" is not on B1572.
$output = & pwsh -NoProfile -File (Join-Path $root 'check-references.ps1') -Libs (Join-Path $root 'libs_1572') -Dll $modernDll 2>&1
if ($LASTEXITCODE -ne 1 -or -not ($output -match 'Player patreonLevel -> expected')) {
    throw "The gate did not reject the B1551 supporter-level name on B1572: $output"
}
"PASS: The reference gate rejects the B1551 supporter-level name on B1572."

# A wrong name in the DLL constant.
$modernResolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
$modernResolver.AddSearchDirectory((Join-Path $root 'libs_1551_1'))
$modernParameters = [Mono.Cecil.ReaderParameters]::new()
$modernParameters.AssemblyResolver = $modernResolver
$modernParameters.ReadingMode = [Mono.Cecil.ReadingMode]::Immediate
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($modernDll, $modernParameters)
try {
    $field = $assembly.MainModule.GetType('PuckReplayMod.GameAccess').Fields | Where-Object Name -eq 'PlayerSupporterLevelField'
    $field.Constant = 'missingLevel'
    $testDll = Join-Path $testDirectory 'invalid-Contract.dll'
    $assembly.Write($testDll)
}
finally { $assembly.Dispose(); $modernResolver.Dispose() }
$output = & pwsh -NoProfile -File (Join-Path $root 'check-references.ps1') -Libs (Join-Path $root 'libs_1551_1') -Dll $testDll 2>&1
if ($LASTEXITCODE -ne 1 -or -not ($output -match 'Player missingLevel -> expected')) {
    throw "The gate did not reject the wrong supporter-level name: $output"
}
"PASS: The reference gate rejects a wrong supporter-level name in the DLL."
Remove-Item -LiteralPath $testDll
