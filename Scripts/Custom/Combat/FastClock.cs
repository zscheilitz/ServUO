using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Server.Commands;
using Server.Misc;
using Server.Network;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Runs the shard faster than real time by driving the clock instead of reading it.
    ///
    /// Every combat deadline in the server is "Core.TickCount + n milliseconds" -- swing
    /// recovery (Mobile.m_NextCombatTime), the action and skill gates (NextActionTime,
    /// NextSkillTime), spell casting, movement, bandages, potions. None of them consult
    /// the wall clock. So compressing Core.TickCount compresses all of them together, in
    /// the correct proportion, with no change to any combat script.
    ///
    /// What that buys is throughput for headless work. A 30-second fight costs 30 seconds
    /// of wall clock only because the server waits out the swing timers, and almost none
    /// of that waiting is CPU. Take the waiting away and the fight costs whatever the
    /// pathing and damage arithmetic actually cost, which is far less.
    ///
    /// The mechanism is three moves:
    ///
    ///   1. Park the timer thread. It free-runs on a 1ms poll and would otherwise race us
    ///      over m_NextPriorities and t.m_Next -- nondeterministically, which is the one
    ///      thing a training harness cannot tolerate.
    ///   2. Detach Core.TickCount from the Stopwatch (Core.BeginVirtualClock).
    ///   3. From the main loop, step: advance the clock, promote due timers, drain the
    ///      delta queues, execute. That is one main-loop pass with the sleeping removed.
    ///
    /// CombatLab needs no changes to benefit. Its drive timer is an ordinary Timer on a
    /// 100ms interval, so it fires every 100ms of *virtual* time and every trial it runs
    /// compresses along with everything else.
    ///
    /// SCOPE: PvP combat. Anything still reading DateTime.UtcNow keeps real time and so
    /// diverges under compression -- see README.md for the short list that matters. Bard
    /// effects (BaseAI's BardEndTime) are the notable combat-path case and are out of
    /// scope deliberately: a bard tactic under compression would misbehave.
    ///
    /// The world clock is no longer on that list: since 2026-09-25 Clock.GetTime (the
    /// hour of the day, the light, the moons, every routine's schedule) is derived from
    /// Core.TickCount too, so a compressed shard has compressed days. The direction is
    /// to move everything onto the tick; the wall clock is for stamping logs.
    /// </summary>
    public static class FastClock
    {
        // -- config ----------------------------------------------------------

        /// <summary>
        /// Virtual milliseconds per step.
        ///
        /// This is the resolution everything is quantised to: a timer due in less than a
        /// step still waits a whole one. Quantisation therefore only ever delays, never
        /// advances, so in principle it should show up as fights measuring long.
        ///
        /// In practice, at this scale, it does not. Five runs of 100 mirror duels at 10ms
        /// and five at 50ms put mean kill time at 53.3s and 53.5s -- indistinguishable,
        /// and both inside the run-to-run spread, which is about 5s either way. An earlier
        /// single-run comparison appeared to show 50ms running 10% long; that was noise,
        /// and it is recorded here because one run looked entirely convincing.
        ///
        /// 10 is the default only because a step with nothing due is nearly free, so the
        /// finer grid costs no measurable wall clock. There is no evidence 50 is worse.
        /// Anything much coarser is untested.
        /// </summary>
        public static int StepMs { get; set; }

        /// <summary>
        /// Target multiple of real time. Zero or less means unbounded: step as fast as the
        /// CPU allows, which is the setting for training runs.
        ///
        /// A finite value is for watching, and for validation. 1.0 in particular runs the
        /// virtual clock at real-time pace, which exercises every part of this file while
        /// leaving the physics identical -- the cheapest way to tell a fast-clock bug apart
        /// from a compression artefact.
        /// </summary>
        public static double Speed { get; set; }

        /// <summary>
        /// Real milliseconds the pump may spend inside one main-loop pass before yielding.
        ///
        /// The console, the control file and any staff client are serviced between passes,
        /// so this is their worst-case latency. It does not cap throughput; the loop comes
        /// straight back.
        /// </summary>
        public static int MaxPassMs { get; set; }

        /// <summary>
        /// Engage even with ordinary players connected. Off, and it stays off unless
        /// somebody means it: to a client, compressed time is a server that has lost its
        /// mind, and the resulting corpses are real.
        /// </summary>
        public static bool AllowWithPlayersOnline { get; set; }

        // -- state -----------------------------------------------------------

        public static bool Engaged { get; private set; }

        private static bool m_InPump;
        private static bool m_SavesWere;

        private static long m_RealStart;
        private static long m_VirtualStart;
        private static long m_Steps;

        /// <summary>
        /// Engage as soon as the world has loaded, without waiting to be asked.
        ///
        /// This is what a scripted run wants -- CombatLab.AutoRun drains a batch and exits,
        /// with nobody around to type a command -- and it is how a training harness will
        /// start the shard. Interactive use should leave it off and use `set fast`.
        /// </summary>
        public static bool OnStartup { get; set; }

        public static void Configure()
        {
            StepMs = Config.Get("CombatLab.FastStepMs", 10);
            Speed = Config.Get("CombatLab.FastSpeed", 0.0);
            MaxPassMs = Config.Get("CombatLab.FastMaxPassMs", 25);
            AllowWithPlayersOnline = Config.Get("CombatLab.FastAllowPlayersOnline", false);
            OnStartup = Config.Get("CombatLab.FastOnStartup", false);

            RandomImpl.PerActor = Config.Get("CombatLab.PerActorRandom", true);
            RandomImpl.Auditing = Config.Get("CombatLab.AuditRandom", false);
            RandomImpl.ProfileLeaks = RandomImpl.Auditing;
            TeamALuck = Config.Get("CombatLab.TeamALuck", 0.0);
            TeamBLuck = Config.Get("CombatLab.TeamBLuck", 0.0);

            // Before anything can have drawn a number. Configure runs ahead of the world
            // load, which is early enough.
            m_Seed = Config.Get("CombatLab.RandomSeed", 0);

            if (m_Seed != 0)
            {
                RandomImpl.UseSeed(m_Seed);
                Console.WriteLine("CombatLab: RNG seeded with {0}; trials reseed per ordinal.", m_Seed);
            }
        }

        public static void Initialize()
        {
            CommandSystem.Register("FastClock", AccessLevel.Administrator, OnCommand);

            EventSink.Shutdown += e => Disengage();

            if (OnStartup)
            {
                // Not here: Initialize runs before the world is loaded, and compressing
                // time through a load would only starve the load of the CPU it needs.
                EventSink.ServerStarted += () => Console.WriteLine("CombatLab: " + Engage(Speed));
            }
        }

        // -- engage / disengage ----------------------------------------------

        /// <summary>
        /// Start compressing time. Returns a line describing what happened, suitable for
        /// the control channel or an in-game reply; a leading bang means it refused.
        /// </summary>
        public static string Engage(double speed)
        {
            if (Engaged)
            {
                // Re-base the pace from now. The allowance is measured from the engage
                // point, so dropping from unbounded to a multiplier without this leaves
                // the virtual clock thousands of seconds past what the new speed allows,
                // and the pump then sleeps until real time catches up -- measured at ten
                // seconds unbounded then 40x: the shard stood still, timers and control
                // channel included, for two and a half minutes.
                Speed = speed;
                m_RealStart = Core.RealTickCount;
                m_VirtualStart = Core.TickCount;
                m_Steps = 0;
                return "fast clock: already on, speed now " + Describe(speed) + " (pace re-based from now)";
            }

            if (World.Saving || World.Loading)
            {
                return "! fast clock refused: world is saving or loading";
            }

            if (!AllowWithPlayersOnline)
            {
                var watching = NetState.Instances.Count(
                    ns => ns.Mobile != null && ns.Mobile.AccessLevel < AccessLevel.GameMaster);

                if (watching > 0)
                {
                    return String.Format(
                        "! fast clock refused: {0} non-staff client(s) online (FastAllowPlayersOnline=false)",
                        watching);
                }
            }

            // Park the timer thread before touching the clock, not after: in between it
            // would be reading a clock that has just jumped, and acting on what it read.
            if (!Timer.TimerThread.Pause(2000))
            {
                Timer.TimerThread.Resume();
                return "! fast clock refused: timer thread did not park within 2s";
            }

            m_SavesWere = AutoSave.SavesEnabled;
            AutoSave.SavesEnabled = false;

            Speed = speed;

            Core.BeginVirtualClock();

            // Align the virtual clock to the step grid before anything schedules against
            // it. BeginVirtualClock seeds from the real clock, so without this the run
            // starts at a wall-clock-dependent phase, every deadline quantises to a
            // different point, and two runs of the same seed diverge on timing alone.
            var step = Math.Max(1, StepMs);
            var phase = Core.TickCount % step;

            if (phase != 0)
            {
                Core.AdvanceClock(step - phase);
            }

            m_RealStart = Core.RealTickCount;
            m_VirtualStart = Core.TickCount;
            m_Steps = 0;

            Core.Slice += Pump;
            Engaged = true;

            Core.Set();

            return String.Format(
                "fast clock: on, {0}ms steps, speed {1}, saves suspended", StepMs, Describe(speed));
        }

        /// <summary>
        /// Stop compressing time and hand the clock back.
        ///
        /// Core.EndVirtualClock banks the virtual reading as an offset rather than
        /// reverting to the Stopwatch, so TickCount carries on from where compression left
        /// it. A revert would move time backwards past every deadline scheduled during the
        /// run, and each of those timers would then sit unfired until real time caught up.
        /// </summary>
        public static string Disengage()
        {
            if (!Engaged)
            {
                return "fast clock: already off";
            }

            var report = Status();

            Core.Slice -= Pump;
            Engaged = false;

            Core.EndVirtualClock();
            Timer.TimerThread.Resume();

            AutoSave.SavesEnabled = m_SavesWere;

            Core.Set();

            return "fast clock: off -- " + report;
        }

        // -- per-trial seeding -----------------------------------------------

        private static int m_Seed;
        private static int m_TrialOrdinal;

        /// <summary>Base seed from config, or 0 for the shard default.</summary>
        public static int RandomSeed { get { return m_Seed; } }

        /// <summary>
        /// Reseed for the next trial, so that trial is reproducible no matter what drew
        /// numbers before it.
        ///
        /// Seeding once at boot is not enough, and this is the thing that is easy to get
        /// wrong. Between Configure and the first trial the shard runs on the real clock
        /// with the timer thread live, and everything that boots -- spawners, Honesty item
        /// generation, regional systems -- draws from the same global stream at an
        /// interleaving nobody controls. The seed is honoured; the stream is simply at a
        /// different position by the time a fight starts. Reseeding per trial makes the
        /// starting position a function of the trial's ordinal instead of of boot noise.
        ///
        /// Trials still share one global generator, so this only yields reproducible
        /// trials at Concurrency=1. Above that, concurrent fights interleave their draws
        /// and the ordinal no longer pins the stream.
        /// </summary>
        public static void SeedTrial()
        {
            ++m_TrialOrdinal;

            if (m_Seed != 0)
            {
                RandomImpl.UseSeed(m_Seed + m_TrialOrdinal);
            }
        }

        /// <summary>
        /// Seed for one stream belonging to the trial now being set up.
        ///
        /// Keyed to the trial ordinal rather than to anything wall-clock, so a seeded run
        /// replays. An unseeded run still gets distinct streams per trial -- isolation
        /// without reproducibility, which is the more important half: it is what stops
        /// concurrent fights reaching each other's dice.
        /// </summary>
        private static int StreamSeed(int salt)
        {
            return (m_Seed != 0 ? m_Seed : 0x5EED) + (m_TrialOrdinal * 1024) + salt;
        }

        /// <summary>
        /// A stream for decisions that belong to the trial rather than to any one
        /// character -- act order, for instance.
        ///
        /// Per-character streams do not cover everything, which is worth knowing before
        /// assuming they do. Shuffling who acts first is a real draw and it is nobody's
        /// action; charge it to the trial, or it falls back to the global generator and
        /// puts every concurrent fight back in touch with every other.
        /// </summary>
        public static ActorRandom TrialStream()
        {
            return new ActorRandom(StreamSeed(0));
        }

        /// <summary>
        /// Give every combatant in a trial a stream pinned to that trial's ordinal.
        ///
        /// This is what makes concurrency stop mattering. Each character then draws a
        /// sequence that depends only on its own actions, so however many fights run at
        /// once and in whatever order the scheduler interleaves them, no fight can shift
        /// the dice under another.
        /// </summary>
        public static void SeedCombatants(IEnumerable<LabSide> sides)
        {
            if (!RandomImpl.PerActor)
            {
                return;
            }

            var i = 0;

            foreach (var side in sides)
            {
                if (side.Bot == null)
                {
                    continue;
                }

                side.Bot.SeedRandom(StreamSeed(++i));

                // A/B the luck skew: give one side a bias and measure what it is worth in
                // win rate. That is the only honest way to price a blessing, and it is why
                // the lever exists here rather than only on a spell.
                var luck = side.Team == 1 ? TeamALuck : TeamBLuck;

                if (luck != 0.0)
                {
                    side.Bot.LuckBias = luck;
                }
            }
        }

        /// <summary>Luck applied to every bot on the side under test. See LuckBias.</summary>
        public static double TeamALuck { get; set; }

        /// <summary>Luck applied to the opposing side of a duel.</summary>
        public static double TeamBLuck { get; set; }

        // -- the pump --------------------------------------------------------

        /// <summary>
        /// One main-loop pass worth of stepping. Mirrors the order in Core.Main's loop:
        /// timers are promoted (there, by the timer thread), the delta queues drain, then
        /// the queue executes. Keeping that order is what makes a compressed fight play
        /// out the way a real-time one does.
        /// </summary>
        private static void Pump()
        {
            if (!Engaged || m_InPump)
            {
                return;
            }

            if (Core.Closing)
            {
                Disengage();
                return;
            }

            // A save runs on its own thread and takes real time. Let it finish rather than
            // racing the world out from under it.
            if (World.Saving || World.Loading)
            {
                Thread.Sleep(1);
                Core.Set();
                return;
            }

            m_InPump = true;

            var stepped = 0;

            try
            {
                var passStart = Core.RealTickCount;
                var budget = Math.Max(1, MaxPassMs);
                var step = Math.Max(1, StepMs);

                do
                {
                    if (Speed > 0.0 && Core.TickCount + step > Allowance())
                    {
                        break;
                    }

                    Core.AdvanceClock(step);
                    ++m_Steps;
                    ++stepped;

                    Timer.TimerThread.StepOnce();

                    Mobile.ProcessDeltaQueue();
                    Item.ProcessDeltaQueue();

                    Timer.Slice();
                }
                while (Core.RealTickCount - passStart < budget);
            }
            finally
            {
                m_InPump = false;
            }

            // Nothing was due yet under a paced speed. Yield exactly as the parked timer
            // thread would have, so pacing costs a sleeping core rather than a spinning one.
            if (stepped == 0)
            {
                Thread.Sleep(1);
            }

            // The main loop blocks on its signal and the timer thread is parked, so the
            // only thing left that can wake it is us.
            Core.Set();
        }

        /// <summary>How far the virtual clock is allowed to have run, under a paced speed.</summary>
        private static long Allowance()
        {
            return m_VirtualStart + (long)((Core.RealTickCount - m_RealStart) * Speed);
        }

        // -- reporting -------------------------------------------------------

        public static string Status()
        {
            if (!Engaged)
            {
                return String.Format(
                    "fast clock: off (would run {0}ms steps at speed {1})", StepMs, Describe(Speed));
            }

            var real = Math.Max(1L, Core.RealTickCount - m_RealStart);
            var virt = Core.TickCount - m_VirtualStart;

            return String.Format(
                "fast clock: on, {0} step(s), {1:N1}s virtual in {2:N1}s real = {3:N1}x",
                m_Steps, virt / 1000.0, real / 1000.0, virt / (double)real);
        }

        private static string Describe(double speed)
        {
            return speed > 0.0 ? speed.ToString("0.##") + "x" : "unbounded";
        }

        /// <summary>
        /// Parses the value half of "fast &lt;value&gt;", for both the control channel and
        /// the command. Accepts off, on, max, unbounded, or a multiplier.
        /// </summary>
        public static string Apply(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "":
                case "status":
                    return Status();

                case "off":
                case "false":
                case "no":
                case "0":
                    return Disengage();

                case "on":
                case "true":
                case "yes":
                case "max":
                case "unbounded":
                    return Engage(0.0);
            }

            double speed;

            if (!Double.TryParse(value.TrimEnd('x', 'X'), out speed) || speed < 0.0)
            {
                return "! fast clock: expected off, max, or a multiplier -- got " + value;
            }

            return Engage(speed);
        }

        // -- command ---------------------------------------------------------

        [Usage("FastClock [status|off|max|<multiplier>|step <ms>]")]
        [Description("Compresses server time for headless combat runs. Refuses while players are online.")]
        private static void OnCommand(CommandEventArgs e)
        {
            var sub = e.Length > 0 ? e.GetString(0) : "status";

            if (sub.Equals("step", StringComparison.OrdinalIgnoreCase))
            {
                int ms;

                if (e.Length < 2 || !Int32.TryParse(e.GetString(1), out ms) || ms < 1)
                {
                    e.Mobile.SendMessage(0x22, "Usage: [FastClock step <milliseconds>");
                    return;
                }

                StepMs = ms;
                e.Mobile.SendMessage(0x40, "Fast clock step is now {0}ms.", ms);
                return;
            }

            var reply = Apply(sub);

            e.Mobile.SendMessage(reply.StartsWith("!") ? 0x22 : 0x40, reply);
        }
    }
}
