#!/usr/bin/env python3
"""Build only the patched LLVM AOT compiler in a dedicated source-build scratch tree.

Does not replace an installed toolchain or rebuild the runtime/framework. The
scratch directory owns its runtime-llvm checkout, which may be reset on rebuild;
never point it at an existing engineering runtime tree.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import subprocess

from build_from_source import (
    REPO_ROOT,
    engine,
    step_images,
    step_llvm_cross,
    step_mono_nx_sdk,
)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--scratch", type=Path,
                        default=Path.home() / ".cache/terrabuilder/llvm-cross-build")
    parser.add_argument("--lock", type=Path, default=REPO_ROOT / "toolchain.lock.json")
    parser.add_argument("--sdk-pristine", type=Path,
                        help="reuse an existing extracted mono-nx SDK, mounted read-only")
    args = parser.parse_args()

    scratch = args.scratch.expanduser().resolve()
    scratch.mkdir(parents=True, exist_ok=True)
    lock = json.loads(args.lock.read_text())
    eng = engine()
    if args.sdk_pristine:
        sdk = args.sdk_pristine.expanduser().resolve()
        if not (sdk / "icu/libnx/lib/libicuuc.a").is_file():
            parser.error(f"not an extracted mono-nx SDK: {sdk}")
    else:
        sdk = step_mono_nx_sdk(lock, scratch, eng)
    step_images(lock, scratch, eng)
    compiler = step_llvm_cross(lock, scratch, eng, sdk)
    print(f"Patched LLVM AOT compiler: {compiler}")
    print("The installed toolchain and engineering runtime trees were not replaced.")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except subprocess.CalledProcessError as error:
        raise SystemExit(f"error: {Path(str(error.cmd[0])).name} exited with code {error.returncode}") from None
