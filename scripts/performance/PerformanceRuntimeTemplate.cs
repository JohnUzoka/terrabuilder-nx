using System;
using System.Globalization;
using System.IO;
using System.Diagnostics;

// Compiled into the patch tool only. ViewAndPacingPatch copies these fields/methods into
// Terraria.Main, remapping framework references to the game's own framework scopes.
internal static class PerformanceRuntimeTemplate
{
    // Saved selector value: 30 full draws, plus an optional copied present.
    private const int ExtraPresentMode = 31;
    private static bool _NXPerfInitialized;
    private static float _NXPerfMinimumWorldZoom;
    private static int _NXPerfRenderFps;
    // Zero means the native game config has no override for performance.txt.
    private static int _NXPerfSelectedRenderFps;
    private static uint _NXPerfUpdateSerial;
    private static uint _NXPerfLastDrawSerial;
    private static bool _NXPerfTileCache;
    // Split each scheduled tileTarget refresh over two draws (tModLoader: TileTargetSplitPatch.cs,
    // vanilla: VanillaTileTargetSplitPatch.cs).
    private static bool _NXPerfTileSplit;
    private static bool _NXPerfParallelLighting;
    private static bool _NXPerfTraversal;
    private static bool _NXPerfTileWalkProfile;
    private static bool _NXPerfTextureAllocations;
    private static long _NXPerfTraversalStart;

    private static void _NXPerfInitialize()
    {
        if (_NXPerfInitialized) return;
        _NXPerfInitialized = true;
        _NXPerfMinimumWorldZoom = 1f;
        // Switch default: 30 full draws plus a copied present; config.json and performance.txt override it.
        _NXPerfRenderFps = ExtraPresentMode;
        _NXPerfTileSplit = true;
        try
        {
            const string path = "sdmc:/mono/performance.txt";
            if (File.Exists(path))
            {
                // Bound both the allocation and read, including unexpectedly large files.
                char[] buffer = new char[4097];
                int count;
                using (var reader = new StreamReader(path))
                    count = reader.ReadBlock(buffer, 0, buffer.Length);
                if (count > 4096)
                    Console.WriteLine("[NX_PERF] ignoring performance.txt: exceeds 4096 characters");
                else
                    _NXPerfParse(new string(buffer, 0, count));
            }
        }
        catch (IOException)
        {
            Console.WriteLine("[NX_PERF] cannot read performance.txt; using defaults");
        }
        catch (UnauthorizedAccessException)
        {
            Console.WriteLine("[NX_PERF] cannot access performance.txt; using defaults");
        }
        if (_NXPerfSelectedRenderFps != 0) _NXPerfRenderFps = _NXPerfSelectedRenderFps;
        if (_NXPerfTraversal || _NXPerfTileWalkProfile || _NXPerfTextureAllocations)
            _NXPerfTraversalStart = Stopwatch.GetTimestamp();
        if (_NXPerfTraversal)
        {
            Console.WriteLine("[NX_TRAVERSE] enabled; slow operations >=5 ms; camera in world pixels");
        }
        Console.WriteLine("[NX_PERF] min_world_zoom=" +
            _NXPerfMinimumWorldZoom.ToString("0.00", CultureInfo.InvariantCulture) +
            " render_fps=" + (_NXPerfCapped() ? 30 : 60).ToString(CultureInfo.InvariantCulture) +
            " extra_present=" + (_NXPerfWantsExtra() ? "true" : "false") +
            " tile_split=" + (_NXPerfTileSplit ? "true" : "false"));
        if (_NXPerfCapped())
            Console.WriteLine("[NX_PERF] fixed 60 Hz updates; effective Frame Skip On; sleep-only FNA waits; draw at most once per two updates");
    }

