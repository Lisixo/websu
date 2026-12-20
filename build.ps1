param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$Publish,
    [switch]$NoAot,
    [switch]$SkipFrontend,
    [switch]$SkipBackend,
    [switch]$RebuildInputs,
    [switch]$StrictPatch,
    [switch]$DangerousFeatures
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot

function Invoke-Checked {
    param(
        [string]$FilePath,
        [string[]]$ArgumentList
    )

    & $FilePath @ArgumentList
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($ArgumentList -join ' ')"
    }
}

function Get-JsPackageManager {
    if (Get-Command bun -ErrorAction SilentlyContinue) {
        return "bun"
    }
    if (Get-Command npm -ErrorAction SilentlyContinue) {
        return "npm"
    }
    throw "Neither 'bun' nor 'npm' was found in PATH."
}

$inputDir = Join-Path $repoRoot "build\artifacts\input"
$patchedDir = Join-Path $repoRoot "build\artifacts\patched"
$frontendDir = Join-Path $repoRoot "frontend"
$frontendMainJs = Join-Path $repoRoot "build\frontend\main.js"
$hostProject = Join-Path $repoRoot "src\OsuWasm.Host\OsuWasm.Host.csproj"

$requiredInputs = @(
    "osu.Framework.dll",
    "osu.Game.dll",
    "osu.Game.Rulesets.Osu.dll",
    "osu.Game.Rulesets.Taiko.dll",
    "osu.Game.Rulesets.Catch.dll",
    "osu.Game.Rulesets.Mania.dll"
)

Push-Location $repoRoot
try {
    $missingInputs = $requiredInputs | Where-Object { -not (Test-Path (Join-Path $inputDir $_) -PathType Leaf) }
    if ($RebuildInputs -or $missingInputs.Count -gt 0) {
        Write-Host "[1/3] Building untouched upstream input assemblies ($Configuration)..."
        New-Item -ItemType Directory -Force -Path $inputDir, $patchedDir | Out-Null

        $sampleProject = Join-Path $repoRoot "external\osu-framework\SampleGame\SampleGame.csproj"
        Invoke-Checked "dotnet" @("build", $sampleProject, "-c", $Configuration)
        $sampleOut = Join-Path $repoRoot "external\osu-framework\SampleGame\bin\$Configuration\net10.0"
        Copy-Item (Join-Path $sampleOut "osu.Framework.dll") (Join-Path $inputDir "osu.Framework.dll") -Force

        $osuProjects = @(
            @{ Project = "external\osu\osu.Game\osu.Game.csproj"; OutDir = "external\osu\osu.Game\bin\$Configuration\net10.0"; Dll = "osu.Game.dll" },
            @{ Project = "external\osu\osu.Game.Rulesets.Osu\osu.Game.Rulesets.Osu.csproj"; OutDir = "external\osu\osu.Game.Rulesets.Osu\bin\$Configuration\net10.0"; Dll = "osu.Game.Rulesets.Osu.dll" },
            @{ Project = "external\osu\osu.Game.Rulesets.Taiko\osu.Game.Rulesets.Taiko.csproj"; OutDir = "external\osu\osu.Game.Rulesets.Taiko\bin\$Configuration\net10.0"; Dll = "osu.Game.Rulesets.Taiko.dll" },
            @{ Project = "external\osu\osu.Game.Rulesets.Catch\osu.Game.Rulesets.Catch.csproj"; OutDir = "external\osu\osu.Game.Rulesets.Catch\bin\$Configuration\net10.0"; Dll = "osu.Game.Rulesets.Catch.dll" },
            @{ Project = "external\osu\osu.Game.Rulesets.Mania\osu.Game.Rulesets.Mania.csproj"; OutDir = "external\osu\osu.Game.Rulesets.Mania\bin\$Configuration\net10.0"; Dll = "osu.Game.Rulesets.Mania.dll" }
        )

        foreach ($item in $osuProjects) {
            Invoke-Checked "dotnet" @("build", (Join-Path $repoRoot $item.Project), "-c", $Configuration)
            $srcDll = Join-Path (Join-Path $repoRoot $item.OutDir) $item.Dll
            Copy-Item $srcDll (Join-Path $inputDir $item.Dll) -Force
        }
    } else {
        Write-Host "[1/3] Upstream input assemblies already present in build\artifacts\input (skipping; pass -RebuildInputs to force)."
    }

    if (-not $SkipFrontend) {
        Write-Host "[2/3] Building frontend..."
        $pkgMgr = Get-JsPackageManager
        Push-Location $frontendDir
        try {
            if (-not (Test-Path (Join-Path $frontendDir "node_modules") -PathType Container)) {
                Write-Host "Installing frontend dependencies using $pkgMgr..."
                Invoke-Checked $pkgMgr @("install")
            }
            Invoke-Checked $pkgMgr @("run", "build")
        }
        finally {
            Pop-Location
        }
    } else {
        Write-Host "[2/3] Skipping frontend build (-SkipFrontend)."
    }

    if (-not $SkipBackend) {
        if (-not (Test-Path $frontendMainJs -PathType Leaf)) {
            throw "Missing frontend entrypoint '$frontendMainJs'. Run without -SkipFrontend or build frontend first."
        }

        $verb = if ($Publish) { "publish" } else { "build" }
        $dangerousEnabled = $DangerousFeatures.IsPresent -or ($env:ENABLE_DANGEROUS_FEATURES -match '^(?i:true|1)$')
        $dangerousStatus = if ($dangerousEnabled) { "ENABLED" } else { "DISABLED" }
        Write-Host "[3/3] Running dotnet $verb on OsuWasm.Host ($Configuration, Dangerous features: $dangerousStatus)..."

        $dotnetArgs = @($verb, $hostProject, "-c", $Configuration)
        if ($dangerousEnabled) {
            $dotnetArgs += "-p:EnableDangerousFeatures=true"
        } else {
            $dotnetArgs += "-p:EnableDangerousFeatures=false"
        }
        if ($StrictPatch) {
            $dotnetArgs += "-p:OsuWasmFailOnMismatch=true"
        }
        if ($NoAot) {
            $dotnetArgs += "-p:RunAOTCompilation=false"
        }

        Invoke-Checked "dotnet" $dotnetArgs
    } else {
        Write-Host "[3/3] Skipping .NET browser-wasm host build (-SkipBackend)."
    }

    Write-Host ""
    Write-Host "Build completed successfully. Start the app with: .\start.ps1"
}
finally {
    Pop-Location
}
