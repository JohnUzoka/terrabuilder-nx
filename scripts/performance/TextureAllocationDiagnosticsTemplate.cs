using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

internal enum TextureAllocationSite
{
    XnbDecoded, XnbCompressed, LzxWindow, LzxTrees, LzxRawBlock,
    MipRead, MipDxtRead, MipXboxRead, DxtRgba, XboxSwap, RawImgRgba,
    Count,
}

internal enum LzxScratch
{
    Window, MainTable, LengthTable,
}

// Copied into FNA. No type initializer; counters stay unallocated when disabled.
internal static class TextureAllocationDiagnosticsTemplate
{
    public static int _NXPerfTextureEnabled;
    private static long[] _NXPerfTextureCounts;
    private static long[] _NXPerfTextureSnapshot;
    private static long _NXPerfTextureEpoch;
    private static long _NXPerfTextureWindow;
    // At most one array per slot across all decoder threads. Exchange transfers
    // ownership; an in-flight decoder never shares its writable scratch.
    private static object _NXPerfLzxWindow;
    private static object _NXPerfLzxMainTable;
    private static object _NXPerfLzxLengthTable;
    private static object _NXPerfXnbPool;

    // Two exact-length buffers per power-of-two size band, shared by all readers.
    // The sum of the band limits bounds idle payloads to less than 4 MiB.
    private const int XnbMinShift = 13;
    private const int XnbMaxShift = 20;

    private const int Stride = 6;
    private const int LargeRequestBytes = 8192; // Payload size bucket, not Mono's LOS cutoff.

    internal static object _NXPerfLzxTake(int length, int slot)
    {
        Array buffer;
        if (slot == (int)LzxScratch.Window)
        {
            if (length != 65536) return null;
            buffer = (Array)Interlocked.Exchange(ref _NXPerfLzxWindow, null);
        }
        else if (slot == (int)LzxScratch.MainTable)
            buffer = (Array)Interlocked.Exchange(ref _NXPerfLzxMainTable, null);
        else
            buffer = (Array)Interlocked.Exchange(ref _NXPerfLzxLengthTable, null);

        if (buffer == null || buffer.Length != length) return null;
        // The stock constructor fills the window with 0xdc. Huffman tables
        // must instead start zeroed, just as on the original newarr path.
        if (slot != (int)LzxScratch.Window) Array.Clear(buffer, 0, length);
        return buffer;
    }

    internal static void _NXPerfLzxReturn(Array buffer, int slot)
    {
        if (slot == (int)LzxScratch.Window)
        {
            if (buffer.Length == 65536)
                Interlocked.CompareExchange(ref _NXPerfLzxWindow, buffer, null);
        }
        else if (slot == (int)LzxScratch.MainTable)
            Interlocked.CompareExchange(ref _NXPerfLzxMainTable, buffer, null);
        else
            Interlocked.CompareExchange(ref _NXPerfLzxLengthTable, buffer, null);
    }

    private static int _NXPerfXnbSlot(int length)
    {
        int slot = 0;
        for (int limit = 1 << XnbMinShift; length > limit; limit <<= 1) slot += 2;
        return slot;
    }

    internal static byte[] _NXPerfXnbTake(int length, out object lease)
    {
        lease = null;
        bool eligible = length >= (1 << XnbMinShift) && length <= (1 << XnbMaxShift);
        if (eligible)
        {
            var pool = (byte[][])Interlocked.CompareExchange(ref _NXPerfXnbPool, null, null);
            if (pool == null)
            {
                pool = new byte[2 * (XnbMaxShift - XnbMinShift + 1)][];
                pool = (byte[][])(Interlocked.CompareExchange(ref _NXPerfXnbPool, pool, null) ?? pool);
            }
            int slot = _NXPerfXnbSlot(length);
            byte[] buffer = null;
            lock (pool)
            {
                byte[] newest = pool[slot];
                byte[] previous = pool[slot + 1];
                if (newest != null && newest.Length == length)
                {
                    buffer = newest;
                    pool[slot] = previous;
                    pool[slot + 1] = null;
                }
                else if (previous != null && previous.Length == length)
                {
                    buffer = previous;
                    pool[slot + 1] = null;
                }
            }
            if (buffer != null)
            {
                // LZX's Intel transform can read ahead from the output stream.
                // Restore newarr's zero contents without copying a payload.
                Array.Clear(buffer, 0, length);
                lease = buffer;
                return buffer;
            }
        }

        if (Interlocked.CompareExchange(ref _NXPerfTextureEnabled, 0, 0) != 0)
            _NXPerfTextureRequest(length, 1, (int)TextureAllocationSite.XnbDecoded);
        var fresh = new byte[length];
        if (eligible) lease = fresh;
        return fresh;
    }

    internal static void _NXPerfXnbReturn(object lease)
    {
        if (lease == null) return;
        var buffer = (byte[])lease;
        var pool = (byte[][])_NXPerfXnbPool; // Installed before any lease was issued.
        int slot = _NXPerfXnbSlot(buffer.Length);
        lock (pool)
        {
            pool[slot + 1] = pool[slot];
            pool[slot] = buffer;
        }
    }

