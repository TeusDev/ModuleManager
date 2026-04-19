#!/usr/bin/env python3
"""Cross-platform build/package/install utility replacing the legacy Makefile.

Provides a single entry-point for all ModuleManager lifecycle verbs (build,
package as tar.gz or zip, install to a live KSP installation, uninstall, and
clean).  All actual compilation is delegated to deploy.py so the two scripts
share one authoritative build path rather than duplicating MSBuild/dotnet
logic.
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import tarfile
import zipfile
from pathlib import Path


def run_checked(cmd, cwd: Path) -> None:
    """Raise RuntimeError when a subprocess exits with a non-zero status.

    Using check=False and inspecting returncode ourselves lets callers receive
    a descriptive message that includes the full command, which subprocess's
    built-in CalledProcessError does not surface in the same readable way.
    """
    result = subprocess.run(cmd, cwd=str(cwd), check=False)
    if result.returncode != 0:
        raise RuntimeError(f"Command failed ({result.returncode}): {' '.join(cmd)}")


def default_kspdir() -> str:
    """Return the canonical Steam KSP install path on Linux/macOS as a fallback.

    This path is only used when KSPDIR is not set in the environment, so it
    serves developer workstations on Linux where the Steam default layout is
    predictable.  Windows machines are expected to always set KSPDIR explicitly.
    """
    return str(Path.home() / ".local" / "share" / "Steam" / "SteamApps" / "common" / "Kerbal Space Program")


def build_dll(repo_root: Path, configuration: str = "Release") -> Path:
    """Invoke deploy.py to compile the DLL and return its expected output path.

    Delegating to deploy.py rather than reimplementing the build invocation
    keeps a single source of truth for MSBuild vs dotnet selection, reference
    path resolution, and post-build suppression flags.
    """
    run_checked(["python", "deploy.py", "--build-configuration", configuration], repo_root)
    return repo_root / "ModuleManager" / "bin" / configuration / "ModuleManager.dll"


def cmd_info(args) -> int:
    """Print a diagnostic summary of available build tools and the resolved KSP path.

    Useful for verifying the environment before committing to a build,
    especially in CI where PATH and KSPDIR may differ from local machines.
    """
    print("== ModuleManager Build Information ==")
    print(f"  python:  {shutil.which('python') or 'not found'}")
    print(f"  msbuild: {shutil.which('msbuild') or 'not found'}")
    print(f"  dotnet:  {shutil.which('dotnet') or 'not found'}")
    print(f"  git:     {shutil.which('git') or 'not found'}")
    print(f"  KSPDIR:  {args.kspdir}")
    print("====================================")
    return 0


def version_suffix(repo_root: Path) -> str:
    """Derive a reproducible, sortable version suffix from the git history.

    Combining rev-list count with the short hash gives a suffix that is both
    monotonically increasing (useful for package comparisons) and traceable
    back to an exact commit.  Falls back to '0.local' so packaging still
    works on machines without git or in shallow/detached clones.
    """
    git = shutil.which("git")
    if not git:
        return "0.local"
    try:
        rev_count = subprocess.check_output([git, "rev-list", "--count", "HEAD"], cwd=str(repo_root), text=True).strip()
        rev_hash = subprocess.check_output([git, "log", "-1", "--format=%h"], cwd=str(repo_root), text=True).strip()
        return f"0.{rev_count}.g{rev_hash}"
    except Exception:
        return "0.local"


def cmd_build(args) -> int:
    """Compile the DLL without producing any package or copying it anywhere."""
    build_dll(Path(args.repo_root), args.configuration)
    return 0


def cmd_targz(args) -> int:
    """Build and package the DLL into a tar.gz suitable for GitHub releases.

    The tar.gz format is preferred for Linux/macOS consumers and mirrors the
    layout expected by CKAN's ModuleManager package definition.
    """
    repo_root = Path(args.repo_root)
    dll_path = build_dll(repo_root, args.configuration)
    out_name = f"ModuleManager-{version_suffix(repo_root)}.tar.gz"
    out_path = repo_root / out_name
    with tarfile.open(out_path, "w:gz") as tar:
        tar.add(dll_path, arcname="build/ModuleManager.dll")
    print(f"Created {out_path}")
    return 0


def cmd_zip(args) -> int:
    """Build and package the DLL into a zip archive suitable for SpaceDock/Curse.

    ZIP with maximum deflate compression is used because mod hosting sites
    typically require zip format and benefit from smaller upload sizes.
    """
    repo_root = Path(args.repo_root)
    dll_path = build_dll(repo_root, args.configuration)
    out_name = f"ModuleManager-{version_suffix(repo_root)}.zip"
    out_path = repo_root / out_name
    with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        archive.write(dll_path, arcname="build/ModuleManager.dll")
    print(f"Created {out_path}")
    return 0


def cmd_clean(args) -> int:
    """Remove generated build and package directories.

    ignore_errors=True is intentional so clean is always idempotent and safe
    to run on a fresh checkout where these directories do not yet exist.
    """
    repo_root = Path(args.repo_root)
    print("Cleaning up build and package directories...")
    shutil.rmtree(repo_root / "build", ignore_errors=True)
    shutil.rmtree(repo_root / "package", ignore_errors=True)
    return 0


def cmd_install(args) -> int:
    """Build the DLL and copy it directly into the live KSP GameData directory."""
    repo_root = Path(args.repo_root)
    dll_path = build_dll(repo_root, args.configuration)
    game_data = Path(args.kspdir) / "GameData"
    game_data.mkdir(parents=True, exist_ok=True)
    shutil.copy2(dll_path, game_data)
    print(f"Installed to {game_data}")
    return 0


def cmd_uninstall(args) -> int:
    """Remove the deployed DLL from the live KSP GameData directory."""
    target = Path(args.kspdir) / "GameData" / "ModuleManager.dll"
    if target.exists():
        target.unlink()
        print(f"Removed {target}")
    return 0


def parse_args() -> argparse.Namespace:
    """Build the argument parser and resolve the KSP install directory.

    KSPDIR is read from the environment rather than required as a CLI argument
    so that the script integrates transparently with shell profiles and CI
    secrets without exposing a local path in command history or build logs.
    The Steam default path acts as a final fallback for unattended Linux builds.
    """
    parser = argparse.ArgumentParser(description="Cross-platform ModuleManager utility")
    # Why: 'info' is the most useful no-argument default for a tool that may
    # be invoked accidentally without a subcommand.
    parser.set_defaults(func=lambda _args: cmd_info(_args))
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parent))
    parser.add_argument("--kspdir", default=os.environ.get("KSPDIR", default_kspdir()))
    parser.add_argument("--configuration", default="Release")

    subparsers = parser.add_subparsers(dest="command")

    p_info = subparsers.add_parser("info")
    p_info.set_defaults(func=cmd_info)

    p_build = subparsers.add_parser("build")
    p_build.set_defaults(func=cmd_build)

    p_targz = subparsers.add_parser("tar.gz")
    p_targz.set_defaults(func=cmd_targz)

    p_zip = subparsers.add_parser("zip")
    p_zip.set_defaults(func=cmd_zip)

    p_clean = subparsers.add_parser("clean")
    p_clean.set_defaults(func=cmd_clean)

    p_install = subparsers.add_parser("install")
    p_install.set_defaults(func=cmd_install)

    p_uninstall = subparsers.add_parser("uninstall")
    p_uninstall.set_defaults(func=cmd_uninstall)

    return parser.parse_args()


def main() -> int:
    """Dispatch to the selected subcommand and return its exit code."""
    args = parse_args()
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
