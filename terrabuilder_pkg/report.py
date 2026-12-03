"""`./terrabuilder report`: one zip that is the whole bug report.

Output/terrabuilder-report-<stamp>.zip holds the logs in Output/logs, a system.txt describing this
copy of terrabuilder and this computer, and the Switch's mono/log.txt from any SD card that is
mounted. Nothing else: no game files, no builds.
"""
from __future__ import annotations

import argparse
import datetime
import glob
import os
import subprocess
import traceback
import zipfile
from pathlib import Path

from terrabuilder_pkg import cli, installer

# Logs can grow large (a Switch log over a long session); the end is the part that explains a failure.
LOG_CAP = 20 * 1024 * 1024
# Where an SD card shows up: WSL drive letters, then udisks mounts.
SD_MOUNTS = ("/mnt/[a-z]", "/media/*/*", "/run/media/*/*")
# Set by scripts/launch.sh: the launcher's folder, which gets a copy of Output/ after each run.
LAUNCHER_DIR_ENV = "TERRABUILDER_LAUNCHER_DIR"


def tail_bytes(path: Path) -> bytes:
    with path.open("rb") as f:
        size = f.seek(0, os.SEEK_END)
        f.seek(max(0, size - LOG_CAP))
        data = f.read()
    return data if size <= LOG_CAP else b"[first %d bytes cut]\n" % (size - LOG_CAP) + data


def command(*args: str) -> str:
    try:
        result = subprocess.run(args, capture_output=True, text=True, timeout=60)
        return (result.stdout + result.stderr).rstrip() or f"(no output, exit code {result.returncode})"
    except (OSError, subprocess.SubprocessError) as error:
        return f"({args[0]} failed: {error})"


def existing(path: Path) -> Path:
    while not path.exists() and path != path.parent:
        path = path.parent
    return path


def switch_logs() -> list[Path]:
    """mono/log.txt of every mounted SD card that looks like a Switch's (it has switch/)."""
    found = []
    for pattern in SD_MOUNTS:
        for mount in sorted(glob.glob(pattern)):
            try:
                log = Path(mount) / "mono/log.txt"
                if (Path(mount) / "switch").is_dir() and log.is_file():
                    found.append(log)
            except OSError:
                continue
    return found


def system_text(workdir: Path, checks: list[dict] | None, sd_logs: list[Path]) -> str:
    lines = [*installer.describe_setup(workdir), ""]
    lines += ["$ git log -1 --oneline", command("git", "-C", str(cli.ROOT), "log", "-1", "--oneline"), ""]
    lines += ["$ git status --short", command("git", "-C", str(cli.ROOT), "status", "--short"), ""]
    try:
        meminfo = Path("/proc/meminfo").read_text().splitlines()
        lines += [line for line in meminfo if line.split(":")[0] in ("MemTotal", "MemAvailable", "SwapTotal")]
    except OSError as error:
        lines.append(f"/proc/meminfo: {error}")
    lines += [f"nproc: {command('nproc')}", ""]
    lines += ["$ df -h", command("df", "-h", str(existing(workdir)), str(Path.home())), ""]
    try:
        kernel = Path("/proc/version").read_text().strip()
    except OSError as error:
        kernel = f"/proc/version: {error}"
    lines += [f"WSL: {'yes' if 'microsoft' in kernel.lower() else 'no'}", f"kernel: {kernel}", ""]
    lines.append("machine checks:")
    try:
        lines += installer.check_lines(cli.machine_checks(workdir) if checks is None else checks)
    except Exception:
        lines.append("  the machine checks failed:")
        lines += ["  " + line for line in traceback.format_exc().splitlines()]
    lines += ["", "Switch logs: " + (", ".join(str(log) for log in sd_logs) or
                                     "none (no mounted SD card with switch/ and mono/log.txt)")]
    return "\n".join(lines) + "\n"


def write_report(workdir: Path, out_dir: Path | None = None, checks: list[dict] | None = None) -> Path:
    """Write <out_dir>/terrabuilder-report-<stamp>.zip; `checks` are machine checks already run."""
    out_dir = (out_dir or installer.OUT_DIR).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    report = out_dir / f"terrabuilder-report-{datetime.datetime.now().strftime('%Y-%m-%d_%H%M%S')}.zip"
    # The launcher writes its own logs into the Output folder next to it, which --out names.
    logs: dict[str, Path] = {}
    for folder in dict.fromkeys((out_dir / "logs", installer.OUT_DIR / "logs")):
        if folder.is_dir():
            for path in sorted(folder.rglob("*")):
                if path.is_file():
                    logs.setdefault(path.relative_to(folder).as_posix(), path)
    sd_logs = switch_logs()
    with zipfile.ZipFile(report, "w", zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("system.txt", system_text(workdir, checks, sd_logs))
        for name, path in sorted(logs.items()):
            try:
                zf.writestr(f"logs/{name}", tail_bytes(path))
            except OSError as error:
                zf.writestr(f"logs/{name}.unreadable.txt", f"{path}: {error}\n")
        for n, log in enumerate(sd_logs, 1):
            try:
                zf.writestr(f"switch-log-{n}.txt", tail_bytes(log))
            except OSError as error:
                zf.writestr(f"switch-log-{n}.unreadable.txt", f"{log}: {error}\n")
    return report


def locations(report: Path) -> list[str]:
    """Where the user finds `report`: the launcher's copy of Output/ when a launcher runs this
    build, and its Explorer path under WSL."""
    shown = report
    launcher = os.environ.get(LAUNCHER_DIR_ENV)
    if launcher and report.is_relative_to(installer.OUT_DIR):
        shown = Path(launcher) / "Output" / report.relative_to(installer.OUT_DIR)
    # The launcher's copy appears only after the run, and wslpath wants a path that exists.
    folder = installer.windows_path(shown.parent) if shown.parent.is_dir() else None
    return [str(shown), *([folder.rstrip("\\") + "\\" + shown.name] if folder else [])]


def help_lines(workdir: Path, checks: list[dict] | None = None) -> list[str]:
    """Save a report after a failure and say which one file to send."""
    try:
        where = locations(write_report(workdir, checks=checks))
    except Exception as error:
        return [f"Saving a report failed ({error}). If you need help, send the Output/logs folder."]
    return ["If you need help, send this one file:", *("  " + path for path in where)]


def main(args: argparse.Namespace) -> int:
    report = write_report(args.workdir.expanduser().resolve(), Path(args.out) if args.out else None)
    where = locations(report)
    print(f"Saved {where[0]}")
    if len(where) > 1:
        print(f"In Windows: {where[1]}")
    print("When you ask for help, send this one file.")
    return 0
