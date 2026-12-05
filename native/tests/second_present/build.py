#!/usr/bin/env python3
"""Build the standalone panel cadence NRO with the game's pinned SDL2/Mesa stack."""
from __future__ import annotations

import argparse
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[2]))
from terrabuilder_pkg import containers

BUILD = r"""
dkp=/opt/devkitpro
portlibs=$dkp/portlibs/switch
"$dkp/devkitA64/bin/aarch64-none-elf-gcc" -std=gnu11 -O2 -g -Wall -Wextra \
    -march=armv8-a+crc+crypto -mtune=cortex-a57 -mtp=soft -fPIE -ffunction-sections \
    -D__SWITCH__ -pthread -I"$portlibs/include" -I"$dkp/libnx/include" -I/fna/include \
    -specs="$dkp/libnx/switch.specs" -Wl,-Map,second_present.map \
    -o second_present.elf /src/main.c \
    -L/mesa/lib -L"$portlibs/lib" -L"$dkp/libnx/lib" \
    /fna/lib/libFNA3D.a /fna/lib/libmojoshader.a \
    -lSDL2 -lEGL -lglapi -ldrm_nouveau -lnx -pthread -lm -lstdc++
"$dkp/tools/bin/nacptool" --create "Second Present" terrabuilder-nx 1.0.0 second_present.nacp
mkdir -p romfs
printf 'Terrabuilder second-present diagnostic\n' > romfs/title.txt
"$dkp/tools/bin/elf2nro" second_present.elf second_present.nro --nacp=second_present.nacp --romfsdir=romfs
"""


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--toolchain", type=Path, required=True, help="Terrabuilder toolchain bundle root")
    ap.add_argument("--out", type=Path, required=True, help="isolated output directory")
    args = ap.parse_args()
    toolchain = args.toolchain.expanduser().resolve()
    mesa = toolchain / "mesa"
    for name in ("libEGL.a", "libglapi.a"):
        if not (mesa / "lib" / name).is_file():
            ap.error(f"missing pinned Mesa archive: {mesa / 'lib' / name}")
    eng = containers.engine()
    if eng is None:
        ap.error("podman or docker is required")
    out = args.out.expanduser().resolve()
    out.mkdir(parents=True, exist_ok=True)
    subprocess.run([
        eng, "run", "--rm", *containers.user_args(eng), "--entrypoint", "sh",
        "-v", f"{HERE}:/src:ro", "-v", f"{mesa}:/mesa:ro",
        "-v", f"{toolchain / 'native-deps'}:/fna:ro", "-v", f"{out}:/out",
        "-w", "/out", containers.BUILD_IMAGE, "-ec", BUILD,
    ], check=True)
    print(out / "second_present.nro")


if __name__ == "__main__":
    main()
