using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace NxPerformance
{
    // One persistent worker; no Task, closure, wait-handle, or thread allocation
    // per frame. The publisher cannot overwrite a job before joining it.
    internal static class SnapshotWorker
    {
        private static readonly AutoResetEvent ready = new AutoResetEvent(false);
        private static readonly AutoResetEvent finished = new AutoResetEvent(false);
        private static readonly object gate = new object();
        private static Thread? thread;
        private static Action? work;
        private static ExceptionDispatchInfo? failure;
        private static bool pending;

        internal static void Begin(Action action)
        {
            lock (gate)
            {
                if (pending)
                    throw new InvalidOperationException("A performance snapshot job has not been joined");
                if (thread == null)
                {
                    thread = new Thread(Loop) { IsBackground = true, Name = "Nx lighting snapshots" };
                    thread.Start();
                }
                work = action;
                failure = null;
                pending = true;
                ready.Set();
            }
        }

        internal static void Complete()
        {
            finished.WaitOne();
            ExceptionDispatchInfo? error;
            lock (gate)
            {
                error = failure;
                failure = null;
                pending = false;
            }
            error?.Throw();
        }

        internal static void Run(Action action)
        {
            Begin(action);
            Complete();
        }

        private static void Loop()
        {
            while (true)
            {
                ready.WaitOne();
                Action? action;
                lock (gate)
                    action = work;
                try
                {
                    action!();
                }
                catch (Exception exception)
                {
                    lock (gate)
                        failure = ExceptionDispatchInfo.Capture(exception);
                }
                finally
                {
                    lock (gate)
                        work = null;
                    finished.Set();
                }
            }
        }
    }

    internal static class PerformanceConfiguration
    {
        internal static bool TileCache;
        internal static bool LightingWorker;
    }

    public static class LightingWorker
    {
        private static bool announced;
        public static bool Enabled => PerformanceConfiguration.LightingWorker;

        // The adapter provides a cached delegate to cloned, audited LightMap
        // math, not ProcessScan, Main.tile access, or a mod hook. The original
        // game thread joins before Present, so teleport/biome/light publication
        // has exactly the original phase boundary and no stale-frame result.
        public static void Run(Action blur)
        {
            SnapshotWorker.Run(blur);
            if (!announced)
            {
                announced = true;
                Console.WriteLine("NxPerformance: audited LightMap blur ran on worker and joined before Present");
            }
        }
    }
}
