#!/usr/bin/env python3
"""Cross-platform build and deploy script for ModuleManager.

Handles the full compile-then-deploy cycle: resolves the KSP install root,
selects the best available build tool, compiles the C# project, removes any
stale versioned DLLs from GameData, and copies the fresh artifacts.  The
optional --wipe flag additionally purges ModuleManager's on-disk cache so
KSP starts with a clean config parse on the next launch.
"""

from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Iterable, Optional


# Why: shutil.which("msbuild") only finds MSBuild when it is on PATH, which is
# not the case for Visual Studio installations that intentionally do not modify
# PATH.  These known locations cover BuildTools and Community editions so
# developers can build without running a VS Developer Command Prompt first.
MSBUILD_FALLBACKS = [
    r"C:\BuildTools2022\MSBuild\Current\Bin\MSBuild.exe",
    r"C:\Program Files\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe",
    r"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
]


def parse_args() -> argparse.Namespace:
    """Parse CLI arguments, preserving backward-compatible --wipe handling.

    The duplicate legacy_wipe check exists because an older shell wrapper
    passed --wipe as a positional word that argparse would not recognise;
    scanning sys.argv keeps that workflow working without changing the wrapper.
    """
    parser = argparse.ArgumentParser(description="Build and deploy ModuleManager")
    parser.add_argument("--build-configuration", default="Release")
    parser.add_argument("--project-name", default="ModuleManager")
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--wipe", action="store_true")

    legacy_wipe = any(arg == "--wipe" for arg in sys.argv[1:])
    args = parser.parse_args()
    args.wipe = args.wipe or legacy_wipe
    return args


def read_install_root(repo_root: Path) -> Path:
    """Resolve the KSP installation root, preferring the environment variable.

    KSPDIR is read from the environment rather than required as a CLI argument
    so that the path is never exposed in shell history, build logs, or CI
    pipeline transcripts.  deploy.user.cfg acts as a local developer fallback
    that is gitignored, keeping personal machine paths out of version control.
    """
    env_kspdir = os.environ.get("KSPDIR")
    if env_kspdir:
        return Path(env_kspdir)

    config_path = repo_root / "deploy.user.cfg"
    if not config_path.exists():
        raise RuntimeError(f"Expected KSPDIR to be set or {config_path} to exist")

    config_text = config_path.read_text(encoding="utf-8")
    first_line = config_text.splitlines()[0] if config_text else ""
    match = re.match(r"^InstallRoot=(.+)$", first_line)
    if not match:
        raise RuntimeError("deploy.user.cfg must contain InstallRoot=<path>")

    return Path(match.group(1).strip())


def get_ksp_managed_dir(install_root: Path) -> Path:
    """Locate the directory containing KSP's managed assemblies.

    KSP ships different Data directory names depending on the platform and
    whether it is the 32-bit or 64-bit build.  Probing for Assembly-CSharp.dll
    is more reliable than pattern-matching directory names because it confirms
    the assemblies the C# compiler actually needs are present there.
    """
    candidates = [
        install_root / "KSP_x64_Data" / "Managed",
        install_root / "KSP_Data" / "Managed",
        install_root / "Managed",
    ]

    for candidate in candidates:
        if (candidate / "Assembly-CSharp.dll").exists():
            return candidate

    raise RuntimeError(f"Could not locate KSP managed assemblies under install root: {install_root}")


def resolve_msbuild() -> Optional[Path]:
    """Return the path to MSBuild, checking PATH then the known fallback locations.

    MSBuild is strongly preferred over dotnet build for this project because
    the .csproj targets a legacy .NET Framework moniker (net471) that the
    dotnet SDK toolchain handles less predictably, particularly around
    framework reference resolution on machines that lack the full .NET 4.7.1
    targeting pack.
    """
    msbuild = shutil.which("msbuild")
    if msbuild:
        return Path(msbuild)

    for candidate in MSBUILD_FALLBACKS:
        path = Path(candidate)
        if path.exists():
            return path

    return None


def run_checked(cmd: Iterable[str], cwd: Path) -> None:
    """Run a subprocess and raise RuntimeError on non-zero exit.

    check=False is used deliberately so the error message can include the
    full command string, which CalledProcessError does not format readably.
    """
    result = subprocess.run(list(cmd), cwd=str(cwd), check=False)
    if result.returncode != 0:
        raise RuntimeError(f"Command failed ({result.returncode}): {' '.join(cmd)}")


