#nullable disable
using System;
using System.Diagnostics;
using System.Globalization;

internal enum TileWalkProbe
{
    Tile, Clock, CenterLight, FrameCenterLight, SliceLight, LightOverride, FinalLight,
    DrawData, DrawDataHooks, Texture, PreDraw, DrawEffects, PostDraw, Liquid, SpriteEnqueue, TileEnqueue,
    Count,
}

// Copied into FNA so the actual SpriteBatch enqueue can participate without a
// reverse reference from FNA to tModLoader or a callback on every sprite.
internal static class TileWalkProfileTemplate
{
    private const int HeaderSize = 6;
    private const int LayerSize = HeaderSize + 2 * (int)TileWalkProbe.Count;

    private static bool _NXPerfTileEnabled;
    private static long _NXPerfTileEpoch;
    [ThreadStatic] private static int _NXPerfTileDepth;
    [ThreadStatic] private static int _NXPerfTileLayer;
    [ThreadStatic] private static int _NXPerfTileIndex;
    [ThreadStatic] private static int _NXPerfTilePhase;
    [ThreadStatic] private static long _NXPerfTilePassStart;
    [ThreadStatic] private static long _NXPerfTileSampleStart;
    [ThreadStatic] private static long[] _NXPerfTileStats;

    public static void _NXPerfTileConfigure(bool enabled, long epoch)
    {
        _NXPerfTileEpoch = epoch;
        _NXPerfTileEnabled = enabled;
        if (enabled)
            Console.WriteLine("[NX_TILE] enabled; 1-in-128 eligible tiles with rotating phase; times inclusive");
    }

    public static int _NXPerfTilePassEnter(bool solid)
    {
        if (!_NXPerfTileEnabled) return 0;
        if (++_NXPerfTileDepth != 1) return 2;
        if (_NXPerfTileStats == null)
            _NXPerfTileStats = new long[2 * LayerSize];
        int layer = solid ? 0 : LayerSize;
        _NXPerfTileLayer = layer;
        // A separate serial for each layer, retained across report boundaries.
        _NXPerfTilePhase = (int)(_NXPerfTileStats[layer]++ & 127);
        _NXPerfTileIndex = 0;
        _NXPerfTilePassStart = Stopwatch.GetTimestamp();
        if (_NXPerfTileStats[layer + 1] == 0) _NXPerfTileStats[layer + 1] = _NXPerfTilePassStart;
        return 1;
    }

    public static bool _NXPerfTileSelect()
    {
        if (((_NXPerfTileIndex++ + _NXPerfTilePhase) & 127) != 0) return false;
        _NXPerfTileSampleStart = Stopwatch.GetTimestamp();
        long clock = Stopwatch.GetTimestamp();
        _NXPerfTileRecord((int)TileWalkProbe.Clock, Stopwatch.GetTimestamp() - clock);
        return true;
    }

    public static void _NXPerfTileFinish()
    {
        long end = Stopwatch.GetTimestamp();
        _NXPerfTileRecord((int)TileWalkProbe.Tile, end - _NXPerfTileSampleStart);
        _NXPerfTileSampleStart = 0;
    }

    public static long _NXPerfTileOpStart()
    {
        return _NXPerfTileEnabled && _NXPerfTileDepth == 1 && _NXPerfTileSampleStart != 0
            ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void _NXPerfTileOpEnd(long start, int probe)
    {
        if (start != 0) _NXPerfTileRecord(probe, Stopwatch.GetTimestamp() - start);
    }

    private static void _NXPerfTileRecord(int probe, long ticks)
    {
        int index = _NXPerfTileLayer + HeaderSize + 2 * probe;
        _NXPerfTileStats[index]++;
        _NXPerfTileStats[index + 1] += ticks;
    }

    public static void _NXPerfTilePassExit(bool completed)
    {
        if (--_NXPerfTileDepth != 0) return;
        long end = Stopwatch.GetTimestamp();
        _NXPerfTileSampleStart = 0;
        int layer = _NXPerfTileLayer;
        _NXPerfTileStats[layer + 2]++;
        if (!completed) _NXPerfTileStats[layer + 3]++;
        _NXPerfTileStats[layer + 4] += end - _NXPerfTilePassStart;
        _NXPerfTileStats[layer + 5] += _NXPerfTileIndex;
        if (end - _NXPerfTileStats[layer + 1] < 5 * Stopwatch.Frequency) return;

        string line = "[NX_TILE] layer=" + (layer == 0 ? "solid" : "nonsolid") +
            " elapsed_ms=" + _NXPerfTileNumber((end - _NXPerfTileEpoch) * 1000 / Stopwatch.Frequency) +
            " window_ms=" + _NXPerfTileNumber((end - _NXPerfTileStats[layer + 1]) * 1000 / Stopwatch.Frequency) +
            " passes=" + _NXPerfTileNumber(_NXPerfTileStats[layer + 2]) +
            " aborted=" + _NXPerfTileNumber(_NXPerfTileStats[layer + 3]) +
            " pass_us=" + _NXPerfTileNumber(_NXPerfTileMicroseconds(_NXPerfTileStats[layer + 4])) +
            " eligible=" + _NXPerfTileNumber(_NXPerfTileStats[layer + 5]);
        for (int probe = 0; probe < (int)TileWalkProbe.Count; ++probe)
        {
            int index = layer + HeaderSize + 2 * probe;
            line += " " + _NXPerfTileProbeName(probe) + "=" + _NXPerfTileNumber(_NXPerfTileStats[index]) +
                "/" + _NXPerfTileNumber(_NXPerfTileMicroseconds(_NXPerfTileStats[index + 1]));
        }
        // Clear the report window before logging; retain the sampling serial.
        Array.Clear(_NXPerfTileStats, layer + 1, LayerSize - 1);
        try { Console.WriteLine(line); }
        catch (System.IO.IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static long _NXPerfTileMicroseconds(long ticks) => ticks * 1000000 / Stopwatch.Frequency;
    private static string _NXPerfTileNumber(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string _NXPerfTileProbeName(int probe) => probe switch
    {
        (int)TileWalkProbe.Tile => "tile",
        (int)TileWalkProbe.Clock => "clock",
        (int)TileWalkProbe.CenterLight => "center_light",
        (int)TileWalkProbe.FrameCenterLight => "frame_center_light",
        (int)TileWalkProbe.SliceLight => "slice_light",
        (int)TileWalkProbe.LightOverride => "light_override",
        (int)TileWalkProbe.FinalLight => "final_light",
        (int)TileWalkProbe.DrawData => "draw_data",
        (int)TileWalkProbe.DrawDataHooks => "draw_data_hooks",
        (int)TileWalkProbe.Texture => "texture",
        (int)TileWalkProbe.PreDraw => "pre_draw",
        (int)TileWalkProbe.DrawEffects => "draw_effects",
        (int)TileWalkProbe.PostDraw => "post_draw",
        (int)TileWalkProbe.Liquid => "liquid",
        (int)TileWalkProbe.SpriteEnqueue => "sprite_enqueue",
        (int)TileWalkProbe.TileEnqueue => "tile_enqueue",
        _ => throw new ArgumentOutOfRangeException(nameof(probe)),
    };
}
