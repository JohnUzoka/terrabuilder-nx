"""Build the FNA-only performance helper from repository sources, never game code."""
from __future__ import annotations

import hashlib
import os
from pathlib import Path
import shutil
import subprocess

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "managed/nx_performance"


def digest(fna: Path) -> str:
    files = sorted(p for p in SOURCE.iterdir() if p.suffix in (".cs", ".csproj", ".fx", ".fxb"))
    value = hashlib.sha256()
    for path in [*files, fna]:
        value.update(path.name.encode() + b"\0")
        with path.open("rb") as stream:
            value.update(hashlib.file_digest(stream, "sha256").digest())
    return value.hexdigest()


def build_runtime(*, dotnet: Path, fna: Path, tools: Path) -> Path:
    """Return a cached NxPerformance.dll compiled against this target's FNA API."""
    dotnet, fna, tools = dotnet.resolve(), fna.resolve(), tools.resolve()
    effect = SOURCE / "TileLighting.fxb"
    if not effect.is_file():
        raise RuntimeError("missing TileLighting.fxb; compile managed/nx_performance/TileLighting.fx with fxc /T fx_2_0 /Fo TileLighting.fxb")
    key = digest(fna)[:16]
    output = tools / ("nxperformance-" + key)
    assembly = output / "NxPerformance.dll"
    if assembly.is_file():
        return assembly
    tools.mkdir(parents=True, exist_ok=True)
    staging = tools / ("nxperformance-source-" + key)
    partial = output.with_name(output.name + ".partial")
    for path in (staging, partial):
        shutil.rmtree(path, ignore_errors=True)
    shutil.copytree(SOURCE, staging, ignore=shutil.ignore_patterns("bin", "obj"))
    environment = dict(os.environ, DOTNET_ROOT=str(dotnet.parent), DOTNET_CLI_HOME=str(tools / "dotnet-home"),
                       DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
    command = [str(dotnet), "msbuild", str(staging / "NxPerformance.csproj"), "-restore", "-t:Build", "-nologo", "-v:q",
               "-p:Configuration=Release", f"-p:OutDir={partial}/", f"-p:FnaPath={fna}",
               f"-p:TileLightingEffect={staging / 'TileLighting.fxb'}", "-p:Deterministic=true",
               "-p:UseSharedCompilation=false", "-p:EnableSourceControlManagerQueries=false",
               f"-p:PathMap={staging}=/_/repo/managed/nx_performance"]
    result = subprocess.run(command, env=environment, capture_output=True, text=True)
    if result.returncode:
        raise RuntimeError("building NxPerformance failed:\n" + result.stdout + result.stderr)
    if not (partial / "NxPerformance.dll").is_file():
        raise RuntimeError("NxPerformance build did not produce its assembly")
    partial.rename(output)
    shutil.rmtree(staging)
    return assembly
