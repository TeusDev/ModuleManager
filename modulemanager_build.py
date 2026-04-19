#!/usr/bin/env python3
"""Cross-platform build/package/install utility replacing the legacy Makefile."""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import tarfile
import zipfile
from pathlib import Path


def run_checked(cmd, cwd: Path) -> None:
    result = subprocess.run(cmd, cwd=str(cwd), check=False)
    if result.returncode != 0:
        raise RuntimeError(f"Command failed ({result.returncode}): {' '.join(cmd)}")


def default_kspdir() -> str:
    return str(Path.home() / ".local" / "share" / "Steam" / "SteamApps" / "common" / "Kerbal Space Program")


def build_dll(repo_root: Path, configuration: str = "Release") -> Path:
    run_checked(["python", "modulemanager_deploy.py", "--build-configuration", configuration], repo_root)
    return repo_root / "ModuleManager" / "bin" / configuration / "ModuleManager.dll"


def cmd_info(args) -> int:
    print("== ModuleManager Build Information ==")
    print(f"  python:  {shutil.which('python') or 'not found'}")
    print(f"  msbuild: {shutil.which('msbuild') or 'not found'}")
    print(f"  dotnet:  {shutil.which('dotnet') or 'not found'}")
    print(f"  git:     {shutil.which('git') or 'not found'}")
    print(f"  KSPDIR:  {args.kspdir}")
    print("====================================")
    return 0


def version_suffix(repo_root: Path) -> str:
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
    build_dll(Path(args.repo_root), args.configuration)
    return 0


def cmd_targz(args) -> int:
    repo_root = Path(args.repo_root)
    dll_path = build_dll(repo_root, args.configuration)
    out_name = f"ModuleManager-{version_suffix(repo_root)}.tar.gz"
    out_path = repo_root / out_name
    with tarfile.open(out_path, "w:gz") as tar:
        tar.add(dll_path, arcname="build/ModuleManager.dll")
    print(f"Created {out_path}")
    return 0


def cmd_zip(args) -> int:
    repo_root = Path(args.repo_root)
    dll_path = build_dll(repo_root, args.configuration)
    out_name = f"ModuleManager-{version_suffix(repo_root)}.zip"
    out_path = repo_root / out_name
    with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        archive.write(dll_path, arcname="build/ModuleManager.dll")
    print(f"Created {out_path}")
    return 0


def cmd_clean(args) -> int:
    repo_root = Path(args.repo_root)
    print("Cleaning up build and package directories...")
    shutil.rmtree(repo_root / "build", ignore_errors=True)
    shutil.rmtree(repo_root / "package", ignore_errors=True)
    return 0


def cmd_install(args) -> int:
    repo_root = Path(args.repo_root)
    dll_path = build_dll(repo_root, args.configuration)
    game_data = Path(args.kspdir) / "GameData"
    game_data.mkdir(parents=True, exist_ok=True)
    shutil.copy2(dll_path, game_data)
    print(f"Installed to {game_data}")
    return 0


def cmd_uninstall(args) -> int:
    target = Path(args.kspdir) / "GameData" / "ModuleManager.dll"
    if target.exists():
        target.unlink()
        print(f"Removed {target}")
    return 0


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Cross-platform ModuleManager utility")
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
    args = parse_args()
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
