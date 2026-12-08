<#
  Builds PollingRateFix.dll without the .NET SDK, using the C# compiler that ships with PowerShell 7.
  Optionally copies it into a BepInEx plugins folder and/or makes the Thunderstore zip.

  Requirements: PowerShell 7 (pwsh), Super Battle Golf, and BepInEx 5's core folder (BepInEx.dll).

  Examples:
    pwsh ./build.ps1
    pwsh ./build.ps1 -Package
    pwsh ./build.ps1 -BepInExCore "$env:APPDATA\r2modmanPlus-local\SuperBattleGolf\profiles\Default\BepInEx\core" `
                     -InstallTo   "$env:APPDATA\r2modmanPlus-local\SuperBattleGolf\profiles\Default\BepInEx\plugins"
#>
param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Super Battle Golf",
    [string]$ManagedDir = "",
    [string]$BepInExCore = "",
    [string]$OutDir = (Join-Path $PSScriptRoot "build/plugins"),
    [string]$InstallTo = "",
    [switch]$Package
)
$ErrorActionPreference = 'Stop'

$name = 'PollingRateFix'

if (-not $ManagedDir) { $ManagedDir = Join-Path $GameDir "Super Battle Golf_Data/Managed" }
if (-not $BepInExCore) {
    $gameBepInEx = Join-Path $GameDir "BepInEx/core"
    $r2BepInEx = Join-Path $env:APPDATA "r2modmanPlus-local\SuperBattleGolf\profiles\Default\BepInEx\core"
    if (Test-Path (Join-Path $gameBepInEx "BepInEx.dll")) { $BepInExCore = $gameBepInEx }
    elseif (Test-Path (Join-Path $r2BepInEx "BepInEx.dll")) { $BepInExCore = $r2BepInEx }
    else { $BepInExCore = $gameBepInEx }
}
if (-not (Test-Path (Join-Path $ManagedDir "Unity.InputSystem.dll"))) {
    throw "Unity.InputSystem.dll not found in '$ManagedDir'. Pass -GameDir or -ManagedDir."
}
if (-not (Test-Path (Join-Path $BepInExCore "BepInEx.dll"))) {
    throw "BepInEx.dll not found in '$BepInExCore'. Pass -BepInExCore (e.g. your r2modman profile's BepInEx/core folder)."
}

# Keep the plugin and manifest versions in step.
$manifest = Get-Content (Join-Path $PSScriptRoot 'thunderstore/manifest.json') -Raw | ConvertFrom-Json
$pluginSource = Get-Content (Join-Path $PSScriptRoot 'plugin/src/Plugin.cs') -Raw
if ($pluginSource -notmatch 'Version\s*=\s*"([^"]+)"') { throw 'Version not found in plugin/src/Plugin.cs.' }
if ($Matches[1] -ne $manifest.version_number) {
    throw "Version mismatch: Plugin.cs has $($Matches[1]), thunderstore/manifest.json has $($manifest.version_number)."
}

$pwshDir = Split-Path ([System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
$roslyn = Join-Path $pwshDir 'Microsoft.CodeAnalysis.CSharp.dll'
if (-not (Test-Path $roslyn)) { throw "Run this with PowerShell 7 (pwsh), which includes the C# compiler." }
Add-Type -Path (Join-Path $pwshDir 'Microsoft.CodeAnalysis.dll')
Add-Type -Path $roslyn

# Game's Mono class library + Unity assemblies + BepInEx.
$refFiles = @(Get-ChildItem $ManagedDir -Filter *.dll | ForEach-Object FullName) +
            @((Join-Path $BepInExCore 'BepInEx.dll'))
$refs = [Microsoft.CodeAnalysis.MetadataReference[]]@($refFiles | ForEach-Object { [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($_) })

$parse = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::CSharp9)
$opts = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$opts = $opts.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).
              WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Disable).
              WithAllowUnsafe($true).
              WithDeterministic($true)

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$files = @(Get-ChildItem -Recurse -Filter *.cs (Join-Path $PSScriptRoot "plugin/src") | ForEach-Object FullName)
$trees = [Microsoft.CodeAnalysis.SyntaxTree[]]@($files | ForEach-Object {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($_), $parse, $_) })
$comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($name, $trees, $refs, $opts)

$out = Join-Path $OutDir "$name.dll"
$fs = [IO.File]::Create($out)
try { $res = $comp.Emit($fs) } finally { $fs.Dispose() }

# CS1701: BepInEx references mscorlib 2.0, the game ships 4.0. Normal for BepInEx 5 mods.
$diags = @($res.Diagnostics | Where-Object { $_.Severity -ge [Microsoft.CodeAnalysis.DiagnosticSeverity]::Warning -and $_.Id -ne 'CS1701' })
$diags | ForEach-Object { Write-Host $_.ToString() }
if (-not $res.Success) { Remove-Item $out -ErrorAction SilentlyContinue; throw "$name failed to build." }
Write-Host "Built $out"

if ($InstallTo) {
    $dest = Join-Path $InstallTo $name
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    Copy-Item $out $dest -Force
    Write-Host "Installed $name to $dest"
}

if ($Package) {
    $iconPath = Join-Path $PSScriptRoot 'thunderstore/icon.png'
    if (-not (Test-Path $iconPath)) {
        throw "thunderstore/icon.png is required before packaging for Thunderstore."
    }

    $stage = Join-Path $PSScriptRoot 'build/package'
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null

    foreach ($f in 'manifest.json', 'icon.png', 'README.md') { Copy-Item (Join-Path $PSScriptRoot "thunderstore/$f") $stage }
    $changelog = Join-Path $PSScriptRoot 'CHANGELOG.md'
    if (Test-Path $changelog) { Copy-Item $changelog $stage }
    Copy-Item $out $stage

    $zip = Join-Path $PSScriptRoot "build/lmkHenlo-$name-$($manifest.version_number).zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
    Remove-Item $stage -Recurse -Force
    Write-Host "Packaged $zip"
}
