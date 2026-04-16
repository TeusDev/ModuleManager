param(
    [string]$BuildConfiguration = "Release",
    [string]$ProjectName = "ModuleManager",
    [switch]$SkipBuild,
    [switch]$Wipe
)

$remainingArgs = @($args)
if ($BuildConfiguration -eq "--wipe") {
    $Wipe = $true
    $BuildConfiguration = "Release"
    $remainingArgs = @()
}

$Wipe = $Wipe -or ($remainingArgs -contains "--wipe")

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectDir = Join-Path $repoRoot $ProjectName
$projectFile = Join-Path $projectDir "$ProjectName.csproj"
$configPath = Join-Path $repoRoot "deploy.user.cfg"

function Get-InstallRoot {
    if ($env:KSPDIR) {
        return $env:KSPDIR
    }

    if (-not (Test-Path $configPath)) {
        throw "Expected KSPDIR to be set or $configPath to exist"
    }

    $configLine = Get-Content $configPath | Select-Object -First 1
    if ($configLine -notmatch '^InstallRoot=(.+)$') {
        throw "deploy.user.cfg must contain InstallRoot=<path>"
    }

    return $matches[1].Trim()
}

function Get-KspManagedDir {
    param(
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot
    )

    $candidates = @(
        (Join-Path $InstallRoot "KSP_x64_Data\Managed"),
        (Join-Path $InstallRoot "KSP_Data\Managed"),
        (Join-Path $InstallRoot "Managed")
    )

    foreach ($candidate in $candidates) {
        if (Test-Path (Join-Path $candidate "Assembly-CSharp.dll")) {
            return $candidate
        }
    }

    throw "Could not locate KSP managed assemblies under install root: $InstallRoot"
}

function Invoke-Build {
    param(
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot
    )

    if (-not (Test-Path $projectFile)) {
        throw "Expected project file to exist: $projectFile"
    }

    if ($SkipBuild) {
        Write-Host "Skipping build as requested"
        return
    }

    $kspManagedDir = Get-KspManagedDir -InstallRoot $InstallRoot
    $netFxReferenceRoot = Join-Path $repoRoot "packages\Microsoft.NETFramework.ReferenceAssemblies.net471.1.0.3\build"
    $frameworkPathOverride = Join-Path $netFxReferenceRoot ".NETFramework\v4.7.1"

    $buildProps = @(
        "/p:Configuration=$BuildConfiguration",
        "/p:ReferencePath=$kspManagedDir",
        "/p:RunPostBuildEvent=Never",
        "/p:PostBuildEvent="
    )
    if (Test-Path (Join-Path $frameworkPathOverride "mscorlib.dll")) {
        $buildProps += "/p:TargetFrameworkRootPath=$netFxReferenceRoot\"
        $buildProps += "/p:FrameworkPathOverride=$frameworkPathOverride"
    }

    Push-Location $repoRoot
    try {
        $msbuild = Get-Command msbuild -ErrorAction SilentlyContinue
        if (-not $msbuild) {
            $msbuildFallbacks = @(
                "C:\BuildTools2022\MSBuild\Current\Bin\MSBuild.exe",
                "C:\Program Files\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe",
                "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
            )

            foreach ($candidate in $msbuildFallbacks) {
                if (Test-Path $candidate) {
                    $msbuild = @{ Path = $candidate }
                    break
                }
            }
        }

        if ($msbuild) {
            Write-Host "Building with MSBuild"
            & $msbuild.Path $projectFile @buildProps /m
            if ($LASTEXITCODE -ne 0) {
                throw "MSBuild failed with exit code $LASTEXITCODE"
            }
            return
        }

        $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($dotnet) {
            Write-Host "Building with dotnet build"
            & $dotnet.Path build $projectFile -c $BuildConfiguration @buildProps
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet build failed with exit code $LASTEXITCODE"
            }
            return
        }

        throw "No build tool found. Install MSBuild (recommended) or dotnet SDK."
    }
    finally {
        Pop-Location
    }
}

$installRoot = Get-InstallRoot
$gameDataDir = Join-Path $installRoot "GameData"

if (-not (Test-Path $installRoot)) {
    throw "Expected install root to exist: $installRoot"
}

if (-not (Test-Path $gameDataDir)) {
    throw "Expected GameData directory to exist: $gameDataDir"
}

Invoke-Build -InstallRoot $installRoot

$targetDir = Join-Path $projectDir (Join-Path "bin" $BuildConfiguration)
$targetPath = Join-Path $targetDir "$ProjectName.dll"

if (-not (Test-Path $targetPath)) {
    throw "Expected build output to exist: $targetPath"
}

# Remove stale versioned ModuleManager assemblies so KSP doesn't load an outdated binary.
$staleAssemblyPattern = Join-Path $gameDataDir "ModuleManager.*.dll"
$staleAssemblies = Get-ChildItem -Path $staleAssemblyPattern -File -ErrorAction SilentlyContinue
foreach ($staleAssembly in $staleAssemblies) {
    if ($staleAssembly.Name -ne "$ProjectName.dll") {
        Write-Host "Removing stale assembly $($staleAssembly.FullName)"
        Remove-Item $staleAssembly.FullName -Force
    }
}

Write-Host "Copying $targetPath to $gameDataDir"
Copy-Item $targetPath $gameDataDir -Force

$pdbPath = Join-Path $targetDir "$ProjectName.pdb"
if (Test-Path $pdbPath) {
    Copy-Item $pdbPath $gameDataDir -Force
}

$mdbPath = Join-Path $targetDir "$ProjectName.dll.mdb"
if (Test-Path $mdbPath) {
    Copy-Item $mdbPath $gameDataDir -Force
}

if ($Wipe) {
    $wipeTargets = @(
        (Join-Path $gameDataDir "ModuleManager.ConfigCache"),
        (Join-Path $gameDataDir "ModuleManager.ConfigCache.pre_update"),
        (Join-Path $gameDataDir "ModuleManager.ConfigSHA"),
        (Join-Path $gameDataDir "ModuleManager.ConfigSHA.pre_update"),
        (Join-Path $gameDataDir "ModuleManager.Physics"),
        (Join-Path $gameDataDir "ModuleManager.TechTree")
    )

    $wipedCount = 0

    foreach ($wipeTarget in $wipeTargets) {
        if (Test-Path $wipeTarget) {
            Remove-Item $wipeTarget -Force
            $wipedCount++
        }
    }

    Write-Host "Wipe completed: removed $wipedCount ModuleManager cache file(s)"
}

Write-Host "Build and deploy completed: $installRoot"
