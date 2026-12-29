# Testing on a Switch

How to install a build, what to check, and what to send back when something
goes wrong. Builds are tested on Switch hardware running Atmosphère and hbmenu.

## Install

Each build writes an `sdcard/` folder that mirrors the SD card, and a receipt
JSON next to it, under `Output/` in the repository (or `build --out`).

| Target | Copy | To |
| --- | --- | --- |
| Vanilla | contents of `Output/Terraria/sdcard/` (`switch/Terraria.nro`, `mono/`) | SD card root |
| tModLoader | contents of `Output/tModLoader/sdcard/` (`switch/tmodloader.nro`, `switch/tmodloader/`, `mono/`) | SD card root, overwriting existing files |

Debug and Profiler builds use `Output/Terraria-debug/`, `Output/Terraria-profiler/`
and the `tModLoader-*` equivalents, with matching NRO names.

Both NROs include a 256x256 JPEG menu icon generated from the user's files:
vanilla uses `Terraria.png` in the GOG game folder; tModLoader uses
`Libraries/Native/tModLoader256.bmp` in its downloaded release. The menu titles
are `Terraria` and `tModLoader`, without build hashes.

Every `sdcard/` payload contains `mono/config.ini` and the ICU data file
`mono/etc/icudt77l.dat`. Both NROs read these from the SD card before anything
else starts; without them the launch stops with "Can't load app config" or
"Libicu init failed". If the card already holds a `sd:/mono/config.ini` for
another mono-nx app, back it up first: this payload replaces it.

A tModLoader NRO and the `.tmod` files in its `sdcard/` payload are a matched
pair. The mod code is AOT-compiled into the NRO, so a Workshop download, or a
`.tmod` with the same name and version from another build, aborts at mod
loading with `Failed to load AOT module '<Mod>' ... doesn't match assembly`.
Install the whole `sdcard/` payload with every new NRO, and do not update these
mods from the in-game Mod Browser.

Start hbmenu in full application mode: hold R while launching any installed
game. The NROs refuse applet mode (the Album icon) and show an error saying so.

Saves are kept apart from the build output, so a new NRO does not touch them:

- Vanilla: `sd:/switch/terraria/`
- tModLoader: `sd:/switch/tmodloader/Terraria/tModLoader/` (which also holds
  `Mods/`)

## Checks

Vanilla:

1. Boots to the title screen with music.
2. Menus respond to the controller (sticks, D-pad, A/B).
3. A new character and world can be created, and the world plays with sound
   effects.
4. Save and Exit, then reload the same character and world.
5. Holding Plus and Minus together toggles the on-screen FPS counter.
6. Joins a multiplayer server hosted on another device.
7. Quitting from the title screen returns to hbmenu.

tModLoader:

1. Mod loading completes and the main menu appears.
2. The Mods menu lists the built mods as enabled.
3. A world can be created and entered, with audio.
4. Save and Exit, then reload.
5. Plus opens and closes the full-screen map.
6. Holding Plus and Minus together toggles the on-screen FPS counter without
   opening the map.

## Logs

| Path | Contents |
| --- | --- |
| `sd:/mono/log.txt` | Launcher and Mono runtime log for both NROs. It appends across launches, so rename or delete it before a run you want to report. |
| `sd:/client-crashlog.txt` | Vanilla game's managed exception and stack trace. For a resource-pack failure, include this file, the pack name/version, and whether it failed opening the pack list, applying the pack, or starting with it enabled. Newer builds also mirror the exception as `[NX_CRASH]` in `mono/log.txt`. |
| `sd:/tModLoader-Logs/` | tModLoader's `client.log` and `environment-client.log`; earlier sessions move to `Old/`. |
| `sd:/atmosphere/crash_reports/`, `sd:/atmosphere/fatal_reports/` | Atmosphère crash reports. |

