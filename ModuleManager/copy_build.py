#!/usr/bin/env python3
"""Cross-platform post-build copy script for ModuleManager.

This script is intended to be invoked as a Visual Studio / MSBuild post-build
event via the project's .csproj, receiving MSBuild well-known item metadata
(TargetPath, TargetDir, TargetName) as environment variables.  It runs pdb2mdb
when available so that Mono-based KSP can read .NET PDB symbols as .mdb files,
then copies all artifacts to GameData.

Accepting parameters via environment variables rather than positional CLI
arguments is intentional: MSBuild's PostBuildEvent syntax passes values as
environment variable assignments, and the mapping keeps the .csproj readable
without long escaped command strings.
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
from pathlib import Path


def parse_args() -> argparse.Namespace:
    """Map environment variables to typed arguments with CLI overrides.

    Environment variables are used as defaults rather than requiring explicit
    CLI flags so the script works unmodified when invoked by MSBuild, which
    sets TARGET_PATH, TARGET_DIR, TARGET_NAME, KSPDIR, and PDB2MDB as process
    environment variables before executing the post-build event command.
    """
    parser = argparse.ArgumentParser(description="Copy build artifacts to KSP GameData")
    parser.add_argument("--target-path", default=os.environ.get("TARGET_PATH", ""))
    parser.add_argument("--target-dir", default=os.environ.get("TARGET_DIR", ""))
    parser.add_argument("--target-name", default=os.environ.get("TARGET_NAME", ""))
    # Why: KSPDIR intentionally has no fallback default here.  An empty string
    # is treated as "KSP not configured on this machine" and causes the copy
    # step to be skipped gracefully rather than failing, so building on a CI
    # agent that has no KSP install does not break the compile step.
    parser.add_argument("--kspdir", default=os.environ.get("KSPDIR", ""))
    parser.add_argument("--pdb2mdb", default=os.environ.get("PDB2MDB", ""))
    return parser.parse_args()


def copy_if_exists(src: Path, dest: Path) -> None:
    """Copy src to dest only when src is present, silently skipping absent optional files."""
    if src.exists():
        shutil.copy2(src, dest)


def main() -> int:
    """Run pdb2mdb if available, then deploy artifacts to the KSP GameData directory."""
    args = parse_args()

    if not args.target_path:
        raise RuntimeError("Expected target path but it is not defined")
    target_path = Path(args.target_path)
    if not target_path.is_file():
        raise RuntimeError(f"Expected target path to be a file but it is not: {target_path}")

    if not args.target_dir:
        raise RuntimeError("Expected target directory but it is not defined")
    target_dir = Path(args.target_dir)
    if not target_dir.is_dir():
        raise RuntimeError(f"Expected target directory to exist but it is not: {target_dir}")

    if not args.target_name:
        raise RuntimeError("Expected target name but it is not defined")

    # Why: pdb2mdb converts the Windows .pdb file into a .mdb file that the
    # Mono runtime inside KSP can read for stack traces.  check=False is
    # intentional — a pdb2mdb failure should not abort a successful compile.
    if args.pdb2mdb:
        print(f"Running '{args.pdb2mdb}'")
        subprocess.run([args.pdb2mdb, str(target_path)], check=False)
    else:
        print("$PDB2MDB not found")

    if not args.kspdir:
        print("$KSPDIR not found")
        return 0

    kspdir = Path(args.kspdir)
    if not kspdir.is_dir():
        raise RuntimeError(f"Expected KSPDIR to point to a directory but it is not: {kspdir}")

    game_data = kspdir / "GameData"
    if not game_data.is_dir():
        raise RuntimeError(f"Expected KSPDIR to contain a GameData directory but it does not: {kspdir}")

    print(f"Copying to '{kspdir}'")
    shutil.copy2(target_path, game_data)
    copy_if_exists(target_dir / f"{args.target_name}.pdb", game_data)
    copy_if_exists(target_dir / f"{args.target_name}.dll.mdb", game_data)

    # Why: The ConfigCache must be deleted after every deploy because it stores
    # a SHA hash of the previous DLL.  If the cache is left in place after
    # swapping the DLL, ModuleManager detects a hash mismatch on the next KSP
    # launch and forces a full re-parse anyway, but only after printing a
    # warning that confuses developers into thinking the deploy failed.
    config_cache = game_data / "ModuleManager.ConfigCache"
    if config_cache.exists():
        config_cache.unlink()

    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as ex:  # pragma: no cover - top-level script error handling
        print(str(ex), file=sys.stderr)
        raise SystemExit(1)