    internal static void _NXPerfXnbRelease(ref object lease) =>
        _NXPerfXnbReturn(Interlocked.Exchange(ref lease, null));

    internal static void _NXPerfXnbDisownIfCustom(object typeReader, object owner, ref object lease)
    {
        // A custom reader can keep the ContentReader, stream, or exposed array
        // past disposal. Preserve that ability, but never pool its buffer again.
        if (lease != null && typeReader != null && typeReader.GetType().Assembly != owner.GetType().Assembly)
            Interlocked.Exchange(ref lease, null);
    }

    public static void _NXPerfTextureConfigure(bool enabled, long epoch)
    {
        if (!enabled || _NXPerfTextureEnabled != 0) return;
        _NXPerfTextureCounts = new long[(int)TextureAllocationSite.Count * Stride];
        _NXPerfTextureSnapshot = new long[_NXPerfTextureCounts.Length];
        _NXPerfTextureEpoch = epoch;
        _NXPerfTextureWindow = Stopwatch.GetTimestamp();
        // Asset reader workers acquire via the injected volatile ldsfld.
        Interlocked.Exchange(ref _NXPerfTextureEnabled, 1);
        _NXPerfTextureWrite("[NX_TEX_ALLOC] enabled; 5 s windows; positive payload requests only; excludes native allocations and object overhead");
    }

    public static void _NXPerfTextureRequest(int length, int elementSize, int site)
    {
        if (length <= 0) return;
        long bytes = (long)length * elementSize;
        int offset = site * Stride;
        long[] counts = _NXPerfTextureCounts;
        lock (counts)
        {
            counts[offset]++;
            counts[offset + 1] += bytes;
            if (bytes >= LargeRequestBytes)
            {
                counts[offset + 2]++;
                counts[offset + 3] += bytes;
            }
            if (bytes > counts[offset + 4])
            {
                counts[offset + 4] = bytes;
                counts[offset + 5] = Stopwatch.GetTimestamp();
            }
        }
    }

    // Called only on the main update thread, never from a texture/array request.
    public static void _NXPerfTextureFlush()
    {
        if (_NXPerfTextureEnabled == 0) return;
        long now = Stopwatch.GetTimestamp();
        if (now - _NXPerfTextureWindow < Stopwatch.Frequency * 5L) return;
        long[] counts = _NXPerfTextureCounts;
        long[] snapshot = _NXPerfTextureSnapshot;
        lock (counts)
        {
            now = Stopwatch.GetTimestamp();
            Array.Copy(counts, snapshot, counts.Length);
            Array.Clear(counts, 0, counts.Length);
        }
        long window = now - _NXPerfTextureWindow;
        _NXPerfTextureWindow = now;
        for (int site = 0; site < (int)TextureAllocationSite.Count; site++)
        {
            int offset = site * Stride;
            if (snapshot[offset] == 0) continue;
            _NXPerfTextureWrite("[NX_TEX_ALLOC] site=" + _NXPerfTextureSiteName(site) +
                " elapsed_ms=" + _NXPerfTextureNumber((now - _NXPerfTextureEpoch) * 1000 / Stopwatch.Frequency) +
                " window_ms=" + _NXPerfTextureNumber(window * 1000 / Stopwatch.Frequency) +
                " requests=" + _NXPerfTextureNumber(snapshot[offset]) +
                " requested_bytes=" + _NXPerfTextureNumber(snapshot[offset + 1]) +
                " ge_8k_requests=" + _NXPerfTextureNumber(snapshot[offset + 2]) +
                " ge_8k_bytes=" + _NXPerfTextureNumber(snapshot[offset + 3]) +
                " max_bytes=" + _NXPerfTextureNumber(snapshot[offset + 4]) +
                " max_at_ms=" + _NXPerfTextureNumber((snapshot[offset + 5] - _NXPerfTextureEpoch) * 1000 / Stopwatch.Frequency));
        }
    }

    private static string _NXPerfTextureNumber(long number) => number.ToString(CultureInfo.InvariantCulture);

    private static string _NXPerfTextureSiteName(int site)
    {
        switch (site)
        {
            case (int)TextureAllocationSite.XnbDecoded: return "xnb_decoded";
            case (int)TextureAllocationSite.XnbCompressed: return "xnb_compressed";
            case (int)TextureAllocationSite.LzxWindow: return "lzx_window";
            case (int)TextureAllocationSite.LzxTrees: return "lzx_large_tables";
            case (int)TextureAllocationSite.LzxRawBlock: return "lzx_raw_block";
            case (int)TextureAllocationSite.MipRead: return "mip_read";
            case (int)TextureAllocationSite.MipDxtRead: return "mip_dxt_read";
            case (int)TextureAllocationSite.MipXboxRead: return "mip_xbox_read";
            case (int)TextureAllocationSite.DxtRgba: return "dxt_rgba";
            case (int)TextureAllocationSite.XboxSwap: return "xbox_swap";
            case (int)TextureAllocationSite.RawImgRgba: return "rawimg_rgba";
            default: return "unknown";
        }
    }

    private static void _NXPerfTextureWrite(string message)
    {
        try { Console.WriteLine(message); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