def invoke_build(repo_root: Path, project_file: Path, install_root: Path, configuration: str, skip_build: bool) -> None:
    """Compile the project using MSBuild if available, falling back to dotnet build.

    The build_props list suppresses the project's post-build event in both
    tool paths because that event runs a shell copy command that assumes a
    specific Windows environment and would fail on Linux or in CI.  The deploy
    step in main() performs the copy in a cross-platform way instead.

    When the NuGet-restored .NET Framework reference assemblies are present,
    TargetFrameworkRootPath and FrameworkPathOverride redirect the compiler to
    them so the build does not depend on the host machine having the .NET 4.7.1
    targeting pack installed system-wide.

    For the dotnet path specifically, PreBuildEvent is also blanked out because
    dotnet build honours it even when RunPostBuildEvent=Never is set, which
    would cause spurious failures on machines where the event's shell commands
    are not available.
    """
    if not project_file.exists():
        raise RuntimeError(f"Expected project file to exist: {project_file}")

    if skip_build:
        print("Skipping build as requested")
        return

    ksp_managed_dir = get_ksp_managed_dir(install_root)
    netfx_root = repo_root / "packages" / "Microsoft.NETFramework.ReferenceAssemblies.net471.1.0.3" / "build"
    framework_override = netfx_root / ".NETFramework" / "v4.7.1"

    build_props = [
        f"/p:Configuration={configuration}",
        f"/p:ReferencePath={ksp_managed_dir}",
        "/p:RunPostBuildEvent=Never",
        "/p:PostBuildEvent=",
    ]

    if (framework_override / "mscorlib.dll").exists():
        build_props.append(f"/p:TargetFrameworkRootPath={netfx_root}{os.sep}")
        build_props.append(f"/p:FrameworkPathOverride={framework_override}")

    msbuild = resolve_msbuild()
    if msbuild is not None:
        print("Building with MSBuild")
        run_checked([str(msbuild), str(project_file), *build_props, "/m"], repo_root)
        return

    dotnet = shutil.which("dotnet")
    if dotnet:
        print("Building with dotnet build")
        # Why: dotnet build does not suppress PreBuildEvent via RunPostBuildEvent=Never,
        # so it must be blanked explicitly to prevent event commands designed for
        # a Visual Studio environment from failing in headless or cross-platform builds.
        run_checked([dotnet, "build", str(project_file), "-c", configuration, *build_props], repo_root)
        return

    raise RuntimeError("No build tool found. Install MSBuild (recommended) or dotnet SDK.")


def copy_if_exists(src: Path, dest: Path) -> None:
    """Copy src to dest only when src exists, silently skipping absent optional files."""
    if src.exists():
        shutil.copy2(src, dest)


def wipe_cache_files(game_data_dir: Path) -> int:
    """Delete ModuleManager's persistent cache files and return the count removed.

    ModuleManager caches the processed config tree on disk so it can skip
    re-parsing on subsequent launches.  After deploying a new DLL the old
    cache may reference modules or patches that no longer exist, causing
    subtle in-game bugs.  Wiping forces a clean reload from source configs.
    """
    wipe_targets = [
        game_data_dir / "ModuleManager.ConfigCache",
        game_data_dir / "ModuleManager.ConfigCache.pre_update",
        game_data_dir / "ModuleManager.ConfigSHA",
        game_data_dir / "ModuleManager.ConfigSHA.pre_update",
        game_data_dir / "ModuleManager.Physics",
        game_data_dir / "ModuleManager.TechTree",
    ]

    wiped = 0
    for target in wipe_targets:
        if target.exists():
            target.unlink()
            wiped += 1

    return wiped


def main() -> int:
    """Orchestrate the full build-and-deploy pipeline."""
    args = parse_args()

    repo_root = Path(__file__).resolve().parent
    project_dir = repo_root / args.project_name
    project_file = project_dir / f"{args.project_name}.csproj"

    install_root = read_install_root(repo_root)
    game_data_dir = install_root / "GameData"

    if not install_root.exists():
        raise RuntimeError(f"Expected install root to exist: {install_root}")
    if not game_data_dir.exists():
        raise RuntimeError(f"Expected GameData directory to exist: {game_data_dir}")

    invoke_build(repo_root, project_file, install_root, args.build_configuration, args.skip_build)

    target_dir = project_dir / "bin" / args.build_configuration
    target_path = target_dir / f"{args.project_name}.dll"
    if not target_path.exists():
        raise RuntimeError(f"Expected build output to exist: {target_path}")

    # Why: ModuleManager historically shipped versioned DLL names such as
    # ModuleManager.4.2.2.0.dll.  Leaving stale versioned copies alongside the
    # new unversioned DLL causes KSP to load both, resulting in duplicate patches
    # and unpredictable behaviour.
    for stale in game_data_dir.glob("ModuleManager.*.dll"):
        if stale.name != f"{args.project_name}.dll":
            print(f"Removing stale assembly {stale}")
            stale.unlink()

    print(f"Copying {target_path} to {game_data_dir}")
    shutil.copy2(target_path, game_data_dir)
    copy_if_exists(target_dir / f"{args.project_name}.pdb", game_data_dir)
    copy_if_exists(target_dir / f"{args.project_name}.dll.mdb", game_data_dir)

    if args.wipe:
        wiped_count = wipe_cache_files(game_data_dir)
        print(f"Wipe completed: removed {wiped_count} ModuleManager cache file(s)")

    print(f"Build and deploy completed: {install_root}")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as ex:  # pragma: no cover - top-level script error handling
        print(str(ex), file=sys.stderr)
        raise SystemExit(1)
