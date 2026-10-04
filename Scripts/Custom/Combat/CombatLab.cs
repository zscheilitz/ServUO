using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Server.Misc;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Headless combat testing. Spawns scripted players against real spawns in
    /// isolated arenas, runs many trials at once, and writes per-trial telemetry.
    ///
    /// Nothing here touches a core script -- see Custom/README.md. The whole
    /// system is driven from one timer so that trial ordering is deterministic
    /// and teardown can never race a tick.
    /// </summary>
    public static class CombatLab
    {
        public const int Version = 1;

        // -- config ----------------------------------------------------------

        /// <summary>Run a batch at startup and shut down after. Set by Config/CombatLab.cfg.</summary>
        public static bool AutoRun { get; set; }

        /// <summary>Batch file to run when AutoRun is set, relative to the server root.</summary>
        public static string AutoRunBatch { get; set; }

        /// <summary>Drive rate for every live trial.</summary>
        public static TimeSpan TickInterval { get; set; }

        /// <summary>Trials in flight at once. Each occupies its own arena.</summary>
        public static int Concurrency { get; set; }

        /// <summary>A trial that has not resolved by now is recorded as a timeout.</summary>
        public static TimeSpan TrialTimeout { get; set; }

        /// <summary>Name of the map the arena grid is cut from.</summary>
        public static string ArenaMapName { get; set; }

        private static Map m_ArenaMap;

        /// <summary>
        /// Map the arena grid is cut from.
        ///
        /// Resolved on first use, never in <see cref="Configure"/>: maps are created
        /// by MapDefinitions.Configure, and the order Configure runs in across
        /// scripts is not defined. Reading Map.Trammel too early returns null.
        /// </summary>
        public static Map ArenaMap
        {
            get
            {
                if (m_ArenaMap == null)
                {
                    m_ArenaMap = Map.Parse(ArenaMapName) ?? Map.Trammel;
                }

                return m_ArenaMap;
            }
            set { m_ArenaMap = value; }
        }

        /// <summary>Top-left of the region searched for arena sites.</summary>
        public static Point2D ArenaSearchOrigin { get; set; }

        public static int ArenaSearchWidth { get; set; }
        public static int ArenaSearchHeight { get; set; }

        /// <summary>Half-width of the guaranteed-flat floor of one arena.</summary>
        public static int ArenaRadius { get; set; }

        /// <summary>Where results land.</summary>
        public static string OutputDirectory { get; set; }

        public static void Configure()
        {
            AutoRun = Config.Get("CombatLab.AutoRun", false);
            AutoRunBatch = Config.Get("CombatLab.AutoRunBatch", "Config/CombatLabBatch.txt");
            TickInterval = TimeSpan.FromMilliseconds(Config.Get("CombatLab.TickIntervalMs", 100));
            Concurrency = Config.Get("CombatLab.Concurrency", 12);
            TrialTimeout = TimeSpan.FromSeconds(Config.Get("CombatLab.TrialTimeoutSeconds", 180.0));
            ArenaRadius = Config.Get("CombatLab.ArenaRadius", 14);
            ArenaSearchWidth = Config.Get("CombatLab.ArenaSearchWidth", 700);
            ArenaSearchHeight = Config.Get("CombatLab.ArenaSearchHeight", 700);
            OutputDirectory = Config.Get("CombatLab.OutputDirectory", "Logs/CombatLab");
            LabControl.Configure();

            ArenaMapName = Config.Get("CombatLab.ArenaMap", "Trammel");
            ArenaSearchOrigin = new Point2D(
                Config.Get("CombatLab.ArenaSearchX", 5100),
                Config.Get("CombatLab.ArenaSearchY", 800));

            // Env override, so a scripted run never has to edit the config file.
            // Leaving AutoRun=true behind in Config/CombatLab.cfg by accident would
            // turn the next ordinary start of the shard into a batch that shuts
            // itself down, which is a confusing thing to debug.
            var envBatch = Environment.GetEnvironmentVariable("COMBATLAB_BATCH");

            if (!String.IsNullOrEmpty(envBatch))
            {
                AutoRun = true;
                AutoRunBatch = envBatch;
            }

            EventSink.ServerStarted += OnServerStarted;
        }

        // -- state -----------------------------------------------------------

        private static Timer m_Driver;

        private static readonly List<LabTrial> m_Active = new List<LabTrial>();
        private static readonly Queue<LabTrialSpec> m_Pending = new Queue<LabTrialSpec>();
        private static readonly List<LabResult> m_Results = new List<LabResult>();

        /// <summary>Trials still running.</summary>
        public static List<LabTrial> Active { get { return m_Active; } }

        public static int PendingCount { get { return m_Pending.Count; } }
        public static int ResultCount { get { return m_Results.Count; } }

        public static List<LabResult> Results { get { return m_Results; } }

        /// <summary>Name of the batch currently draining, for the report header.</summary>
        public static string BatchName { get; private set; }

        public static bool IsRunning { get { return m_Active.Count > 0 || m_Pending.Count > 0; } }

        /// <summary>Invoked once a batch fully drains. Used by the autorun path.</summary>
        public static Action<List<LabResult>> BatchComplete;

        // -- batch control ---------------------------------------------------

        public static void Enqueue(LabTrialSpec spec)
        {
            m_Pending.Enqueue(spec);
            EnsureDriver();
        }

        public static void EnqueueAll(IEnumerable<LabTrialSpec> specs)
        {
            foreach (var s in specs)
            {
                m_Pending.Enqueue(s);
            }

            EnsureDriver();
        }

        public static void BeginBatch(string name)
        {
            BatchName = name;
            m_Results.Clear();

            // Count from here, not from process start. Boot generates a world -- Honesty
            // items, runic reforging, SOS locations -- and every draw it makes is unscoped
            // and irrelevant: it happens once, before any trial exists. Left in, it buried
            // the figure that matters under about 80,000 draws of noise.
            RandomImpl.ResetLeaks();
        }

        /// <summary>Hard stop: abandons pending work and tears down every live trial.</summary>
        public static void Abort()
        {
            m_Pending.Clear();

            foreach (var t in m_Active.ToList())
            {
                t.Abort();
                t.Teardown();
            }

            m_Active.Clear();
            ArenaPool.ReleaseAll();
            StopDriver();
        }

        private static bool m_SavesWereEnabled;
        private static bool m_SavesSuspended;

        /// <summary>
        /// Stops the world autosaving while trials are live.
        ///
        /// Two reasons, and the second one cost a world save to learn. A save taken
        /// mid-batch serialises bots and test spawns, which then have to be swept on
        /// load. Worse: a batch is the one time this shard is routinely killed from
        /// outside -- to rebuild, to switch a config arm -- and killing it inside
        /// the save window truncates Mobiles.idx to zero bytes and the world will
        /// not load at all. Suspending the timer removes the window.
        /// </summary>
        private static void SuspendSaves()
        {
            if (!m_SavesSuspended)
            {
                m_SavesWereEnabled = AutoSave.SavesEnabled;
                AutoSave.SavesEnabled = false;
                m_SavesSuspended = true;
            }
        }

        private static void ResumeSaves()
        {
            if (m_SavesSuspended)
            {
                AutoSave.SavesEnabled = m_SavesWereEnabled && !AutoRun;
                m_SavesSuspended = false;
            }
        }

        private static void EnsureDriver()
        {
            SuspendSaves();

            if (m_Driver == null)
            {
                m_Driver = Timer.DelayCall(TickInterval, TickInterval, Tick);
            }
        }

        private static void StopDriver()
        {
            if (m_Driver != null)
            {
                m_Driver.Stop();
                m_Driver = null;
            }

            ResumeSaves();
        }

        // -- drive -----------------------------------------------------------

        private static void Tick()
        {
            // Decided up front so every tactic in this pass agrees. Pairs with the
            // Flush barrier at the bottom: one pass, one decision, one exchange.
            RlBridge.BeginPass();

            for (int i = m_Active.Count - 1; i >= 0; --i)
            {
                var trial = m_Active[i];

                try
                {
                    trial.Tick();
                }
                catch (Exception ex)
                {
                    Utility.PushColor(ConsoleColor.Red);
                    Console.WriteLine("CombatLab: trial {0} threw, aborting it.\n{1}", trial.Spec.Label, ex);
                    Utility.PopColor();
                    trial.Fault(ex);
                }

                if (trial.Finished)
                {
                    m_Active.RemoveAt(i);
                    m_Results.Add(trial.Result);

                    // Before Teardown, while the bots still exist: an episode that
                    // ends by timeout has to report a terminal transition, or the
                    // trainer bootstraps off a finished fight as if it continued.
                    RlBridge.Finish(trial);

                    trial.Teardown();
                }
            }

            // Every trial has now had its turn, so every RL agent that wanted to
            // act this pass has submitted. This is the only point in the drive
            // that knows that, which is why the batching barrier lives here and
            // not inside the tactic: one exchange carries all sixty arenas, and
            // the bridge costs O(1) per step instead of O(agents).
            //
            // No-op unless CombatLab.RlEnabled and agents are actually pending.
            RlBridge.Flush();

            while (m_Active.Count < Concurrency && m_Pending.Count > 0)
            {
                var spec = m_Pending.Peek();
                var arena = ArenaPool.Acquire();

                if (arena == null)
                {
                    if (m_Active.Count > 0)
                    {
                        break; // Out of floor space; wait for a live trial to free one.
                    }

                    // Nothing running and nothing to run it on: the arena scan
                    // found no usable ground. Spinning here would hang the batch
                    // forever with no output, so fail every trial and say why.
                    Utility.PushColor(ConsoleColor.Red);
                    Console.WriteLine(
                        "CombatLab: no usable arena sites in {0} at {1},{2} +{3}x{4}. " +
                        "Failing {5} queued trial(s). Check CombatLab.Arena* in Config/CombatLab.cfg.",
                        ArenaMap, ArenaSearchOrigin.X, ArenaSearchOrigin.Y,
                        ArenaSearchWidth, ArenaSearchHeight, m_Pending.Count);
                    Utility.PopColor();

                    while (m_Pending.Count > 0)
                    {
                        var dead = m_Pending.Dequeue();
                        var failed = new LabTrial(dead, null);
                        failed.Fault(new InvalidOperationException("no arena site available"));
                        m_Results.Add(failed.Result);
                    }

                    break;
                }

                m_Pending.Dequeue();

                var trial = new LabTrial(spec, arena);

                try
                {
                    trial.Setup();
                    m_Active.Add(trial);
                }
                catch (Exception ex)
                {
                    Utility.PushColor(ConsoleColor.Red);
                    Console.WriteLine("CombatLab: setup failed for {0}.\n{1}", spec.Label, ex);
                    Utility.PopColor();
                    trial.Fault(ex);
                    m_Results.Add(trial.Result);
                    trial.Teardown();
                }
            }

            if (m_Active.Count == 0 && m_Pending.Count == 0)
            {
                StopDriver();

                var done = BatchComplete;

                if (done != null)
                {
                    BatchComplete = null;
                    done(m_Results);
                }
            }
        }

        // -- autorun ---------------------------------------------------------

        private static void OnServerStarted()
        {
            // Anything thrown out of a ServerStarted handler reaches the core crash
            // handler, which writes a report and relaunches the process. With the
            // batch coming from an inherited environment variable, the relaunch
            // would run it again and crash again -- an unattended restart loop. So
            // the autorun path always exits on its own terms.
            try
            {
                StartUp();
            }
            catch (Exception ex)
            {
                Utility.PushColor(ConsoleColor.Red);
                Console.WriteLine("CombatLab: startup failed.\n{0}", ex);
                Utility.PopColor();

                if (AutoRun)
                {
                    Core.Kill(false);
                }
            }
        }

        private static void StartUp()
        {
            Console.WriteLine("CombatLab: ready (autorun={0}).", AutoRun);

            Sweep("startup");
            LabControl.Start();

            if (!AutoRun)
            {
                return;
            }

            if (!LabBot.MovementClockAvailable)
            {
                Utility.PushColor(ConsoleColor.Red);
                Console.WriteLine(
                    "CombatLab: PlayerMobile.m_NextMovementTime is unreachable, so player movement " +
                    "throttling cannot be reproduced. Refusing to run -- see Combat/README.md.");
                Utility.PopColor();
                Core.Kill(false);
                return;
            }

            Console.WriteLine("CombatLab: autorun from {0}", AutoRunBatch);

            ArenaPool.EnsureScanned();

            AutoSave.SavesEnabled = false;

            List<LabTrialSpec> specs;

            try
            {
                specs = LabBatchFile.Load(AutoRunBatch);
            }
            catch (Exception ex)
            {
                Console.WriteLine("CombatLab: cannot read batch file.\n{0}", ex);
                Core.Kill(false);
                return;
            }

            if (specs.Count == 0)
            {
                Console.WriteLine("CombatLab: batch file has no trials.");
                Core.Kill(false);
                return;
            }

            BeginBatch(Path.GetFileNameWithoutExtension(AutoRunBatch));

            BatchComplete = results =>
            {
                var path = LabReport.Write(results, BatchName);
                Console.WriteLine("CombatLab: {0} trial(s) done -> {1}", results.Count, path);

                if (RandomImpl.Auditing)
                {
                    // Draws that reached the global generator instead of a character's own
                    // stream. Every one of them is a place two concurrent fights can still
                    // reach each other, so this number is the remaining work, not a warning.
                    Console.WriteLine(
                        "CombatLab: RNG audit -- {0:N0} global draw(s) escaped per-actor scopes.",
                        RandomImpl.Leaks);

                    foreach (var site in RandomImpl.LeakSites().Take(12))
                    {
                        Console.WriteLine("CombatLab:   {0,-44} {1,10:N0}", site.Key, site.Value);
                    }

                    RandomImpl.ResetLeaks();
                }

                Core.Kill(false);
            };

            EnqueueAll(specs);
        }

        /// <summary>
        /// Deletes anything the lab left behind. A crash mid-batch strands bots and
        /// spawns in the arena grid; without this they accumulate across restarts.
        /// </summary>
        public static int Sweep(string why)
        {
            var doomed = new List<Mobile>();

            foreach (var m in World.Mobiles.Values)
            {
                if (m is LabBot || LabTrial.IsLabSpawn(m))
                {
                    doomed.Add(m);
                }
            }

            foreach (var m in doomed)
            {
                m.Delete();
            }

            if (doomed.Count > 0)
            {
                Console.WriteLine("CombatLab: swept {0} stray mobile(s) ({1}).", doomed.Count, why);
            }

            return doomed.Count;
        }
    }
}