After a fatal Mono error the launcher writes the error to `sd:/mono/log.txt`
and then aborts on purpose. The abort leaves an Atmosphère crash report with
result `2347-0093`; the cause is in the log, not the report.

Release builds keep diagnostics quiet. Build with `--profile debug` for frame,
GPU, and audio diagnostics in the log.

## Reporting a problem

Include:

- the NRO SHA-256 (`nro.sha256` in the build's receipt JSON);
- the target and, for tModLoader, the `--mods` selection;
- what you did and what happened;
- the logs above from that run.

## Performance

Vanilla, in world, at default (handheld, un-overclocked) clocks: roughly 48-53
fps in the starting area with the default "Color" lighting. Setting Lighting
to White (Settings > Lighting) skips colored-light propagation and reached
about 60 fps in the same starting area and clock profile; worth trying if you
want the smoothest experience and don't need colored lighting. Not yet
measured in busier areas, docked, or with a CPU/GPU overclock.

### Stock-clock performance options

Open **Settings → Video → Render Rate** (below Frame Skip). In both games,
the row is available at the title screen and in a world.
Press Confirm or tap the row to cycle **60 FPS**, **30 FPS (60 Hz sim)**,
and **30 FPS + Extra Present**. The selection is saved in
that target's `config.json` as `NxRenderRate` and takes precedence over
`render_fps` in `performance.txt`. With neither set, both games use
**30 FPS + Extra Present**. **60 FPS** restores stock pacing and leaves your
saved Frame Skip setting intact.

Both games also start with the lowest Video settings unless `config.json`
already has a value for them: Quality Low, Background Off, Lighting White,
Waves Off, Heat Distortion Off, Storm Effects Off, and Tiles Sway in Wind Off
(`SettingsDefaultsPatch.cs`). The game writes every Video setting to
`config.json` when it saves, so an existing `config.json` keeps its choices.
Render Rate is saved only once it has been picked in the menu, so an existing
`config.json` without it switches to 30 FPS + Extra Present.

The draw cap is suspended while in-world Settings or the title Video
screen is open, so menu presses aren't lost between draws. Extra presents
are disabled in menus.

**Extra Present** copies the previous complete frame on the intervening
update. It does not interpolate motion or run Terraria's draw code twice.
Missed slots are dropped. Compare it against plain 30 FPS on the same
handheld route, leaving the tile cache and zoom unchanged. Use `NX_PHASE`
in vanilla to check actual updates and draws. In tModLoader, `NX_FPS`
separates `regular` and `copied` swap counts (window/total); the headline FPS
includes both, so it is not the full-render rate. `NX_EXTRA` reports captures,
submissions and drops in both games. These counters do not prove panel scanout.

Other optional settings go in `sd:/mono/performance.txt`, read once per launch.
With no file, zoom and rendering effects keep their defaults and the saved
Render Rate still applies. Enable one setting per run before combining them:

```ini
min_world_zoom=1.33
render_fps=30
tile_cache=true
parallel_lighting=true
```

- `min_world_zoom` (1.0–2.0, default 1.0): lower bound on effective in-world
  zoom. Check camera bounds, inventory, touch aiming, and the map; UI scale
  and saved zoom are unchanged.
- `render_fps` (30 or 60; used only when `config.json` has no Render Rate):
  30 admits one draw per two fixed 60 Hz
  updates, without changing the saved Frame Skip setting. It does not
  interpolate frames. Check audio, input, and movement before interpreting FPS;
  falling below 60 updates/s can make draw cadence dip below 30.
  The cap forces the scheduler's effective Frame Skip mode to On. Without the
  cap, Frame Skip On catches up simulation when drawing falls behind; it does
  not select a 30 Hz rendering cadence.
- `tile_cache` (default false): GPU-lit 20×20 Dirt/Stone chunks; the native tile
  batch still determines draw order. The shader smooths lighting differently
  from native lighting and can retain about 75 MiB of textures. Shimmer,
  painted, sloped, special and dark tiles use the native path; global mod tile
  hooks disable the cache. Look for `GPU-lit basic-tile chunk cache hit`, then
  inspect mining, placing, scrolling across chunks, liquids, and dock changes.
- `parallel_lighting` (default false): moves audited Color-lighting blur to a
  worker and joins before publication; only immutable cache snapshots can
  overlap light gathering. Loaded user mods retain native blur. Scene metrics
  and all live tile reads stay on the game thread. Look for `LightMap blur ran
  on worker` before comparing timings.
- `tile_split` (default true in both games): draws each scheduled tile-layer
  refresh over two draws (top half, then bottom half and a swap to the new
  target), so no single frame carries the whole refresh. It needs a second
  tile target (about 7 MB at 1280×720). `false`, `tile_cache=true` and
  `Main.drawToScreen` (no render targets) keep the single-draw refresh. Look for
  `NX_TILESPLIT` in the log; when testing, check the tile layer, display dolls,
  hat racks, tile cracks, the placement preview and placed or mined tiles while
  moving fast. Vanilla (`VanillaTileTargetSplitPatch.cs`) splits the solid tile
  layer of `Main.RenderToTargets`; walls and non-solid tiles still refresh in
  full on the same draw as the top half, as 1.4.5.8 stacks them there in every
  lighting mode. Vanilla split timing has not been measured on hardware.
- `tile_walk_profile` works only in `--profile profiler` builds; other builds
  do not contain its per-tile probes.

At stock clocks, keep the same world, location, lighting, quality, and audio
settings. Capture 60 seconds standing still and 60 seconds moving/fighting;
compare frame-time spikes and update counts, not only average FPS. Use `NX_PHASE`
for vanilla and `NX_FPS`/`NX_GC` for tModLoader. Emulator timings do not establish
Switch performance.

Leave `tile_cache` off for normal play. The first cache-on hardware captures
(`log90.txt`, `logt46.txt`) showed 39.2 FPS in the first minute of vanilla play
and 31.5 FPS in the selected Fargo gameplay window, with 19.1% of Fargo frames
over 50 ms. Several ~28 FPS Fargo windows logged 630 allocations of 1,936 bytes
per five seconds, matching the size of one chunk's 22×22 RGBA light upload.
These are not matched cache-off comparisons; use the same NRO and route to
isolate cache cost.

With `render_fps=30` and the tile cache off, vanilla `log91.txt` recorded
about 30 draws and 60 updates per second in five consecutive settled
in-world windows. Fargo `logt47.txt` averaged 29.99 presents/s over 472 s
after settling, with 0.76% of intervals above 50.5 ms. `NX_FPS` does not count
simulation updates. The Fargo histogram also puts 46% of intervals in the
34–50.5 ms bin, so 30 FPS averages do not establish regular individual presents.
Check display cadence separately before testing 2× interpolation.

For Fargo's Souls at stock handheld clocks, try `min_world_zoom=1.33` with
plain **30 FPS (60 Hz sim)** and `tile_cache=false`. Disable `traversal_trace`,
`tile_walk_profile`, and `texture_allocations` outside diagnostic runs. In
~40-second settled samples near the spawn of `Healthy Ring`, the 1.33× floor
reduced intervals over 50.5 ms from 20.5% to 0.9%, with both runs averaging
about 30 swaps/s. On the shared outbound terrain segment (`camera_px` x
32,000 down to 22,500), the frequency dropped from 10.5% to 2.3%, with both
runs at 30 swaps/s and worst intervals of 63.5 and 62.1 ms respectively.
The zoom floor narrows the world view, not the UI. It did not eliminate
one-off stalls, and the comparison does not cover boss fights or world loading.

A player-driven traversal capture (2026-12-01; Fargo's Souls profiler build,
stock clocks, zoom 1.0, 30 FPS, no diagnostic traces; about 100 s in a world
crossing to the edge and down to the lava) had 302 frames of 50 ms or more.
Classified by the game thread's leaf frames:

| Cause | Frames ≥50 ms | Time over the 33 ms budget |
|---|---:|---:|
| Game CPU, almost all in `Main.RenderTiles` (± `RenderBlack`) | 281 | 5.3-6.7 s |
| Forced serial GC major | 1 | 0.5 s |
| No profiler samples | 10 | 0.5 s |
| Synchronous RomFS reads (XNB textures with LZX, XACT wave bank) | 3-9 | 0.4-0.7 s |

`RenderTiles` refreshes the tile render target about 6.7 times per second
(once every four to five draws at 30 FPS), takes 18 ms (median; p90 22 ms),
and 39% of those refreshes overflow into a frame of 50 ms or more. Slow frames
spend 31% of game-thread samples in tile drawing, against 9% in other frames.
The refresh is single-layer; forced catch-up redraws of several layers in one
frame were not seen. This is the regular stutter while moving, and it scales
with the number of visible tiles, which is why `min_world_zoom=1.33` cuts it.

The same player then drove the same route on a debug build with four changes:
the tile refresh split over two draws (`tile_split`, `TileTargetSplitPatch.cs`),
`RenderBlack` moved to the renderCount 1 draw under White and Color lighting
(`LightingCyclePatch.cs`), boxing-free `TilePaintSystemV2` lookups
(`PaintLookupPatch.cs`), and the tile-walk probes left out of non-profiler
builds. In-world, after the first second:

| Run | Frames ≥50 ms | ≥67 ms | ≥100 ms | Mean NX_FPS |
|---|---:|---:|---:|---:|
| Before (profiler build, 104 s) | 184/min | 21/min | 9.9/min | 27.9 |
| After (debug build, 107 s) | 38/min | 7.3/min | 3.4/min | 28.8 |

The baseline was a profiler build, whose sampling and tile-walk probes add some
cost of their own, so not all of the drop belongs to these changes. The player
saw no tile, mannequin or hat rack artifacts. The largest remaining frames are
forced GC majors (two of about 490 ms).

Vanilla 1.4.5.8 gets the tile split, `PaintLookupPatch.cs` and the settings
defaults, but needs neither `LightingCyclePatch.cs` nor `SoundLimitPatch.cs`:
its `TileDrawingBase.DrawOwnBlacks` (on by default) draws blacks per tile in
the tile and wall walks, so `Main.RenderBlacks` returns at once and there is no
separate black target, and `SoundPlayer.GetActiveSoundCount` already compares
the style before querying FAudio state.

The standalone `Second Present` NRO isolates panel cadence; it does not
interpolate or run Terraria. Use the built-in panel at stock clocks and film
at 120 or 240 fps. Press A for a 20-second real-only run, wait until the image
stops changing, then press X for a 20-second alternating run. B cancels a run
and Plus exits. Green marks a real image; pink marks a copied probe. The
10-bit serial is read left to right. The alternating run should put green
and pink images with the same serial on successive refreshes without
skipping a real image. Send the video and `sd:/log_second_present.txt` before
relaunching. The log records CPU-side swaps, not panel scanout.

For movement hitches, add `traversal_trace=true` to `performance.txt` and
restart. With the 30 FPS cap on and the tile cache off, cross the affected
area, then retrace the same route without reloading. Keep the world, zoom
and lighting settings fixed. `[NX_TRAVERSE]` records completed operations
at least 5 ms long with elapsed time and camera position in world pixels.
It separates on-demand section framing, preframing, tile/wall/black passes,
lighting, and the synchronous tile, wall, background, item, NPC and projectile
load entrypoints (`detail` is the asset ID for these). Timings are inclusive;
do not sum overlapping phases. This trace is off by default.

The renderer split adds `PreDrawTiles` (tModLoader), `TileWalk`/`WallWalk`,
batch `End` calls, and target bind, clear and restore calls. `TileWalk`
includes draw preparation, asset loads and any batching work done during the
walk; batch `End` measures the final flush, not every submission. Target
restore includes any resolve or waits performed by FNA in that call. These
are CPU-side elapsed times, not GPU timestamps.

The trace itself causes hitches: each line is written to `/mono/log.txt` on the
SD card from the game thread. On the same Fargo's Souls route, build and
settings, 90 s of traversal had 47 frames over 50 ms with `traversal_trace=true`
and 5 without it. Remove `traversal_trace`, `tile_walk_profile` and
`texture_allocations` from `performance.txt` after the capture, and do not
compare hitch counts between traced and untraced runs.

For tModLoader texture allocation investigations, set `texture_allocations=true`
in `sd:/mono/performance.txt` and restart. Keep `traversal_trace=true` to align
allocation reports with asset loads, but turn Mono `runtime_logging` back off
in `sd:/mono/config.ini` when comparing timings. Play through the troublesome
route, then retrace it without reloading. Send `sd:/mono/log.txt`.

`[NX_TEX_ALLOC]` reports per-site request counts, requested bytes, requests at
least 8 KiB, and the largest request's size and traversal-clock timestamp in
each reporting window of at least five seconds. It distinguishes XNB decoded
and compressed buffers, LZX scratch, mip reads and format conversions, and
`.rawimg` staging. These are managed payload requests, not live heap bytes,
native allocations, or an exact count of large-object-space allocations.

The tModLoader XNB decoder reuses one 64 KiB window and two Huffman tables
after a successful decode. Simultaneous decoders use distinct scratch arrays.
Eligible decoded XNB buffers also reuse exact-length arrays, with less than
4 MiB retained idle. The reader owns its buffer until disposal; a custom
content reader disqualifies that buffer from reuse. `xnb_decoded` counts new
allocations, not pool hits. Compare traversal hitches on the same
first-visit route and count major-GC pauses as well as frame intervals over
50 ms. Decoder request reductions are not a frame-pacing result.

For the Fargo GC trigger capture, use a debug or profiler NRO. Create an
empty `sd:/mono/gc_trace.txt` and restart; the file's presence enables tracing
for that launch. Keep GC settings unchanged, leave Extra Present off, and
leave ordinary logging on but `runtime_logging` off. Send `sd:/mono/log.txt`
after the same route out and back, and remove the marker before the next
normal launch.

`NX_GC_TRACE pause` reports major stop-the-world pauses of at least 50 ms,
collection reasons, and the active pinned or large-object allocation's
aligned object size and vtable when known. `alloc_type` gives the copied type
name when available. `slow_frame` uses the same raw ARM tick clock to align
slow swaps with pauses. Allocation context is not proof that the request
caused the collection; `alloc=none` means the path was not observed by the
allocation hooks. The bounded trace can drop records and does not walk stacks.

With the GC trace on, an empty `sd:/mono/heap_census.txt` also takes a heap
census (`gc_trace.c`): after a serial major collection, at most eight times
and 45 s apart, the launcher walks the live heap with `mono_gc_walk_heap` while
the world is still stopped and logs `NX_HEAP_CENSUS` lines with the total, the
40 largest classes by bytes and the 12 largest single objects. Each walk adds
its own duration to that pause (about 230 ms for 2.1 million objects).

In a Fargo's Souls census (stock clocks, 2026-12-02, an 8400×2400 world)
the live heap was 670 MB while SGen counted 814 MB: SGen's heap size counts
whole major-heap blocks, so the governor saw about 145 MB of fragmentation
as heap. The world's tile and wall arrays held 327 MB and the map 77 MB.
Other large items: 119,000 `Item` objects (93 MB; presumably chest slots and
inventories, which hold an `Item` even when empty), 41,019
`RuntimeMethodBody` objects with their IL `byte[]`, locals and clauses (about
50 MB), 380,659 `RuntimeMethodInfo` (23 MB) and 262,524 `HitTileObject`
(14 MB) preallocated for all 256 player slots. tModLoader's force-JIT passes
(`Program.ForceLoadAssembly`, `AssemblyManager.JITAssembliesAsync`) are not
what keeps the reflection objects: a build with both passes removed had the
same counts, and `JITModsAsync` still logged about 12 s, so that time is not
JIT work either.

Above the soft limit (712 MB of a 968 MB cap) every major is forced and
serial: about 490 ms, every 16 MB of growth (roughly every 100 s in play).
A concurrent major needs the surviving heap below three quarters of the soft
limit (`sgen-memory-governor.c`: the trigger is the survivors plus a third,
capped at the soft limit), so with these survivors lowering live data
shortens each pause, and a higher soft limit is what spaces them out.

tModLoader builds therefore switch the soft limit by mode (`gc_mode.c`,
`GcModePatch.cs`): while a world is being played it is the heap cap minus
96 MB (872 MB with a 968 MB cap), so the next major waits for about 60 MB more
growth instead of 16 MB; on menus, during world loading and generation, and
while a world or player save runs it is the configured limit (712 MB), the
setting world loads and saves need. The log shows `NX_GC_MODE ready` with
both limits, then `NX_GC_MODE play` and `NX_GC_MODE safe` at each switch.
`NX_GC_MODE off` means `gc_params.txt` sets no cap and soft limit at least
96 MB apart. Majors above the play limit are still forced and serial; the
change spaces them out, it does not shorten them.

On hardware (same Switch, world and mods, 2026-12-03), the log showed
`NX_GC_MODE ready` (872 MB in play, 712 MB otherwise), `play` on entering the
world and `safe` at each save. In about 310 s of play no major collection ran
(the census build before it: two in about 280 s); SGen's allocation grew about
12 MB a minute, so with about 60 MB of allowance the next major would come
after roughly five minutes of play. The save and quit that followed
completed without an out-of-memory error. A census at that world load found
no managed object referencing the 41,022 `RuntimeMethodBody` instances, and
managed referrers (mostly `RuntimePropertyInfo` accessors) for only about
55,000 of the 380,663 `RuntimeMethodInfo`: the rest are held from outside the
managed heap, presumably Mono's reflection cache.

For an unattended route with sys-autopilot, use a copy of the player and
world with autosave disabled. Bind gameplay Left/Right to D-pad Left/Right
in the copy's input profile, then hold a direction while tapping Jump.
Check the `camera_px` range: accepted controller requests do not mean the
player got past the terrain. Capture screenshots between timed legs rather
than during them. Compare the same camera segment and report first-visit
and return results separately if the character stalls or follows a
different route.
On a stationary spawn control, twelve screenshots taken about three seconds
apart did not reproduce the 250–400 ms spikes. Long stalls also occurred
after capture stopped, so do not attribute them to screenshots alone.

In the `Healthy Ring` world-load capture, `major=marksweep-par` did not
shorten the eight traced pauses over 50 ms (3.46 s total with the original
settings, 3.47 s with parallel marking). The longest pauses were forced
serial collections. Do not change the default GC settings on this evidence.

On the same stock-clock Switch and copied world, deferring the sparse
unloaded-tile lookup's allocation removed the 8 MiB `PosData<ushort>[]`
request seen in the baseline traces. Four baseline captures had eight
pauses totaling 3.45–3.46 s during world load; the patched capture had seven
totaling 2.98 s and still reached gameplay. The longest individual pause
remained about 490 ms. This is a world-entry improvement, not evidence that
the patch fixes first-visit rendering hitches.

Sizing the world tag's decompression buffer from the gzip footer
(`WorldLoadGcPatch.cs`) removed the 16 and 32 MiB buffer allocations. In one
capture, the world load had five traced pauses totaling 1.97 s, and the load
took 9.97 s from "Loading World" to "Entering world" (10.68 s before). An
autosave in the same session completed without an out-of-memory error;
it had five forced majors totaling 2.4 s.

Also removing tModLoader's forced `GC.Collect` on world entry
(`Interface.ResetData`) shortened the first in-world frame from about 1.8 s
to 1.2 s. The same forced major then ran about 95 s into gameplay instead, as a
470 ms mid-route hitch, so that collection is kept. While the heap stays above
SGen's soft limit, removing a collection only moves its pause.

Autosave (same Switch, world, and route; one run per build; frames of
100 ms or longer from about 15 s before "Saving world data" to 15 s after
"Saving modded world data"). The first three runs had `traversal_trace=true`
in `performance.txt`:

| Build | `traversal_trace` | Forced majors | Frames ≥100 ms |
|---|---|---:|---:|
| Before | on | 5, 2.40 s | 16, 8.6 s |
| Tile/wall save buffer sized up front | on | 3, 1.42 s | 16, 8.1 s |
| Also player and world saves on their own threads | on | 3, 1.41 s | 24, 11.4 s |
| Buffer fix, profiler build | on | 3, 1.41 s | 21, 8.2 s |
| Buffer fix, profiler build | off | 3, 1.41 s | 19, 6.5 s |

Sizing `TileIO`'s save buffer up front (`WorldSaveBufferPatch.cs`) removed
the 8 MiB doubling steps that started two of the majors; the remaining
tile/wall collection starts at the presized buffer or the 10 MB copy.
Running the save callbacks on dedicated threads instead of the thread pool
did not help, so that change was dropped.

The profiler build's game-thread samples explain the rest. With the
traversal trace on, 82% of the bytes logged during the save were
`[NX_TRAVERSE]` lines. stdout goes to `/mono/log.txt` through mono-nx's
`file_io_redirect`, an append-mode `FILE`, so every buffer flush makes the game
thread call `fsFileGetSize` and `fsFileWrite`. Those calls wait behind the
world save's writes: one 2.4 s stall was mostly those two calls, and another
0.9 s was `StreamWriter.Flush` running in the interpreter. Compare autosave
runs with the trace off.

With the trace off, the GC majors leave about 1.4 s, and a 4 s run of slow
frames (up to 1.07 s) remains around "Backing up player file", before the
world save starts, with no GC pause traced. There the game thread waits on
newlib's global `malloc` lock (about 1.2 s of samples; 42% under interpreter
entry trampolines, which allocate call info on every call), on `FastParallel`
lighting chunks, and on GC thread suspension. The world-save
thread spends most of that time blocked in `fsFileWrite`. It also runs
`BackupIO` archiving (Ionic.Zip) in the interpreter. The player save's thread
is not among the profiler's registered threads, so what it holds during the
stall is not measured.

## Known issues

Vanilla:

- Hosting a multiplayer game from the Switch is not supported; joining works.

tModLoader (experimental):

- The curated Luminance build registers screen modifiers by stable ascending
  byte-layer insertion instead of initializing LINQ's default byte comparer.
  This avoids the null Mono AOT generic context seen in startup crash
  `01795208815`; it does not change how modifiers run or fix the runtime's
  generic-context handling for unrelated call sites.

- In-world the LLVM build ran at a median of about 43 fps (run 39), with frame
  drops on lighting cycles and 1-2 s stalls on some saves and menus.
- Host & Play from the multiplayer menu can't work: tModLoader starts the
  server as a separate process (`Main.OnSubmitServerPassword` creates a
  `System.Diagnostics.Process`), which a homebrew app can't do. Submitting the
  password throws `PlatformNotSupportedException` and leaves the menu stuck on
  that screen. Steam is not involved.
- Multiplayer and extended play are untested.
- Only the curated open-source mods in `terrabuilder_pkg/curated_tmod_mods.json`
  can be built.
