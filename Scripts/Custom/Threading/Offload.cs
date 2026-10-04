using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace Server.Custom.Threading
{
    /// <summary>
    /// Pure work off the game loop; results back on it.
    ///
    /// ServUO's world is single-threaded, and nothing about that is going to change
    /// piecemeal: a Mobile, an Item, a sector's item list, the movement rule's scratch
    /// lists -- all of it is touched from the main thread without locks. So the rule for
    /// work handed to this class is strict. The function runs on a worker and may read
    /// only data that nothing on the main thread is changing: a snapshot taken before
    /// the call, or a structure built once and never written again (the road network,
    /// the walk grid). The completion runs on the main thread, inside Core.Slice, and is
    /// where anything is done with the answer.
    ///
    /// That is the same shape as the LLM dispatcher, generalised: sense on the main
    /// thread, think anywhere, act on the main thread. It is the shape NPC decision-
    /// making in general would need to take to use more than one core -- or, some day, a
    /// GPU -- without making the world itself concurrent.
    /// </summary>
    public static class Offload
    {
        public static int Workers { get; private set; }

        private static BlockingCollection<Action> m_Work;
        private static readonly ConcurrentQueue<Action> m_Done = new ConcurrentQueue<Action>();
        private static Thread[] m_Threads;
        private static readonly object m_Lock = new object();

        private static long m_Submitted, m_Completed, m_Faulted;
        private static long m_ComputeTicks, m_MaxComputeTicks, m_MaxWaitTicks, m_MaxApplyTicks;

        public static void Configure()
        {
            Workers = Math.Max(1, Config.Get("Offload.Workers", 2));

            Core.Slice += Drain;
        }

        /// <summary>
        /// Run <paramref name="work"/> on a worker; call <paramref name="done"/> on the
        /// main thread with its result, or with the exception it threw.
        /// </summary>
        public static void Run<T>(Func<T> work, Action<T, Exception> done)
        {
            Start();

            Interlocked.Increment(ref m_Submitted);

            var queued = Stopwatch.GetTimestamp();

            m_Work.Add(() =>
            {
                var began = Stopwatch.GetTimestamp();
                var result = default(T);
                Exception error = null;

                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    error = ex;
                    Interlocked.Increment(ref m_Faulted);
                }

                var ended = Stopwatch.GetTimestamp();

                Interlocked.Add(ref m_ComputeTicks, ended - began);
                Max(ref m_MaxComputeTicks, ended - began);
                Max(ref m_MaxWaitTicks, began - queued);

                m_Done.Enqueue(() => done(result, error));

                // The main loop sleeps until something signals it. Without this a result
                // can sit in the queue until the next timer happens to fire.
                Core.Set();
            });
        }

        private static void Start()
        {
            if (m_Threads != null)
            {
                return;
            }

            lock (m_Lock)
            {
                if (m_Threads != null)
                {
                    return;
                }

                m_Work = new BlockingCollection<Action>();

                var threads = new Thread[Workers];

                for (var i = 0; i < threads.Length; i++)
                {
                    // Background: a worker in the middle of a search must not keep the
                    // process alive after the server has said it is shutting down.
                    threads[i] = new Thread(Loop)
                    {
                        IsBackground = true,
                        Name = "Offload " + i,
                        Priority = ThreadPriority.BelowNormal
                    };

                    threads[i].Start();
                }

                m_Threads = threads;
            }
        }

        private static void Loop()
        {
            foreach (var item in m_Work.GetConsumingEnumerable())
            {
                item();
            }
        }

        private static void Drain()
        {
            Action apply;

            while (m_Done.TryDequeue(out apply))
            {
                var began = Stopwatch.GetTimestamp();

                try
                {
                    apply();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Offload: completion threw: {0}", ex);
                }

                Max(ref m_MaxApplyTicks, Stopwatch.GetTimestamp() - began);
                Interlocked.Increment(ref m_Completed);
            }
        }

        private static void Max(ref long target, long value)
        {
            long seen;

            while (value > (seen = Interlocked.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, value, seen) == seen)
                {
                    return;
                }
            }
        }

        private static double Ms(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        public static string Describe()
        {
            var completed = Interlocked.Read(ref m_Completed);

            return String.Format(
                "offload: {0} workers; {1} submitted, {2} completed, {3} faulted, {4} queued; " +
                "worker time avg {5:F1}ms max {6:F1}ms; longest wait for a worker {7:F1}ms; longest completion on the main thread {8:F2}ms",
                Workers, Interlocked.Read(ref m_Submitted), completed, Interlocked.Read(ref m_Faulted),
                m_Work == null ? 0 : m_Work.Count,
                completed == 0 ? 0 : Ms(Interlocked.Read(ref m_ComputeTicks)) / completed,
                Ms(Interlocked.Read(ref m_MaxComputeTicks)), Ms(Interlocked.Read(ref m_MaxWaitTicks)),
                Ms(Interlocked.Read(ref m_MaxApplyTicks)));
        }
    }
}
