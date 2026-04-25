"""ModuleManager deployment diagnostics for the Developer Mod Manager.

Deployment summary:
  Build:   ModuleManager/bin/Release/ModuleManager.dll  (MSBuild or dotnet)
  Deploy:  GameData/ModuleManager.dll
  Extras:  GameData/ModuleManager.*.dll  (stale versioned copies, should be absent)
"""

from __future__ import annotations

import hashlib
from pathlib import Path


def _digest(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _files_differ(a: Path, b: Path) -> bool:
    if not a.exists() or not b.exists():
        return True
    if a.stat().st_size != b.stat().st_size:
        return True
    return _digest(a) != _digest(b)


def on_check(ksp_dir: Path, repo_root: Path) -> list[dict]:
    gamedata = ksp_dir / "GameData"
    deployed_dll = gamedata / "ModuleManager.dll"

    if not deployed_dll.exists():
        return [
            {
                "severity": "warning",
                "source": "ModuleManager",
                "message": "ModuleManager.dll is not deployed to GameData.",
                "context": str(deployed_dll),
            }
        ]

    issues: list[dict] = []

    built_dll = repo_root / "ModuleManager" / "bin" / "Release" / "ModuleManager.dll"
    if built_dll.exists() and _files_differ(built_dll, deployed_dll):
        issues.append(
            {
                "severity": "warning",
                "source": "ModuleManager",
                "message": "Built ModuleManager.dll differs from the deployed version.",
                "context": f"Built:    {built_dll}\nDeployed: {deployed_dll}",
            }
        )

    stale = sorted(p for p in gamedata.glob("ModuleManager.*.dll") if p.name != "ModuleManager.dll")
    if stale:
        issues.append(
            {
                "severity": "warning",
                "source": "ModuleManager",
                "message": f"{len(stale)} stale versioned ModuleManager DLL(s) found in GameData.",
                "context": "\n".join(p.name for p in stale),
            }
        )

    return issues
