# patch_vanilla

Reproducible Cecil patcher for a clean GOG Terraria 1.4.5.8 install. It emits `Terraria.exe`, patched `ReLogic.dll` and `FNA.dll`, `NxCrypto.dll`, `NxInputDiag.dll`, `NxPerformance.dll`, the other embedded game dependencies, and `patch_vanilla_receipt.json`.

```bash
TB=~/.cache/terrabuilder
python3 scripts/patch_vanilla/run.py "$HOME/GOG Games/Terraria1_4_5_8/game" \
  --workdir $TB --toolchain $TB/toolchain --out $TB/scratch/patch-vanilla
```

The driver builds `NxPerformance.dll` with the toolchain's host .NET SDK, then builds and runs the patcher inside devkitPro's pinned image (`BUILD_IMAGE` in `terrabuilder_pkg/containers.py`) without network access. Outputs stay under `--workdir`; the CLI selects `patch/<inputs hash>`.

Patches: LinuxLaunch caches embedded ReLogic resolution; player save/load redirects AES-CBC transforms to `NxCrypto`; background force-load, Chroma, Windows performance diagnostics, and WeGame dispatcher are disabled for Switch; TimeLogger uses ordered per-instance storage; draw/hint prepasses avoid unnecessary work; TCP connection probing avoids disposed/lazy streams; AOT-inlining flags protect display methods. FNA roots content at `romfs:/`, installs Switch input diagnostics, latches gamepad/tick phases, unbinds render targets on dispose, marks hot FNA3D pinvokes with `SuppressGCTransition`, and shares one FAudio engine.

Stock-clock patches cache chat regex captures (not mutable snippets), preframe nearby sections in slices, preserve lowest-free dust slot order without rescanning active slots, skip unchanged sound setters, space out sound cleanup, reduce per-tile wind random draws, cache only the pylon map tint check, and split the scheduled solid tile-layer refresh over two draws (`tile_split`). Authoritative teleport validation is unchanged. The shared patch path adds the opt-in zoom, pacing, tile-cache and lighting settings in [Testing](../../docs/testing.md#stock-clock-performance-options). Changed game, FNA and ReLogic module IDs derive from the patched bytes.
