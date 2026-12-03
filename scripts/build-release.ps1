[CmdletBinding()]
param(
    [string]$GameDir = "",
    [switch]$SkipTests,
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$csprojPath = Join-Path $repoRoot "QuickSave.csproj"
$testsProjPath = Join-Path $repoRoot "tests\QuickSave.Tests.csproj"
$releaseOutDir = Join-Path $repoRoot "bin\Release\net6.0"
$dllPath = Join-Path $releaseOutDir "YggBp-QuickSave.dll"
$distDir = Join-Path $repoRoot "dist"

# Clean prior Release output so stale PDBs cannot linger
if (Test-Path $releaseOutDir) {
    Remove-Item -Recurse -Force $releaseOutDir
}

$buildArgs = @("build", $csprojPath, "-c", "Release", "-p:SkipDeploy=true")
if ($NoRestore) {
    $buildArgs += "--no-restore"
}
if (-not [string]::IsNullOrWhiteSpace($GameDir)) {
    $buildArgs += "-p:GameDir=$GameDir"
}

Write-Host "==> Building YggBp-QuickSave (Release, no debug symbols)..."
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "Release build failed with exit code $LASTEXITCODE." }

if (-not (Test-Path $dllPath)) {
    throw "Expected Release DLL not found at '$dllPath'."
}

# 1. Verify no PDB files were emitted
$pdbs = Get-ChildItem -Path $releaseOutDir -Filter "*.pdb" -Recurse
if ($pdbs.Count -gt 0) {
    throw "Release output contains PDB file(s): $($pdbs.FullName -join ', ')"
}

# 2. Scan the compiled DLL bytes for local paths or debug metadata leaks
$rawBytes = [System.IO.File]::ReadAllBytes($dllPath)
$asciiText = [System.Text.Encoding]::ASCII.GetString($rawBytes)
$utf16Text = [System.Text.Encoding]::Unicode.GetString($rawBytes)

$forbiddenPatterns = @(
    "Users\",
    "Users/",
    ".pdb"
)
if (-not [string]::IsNullOrWhiteSpace($env:USERNAME) -and $env:USERNAME.Length -ge 2) {
    $forbiddenPatterns += "\$($env:USERNAME)\"
    $forbiddenPatterns += "/$($env:USERNAME)/"
}

$leaks = @()
foreach ($pat in $forbiddenPatterns) {
    if ($asciiText.IndexOf($pat, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or
        $utf16Text.IndexOf($pat, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
        $leaks += $pat
    }
}

if ($leaks.Count -gt 0) {
    throw "Sanitization check FAILED! Release DLL contains forbidden pattern(s): $($leaks -join ', ')"
}
Write-Host "==> Binary sanitization check PASSED (no PDB or local user paths found)."

# 3. Run unit tests against the Release DLL
if (-not $SkipTests) {
    Write-Host "==> Running unit tests against Release build..."
    $testArgs = @("run", "--project", $testsProjPath, "-c", "Release")
    if ($NoRestore) {
        $testArgs += "--no-restore"
    }
    if (-not [string]::IsNullOrWhiteSpace($GameDir)) {
        $testArgs += "-p:GameDir=$GameDir"
    }
    & dotnet @testArgs
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed with exit code $LASTEXITCODE." }
}

# 4. Package dist/YggBp-QuickSave.dll and a single dist/YggBp-QuickSave-v<version>.zip (Mods/YggBp-QuickSave.dll only)
[xml]$csprojXml = Get-Content -Path $csprojPath
$version = ($csprojXml.Project.PropertyGroup.AssemblyVersion | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($version)) { $version = "0.0.0" }
$versionShort = ($version -replace '(\.0)+$', '')
if ($versionShort -notmatch '\.') { $versionShort = "$versionShort.0" }

New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$stageDir = Join-Path $distDir "_stage"
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }

$modsStage = Join-Path $stageDir "Mods"
New-Item -ItemType Directory -Force -Path $modsStage | Out-Null
Copy-Item -Path $dllPath -Destination (Join-Path $modsStage "YggBp-QuickSave.dll")
Copy-Item -Path $dllPath -Destination (Join-Path $distDir "YggBp-QuickSave.dll")

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipPath = Join-Path $distDir "YggBp-QuickSave-v$versionShort.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory($modsStage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true)
Remove-Item -Recurse -Force $stageDir

Write-Host "==> Release artifacts ready:"
Write-Host "    $($distDir)\YggBp-QuickSave.dll"
Write-Host "    $zipPath"
