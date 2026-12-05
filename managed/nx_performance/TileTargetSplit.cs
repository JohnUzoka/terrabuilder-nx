using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace NxPerformance
{
    // State for TileTargetSplitPatch.cs (NxFix): Main.RenderTiles' scheduled tileTarget refresh is
    // drawn over two draws. The first draws the top half of the tile rows into a second target, the
    // next the bottom half at the same camera; then the targets swap and sceneTilePos moves to that
    // camera. On a Switch Lite at stock clocks one refresh took 18 ms (median) and pushed 39% of its
    // frames past the 50 ms vblank (2026-12-01 traversal profile).
    public static class TileTargetSplit
    {
        // 0: every row (not splitting), 1: top half, 2: bottom half. Read by TileDrawing.Draw.
        public static int Slice;
        // True between the two halves.
        public static bool Pending;
        // The camera (Main.screenPosition) both halves are drawn from.
        public static Vector2 Camera;
        private static RenderTarget2D? _back;
        private static bool _logged;

        public static bool SecondHalf => Slice == 2;

        // TileDrawing.Draw visits rows [firstY, lastY + 4): the halves meet at `mid` without overlap.
        public static void ClampRows(ref int firstY, ref int lastY)
        {
            if (Slice == 0) return;
            int mid = firstY + (lastY + 4 - firstY) / 2;
            if (Slice == 1) lastY = mid - 4;
            else firstY = mid;
        }

        // RenderTiles' target: the second target while splitting.
        public static RenderTarget2D Target(RenderTarget2D front) => Slice == 0 ? front : _back!;

        // RenderTiles' clear: the bottom half draws over the top half.
        public static void Clear(GraphicsDevice device, Color color)
        {
            if (Slice != 2) device.Clear(color);
        }

        // Before the top half: a second target shaped like `front` that keeps its contents between
        // binds (the game creates tileTarget with DiscardContents).
        public static bool Begin(RenderTarget2D? front, Vector2 camera)
        {
            if (front == null || front.IsDisposed) return false;
            if (!Matches(front))
            {
                _back?.Dispose();
                _back = new RenderTarget2D(front.GraphicsDevice, front.Width, front.Height, false, front.Format,
                    front.DepthStencilFormat, 0, RenderTargetUsage.PreserveContents);
                if (!_logged)
                {
                    _logged = true;
                    Console.WriteLine("NX_TILESPLIT tileTarget refreshes split over two draws; second target " +
                        front.Width + "x" + front.Height);
                }
            }
            Camera = camera;
            return true;
        }

        // The bottom half can only finish into a target still shaped like the front one.
        public static bool CanFinish(RenderTarget2D? front) => front != null && !front.IsDisposed && Matches(front);

        // After the bottom half: the finished target becomes the front one.
        public static RenderTarget2D Swap(RenderTarget2D front)
        {
            RenderTarget2D done = _back!;
            _back = front;
            return done;
        }

        private static bool Matches(RenderTarget2D front) => _back != null && !_back.IsDisposed &&
            _back.RenderTargetUsage == RenderTargetUsage.PreserveContents && _back.Width == front.Width &&
            _back.Height == front.Height && _back.Format == front.Format && _back.DepthStencilFormat == front.DepthStencilFormat;
    }
}