    private static void _NXPerfParse(string text)
    {
        // Unknown keys belong to other performance policies and are intentionally ignored.
        string[] lines = text.Split(new char[] { '\n' });
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
            int equals = line.IndexOf('=');
            if (equals < 0) continue;
            string key = line.Substring(0, equals).Trim();
            string value = line.Substring(equals + 1).Trim();
            if (key == "min_world_zoom")
            {
                float zoom;
                // Comparisons reject NaN and infinities, without culture-dependent parsing.
                if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out zoom)
                    && zoom >= 1f && zoom <= 2f)
                    _NXPerfMinimumWorldZoom = zoom;
                else
                    Console.WriteLine("[NX_PERF] invalid min_world_zoom; expected 1.0 through 2.0");
            }
            else if (key == "render_fps")
            {
                if (value == "30") _NXPerfRenderFps = 30;
                else if (value == "60") _NXPerfRenderFps = 60;
                else Console.WriteLine("[NX_PERF] invalid render_fps; expected 30 or 60");
            }
            else if (key == "tile_cache" || key == "tile_split" || key == "parallel_lighting" || key == "traversal_trace" ||
                     key == "tile_walk_profile" || key == "texture_allocations")
            {
                if (bool.TryParse(value, out bool enabled))
                {
                    if (key == "tile_cache") _NXPerfTileCache = enabled;
                    else if (key == "tile_split") _NXPerfTileSplit = enabled;
                    else if (key == "parallel_lighting") _NXPerfParallelLighting = enabled;
                    else if (key == "traversal_trace") _NXPerfTraversal = enabled;
                    else if (key == "tile_walk_profile") _NXPerfTileWalkProfile = enabled;
                    else _NXPerfTextureAllocations = enabled;
                }
                else Console.WriteLine("[NX_PERF] invalid " + key + "; expected true or false");
            }
        }
    }

    internal static long _NXPerfTraceStart()
    {
        return _NXPerfTraversal ? Stopwatch.GetTimestamp() : 0L;
    }

    private static long _NXPerfTraceEnd(long start)
    {
        if (start == 0) return 0L;
        long end = Stopwatch.GetTimestamp();
        return end - start >= Stopwatch.Frequency / 200 ? end : 0L;
    }

    private static void _NXPerfTraceLog(long start, long end, string phase, int detail, int x, int y)
    {
        long elapsedMs = (end - _NXPerfTraversalStart) * 1000 / Stopwatch.Frequency;
        long durationUs = (end - start) * 1000000 / Stopwatch.Frequency;
        Console.WriteLine("[NX_TRAVERSE] " + phase + " elapsed_ms=" + elapsedMs.ToString(CultureInfo.InvariantCulture) +
            " duration_us=" + durationUs.ToString(CultureInfo.InvariantCulture) + " detail=" + detail.ToString(CultureInfo.InvariantCulture) +
            " camera_px=" + x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture));
    }

    internal static void _NXPerfCrashLog(string exception)
    {
        try
        {
            Console.WriteLine("[NX_CRASH] " + exception);
            Console.Out.Flush();
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static void _NXPerfReadRenderRate(int choice)
    {
        _NXPerfSelectedRenderFps = choice == 30 || choice == 60 || choice == ExtraPresentMode ? choice : 0;
    }

    internal static string _NXPerfRenderRateLabel()
    {
        if (_NXPerfRenderFps == ExtraPresentMode) return "Render Rate: 30 FPS + Extra Present";
        return _NXPerfRenderFps == 30 ? "Render Rate: 30 FPS (60 Hz sim)" : "Render Rate: 60 FPS";
    }

    private static bool _NXPerfCycleRenderRate()
    {
        _NXPerfRenderFps = _NXPerfRenderFps == 60 ? 30 :
            _NXPerfRenderFps == 30 ? ExtraPresentMode : 60;
        _NXPerfSelectedRenderFps = _NXPerfRenderFps;
        return _NXPerfCapped();
    }

    private static bool _NXPerfCapped() => _NXPerfRenderFps == 30 || _NXPerfRenderFps == ExtraPresentMode;
    private static bool _NXPerfWantsExtra() => _NXPerfRenderFps == ExtraPresentMode;
    private static bool _NXPerfExtraSlot() => _NXPerfWantsExtra() &&
        unchecked(_NXPerfUpdateSerial - _NXPerfLastDrawSerial) == 1;

    private static void _NXPerfResetDrawGate()
    {
        _NXPerfUpdateSerial = 0;
        _NXPerfLastDrawSerial = 0;
    }

    private static float _NXPerfWorldZoom(float original, bool menu, float forcedMinimum)
    {
        // 'original' is already the stock clamped GameZoomTarget. This hook only
        // changes its contribution to GameViewMatrix, never UIScale/UIScaleMatrix,
        // viewport dimensions, BackgroundViewMatrix, or persisted player settings.
        if (menu || _NXPerfMinimumWorldZoom <= 1f) return original;
        float minimum = _NXPerfMinimumWorldZoom / forcedMinimum;
        return original < minimum ? minimum : original;
    }

    private static int _NXPerfFrameSkip(int original)
    {
        // On=1 selects FNA's fixed-step update loop rather than Terraria's variable
        // time Off/Subtle accumulator. The user's saved/UI-visible setting is untouched.
        return _NXPerfCapped() ? 1 : original;
    }

    private static bool _NXPerfFixedStep(bool original)
    {
        return _NXPerfCapped() || original;
    }

    private static void _NXPerfOnUpdate()
    {
        if (_NXPerfCapped())
            _NXPerfUpdateSerial = unchecked(_NXPerfUpdateSerial + 1);
    }

    private static bool _NXPerfShouldDraw()
    {
        // Gate once AFTER FNA's entire catch-up update loop, not SuppressDraw on
        // alternate Update calls: a sticky SuppressDraw would starve rendering when
        // FNA executes two updates per Tick. Unsigned subtraction tolerates rollover.
        return !_NXPerfCapped() ||
            unchecked(_NXPerfUpdateSerial - _NXPerfLastDrawSerial) >= 2;
    }

    private static void _NXPerfDidBeginDraw()
    {
        if (_NXPerfCapped()) _NXPerfLastDrawSerial = _NXPerfUpdateSerial;
    }
}
