using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace NxPerformance
{
    public delegate ulong SampleTile(int x, int y);
    public delegate Texture2D TileTexture(int type);
    public delegate Color TileLight(int x, int y);
    public delegate void DrawCachedTile(Texture2D texture, Vector2 position, Rectangle source);

    public static class TileChunkCache
    {
        private const int ChunkTiles = 20;
        private const int ChunkPixels = ChunkTiles * 16;
        private const int LightTiles = ChunkTiles + 2;
        private const int MaximumChunks = 96;

        private sealed class Chunk : IDisposable
        {
            internal int X, Y, Generation;
            internal readonly ulong[] Source = new ulong[ChunkTiles * ChunkTiles];
            internal readonly ulong[] Snapshot = new ulong[ChunkTiles * ChunkTiles];
            internal readonly Color[] Lights = new Color[LightTiles * LightTiles];
            internal bool Changed, Populated, HasTiles;
            internal RenderTarget2D? Surface;
            internal RenderTarget2D? Lit;
            internal Texture2D? Light;

            internal void EnsureTargets(GraphicsDevice device)
            {
                if (Surface != null)
                    return;
                var surface = NewTarget(device);
                RenderTarget2D? lit = null;
                Texture2D light;
                try
                {
                    lit = NewTarget(device);
                    light = new Texture2D(device, LightTiles, LightTiles, false, SurfaceFormat.Color);
                }
                catch
                {
                    lit?.Dispose();
                    surface.Dispose();
                    throw;
                }
                Surface = surface;
                Lit = lit;
                Light = light;
            }

            public void Dispose()
            {
                Surface?.Dispose();
                Lit?.Dispose();
                Light?.Dispose();
            }
        }

        private static readonly Dictionary<long, Chunk> chunks = new Dictionary<long, Chunk>();
        private static readonly List<Chunk> visible = new List<Chunk>(MaximumChunks);
        private static readonly List<long> expired = new List<long>(MaximumChunks);
        private static readonly Stack<Chunk> spare = new Stack<Chunk>(MaximumChunks);
        private static readonly RenderTargetBinding[] binding = new RenderTargetBinding[1];
        private static readonly Action compare = CompareSnapshots;
        private static GraphicsDevice? graphics;
        private static SpriteBatch? batch;
        private static Effect? effect;
        private static EffectParameter? lightParameter;
        private static Texture2D? dirtTexture, stoneTexture;
        private static SampleTile? sampleTile;
        private static DrawCachedTile? drawTile;
        private static int world, generation;
        private static bool drawing;
        private static bool announced;

        public static void Configure(bool tileCache, bool parallelLighting)
        {
            PerformanceConfiguration.TileCache = tileCache;
            PerformanceConfiguration.LightingWorker = parallelLighting;
        }

        // The adapter calls this only before either native tile batch has begun
        // and while the current target is empty. Restoring a DiscardContents
        // target is therefore safe; no presentation/backbuffer policy is changed.
        public static void Prepare(GraphicsDevice device, int worldId, int worldWidth, int worldHeight,
            Vector2 camera, int margin, int width, int height, bool allowed,
            SampleTile sample, TileTexture texture, TileLight light, DrawCachedTile draw)
        {
            drawing = false;
            if (!PerformanceConfiguration.TileCache || !allowed)
                return;

            if (graphics != device || world != worldId)
            {
                Release();
                graphics = device;
                world = worldId;
            }
            EnsureResources(device);
            sampleTile = sample;
            drawTile = draw;
            Texture2D dirt = texture(0);
            Texture2D stone = texture(1);
            bool textureChanged = dirtTexture != dirt || stoneTexture != stone;
            dirtTexture = dirt;
            stoneTexture = stone;

            int left = Math.Max(0, (int)Math.Floor((camera.X - margin) / ChunkPixels));
            int top = Math.Max(0, (int)Math.Floor((camera.Y - margin) / ChunkPixels));
            int right = Math.Min((worldWidth - 1) / ChunkTiles,
                (int)Math.Floor((camera.X + width + margin) / ChunkPixels));
            int bottom = Math.Min((worldHeight - 1) / ChunkTiles,
                (int)Math.Floor((camera.Y + height + margin) / ChunkPixels));
            if (right < left || bottom < top || (long)(right - left + 1) * (bottom - top + 1) > MaximumChunks)
                return;

            // Some supported FNA builds require an exactly sized output array.
            if (device.GetRenderTargetsNoAllocEXT(null) != 1)
                return;
            device.GetRenderTargetsNoAllocEXT(binding);
            var previous = binding[0].RenderTarget as RenderTarget2D;
            binding[0] = default;
            if (previous == null)
                return;
            Viewport viewport = device.Viewport;
            Rectangle scissor = device.ScissorRectangle;
            visible.Clear();
            expired.Clear();
            generation++;
            // Recycle offscreen GPU allocations before allocating new chunks.
            foreach (KeyValuePair<long, Chunk> pair in chunks)
            {
                Chunk chunk = pair.Value;
                if (chunk.X < left || chunk.X > right || chunk.Y < top || chunk.Y > bottom)
                {
                    expired.Add(pair.Key);
                    spare.Push(chunk);
                }
            }
            for (int i = 0; i < expired.Count; i++)
                chunks.Remove(expired[i]);

            for (int cy = top; cy <= bottom; cy++)
            {
                for (int cx = left; cx <= right; cx++)
                {
                    long key = Key(cx, cy);
                    Chunk chunk;
                    if (!chunks.TryGetValue(key, out chunk!))
                    {
                        chunk = spare.Count == 0 ? new Chunk() : spare.Pop();
                        chunk.X = cx;
                        chunk.Y = cy;
                        chunk.Populated = false;
                        chunks.Add(key, chunk);
                    }
                    if (textureChanged)
                        chunk.Populated = false;
                    chunk.Generation = generation;
                    visible.Add(chunk);
                    chunk.HasTiles = false;
                    for (int y = 0; y < ChunkTiles; y++)
                        for (int x = 0; x < ChunkTiles; x++)
                        {
                            ulong value = sample(cx * ChunkTiles + x, cy * ChunkTiles + y);
                            chunk.Snapshot[y * ChunkTiles + x] = value;
                            chunk.HasTiles |= value != 0;
                        }
                }
            }

            // Only immutable primitive snapshots cross the thread boundary.
            // While comparison runs, all live lighting reads remain here on the
            // game thread, including any tModLoader lighting callbacks.
            SnapshotWorker.Begin(compare);
            try
            {
                for (int i = 0; i < visible.Count; i++)
                {
                    Chunk chunk = visible[i];
                    if (!chunk.HasTiles)
                        continue;
                    for (int y = 0; y < LightTiles; y++)
                        for (int x = 0; x < LightTiles; x++)
                        {
                            int tx = Math.Max(0, Math.Min(worldWidth - 1, chunk.X * ChunkTiles + x - 1));
                            int ty = Math.Max(0, Math.Min(worldHeight - 1, chunk.Y * ChunkTiles + y - 1));
                            chunk.Lights[y * LightTiles + x] = light(tx, ty);
                        }
                }
            }
            finally
            {
                // Always join, even when a game-thread callback throws. A failed
                // world draw can never leave a worker touching next frame's data.
                SnapshotWorker.Complete();
            }

            try
            {
                for (int i = 0; i < visible.Count; i++)
                {
                    Chunk chunk = visible[i];
                    if (!chunk.HasTiles)
                    {
                        chunk.Populated = false;
                        continue;
                    }
                    chunk.EnsureTargets(device);
                    if (chunk.Changed)
                        Populate(device, chunk, dirt, stone);
                    chunk.Light!.SetData(chunk.Lights);
                    device.SetRenderTarget(chunk.Lit);
                    device.Clear(Color.Transparent);
                    lightParameter!.SetValue(chunk.Light);
                    batch!.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp,
                        DepthStencilState.None, RasterizerState.CullNone, effect);
                    batch.Draw(chunk.Surface!, Vector2.Zero, Color.White);
                    batch.End();
                }
            }
            finally
            {
                device.SetRenderTarget(previous);
                // FNA may discard to its diagnostic discard color on rebind.
                // The caller's empty target was transparent, not that color.
                device.Clear(Color.Transparent);
                device.Viewport = viewport;
                device.ScissorRectangle = scissor;
            }
            drawing = true;
        }

        // Keep native per-tile ordering/layers. Blitting the complete chunk into
        // the scene would reorder overlapping special tiles and liquid-behind
        // draws. We instead feed lit cached slices to the original TileBatch.
        // This caches tile preparation, not the native batch's draw-call count.
        public static bool TryDraw(int x, int y, Vector2 camera, Vector2 offset)
        {
            if (!drawing || x < 0 || y < 0)
                return false;
            Chunk chunk;
            if (!chunks.TryGetValue(Key(x / ChunkTiles, y / ChunkTiles), out chunk!) || chunk.Generation != generation)
                return false;
            int lx = x % ChunkTiles;
            int ly = y % ChunkTiles;
            ulong source = chunk.Snapshot[ly * ChunkTiles + lx];
            if (source == 0 || source != sampleTile!(x, y))
                return false;
            Color center = chunk.Lights[(ly + 1) * LightTiles + lx + 1];
            // Native 1.4.5 enqueues its own black occlusion inside DrawSingleTile.
            // Retain that entire original path for unlit tiles, never let smooth
            // neighboring light reveal an otherwise black/occluded tile.
            if (center.R == 0 && center.G == 0 && center.B == 0)
                return false;
            drawTile!(chunk.Lit!, new Vector2(x * 16 - (int)camera.X, y * 16 - (int)camera.Y) + offset,
                new Rectangle(lx * 16, ly * 16, 16, 16));
            if (!announced)
            {
                announced = true;
                Console.WriteLine("NxPerformance: GPU-lit basic-tile chunk cache hit; native ordering and black fallback retained");
            }
            return true;
        }

        public static void End()
        {
            drawing = false;
        }

        public static void Release()
        {
            drawing = false;
            foreach (Chunk chunk in chunks.Values)
                chunk.Dispose();
            chunks.Clear();
            while (spare.Count != 0)
                spare.Pop().Dispose();
            visible.Clear();
            expired.Clear();
            effect?.Dispose();
            batch?.Dispose();
            effect = null;
            batch = null;
            graphics = null;
            dirtTexture = null;
            stoneTexture = null;
            sampleTile = null;
            drawTile = null;
        }

        private static void CompareSnapshots()
        {
            for (int i = 0; i < visible.Count; i++)
            {
                Chunk chunk = visible[i];
                bool changed = !chunk.Populated;
                for (int j = 0; j < chunk.Source.Length; j++)
                    if (chunk.Source[j] != chunk.Snapshot[j])
                    {
                        changed = true;
                        break;
                    }
                chunk.Changed = changed;
            }
        }

        private static void Populate(GraphicsDevice device, Chunk chunk, Texture2D dirt, Texture2D stone)
        {
            device.SetRenderTarget(chunk.Surface);
            device.Clear(Color.Transparent);
            batch!.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp,
                DepthStencilState.None, RasterizerState.CullNone);
            for (int y = 0; y < ChunkTiles; y++)
                for (int x = 0; x < ChunkTiles; x++)
                {
                    ulong value = chunk.Snapshot[y * ChunkTiles + x];
                    if (value == 0)
                        continue;
                    int type = (int)((value >> 1) & 1);
                    int fx = (int)((value >> 2) & 65535);
                    int fy = (int)((value >> 18) & 65535);
                    batch.Draw(type == 0 ? dirt : stone, new Vector2(x * 16, y * 16),
                        new Rectangle(fx, fy, 16, 16), Color.White);
                }
            batch.End();
            Array.Copy(chunk.Snapshot, chunk.Source, chunk.Source.Length);
            chunk.Populated = true;
        }

        private static void EnsureResources(GraphicsDevice device)
        {
            if (batch != null)
                return;
            Effect nextEffect;
            using (Stream stream = typeof(TileChunkCache).Assembly.GetManifestResourceStream("NxPerformance.TileLighting.fxb")
                ?? throw new InvalidDataException("NxPerformance.TileLighting.fxb is missing"))
            {
                byte[] bytecode = new byte[checked((int)stream.Length)];
                int offset = 0;
                while (offset != bytecode.Length)
                {
                    int count = stream.Read(bytecode, offset, bytecode.Length - offset);
                    if (count == 0)
                        throw new EndOfStreamException("Truncated tile-lighting effect");
                    offset += count;
                }
                nextEffect = new Effect(device, bytecode);
            }
            try
            {
                var nextLight = nextEffect.Parameters["LightTexture"]
                    ?? throw new InvalidDataException("Tile-lighting effect has no LightTexture parameter");
                var size = nextEffect.Parameters["LightSize"]
                    ?? throw new InvalidDataException("Tile-lighting effect has no LightSize parameter");
                size.SetValue(new Vector2(LightTiles));
                batch = new SpriteBatch(device);
                effect = nextEffect;
                lightParameter = nextLight;
            }
            catch
            {
                nextEffect.Dispose();
                throw;
            }
        }

        private static RenderTarget2D NewTarget(GraphicsDevice device) =>
            new RenderTarget2D(device, ChunkPixels, ChunkPixels, false, SurfaceFormat.Color,
                DepthFormat.None, 0, RenderTargetUsage.PreserveContents);

        private static long Key(int x, int y) => ((long)x << 32) | (uint)y;
    }
}
