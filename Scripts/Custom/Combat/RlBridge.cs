using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Lockstep link between the shard and an external policy.
    ///
    /// The whole design turns on one number: a duel step is 100ms of virtual time
    /// and the lab runs 60 concurrent trials, so a per-agent round trip would be
    /// 120 socket exchanges to simulate one step. At a millisecond each that is
    /// 120ms of wall clock per 100ms of game time -- the fast clock's 40x thrown
    /// away entirely on IPC, to buy nothing.
    ///
    /// So the bridge batches. Every RL agent submits its observation during the
    /// drive pass, CombatLab calls Flush once at the end of the pass, and a single
    /// exchange carries every arena. The cost of the bridge is then O(1) per step
    /// instead of O(agents), and the shape on the wire is exactly the vectorised
    /// env that SB3 and CleanRL already expect.
    ///
    /// Lockstep is deliberate, not a simplification. Under FastClock the main loop
    /// drives the clock, so blocking here blocks virtual time too: the simulation
    /// cannot run ahead of the policy, and a slow learner makes the run slower
    /// rather than making it wrong. That is the property that lets a training run
    /// be compared against a scripted baseline at all.
    ///
    /// The wire format is mirrored in ml/uoduel/protocol.py, and both ends trade
    /// the protocol version during the handshake. That check is not ceremony --
    /// adding an observation field on one side only does not error, it just shifts
    /// every index under the policy and quietly produces a worse agent.
    /// </summary>
    public static class RlBridge
    {
        public const int ProtocolVersion = 20;

        /// <summary>Must match OBS_FIELDS in ml/uoduel/protocol.py.</summary>
        public const int ObsDim = 237;

        /// <summary>Must match ACTIONS in ml/uoduel/protocol.py.</summary>
        public const int ActionDim = 73;

        // -- config ----------------------------------------------------------

        public static bool Enabled { get; set; }
        public static int Port { get; set; }

        /// <summary>
        /// Real milliseconds to wait for the policy before giving up on a step.
        ///
        /// Generous on purpose. A learner that stalls mid-update is normal; a
        /// shard that tears down the socket because an optimiser step took two
        /// seconds is not. On expiry the step falls back to hold for every agent
        /// rather than dropping the connection, so a hiccup costs one step of bad
        /// actions instead of the whole run.
        /// </summary>
        public static int StepTimeoutMs { get; set; }

        /// <summary>
        /// Terminal reward for an episode that ended without a kill.
        ///
        /// This closes the disengagement hole: with a draw worth zero, the optimal
        /// policy against any opponent it cannot reliably beat is to run away,
        /// because fighting and losing scores about -1.8 and running scores ~0. A
        /// 10M-step run found exactly that and generalised it to every matchup,
        /// finishing 0 wins in 500 fights at a mean separation of 12.5 tiles.
        ///
        /// It only closes the hole if the policy can see it. A terminal reward is
        /// paid once, at the end of a 1500-step episode, so its value at the states
        /// that actually choose to engage is scaled by gamma^1500 -- which at the
        /// gamma of 0.995 this harness first trained under is 0.0005. Every terminal
        /// term here is therefore inert unless the discount is matched to the
        /// episode length; see FrameSkip and the --gamma default in train_ppo.py.
        /// </summary>
        public static double TimeoutPenalty { get; set; }

        /// <summary>
        /// Terminal terms for a duel the lab ended as a chase (one side keeping
        /// its distance, the other closing, no health moving): the team that ran
        /// gets EscapeReward, the team that could not catch it ChaseFailReward.
        /// Both default to the draw penalty, so a chase is a draw that ended
        /// early until they are set apart -- which is a design decision, not a
        /// default: at (-0.25, -0.5) a mage fights when it is better than about
        /// 38% to win and leaves otherwise, and a melee body is no longer told
        /// that a hopeless chase is nearly as bad as dying.
        /// </summary>
        public static double EscapeReward { get; set; }
        public static double ChaseFailReward { get; set; }

        /// <summary>Terminal reward for killing the opponent.</summary>
        public static double WinReward { get; set; }

        /// <summary>Terminal reward for dying. Normally negative.</summary>
        public static double LossReward { get; set; }

        /// <summary>
        /// Charged to a body that falls while its side fights on (protocol
        /// 16), on top of the side's verdict it is paid at the end like
        /// everyone else. Never charged in a duel, whose loser is the fallen
        /// one and pays LossReward then. Half a loss by default: a life
        /// matters, and so does what it bought.
        /// </summary>
        public static double DeathCost { get; set; }

        /// <summary>
        /// Extra reward for a kill, scaled by how much of the clock was left.
        ///
        /// Discounting already prefers a fast kill, so this is not needed to
        /// express "sooner is better" -- it exists to make the preference steep
        /// enough to matter over the 80-115 seconds a melee duel actually takes,
        /// without having to push gamma so close to 1 that the value function
        /// stops distinguishing anything. Zero by default: earn it in an ablation.
        /// </summary>
        public static double WinSpeedBonus { get; set; }

        /// <summary>
        /// Multiplier on the dense health-differential shaping.
        ///
        /// The shaping telescopes -- it sums to the final health differential and
        /// nothing else -- so this trades off how much the policy is steered by
        /// winning the trade against how much it is steered by winning the fight.
        /// </summary>
        public static double ShapingScale { get; set; }

        /// <summary>
        /// Charged on every decision the policy is asked for. Normally negative.
        ///
        /// This is the dense form of the draw penalty. A terminal penalty for
        /// stalling is invisible from the states that choose to stall; a per-step
        /// cost is visible from all of them, which is the whole point.
        /// </summary>
        public static double StepCost { get; set; }

        /// <summary>
        /// Emit the protocol-3 relative-motion fields, or send zeros in their
        /// place. An ablation switch, not a tuning knob.
        ///
        /// Adding the fields cost 259 wins per 1500 across eight seeds and took
        /// the number of seeds that converge from five in eight to none. Two
        /// things changed at once to produce that -- the fields, and a sync that
        /// pulled in whatever else had moved in the working tree -- and the
        /// result says nothing about which. Zeroing the columns while leaving
        /// everything else alone, sources included, isolates them.
        /// </summary>
        public static bool MotionFields { get; set; }

        /// <summary>
        /// Seconds at the start of every RL trial in which both duellists stand
        /// frozen and blessed -- nobody can move or be harmed -- and casting is
        /// allowed. Zero is off.
        ///
        /// This is what "precast" means: the spell finished and standing on its
        /// cursor before the opponent is reachable, a decision made before the
        /// fight rather than a cast at the start of it. Without the window the
        /// only precast on offer was to back off and cast with the foe already
        /// closing, and forced on the policy that cost 364 wins in 1,500. The
        /// policy sees the window as precast_left and cannot release into it.
        /// </summary>
        public static double PrecastSeconds { get; set; }

        /// <summary>
        /// Lab ticks per policy decision. The action is held across the skipped
        /// ticks, so the bot moves and swings at the same rate either way.
        ///
        /// The lab drives at 10Hz because the scripted tactics want that latency.
        /// A policy does not: UO swing timers are 2-4s and casts 1-2s, so at 10Hz
        /// upwards of nine decisions in ten change nothing, and the cost is a
        /// 1500-step credit assignment chain for an outcome one decision in fifty
        /// influences. Skipping shortens the chain without touching the physics or
        /// the scripted opponent, which a slower lab tick would not.
        /// </summary>
        public static int FrameSkip { get; set; }

        /// <summary>
        /// What running away is worth, drawn per agent per fight (protocol 13).
        ///
        /// One escape reward for every fight teaches one answer to "should I
        /// run": at -0.25 the archer ran in a tenth of its fights and the mages
        /// never did. But the worth of getting away is not a property of the
        /// fight, it is the fighter's business -- a guard whose friends are
        /// dying behind it, a courier who only has to reach the next town, a
        /// duellist stepping out until the heal lands -- and an NPC will carry
        /// its own. So each agent draws one of these at the start of every
        /// fight and sees it as flee_value; the foe's is hidden. The user's
        /// three: -0.75 (three quarters as bad as dying), +0.75 (three
        /// quarters as good as winning), 0 (out of the fight, no worse). The
        /// chaser's failed chase stays RlChaseFailReward. Empty means every
        /// fight uses RlEscapeReward as before.
        /// </summary>
        public static double[] EscapeValues { get; private set; }

        /// <summary>
        /// Magic reflection up on every bot that can cast it at the start of
        /// a fight (RlAgent.Prebuff), protocol 15. On by default; off to
        /// measure what it is worth.
        /// </summary>
        public static bool PrebuffReflect { get; set; }

        /// <summary>
        /// The level a body is played at unless a persona says otherwise
        /// (protocol 15, RlAgent.Skill): ten is the policy's best. Applied by
        /// the client (ml/uoduel/skill.py); the shard only asks.
        /// </summary>
        public static int DefaultSkill { get; set; }

        /// <summary>
        /// What the attached client asked to have dealt (protocol 15): the
        /// repertoire every agent starts from and the chance each of its
        /// flags is then dropped, per agent per fight (RlRepertoire.Draw).
        /// Set from the ready message and reset when the client goes, so a
        /// trainer that draws repertoires leaves an evaluator attaching
        /// after it with the full set.
        /// </summary>
        public static int Repertoire { get; set; }
        public static double RepertoireDrop { get; set; }

        /// <summary>
        /// The motive dealt (protocol 17): kill and survive weights, drawn
        /// per agent per fight from a weighted list ("1/0:2,0/1:2,0.5/0.5:3"),
        /// observed by the body as kill_norm and survive_norm and weighing
        /// its reward -- the kill half (damage dealt, the kill, the draw's
        /// penalty, the clock) by twice the kill weight, the survive half
        /// (damage taken, the death) by twice the survive weight, so 0.5/0.5
        /// is the duel reward exactly. The client's ready message sets it
        /// for as long as the client is attached (a trainer deals the
        /// spread, an evaluator fixes one pair); CombatLab.RlMotiveDeal is
        /// what the shard deals with no client, and empty is 0.5/0.5. In
        /// the world (RlWorld) the scripted layer sets each body's pair
        /// from its kind's rule instead.
        /// </summary>
        public static double[][] MotiveDeal { get; set; }

        /// <summary>
        /// The clock (protocol 17): what a whole fight's length costs a body
        /// that is all kill, spread over the fight's timeout and scaled by
        /// twice the kill weight -- so a victor is paid less the longer it
        /// takes and a survivor is not charged for the time it lasts. The
        /// client's ready message sets it while attached; CombatLab.RlTimeCost
        /// otherwise, and zero is the reward as it was.
        /// </summary>
        public static double TimeCost { get; set; }

        private static double[][] m_CfgMotiveDeal;
        private static double m_CfgTimeCost;

        /// <summary>"k/s:w,k/s:w,..." into pairs with weights; a bad entry is skipped; none is an empty deal.</summary>
        public static double[][] ParseMotiveDeal(string spec)
        {
            var deal = new List<double[]>();

            foreach (var entry in (spec ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var part = entry.Split(':');
                var pair = part[0].Split('/');
                double k, v, w = 1.0;

                if (pair.Length != 2
                    || !Double.TryParse(pair[0], NumberStyles.Float, CultureInfo.InvariantCulture, out k)
                    || !Double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                    || k < 0.0 || v < 0.0 || k + v <= 0.0)
                {
                    continue;
                }

                if (part.Length > 1 && (!Double.TryParse(part[1], NumberStyles.Float, CultureInfo.InvariantCulture, out w) || w <= 0.0))
                {
                    continue;
                }

                deal.Add(new[] { k / (k + v), v / (k + v), w });
            }

            return deal.ToArray();
        }

        /// <summary>One pair from the deal by weight; 0.5/0.5 when there is no deal.</summary>
        public static void DrawMotive(out double kill, out double survive)
        {
            DrawMotive(MotiveDeal, out kill, out survive);
        }

        /// <summary>The same from any spread: the world deals its own (RlWorld.MotiveDeal, protocol 19).</summary>
        public static void DrawMotive(double[][] deal, out double kill, out double survive)
        {
            kill = survive = 0.5;

            if (deal == null || deal.Length == 0)
            {
                return;
            }

            double total = 0.0;

            for (int i = 0; i < deal.Length; ++i)
            {
                total += deal[i][2];
            }

            double at = Utility.RandomDouble() * total;

            for (int i = 0; i < deal.Length; ++i)
            {
                at -= deal[i][2];

                if (at <= 0.0 || i == deal.Length - 1)
                {
                    kill = deal[i][0];
                    survive = deal[i][1];
                    return;
                }
            }
        }

        public static string DescribeMotiveDeal(double[][] deal)
        {
            if (deal == null || deal.Length == 0)
            {
                return "0.5/0.5";
            }

            var sb = new StringBuilder();

            for (int i = 0; i < deal.Length; ++i)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(deal[i][0].ToString("0.##", CultureInfo.InvariantCulture)).Append('/')
                  .Append(deal[i][1].ToString("0.##", CultureInfo.InvariantCulture)).Append(':')
                  .Append(deal[i][2].ToString("0.##", CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }

        private static double[] ParseValues(string list)
        {
            var values = new List<double>();

            foreach (var part in (list ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                double v;

                if (Double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                {
                    values.Add(v);
                }
            }

            return values.ToArray();
        }

        // -- endings ---------------------------------------------------------
        //
        // One line per agent per fight, so how fights end can be read per body
        // and per escape stake without a trace: the trial CSV has the outcome
        // and the chase note but not which agent drew what.
        private static readonly object m_EndingSync = new object();

        public static void LogEnding(string id, string template, int team, double stakes, string ending,
            double hp, double foeHp, double seconds, string foe, int party, int foes, double kill, double survive)
        {
            try
            {
                var dir = Path.Combine(Core.BaseDirectory, "Logs", "CombatLab");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "rl-endings.csv");

                lock (m_EndingSync)
                {
                    // Every write checks: a log rotated away between stages of
                    // a run continues in a fresh file, which wants its header.
                    // Protocol 16 adds the sizes of the two sides at the bell,
                    // this body counted on its own; protocol 17 the motive
                    // it was dealt.
                    if (!File.Exists(path))
                    {
                        File.AppendAllText(path, "tick,id,template,team,stakes,ending,hp,foe_hp,seconds,foe,party,foes,kill,survive\r\n");
                    }

                    File.AppendAllText(path, String.Format(CultureInfo.InvariantCulture,
                        "{0},{1},{2},{3},{4:0.##},{5},{6:0.###},{7:0.###},{8:0.#},{9},{10},{11},{12:0.##},{13:0.##}\r\n",
                        Core.TickCount, id, template, team, stakes, ending, hp, foeHp, seconds, foe, party, foes, kill, survive));
                }
            }
            catch
            {
                // A log that cannot be written is not a reason to drop a fight.
            }
        }

        /// <summary>
        /// One line per random body (RlBuilds), as the bell dressed it, so
        /// the endings and a trace can be read by what the body actually was.
        /// </summary>
        public static void LogBuild(string id, RlBuild b)
        {
            try
            {
                var dir = Path.Combine(Core.BaseDirectory, "Logs", "CombatLab");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "rl-builds.csv");

                lock (m_EndingSync)
                {
                    if (!File.Exists(path))
                    {
                        File.AppendAllText(path, "tick,id,kind,label,str,dex,int,weapon,suit,bandages,heal,cure,refresh,explosion,reagents,skills\r\n");
                    }

                    File.AppendAllText(path, String.Format(CultureInfo.InvariantCulture,
                        "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14},{15}\r\n",
                        Core.TickCount, id, b.Kind, b.Label, b.Str, b.Dex, b.Int, b.Weapon ?? "none", b.Suit ?? "none",
                        b.Bandages, b.Heal, b.Cure, b.Refresh, b.Explosion, b.Reagents, b.DescribeSkills()));
                }
            }
            catch
            {
            }
        }

        public static void Configure()
        {
            Enabled = Config.Get("CombatLab.RlEnabled", false);
            TimeoutPenalty = Config.Get("CombatLab.RlTimeoutPenalty", -0.75);
            EscapeReward = Config.Get("CombatLab.RlEscapeReward", TimeoutPenalty);
            ChaseFailReward = Config.Get("CombatLab.RlChaseFailReward", TimeoutPenalty);
            EscapeValues = ParseValues(Config.Get("CombatLab.RlEscapeValues", ""));
            WinReward = Config.Get("CombatLab.RlWinReward", 1.0);
            LossReward = Config.Get("CombatLab.RlLossReward", -1.0);
            DeathCost = Config.Get("CombatLab.RlDeathCost", -0.5);
            WinSpeedBonus = Config.Get("CombatLab.RlWinSpeedBonus", 0.0);
            ShapingScale = Config.Get("CombatLab.RlShapingScale", 1.0);
            StepCost = Config.Get("CombatLab.RlStepCost", 0.0);
            MotionFields = Config.Get("CombatLab.RlMotionFields", false);
            PrecastSeconds = Config.Get("CombatLab.RlPrecastSeconds", 0.0);
            FrameSkip = Math.Max(1, Config.Get("CombatLab.RlFrameSkip", 5));
            Port = Config.Get("CombatLab.RlPort", 2595);
            StepTimeoutMs = Config.Get("CombatLab.RlStepTimeoutMs", 30000);
            PrebuffReflect = Config.Get("CombatLab.RlPrebuffReflect", true);
            DefaultSkill = Config.Get("CombatLab.RlSkill", 10);
            Repertoire = RlRepertoire.All;
            RepertoireDrop = 0.0;
            m_CfgTimeCost = Math.Max(0.0, Config.Get("CombatLab.RlTimeCost", 0.0));
            m_CfgMotiveDeal = ParseMotiveDeal(Config.Get("CombatLab.RlMotiveDeal", ""));
            TimeCost = m_CfgTimeCost;
            MotiveDeal = m_CfgMotiveDeal;
        }

        // -- the handshake's extras, by hand (one message shape, no JSON dependency)

        private static double JsonNumber(string line, string key, double dflt)
        {
            int at = line.IndexOf(key, StringComparison.Ordinal);

            if (at < 0)
            {
                return dflt;
            }

            int i = at + key.Length;
            int start = i;

            while (i < line.Length && line[i] != ',' && line[i] != '}')
            {
                ++i;
            }

            double v;

            return Double.TryParse(line.Substring(start, i - start).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        private static string JsonString(string line, string key)
        {
            int at = line.IndexOf(key, StringComparison.Ordinal);

            if (at < 0)
            {
                return "";
            }

            int i = at + key.Length;
            int end = line.IndexOf('"', i);

            return end < 0 ? "" : line.Substring(i, end - i);
        }

        // -- state -----------------------------------------------------------

        private static TcpListener m_Listener;
        private static Thread m_Accept;

        private static TcpClient m_Client;
        private static NetworkStream m_Stream;
        private static StreamReader m_Reader;

        private static readonly object m_Sync = new object();

        private static readonly List<RlAgent> m_Pending = new List<RlAgent>();
        private static readonly List<RlAgent> m_Live = new List<RlAgent>();
        private static readonly StringBuilder m_Out = new StringBuilder(1 << 16);

        private static long m_Step;
        private static long m_Pass;
        private static bool m_WarnedNoClient;

        /// <summary>
        /// Whether this drive pass is one the policy gets asked about.
        ///
        /// Global rather than per-agent, and that is the whole point. Trials start
        /// at staggered times, so a counter kept per tactic would put every agent
        /// on a different frame-skip phase and each exchange would carry only a
        /// fifth of them. The trainer's VecEnv has a fixed slot per agent and
        /// returns all of them every step, so the absent four fifths would come
        /// back as stale observations with zero reward -- PPO would be trained on
        /// four junk transitions for every real one, and the discount would apply
        /// to those too, undoing the horizon shortening that frame skip is for.
        /// </summary>
        public static bool DecisionPass { get; private set; }

        /// <summary>
        /// Opens a drive pass. Called once, before any trial ticks, so that every
        /// tactic in the pass agrees about whether it is a decision pass.
        /// </summary>
        public static void BeginPass()
        {
            DecisionPass = (m_Pass++ % FrameSkip) == 0;

            // Creatures under the policy (RlCreature.cs) have no side for the
            // trial to tick, so the bridge ticks them: before the trials on
            // one pass and after them on the next, because whoever acts first
            // in a pass swings first, and LabTrial shuffles its sides for
            // exactly that reason.
            RlCreatureAI.Bind();
            ReapFallen();

            // The field (RlField.cs): encounters opened, grown and closed
            // once a pass, whoever is driving it.
            RlShard.FieldTick();

            // The world (RlWorld.cs): fights anywhere, the same once a pass.
            RlWorld.Tick();

            m_CreaturesFirst = (m_Pass & 1) == 0;

            if (m_CreaturesFirst)
            {
                TickCreatures();
            }
        }

        private static bool m_CreaturesFirst;

        /// <summary>
        /// The terminal for a body that fell while its trial goes on (a party
        /// fight, protocol 16). A duel ended with its first death, so the
        /// trial's Finish carried every terminal; a party fight goes on, and
        /// LabSide never ticks a dead bot's tactic again, so nothing would
        /// report the death until the trial ended -- the learner's slot
        /// sitting on a stale observation, then a loss with a stale
        /// bootstrap. Reaped here, once a pass, and sent with this pass.
        /// </summary>
        private static void ReapFallen()
        {
            for (int i = m_Live.Count - 1; i >= 0; --i)
            {
                var agent = m_Live[i];
                var fight = agent.Fight;

                // A fight torn down without a verdict -- an aborted trial, a
                // field session switched off -- left its agents here for
                // good, and this walk is once a pass now.
                if (fight == null || fight.Aborted)
                {
                    agent.Discard();
                    m_Live.RemoveAt(i);
                    continue;
                }

                if (agent.Done || agent.Body.Alive || fight.Finished)
                {
                    // Alive, already terminal, or Finish is about to carry it
                    // with the trial's own ending.
                    continue;
                }

                // Fallen while the trial goes on: it watches. Its step goes
                // out on every decision pass like a live body's -- the death
                // charged on the first (RlAgent.Accrue), hold the only legal
                // verb after, the side's verdict at the end -- so the
                // learner's slot carries the fight through to what the death
                // bought rather than a stale observation.
                if (DecisionPass && !m_Pending.Contains(agent))
                {
                    m_Pending.Add(agent);
                }
            }
        }

        /// <summary>
        /// One lab tick for every creature agent: RlTactic.Tick for a body that
        /// is not on a side. Its own housekeeping, the foe watched, then the
        /// standing action repeated or a decision asked for.
        /// </summary>
        private static void TickCreatures()
        {
            for (int i = 0; i < m_Live.Count; ++i)
            {
                var agent = m_Live[i];
                var body = agent.Body as RlCreatureBody;

                if (body == null || agent.Done)
                {
                    continue;
                }

                // Charged to the creature, as a side's tick is to its bot.
                using (body.Creature.UsingRandom())
                {
                    body.Tick(agent);

                    if (!body.Alive)
                    {
                        // Fallen while its trial goes on: ReapFallen carries
                        // it, watching, to the side's verdict.
                        continue;
                    }

                    agent.Begin();
                    agent.Watch();

                    if (!DecisionPass)
                    {
                        agent.Repeat();
                    }
                    else if (!m_Pending.Contains(agent))
                    {
                        m_Pending.Add(agent);
                    }
                }
            }
        }

        public static bool Connected { get { return m_Stream != null; } }

        /// <summary>Something will answer an observation: a client on the line, or the policy in-process.</summary>
        public static bool HasBrain { get { return m_Stream != null || RlNet.Loaded; } }

        private static DateTime m_LastExchange = DateTime.UtcNow;

        /// <summary>Wall seconds since the client was last sent anything.</summary>
        public static double IdleSeconds { get { return (DateTime.UtcNow - m_LastExchange).TotalSeconds; } }

        /// <summary>
        /// An exchange with nobody in it, for a client whose socket would
        /// otherwise time out while the field is quiet between fights: the
        /// evaluator gives up after two idle minutes, and a crew that is
        /// working rather than fighting is quiet for longer than that. The
        /// client parks every slot, which is what it does with an empty slot
        /// anyway. Never while a step is pending -- that is a real exchange.
        /// </summary>
        public static void Heartbeat()
        {
            if (m_Stream == null || m_Pending.Count > 0)
            {
                return;
            }

            ++m_Step;

            try
            {
                Send();

                if (ReadWithTimeout() == null)
                {
                    Console.WriteLine("RlBridge: heartbeat at step {0} unanswered.", m_Step);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlBridge: heartbeat failed: {0}", ex.Message);

                lock (m_Sync)
                {
                    Drop("io error");
                }
            }
        }
        public static long StepCount { get { return m_Step; } }
        public static int PendingCount { get { return m_Pending.Count; } }

        // -- lifecycle -------------------------------------------------------

        public static void Start()
        {
            if (!Enabled || m_Listener != null)
            {
                return;
            }

            m_Listener = new TcpListener(IPAddress.Loopback, Port);
            m_Listener.Start();

            m_Accept = new Thread(AcceptLoop);
            m_Accept.IsBackground = true;
            m_Accept.Name = "RlBridge accept";
            m_Accept.Start();

            Console.WriteLine("RlBridge: listening on 127.0.0.1:{0} (protocol {1}, obs {2}, actions {3}).",
                              Port, ProtocolVersion, ObsDim, ActionDim);
        }

        public static void Stop()
        {
            lock (m_Sync)
            {
                Drop("shutting down");
            }

            if (m_Listener != null)
            {
                try { m_Listener.Stop(); } catch { }
                m_Listener = null;
            }
        }

        /// <summary>
        /// One client at a time, and a new one replaces the old.
        ///
        /// Replacing rather than refusing is what makes an interrupted training
        /// run recoverable: the trainer crashes, you restart it, and it reattaches
        /// to a shard that still has the world loaded. Refusing would mean a world
        /// reload for every Python traceback.
        /// </summary>
        private static void AcceptLoop()
        {
            while (m_Listener != null)
            {
                TcpClient client;

                try
                {
                    client = m_Listener.AcceptTcpClient();
                }
                catch
                {
                    return;
                }

                lock (m_Sync)
                {
                    if (m_Client != null)
                    {
                        Console.WriteLine("RlBridge: replacing the existing trainer connection.");
                        Drop("replaced");
                    }

                    try
                    {
                        client.NoDelay = true;

                        var stream = client.GetStream();
                        var reader = new StreamReader(stream, Encoding.UTF8);

                        // Handshake before anything else, so a version mismatch is
                        // a refused connection rather than a silently wrong run.
                        var hello = new StringBuilder();

                        hello.Append("{\"t\":\"hello\",\"protocol\":").Append(ProtocolVersion);
                        hello.Append(",\"obs_dim\":").Append(ObsDim);
                        hello.Append(",\"action_dim\":").Append(ActionDim).Append("}\n");

                        var bytes = Encoding.UTF8.GetBytes(hello.ToString());

                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush();

                        var reply = reader.ReadLine();

                        if (reply == null ||
                            reply.IndexOf("\"protocol\":" + ProtocolVersion, StringComparison.Ordinal) < 0)
                        {
                            Console.WriteLine("RlBridge: handshake refused (reply: {0}).", reply == null ? "<none>" : reply);
                            try { client.Close(); } catch { }
                            continue;
                        }

                        // Protocol 15: what this client wants dealt. Absent
                        // from an older client's ready message: everything.
                        RepertoireDrop = Math.Max(0.0, Math.Min(1.0, JsonNumber(reply, "\"repertoire_drop\":", 0.0)));
                        Repertoire = RlRepertoire.Parse(JsonString(reply, "\"repertoire\":\""));

                        // Protocol 17: the motives dealt and the clock's cost,
                        // the shard's own when the client says nothing.
                        string deal = JsonString(reply, "\"motive_deal\":\"");
                        MotiveDeal = deal.Length > 0 ? ParseMotiveDeal(deal) : m_CfgMotiveDeal;
                        TimeCost = Math.Max(0.0, JsonNumber(reply, "\"time_cost\":", m_CfgTimeCost));

                        m_Client = client;
                        m_Stream = stream;
                        m_Reader = reader;
                        m_WarnedNoClient = false;

                        Console.WriteLine("RlBridge: trainer attached (repertoire {0}, drop {1}; motives {2}, time cost {3}).",
                                          RlRepertoire.Describe(Repertoire), RepertoireDrop.ToString("0.##", CultureInfo.InvariantCulture),
                                          DescribeMotiveDeal(MotiveDeal), TimeCost.ToString("0.##", CultureInfo.InvariantCulture));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("RlBridge: accept failed: {0}", ex.Message);
                        try { client.Close(); } catch { }
                    }
                }
            }
        }

        private static void Drop(string why)
        {
            if (m_Client == null)
            {
                return;
            }

            Console.WriteLine("RlBridge: trainer detached ({0}).", why);

            try { m_Reader.Dispose(); } catch { }
            try { m_Stream.Dispose(); } catch { }
            try { m_Client.Close(); } catch { }

            // Nothing dealt on the client's say-so outlives the client.
            Repertoire = RlRepertoire.All;
            RepertoireDrop = 0.0;
            MotiveDeal = m_CfgMotiveDeal;
            TimeCost = m_CfgTimeCost;

            m_Reader = null;
            m_Stream = null;
            m_Client = null;
        }

        // -- the pass --------------------------------------------------------

        /// <summary>Called by an RlTactic when its side is built.</summary>
        public static void Register(RlAgent agent)
        {
            m_Live.Add(agent);
        }

        /// <summary>Called by an RlTactic during the drive pass.</summary>
        public static void Submit(RlAgent agent)
        {
            m_Pending.Add(agent);
        }

        /// <summary>
        /// Capture the terminal transition for a trial that has just finished.
        ///
        /// Without this, an episode that ends by timeout simply stops producing
        /// observations: the trial is removed, the bots are torn down, and the
        /// trainer's last transition for that agent is an ordinary mid-fight step
        /// with done=false. Bootstrapping off that state treats a finished fight
        /// as infinitely continuing, which silently inflates every value estimate
        /// in the batch -- and does it worst for the stalemate-heavy matchups the
        /// matrix showed are common here.
        ///
        /// Must run before LabTrial.Teardown, while the bots still exist and can
        /// still be read.
        /// </summary>
        public static void Finish(LabTrial trial)
        {
            Finish(RlTrialFight.Of(trial));
        }

        /// <summary>The same for any fight: an encounter in the field ends here too.</summary>
        public static void Finish(RlFight fight)
        {
            if (fight == null)
            {
                return;
            }

            for (int i = m_Live.Count - 1; i >= 0; --i)
            {
                if (ReferenceEquals(m_Live[i].Fight, fight))
                {
                    RetireAt(i);
                }
            }
        }

        /// <summary>
        /// One agent's terminal while its fight goes on: a creature the field
        /// released because it wandered off (RlEncounter). Paid what a fight
        /// still running pays, the draw.
        /// </summary>
        public static void Retire(RlAgent agent)
        {
            int i = m_Live.IndexOf(agent);

            if (i >= 0)
            {
                RetireAt(i);
            }
        }

        private static void RetireAt(int i)
        {
            var agent = m_Live[i];

            // Its terminal already went out when it fell mid-fight
            // (protocol 16); a second one would be a phantom episode.
            if (agent.Reported)
            {
                m_Live.RemoveAt(i);
                return;
            }

            agent.ForceDone();
            m_Live.RemoveAt(i);

            // The tactic may already have submitted this pass, in which case
            // marking it terminal is enough -- WriteJson has not run yet.
            if (!m_Pending.Contains(agent))
            {
                m_Pending.Add(agent);
            }
        }

        /// <summary>
        /// End of the drive pass: one exchange for every arena, then the actions
        /// are applied. Called from CombatLab.Tick, which is the only place that
        /// knows every trial has had its turn.
        /// </summary>
        public static void Flush()
        {
            if (!m_CreaturesFirst)
            {
                TickCreatures();
            }

            if (m_Pending.Count == 0)
            {
                return;
            }

            if (m_Stream == null)
            {
                // No client: the policy in-process (RlNet), if one is loaded.
                // A trainer that attaches later takes over from the next
                // pass, which is what makes training on the live shard
                // possible without a restart.
                if (RlNet.Loaded)
                {
                    ++m_Step;

                    try
                    {
                        RlNet.Decide(m_Pending);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("RlBridge: local policy failed at step {0}: {1}", m_Step, ex.Message);
                        HoldAll();
                    }
                    finally
                    {
                        m_Pending.Clear();
                    }

                    return;
                }

                if (!m_WarnedNoClient)
                {
                    Console.WriteLine("RlBridge: {0} agent(s) waiting and no trainer attached; holding.", m_Pending.Count);
                    m_WarnedNoClient = true;
                }

                HoldAll();
                return;
            }

            ++m_Step;

            try
            {
                Send();

                var line = ReadWithTimeout();

                if (line == null)
                {
                    Console.WriteLine("RlBridge: no action for step {0} within {1}ms; holding.", m_Step, StepTimeoutMs);
                    HoldAll();
                    return;
                }

                Apply(line);
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlBridge: step {0} failed: {1}", m_Step, ex.Message);

                lock (m_Sync)
                {
                    Drop("io error");
                }

                HoldAll();
            }
            finally
            {
                m_Pending.Clear();
            }
        }

        private static void Send()
        {
            m_Out.Length = 0;
            m_Out.Append("{\"t\":\"obs\",\"step\":").Append(m_Step).Append(",\"agents\":[");

            for (int i = 0; i < m_Pending.Count; ++i)
            {
                if (i > 0)
                {
                    m_Out.Append(',');
                }

                m_Pending[i].WriteJson(m_Out);
            }

            m_Out.Append("]}\n");

            var bytes = Encoding.UTF8.GetBytes(m_Out.ToString());

            m_Stream.Write(bytes, 0, bytes.Length);
            m_Stream.Flush();
            m_LastExchange = DateTime.UtcNow;
        }

        private static string ReadWithTimeout()
        {
            int was;

            try { was = m_Stream.ReadTimeout; }
            catch { was = Timeout.Infinite; }

            try
            {
                m_Stream.ReadTimeout = StepTimeoutMs;
                return m_Reader.ReadLine();
            }
            catch (IOException)
            {
                return null;
            }
            finally
            {
                try { m_Stream.ReadTimeout = was; } catch { }
            }
        }

        private static int[] m_Actions = new int[0];
        private static int[] m_Intents = new int[0];
        private static int[] m_Values = new int[0];

        /// <summary>
        /// Actions come back as a bare array positionally aligned with the
        /// observations that were sent, so this has to find one array of integers
        /// and nothing else -- which is worth a dozen lines of hand parsing to
        /// avoid taking a JSON dependency into the server for one message shape.
        ///
        /// Protocol 15 adds two optional arrays in the same shape: what the
        /// client read off its policy beside each action, an intent index
        /// (RlIntents) and the value estimate in thousandths. A client that
        /// sends neither leaves the agents' intents where they were.
        /// </summary>
        private static void Apply(string line)
        {
            int n = m_Pending.Count;

            if (m_Actions.Length < n)
            {
                m_Actions = new int[n];
                m_Intents = new int[n];
                m_Values = new int[n];
            }

            int got = ReadInts(line, "\"actions\"", m_Actions, n);

            if (got < 0)
            {
                throw new FormatException("no actions array in: " + Clip(line));
            }

            int intents = ReadInts(line, "\"intents\"", m_Intents, n);
            int values = ReadInts(line, "\"values\"", m_Values, n);

            for (int slot = 0; slot < got; ++slot)
            {
                var agent = m_Pending[slot];

                agent.Execute(m_Actions[slot]);

                if (slot < intents)
                {
                    agent.SetIntent(m_Intents[slot], slot < values ? m_Values[slot] / 1000.0 : agent.Value);
                }
            }

            // A short array is a real bug on the trainer side, and silently
            // holding would hide it behind a policy that merely looks bad.
            if (got != n)
            {
                Console.WriteLine("RlBridge: step {0} returned {1} action(s) for {2} agent(s).", m_Step, got, n);

                for (int slot = got; slot < n; ++slot)
                {
                    m_Pending[slot].Execute(0);
                }
            }
        }

        /// <summary>
        /// The integers of the array under a key, at most max of them, into
        /// the buffer: the count read, or -1 when the key is absent.
        /// </summary>
        private static int ReadInts(string line, string key, int[] into, int max)
        {
            int at = line.IndexOf(key, StringComparison.Ordinal);

            if (at >= 0)
            {
                at = line.IndexOf('[', at);
            }

            if (at < 0)
            {
                return -1;
            }

            int i = at + 1;
            int n = 0;

            while (i < line.Length && n < max)
            {
                char c = line[i];

                if (c == ']')
                {
                    break;
                }

                if (c == ',' || c == ' ')
                {
                    ++i;
                    continue;
                }

                int start = i;

                while (i < line.Length && line[i] != ',' && line[i] != ']')
                {
                    ++i;
                }

                int v;

                if (!Int32.TryParse(line.Substring(start, i - start).Trim(), NumberStyles.Integer,
                                    CultureInfo.InvariantCulture, out v))
                {
                    throw new FormatException("bad integer at " + n + " under " + key + " in: " + Clip(line));
                }

                into[n++] = v;
            }

            return n;
        }

        private static void HoldAll()
        {
            for (int i = 0; i < m_Pending.Count; ++i)
            {
                m_Pending[i].Execute(0);
            }

            m_Pending.Clear();
        }

        private static string Clip(string s)
        {
            return s.Length <= 200 ? s : s.Substring(0, 200) + "...";
        }
    }
}
