using System;
using System.Collections.Generic;
using System.Linq;

using Server.Items;
using Server.Mobiles;

namespace Server.Custom.Combat
{
    public enum LabOutcome
    {
        Running,
        Win,
        Loss,

        /// <summary>
        /// Both sides died. Usually the side under test fell first and something
        /// it left behind -- a summon, a pet, a poison already ticking --
        /// finished the other one off.
        /// </summary>
        Draw,
        Timeout,
        Fault
    }

    /// <summary>One fight to run. Cheap, serialisable, no world state.</summary>
    public class LabTrialSpec
    {
        /// <summary>
        /// The build, or builds, under test. <c>a+b</c> is a mixed team: one of
        /// each, and <see cref="TeamCount"/> multiplies the whole group.
        /// </summary>
        public string Template { get; set; }

        public string Tactic { get; set; }

        /// <summary>
        /// How many of each template on the side under test. This is the gang size
        /// knob: <c>template=noob-swords acount=5</c> is five of them.
        /// </summary>
        public int TeamCount { get; set; }

        public string Foe { get; set; }
        public int FoeCount { get; set; }
        public int StartDistance { get; set; }
        public TimeSpan Timeout { get; set; }

        /// <summary>
        /// A creature tamed to the side under test, by type name. The point of the
        /// whole over-budget question: a pet brings its own skills and none of them
        /// were paid for out of the seven hundred.
        /// </summary>
        public string Pet { get; set; }
        public int PetCount { get; set; }

        /// <summary>Same, for the opposing side of a duel.</summary>
        public string FoePet { get; set; }
        public int FoePetCount { get; set; }

        /// <summary>
        /// Neutral creatures placed in the arena, on nobody side. A bard needs
        /// something to provoke, and whether one is standing nearby is exactly the
        /// difference between a bard being a joke and a bard being the best build
        /// on the shard.
        /// </summary>
        public string Bystander { get; set; }
        public int BystanderCount { get; set; }

        /// <summary>
        /// Whether a gang concentrates on one target or each picks the nearest.
        ///
        /// Not a detail. Focus fire converts a numbers advantage into a damage race
        /// the other side cannot win, while spreading converts it into several
        /// fights it can win one at a time -- so the answer to "how many noobs
        /// beat a capped character" has two different values depending on a thing
        /// no build sheet records.
        /// </summary>
        public bool Focus { get; set; }

        /// <summary>
        /// Re-aggro a foe that has dropped combat.
        ///
        /// On by default so that a trial measures fighting rather than leash
        /// behaviour. Turn it off when the thing under test IS the disengage --
        /// otherwise the rig immediately undoes the mechanic it is measuring.
        /// </summary>
        public bool Reengage { get; set; }

        /// <summary>Free-text group key. Rows sharing one are aggregated in the report.</summary>
        public string Group { get; set; }

        /// <summary>
        /// A foe written as <c>@template</c> means the other side is made of bots
        /// rather than spawns, and the trial is a duel. <c>foetactic=</c> picks
        /// what they play; without one they use the template default.
        /// </summary>
        public bool IsDuel
        {
            get { return !String.IsNullOrEmpty(Foe) && Foe.StartsWith("@"); }
        }

        public string DuelTemplate
        {
            get { return IsDuel ? Foe.Substring(1) : null; }
        }

        public string DuelTactic { get; set; }

        public LabTrialSpec()
        {
            TeamCount = 1;
            FoeCount = 1;
            StartDistance = 6;
            Reengage = true;
            Focus = true;
            Timeout = TimeSpan.Zero;
        }

        public string Label
        {
            get
            {
                return IsDuel
                    ? String.Format("{0}x{1}/{2} vs {3}x{4}/{5}",
                        Template, TeamCount, Tactic, DuelTemplate, FoeCount, DuelTactic)
                    : String.Format("{0} x{1} {2} via {3}", Template, FoeCount, Foe, Tactic);
            }
        }
    }

    /// <summary>Everything the report needs from one fight.</summary>
    public class LabResult
    {
        public string Group { get; set; }
        public string Template { get; set; }
        public string Tactic { get; set; }
        public string Foe { get; set; }
        public int FoeCount { get; set; }

        /// <summary>Pet the side under test fielded, if any. Part of the cell key.</summary>
        public string Pet { get; set; }

        /// <summary>Bots on the side under test.</summary>
        public int TeamSize { get; set; }

        /// <summary>How many of them died. A win with losses is not a clean win.</summary>
        public int TeamDeaths { get; set; }

        /// <summary>How many of the other side died.</summary>
        public int FoeDeaths { get; set; }

        public LabOutcome Outcome { get; set; }
        public double Seconds { get; set; }

        public int BotHitsMax { get; set; }
        public int BotHitsLeft { get; set; }
        public int BotHitsLow { get; set; }

        /// <summary>Lowest stamina reached. Zero means the bot was blocked from moving.</summary>
        public int BotStamLow { get; set; }
        public int DamageTaken { get; set; }
        public int DamageDealt { get; set; }
        public int FoeHitsTotal { get; set; }

        public int Swings { get; set; }
        public int SwingsHit { get; set; }
        public int Bandages { get; set; }
        public int Potions { get; set; }
        public int Spells { get; set; }

        /// <summary>Casts the side under test lost to damage. See LabBot.Damage.</summary>
        public int SpellsDisturbed { get; set; }

        /// <summary>Seconds the primary foe spent paralyzed or frozen.</summary>
        public double FoeParalyzedSeconds { get; set; }

        /// <summary>
        /// Casts, healing received and damage taken by source for the side under
        /// test, as "key=value;..." (LabBot.Breakdown). FoeBreakdown is the same
        /// for the other side.
        /// </summary>
        public string Breakdown { get; set; }

        public string FoeBreakdown { get; set; }

        /// <summary>
        /// Skill points fighting for each side that were not paid for out of the
        /// build budget: pets, summons and provoked monsters. This is the number
        /// the over-seven-hundred question is actually about.
        /// </summary>
        public int BorrowedPoints { get; set; }
        public int FoeBorrowedPoints { get; set; }

        public double MeanDistance { get; set; }
        public int TargetMisses { get; set; }
        public string Note { get; set; }

        public double DamageTakenPerSecond
        {
            get { return Seconds <= 0.0 ? 0.0 : DamageTaken / Seconds; }
        }

        public double DamageDealtPerSecond
        {
            get { return Seconds <= 0.0 ? 0.0 : DamageDealt / Seconds; }
        }

        /// <summary>Fraction of the health bar left. Negative outcomes report zero.</summary>
        public double HealthRemaining
        {
            get { return BotHitsMax <= 0 ? 0.0 : Math.Max(0.0, (double)BotHitsLeft / BotHitsMax); }
        }

        /// <summary>A win in which nothing ever landed on the player.</summary>
        public bool Untouched
        {
            get { return Outcome == LabOutcome.Win && DamageTaken == 0; }
        }
    }

    /// <summary>
    /// One fight, from spawn to teardown. Driven entirely by
    /// <see cref="CombatLab.Tick"/> so that nothing here races the world.
    ///
    /// Three shapes, one code path. A player-versus-monster trial is one side and
    /// a spawn list. A duel is two sides of one bot each. A gang fight is two
    /// sides of several. Keeping them on one path is deliberate: the alternative
    /// is three samplers, and a difference between two of them would read as a
    /// balance result rather than as the bookkeeping bug it was.
    /// </summary>
    public class LabTrial
    {
        private static int m_NextSerial;

        public int Serial { get; private set; }
        public LabTrialSpec Spec { get; private set; }
        public Arena Arena { get; private set; }

        /// <summary>Every bot in the trial, both teams.</summary>
        public List<LabSide> Sides { get; private set; }

        /// <summary>Convenience: the first side on the team under test.</summary>
        public LabSide A { get; private set; }

        /// <summary>The first side on the opposing team. Null when the foe is a spawn.</summary>
        public LabSide B { get; private set; }

        /// <summary>Convenience for the single-bot paths that predate teams.</summary>
        public LabBot Bot { get { return A == null ? null : A.Bot; } }

        public LabTactic Tactic { get { return A == null ? null : A.Tactic; } }

        public List<BaseCreature> Foes { get; private set; }

        /// <summary>Neutral creatures on nobody side, for a bard to borrow.</summary>
        public List<BaseCreature> Bystanders { get; private set; }

        /// <summary>Primary target of the side under test.</summary>
        public Mobile Foe { get; private set; }

        public bool Finished { get; private set; }
        public LabResult Result { get; private set; }

        // Every clock in this file is Core.TickCount, not DateTime.UtcNow. Under the
        // fast clock (see FastClock.cs) wall time keeps running while virtual time is
        // compressed, so a wall-clock timeout would be unreachable, a wall-clock flee
        // detector would never fire, and the reported duration would be the CPU cost of
        // the fight rather than its length. TickCount compresses with the combat it is
        // measuring, and reads identically when the fast clock is off.
        private long m_Started;
        private readonly Dictionary<Mobile, int> m_LastFoeHits = new Dictionary<Mobile, int>();
        private long m_LastCombatTime;
        private int m_Swings;
        private int m_SwingsLanded;
        private int m_SwingPendingTicks;
        private int m_BotHitsLow = int.MaxValue;
        private int m_BotStamLow = int.MaxValue;
        private long m_FoeHeldSince = -1;
        private long m_FoeHeldMs;
        private double m_DistanceSum;
        private int m_DistanceSamples;
        private int m_TeamDeaths;
        private int m_FoeDeaths;
        private bool m_EverFled;
        private long m_FledSince = -1;
        private long m_DisengagedSince = -1;
        private int m_PeakBorrowed;
        private int m_PeakFoeBorrowed;

        /// <summary>Live registry of everything the lab has put in the world.</summary>
        private static readonly HashSet<Mobile> m_Spawned = new HashSet<Mobile>();

        public LabTrial(LabTrialSpec spec, Arena arena)
        {
            Serial = ++m_NextSerial;
            Spec = spec;
            Arena = arena;
            Foes = new List<BaseCreature>();
            Bystanders = new List<BaseCreature>();
            Sides = new List<LabSide>();

            Result = new LabResult
            {
                Group = spec.Group,
                Template = spec.Template,
                Tactic = spec.Tactic,
                Foe = spec.Foe,
                FoeCount = spec.FoeCount,
                Outcome = LabOutcome.Running,

                // Carried into the row and into the aggregation key. A pet ladder
                // is swept on one matrix line, so leaving the pet out of the key
                // collapses a great hart and a dragon into a single cell with an
                // averaged win rate describing neither -- the same mistake the
                // team-size column was making.
                Pet = String.IsNullOrEmpty(spec.Pet) ? null : spec.Pet
                    + (String.IsNullOrEmpty(spec.Bystander) ? "" : "/" + spec.Bystander),
            };
        }

        public IEnumerable<LabSide> TeamA { get { return Sides.Where(s => s.Team == 1); } }
        public IEnumerable<LabSide> TeamB { get { return Sides.Where(s => s.Team == 2); } }

        /// <summary>
        /// Scratch list for the shuffled tick order. Reused so that driving a
        /// hundred and seventy concurrent trials at ten hertz does not allocate.
        /// </summary>
        private readonly List<LabSide> m_Order = new List<LabSide>();

        /// <summary>
        /// Ticks every side, in a different random order each time.
        ///
        /// Order is not a detail. Whoever acts first inside a tick engages first,
        /// swings first, and stays that half-tick ahead for the rest of the fight;
        /// across the five hundred ticks of a fifty-second duel that compounds into
        /// a decisive edge. Ticking the list in declaration order gave the side
        /// under test a systematic first-mover advantage, and the way it showed up
        /// was the one place it could not hide: identical build against identical
        /// build, where the answer has to be a coin flip. Melee mirrors came out
        /// 25-5 to side A. Every asymmetric cell in that matrix was carrying the
        /// same bias, invisibly, because there was nothing to compare it against.
        ///
        /// Shuffling also fixes the same problem inside a gang, where the member
        /// declared first would otherwise always land the opening blow of a focus
        /// fire.
        /// </summary>
        /// <summary>This trial's own stream, for draws that belong to no single character.</summary>
        public ActorRandom Rng
        {
            get { return m_Rng ?? (m_Rng = FastClock.TrialStream()); }
        }

        private ActorRandom m_Rng;

        private void TickSides()
        {
            m_Order.Clear();
            m_Order.AddRange(Sides);

            // Act order is the trial's decision, not any character's, so it draws from the
            // trial stream. On the global one it would be perturbed by every other fight
            // running at the same time -- and act order decides who swings first, so that
            // is not a cosmetic difference.
            using (RandomImpl.Using(Rng))
            {
                for (int i = m_Order.Count - 1; i > 0; --i)
                {
                    int j = Utility.Random(i + 1);

                    var swap = m_Order[i];
                    m_Order[i] = m_Order[j];
                    m_Order[j] = swap;
                }
            }

            foreach (var side in m_Order)
            {
                // Everything a tactic decides -- move, cast, bandage, quaff -- and every
                // skill check it triggers, charged to the character deciding it.
                using (side.Bot != null ? side.Bot.UsingRandom() : RandomImpl.Using(Rng))
                {
                    side.Tick();
                }
            }
        }

        // -- setup -----------------------------------------------------------

        public void Setup()
        {
            // Everything setup does -- placing bots on the arena floor, rolling their
            // gear, skilling spawns -- is the trial's doing, not any one character's,
            // and half of it happens before the characters exist to be charged for it.
            FastClock.SeedTrial();

            using (RandomImpl.Using(Rng))
            {
                SetupCore();
            }
        }

        private void SetupCore()
        {
            BuildTeam(Spec.Template, Spec.Tactic, Spec.TeamCount, 1);

            A = Sides.FirstOrDefault(s => s.Team == 1);

            if (A == null)
            {
                throw new ArgumentException("Trial has no side under test.");
            }

            Result.TeamSize = TeamA.Count();
            Result.BotHitsMax = TeamA.Sum(s => s.Bot.HitsMax);

            if (Spec.IsDuel)
            {
                // A duel is the same machinery with a second team instead of a
                // spawn: every half is a real PlayerMobile running a real tactic,
                // which is the only way to get PvP numbers that mean anything.
                BuildTeam(Spec.DuelTemplate, Spec.DuelTactic, Spec.FoeCount, 2);

                B = Sides.FirstOrDefault(s => s.Team == 2);

                if (B == null)
                {
                    throw new ArgumentException("Duel has no opposing side.");
                }

                Result.Foe = "@" + B.TemplateName + "/" + B.Tactic.Name;
                Result.FoeCount = TeamB.Count();
                Result.FoeHitsTotal = TeamB.Sum(s => s.Bot.HitsMax);
            }
            else
            {
                SpawnFoes();
            }

            SpawnPets(Spec.Pet, Spec.PetCount, 1);

            if (Spec.IsDuel)
            {
                SpawnPets(Spec.FoePet, Spec.FoePetCount, 2);
            }

            SpawnBystanders();

            AssignTargets();

            // Pin every combatant's stream to this trial's ordinal rather than leaving it
            // on the serial default. Serials are handed out in creation order, so they
            // shift with whatever ran before; an ordinal does not, which is the difference
            // between a fight that is merely isolated and one that can be replayed.
            FastClock.SeedCombatants(Sides);

            foreach (var side in Sides)
            {
                side.Tactic.Setup(side);
            }

            m_Started = Core.TickCount;
            m_LastCombatTime = A.Bot.NextCombatTime;
        }

        /// <summary>
        /// Builds one team. <c>a+b</c> is a mixed roster and count multiplies the
        /// whole roster, so <c>noob-swords+noob-mage</c> at three is three of each.
        /// </summary>
        private void BuildTeam(string roster, string tacticOverride, int count, int team)
        {
            var names = (roster ?? "").Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);

            if (names.Length == 0)
            {
                throw new ArgumentException("Empty team roster.");
            }

            var slots = new List<string>();

            foreach (var raw in names)
            {
                for (int i = 0; i < Math.Max(1, count); ++i)
                {
                    slots.Add(raw.Trim());
                }
            }

            int total = slots.Count;

            for (int index = 0; index < total; ++index)
            {
                // Spread the team along its own start arc, on its own side of the
                // arena, so the two gangs start apart rather than interleaved.
                double sweep = total <= 1 ? 0.0 : (Math.PI * index) / (total - 1) - (Math.PI / 2.0);
                double facing = team == 1 ? Math.PI : 0.0;

                int dx = (int)Math.Round(Math.Cos(facing + sweep) * Spec.StartDistance);
                int dy = (int)Math.Round(Math.Sin(facing + sweep) * Spec.StartDistance);

                var where = Arena.Clamp(Arena.PointAt(dx, dy));

                Sides.Add(BuildSide(slots[index], tacticOverride, Sides.Count + 1, team, where));
            }
        }

        private LabSide BuildSide(string templateName, string tacticName, int serial, int team, Point3D where)
        {
            // "template/tactic" on a roster member overrides the line tactic, so a
            // mixed gang can have its mage cast while its warriors swing.
            var slash = templateName.IndexOf('/');

            if (slash > 0)
            {
                tacticName = templateName.Substring(slash + 1);
                templateName = templateName.Substring(0, slash);
            }

            var template = LabTemplate.Find(templateName);

            if (template == null)
            {
                throw new ArgumentException("No such template: " + templateName);
            }

            var name = String.IsNullOrEmpty(tacticName) ? template.DefaultTactic : tacticName;
            var tactic = LabTactic.Create(name);

            if (tactic == null)
            {
                throw new ArgumentException("No such tactic: " + name);
            }

            var side = new LabSide(this)
            {
                Serial = serial,
                Team = team,
                Tactic = tactic,
                TemplateName = template.Name,
            };

            var bot = new LabBot();
            bot.Trial = this;
            bot.Side = side;
            side.Bot = bot;

            m_Spawned.Add(bot);

            bot.MoveToWorld(where, Arena.Map);
            template.Apply(bot);

            m_LastFoeHits[bot] = bot.Hits;

            return side;
        }

        /// <summary>
        /// Tames creatures to a side.
        ///
        /// Set up directly rather than through the Taming skill, because what is
        /// under test is the pet fighting, not the roll to acquire it. The creature
        /// keeps every one of its own skills, which is the entire point.
        /// </summary>
        private void SpawnPets(string types, int count, int team)
        {
            if (String.IsNullOrEmpty(types))
            {
                return;
            }

            var owner = Sides.FirstOrDefault(s => s.Team == team);

            if (owner == null)
            {
                return;
            }

            foreach (var raw in types.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var typeName = raw.Trim();
                var type = ScriptCompiler.FindTypeByName(typeName);

                if (type == null)
                {
                    throw new ArgumentException("No such creature type for pet: " + typeName);
                }

                for (int i = 0; i < Math.Max(1, count); ++i)
                {
                    var bc = Construct(type);

                    bc.Controlled = true;
                    bc.ControlMaster = owner.Bot;
                    bc.ControlOrder = OrderType.Attack;
                    bc.Loyalty = BaseCreature.MaxLoyalty;

                    int dx = owner.Bot.X - Arena.Center.X;
                    int dy = owner.Bot.Y - Arena.Center.Y;

                    var p = Arena.Clamp(Arena.PointAt(dx, dy));

                    bc.MoveToWorld(p, Arena.Map);
                    bc.RangeHome = Arena.Radius;
                    bc.Home = Arena.Center;

                    m_Spawned.Add(bc);
                    owner.Minions.Add(bc);
                    m_LastFoeHits[bc] = bc.Hits;
                }
            }
        }

        /// <summary>
        /// Puts neutral creatures in the arena.
        ///
        /// Deliberately not hostile to anybody at spawn. A bystander that attacks
        /// on sight is a third combatant and measures something else entirely; what
        /// a bard needs is a monster standing there minding its own business.
        /// </summary>
        private void SpawnBystanders()
        {
            if (String.IsNullOrEmpty(Spec.Bystander))
            {
                return;
            }

            foreach (var raw in Spec.Bystander.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var typeName = raw.Trim();
                var type = ScriptCompiler.FindTypeByName(typeName);

                if (type == null)
                {
                    throw new ArgumentException("No such creature type for bystander: " + typeName);
                }

                for (int i = 0; i < Math.Max(1, Spec.BystanderCount); ++i)
                {
                    var bc = Construct(type);

                    ApplyAIOverride(bc);

                    // Off to one side, so a duel does not open inside its reach.
                    var p = Arena.Clamp(Arena.PointAt(0, Spec.StartDistance + 2 + i));

                    bc.MoveToWorld(p, Arena.Map);
                    bc.RangeHome = Arena.Radius;
                    bc.Home = Arena.Center;

                    m_Spawned.Add(bc);
                    Bystanders.Add(bc);
                    m_LastFoeHits[bc] = bc.Hits;

                    foreach (var side in Sides)
                    {
                        side.Bystanders.Add(bc);
                    }
                }
            }
        }

        private static BaseCreature Construct(Type type)
        {
            object o;

            try
            {
                o = Activator.CreateInstance(type);
            }
            catch (Exception ex)
            {
                throw new ArgumentException(
                    "Cannot construct " + type.Name + " with a parameterless constructor.", ex);
            }

            var bc = o as BaseCreature;

            if (bc == null)
            {
                var m = o as Mobile;

                if (m != null)
                {
                    m.Delete();
                }

                throw new ArgumentException(type.Name + " is not a BaseCreature.");
            }

            return bc;
        }

        private void SpawnFoes()
        {
            // "Troll+Lich" is a mixed pull: one of each, and count multiplies the
            // whole group. Mixed groups are where real difficulty lives -- a melee
            // spawn that can be kited for free stops being free the moment
            // something standing behind it can answer at range -- and a single-type
            // count= cannot express that at all.
            var names = Spec.Foe.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            var types = new List<Type>();

            foreach (var raw in names)
            {
                var name = raw.Trim();
                var t = ScriptCompiler.FindTypeByName(name);

                if (t == null)
                {
                    throw new ArgumentException("No such creature type: " + name);
                }

                types.Add(t);
            }

            // Flatten to one spawn per slot, so the placement arc below is a single
            // loop over the whole group rather than a nest that has to track two
            // counters to space three Trolls and a Lich evenly.
            var slots = new List<Type>();

            foreach (var type in types)
            {
                for (int i = 0; i < Math.Max(1, Spec.FoeCount); ++i)
                {
                    slots.Add(type);
                }
            }

            int total = slots.Count;

            for (int index = 0; index < total; ++index)
            {
                var bc = Construct(slots[index]);

                // Spread the whole group around the start arc so they do not stack.
                double angle = (2.0 * Math.PI * index) / Math.Max(1, total);
                int dx = (int)Math.Round(Math.Cos(angle) * Spec.StartDistance);
                int dy = (int)Math.Round(Math.Sin(angle) * Spec.StartDistance);

                var p = Arena.Clamp(Arena.PointAt(dx, dy));

                ApplyAIOverride(bc);

                bc.MoveToWorld(p, Arena.Map);

                // Never let a test spawn wander into the rest of the shard.
                bc.RangeHome = Arena.Radius;
                bc.Home = Arena.Center;

                m_Spawned.Add(bc);
                Foes.Add(bc);

                m_LastFoeHits[bc] = bc.Hits;
                Result.FoeHitsTotal += bc.HitsMax;

                bc.Combatant = A.Bot;

                if (bc.AIObject != null)
                {
                    bc.AIObject.Action = ActionType.Combat;
                }
            }
        }

        /// <summary>
        /// AI substitutions applied to freshly spawned lab foes.
        ///
        /// Set from the control channel (<c>ai Troll AI_Mage</c>). Repointing the
        /// live world is not enough for a batch, because every trial constructs its
        /// own spawn and gets whatever the constructor asked for -- so the override
        /// has to be re-applied at spawn. This is what makes "would this fight be
        /// different if the thing could answer at range" a question the rig can
        /// answer in a couple of minutes rather than a content pass.
        /// </summary>
        public static readonly Dictionary<string, AIType> AIOverrides =
            new Dictionary<string, AIType>(StringComparer.OrdinalIgnoreCase);

        private void ApplyAIOverride(BaseCreature bc)
        {
            if (AIOverrides.Count == 0)
            {
                return;
            }

            AIType ai;

            if (AIOverrides.TryGetValue(bc.GetType().Name, out ai) && bc.AI != ai)
            {
                bc.AI = ai;
            }
        }

        // -- targeting -------------------------------------------------------

        /// <summary>Everything hostile to a given side, bots and creatures alike.</summary>
        private IEnumerable<Mobile> EnemiesOf(LabSide side)
        {
            foreach (var other in Sides)
            {
                if (other.Team == side.Team || other.Bot == null || other.Bot.Deleted || !other.Bot.Alive)
                {
                    continue;
                }

                yield return other.Bot;

                foreach (var minion in other.Minions)
                {
                    if (minion != null && !minion.Deleted && minion.Alive)
                    {
                        yield return minion;
                    }
                }
            }

            if (side.Team == 1)
            {
                foreach (var bc in Foes)
                {
                    if (bc != null && !bc.Deleted && bc.Alive)
                    {
                        yield return bc;
                    }
                }
            }
        }

        /// <summary>
        /// Points every side at something to fight.
        ///
        /// Focus fire is the default because it is what a co-ordinated group does
        /// and because the alternative silently halves a gang damage output: five
        /// attackers spread over five targets kill nobody for four times as long,
        /// during which every one of them is healing. The lowest health fraction is
        /// picked rather than the nearest so that the group finishes what it starts.
        /// </summary>
        private void AssignTargets()
        {
            foreach (var side in Sides)
            {
                if (!side.Alive)
                {
                    continue;
                }

                side.Foe = Spec.Focus ? WeakestEnemy(side) : NearestEnemy(side);
            }

            Foe = A == null ? null : A.Foe;
        }

        private Mobile WeakestEnemy(LabSide side)
        {
            Mobile best = null;
            double bestScore = double.MaxValue;

            foreach (var enemy in EnemiesOf(side))
            {
                // Health remaining as a fraction, not absolute: a gang should finish
                // the bot that is nearly down, not the one with the smallest bar.
                double score = enemy.HitsMax <= 0 ? 1.0 : (double)enemy.Hits / enemy.HitsMax;

                if (score < bestScore)
                {
                    bestScore = score;
                    best = enemy;
                }
            }

            return best;
        }

        private Mobile NearestEnemy(LabSide side)
        {
            Mobile best = null;
            double bestDist = double.MaxValue;

            foreach (var enemy in EnemiesOf(side))
            {
                double d = side.Bot.GetDistanceToSqrt(enemy);

                if (d < bestDist)
                {
                    bestDist = d;
                    best = enemy;
                }
            }

            return best;
        }

        /// <summary>Everything this trial samples health from.</summary>
        private IEnumerable<Mobile> Targets
        {
            get
            {
                foreach (var side in Sides)
                {
                    if (side.Team == 1)
                    {
                        continue;
                    }

                    if (side.Bot != null)
                    {
                        yield return side.Bot;
                    }

                    foreach (var minion in side.Minions)
                    {
                        if (minion != null)
                        {
                            yield return minion;
                        }
                    }
                }

                foreach (var bc in Foes)
                {
                    yield return bc;
                }
            }
        }

        public TimeSpan EffectiveTimeout
        {
            get { return Spec.Timeout > TimeSpan.Zero ? Spec.Timeout : CombatLab.TrialTimeout; }
        }

        /// <summary>
        /// When the last bot on the side under test died, or -1 while one lives.
        ///
        /// Death used to end the trial on the spot, which quietly prejudged every
        /// question about summons and pets: a mage whose vortex was three seconds
        /// from finishing a warrior scored a clean loss, and the creature that
        /// would have finished it was torn down with the arena. Anything that
        /// fights on after its owner falls needs those seconds to land.
        /// </summary>
        private long m_TeamDeadSince = -1;

        /// <summary>How long a fallen side's minions get to finish the job.</summary>
        private static readonly TimeSpan MinionGrace = TimeSpan.FromSeconds(30.0);

        // -- drive -----------------------------------------------------------

        public void Tick()
        {
            if (Finished)
            {
                return;
            }

            if (A == null || A.Bot == null || A.Bot.Deleted)
            {
                Conclude(LabOutcome.Fault, "bot vanished");
                return;
            }

            Sample();

            if (!TeamA.Any(s => s.Alive))
            {
                bool foeDown = Spec.IsDuel ? !TeamB.Any(s => s.Alive) : Foe == null;

                if (foeDown)
                {
                    Conclude(LabOutcome.Draw, "both sides died");
                    return;
                }

                if (m_TeamDeadSince < 0)
                {
                    m_TeamDeadSince = Core.TickCount;
                }

                // Summons and pets keep their own AI and keep swinging. Give them
                // a bounded window to convert the fight before calling it.
                int standing = TeamA.Sum(s => s.Minions.Count(m => m != null && !m.Deleted && m.Alive));

                if (standing > 0 && Core.TickCount - m_TeamDeadSince < MinionGrace.TotalMilliseconds)
                {
                    return;
                }

                Conclude(LabOutcome.Loss, null);
                return;
            }

            if (Spec.IsDuel)
            {
                if (!TeamB.Any(s => s.Alive))
                {
                    Conclude(LabOutcome.Win, null);
                    return;
                }

                AssignTargets();

                if (Core.TickCount - m_Started > EffectiveTimeout.TotalMilliseconds)
                {
                    Conclude(LabOutcome.Timeout, "duel unresolved");
                    return;
                }

                TickSides();

                return;
            }

            AssignTargets();

            if (Foe == null)
            {
                Conclude(LabOutcome.Win, null);
                return;
            }

            if (Core.TickCount - m_Started > EffectiveTimeout.TotalMilliseconds)
            {
                Conclude(LabOutcome.Timeout, m_EverFled ? "foe fled" : null);
                return;
            }

            // Several spawns rout below a health threshold and simply leave. That
            // is a real behaviour and worth recording, but once it happens the
            // fight is over in every sense except the bookkeeping -- so end it
            // rather than burn the rest of the timeout watching an empty field.
            if (!Arena.Contains(Foe))
            {
                m_EverFled = true;

                if (m_FledSince < 0)
                {
                    m_FledSince = Core.TickCount;
                }
                else if (Core.TickCount - m_FledSince > 8000)
                {
                    Conclude(LabOutcome.Timeout, "foe fled");
                    return;
                }
            }
            else
            {
                m_FledSince = -1;
            }

            KeepFoesEngaged();

            TickSides();
        }

        /// <summary>
        /// Reads the fight. Damage is taken from health deltas rather than hooked
        /// at the damage call, so it works for every spawn without subclassing any
        /// of them -- at the cost of missing damage that regeneration heals back
        /// inside one tick, which at 100ms is nothing.
        /// </summary>
        private void Sample()
        {
            if (A.Bot.Hits < m_BotHitsLow)
            {
                m_BotHitsLow = A.Bot.Hits;
            }

            if (A.Bot.Stam < m_BotStamLow)
            {
                m_BotStamLow = A.Bot.Stam;
            }

            // Paralysis is sampled rather than hooked: nothing on Mobile announces it
            // ending, and damage clears it silently (Mobile.Damage).
            bool held = Foe != null && (Foe.Paralyzed || Foe.Frozen);
            
            if (held && m_FoeHeldSince < 0)
            {
                m_FoeHeldSince = Core.TickCount;
            }
            else if (!held && m_FoeHeldSince >= 0)
            {
                m_FoeHeldMs += Core.TickCount - m_FoeHeldSince;
                m_FoeHeldSince = -1;
            }

            // Borrowed skill is sampled at its peak rather than at the end, because
            // summons expire and pets die: reading it during teardown would report
            // zero for the build whose whole advantage was that it had four
            // creatures out at the halfway mark.
            foreach (var side in Sides)
            {
                side.PruneMinions();

                int points = (int)side.BorrowedPoints;

                if (side.Team == 1)
                {
                    if (points > m_PeakBorrowed)
                    {
                        m_PeakBorrowed = points;
                    }
                }
                else if (points > m_PeakFoeBorrowed)
                {
                    m_PeakFoeBorrowed = points;
                }
            }

            int dealtThisTick = 0;

            foreach (var bc in Targets)
            {
                if (bc == null)
                {
                    continue;
                }

                int last;

                if (!m_LastFoeHits.TryGetValue(bc, out last))
                {
                    // A summon that appeared mid-fight. Start tracking it from now
                    // rather than crediting its whole bar as damage dealt.
                    m_LastFoeHits[bc] = bc.Deleted || !bc.Alive ? 0 : bc.Hits;
                    continue;
                }

                // A dead BaseCreature is deleted in the same call that kills it, so
                // the killing blow is never visible as a health delta. Credit
                // whatever it was still carrying, or every kill under-reports the
                // player by most of one swing.
                int now = (bc.Deleted || !bc.Alive) ? 0 : bc.Hits;

                if (now < last)
                {
                    dealtThisTick += last - now;
                }

                m_LastFoeHits[bc] = now;
            }

            Result.DamageDealt += dealtThisTick;

            // The swing timer only ever moves forward when a swing is thrown.
            if (A.Bot.NextCombatTime != m_LastCombatTime)
            {
                if (A.Bot.NextCombatTime > m_LastCombatTime)
                {
                    ++m_Swings;
                    m_SwingPendingTicks = 2;
                }

                m_LastCombatTime = A.Bot.NextCombatTime;
            }

            // Hit rate is inferred, not hooked: OnGaveMeleeAttack is a BaseCreature
            // method, so a player attacker raises nothing. A swing followed by foe
            // damage inside two ticks is counted as a landed blow. At 100ms against
            // swing intervals of a second or more the ambiguity is small, and it is
            // only ever used as a sanity check on the damage totals.
            //
            // It is only meaningful on a one-versus-one row. In a gang fight several
            // attackers share one damage stream, so the attribution is guesswork and
            // the report should not be read for it.
            if (m_SwingPendingTicks > 0)
            {
                if (dealtThisTick > 0)
                {
                    ++m_SwingsLanded;
                    m_SwingPendingTicks = 0;
                }
                else
                {
                    --m_SwingPendingTicks;
                }
            }

            if (Foe != null)
            {
                m_DistanceSum += A.Bot.GetDistanceToSqrt(Foe);
                ++m_DistanceSamples;
            }
        }

        /// <summary>
        /// Re-aggros anything that lost interest.
        ///
        /// Without this the lab would silently measure leash and aggro-drop
        /// behaviour instead of combat. Those are worth measuring -- but on
        /// purpose, and separately.
        /// </summary>
        private void KeepFoesEngaged()
        {
            bool anyEngaged = false;

            foreach (var bc in Foes)
            {
                if (bc == null || bc.Deleted || !bc.Alive)
                {
                    continue;
                }

                if (bc.Combatant != null)
                {
                    anyEngaged = true;
                    continue;
                }

                if (!Spec.Reengage)
                {
                    continue;
                }

                bc.Combatant = NearestTeamMember(bc);

                if (bc.AIObject != null)
                {
                    bc.AIObject.Action = ActionType.Combat;
                }

                anyEngaged = true;
            }

            if (Spec.Reengage)
            {
                return;
            }

            // Disengage is the thing under test, so it ends the trial rather than
            // being papered over. Held for a few seconds because AI actions flicker
            // through Wander between attacks.
            if (anyEngaged)
            {
                m_DisengagedSince = -1;
            }
            else if (m_DisengagedSince < 0)
            {
                m_DisengagedSince = Core.TickCount;
            }
            else if (Core.TickCount - m_DisengagedSince > 5000)
            {
                Conclude(LabOutcome.Timeout, "foe disengaged");
            }
        }

        private Mobile NearestTeamMember(Mobile from)
        {
            Mobile best = null;
            double bestDist = double.MaxValue;

            foreach (var side in TeamA)
            {
                if (!side.Alive)
                {
                    continue;
                }

                double d = from.GetDistanceToSqrt(side.Bot);

                if (d < bestDist)
                {
                    bestDist = d;
                    best = side.Bot;
                }
            }

            return best;
        }

        public void NoteBotDeath(LabBot who)
        {
            if (who == null || who.Side == null)
            {
                return;
            }

            if (who.Side.Team == 1)
            {
                ++m_TeamDeaths;
            }
            else
            {
                ++m_FoeDeaths;
            }
        }

        // -- finish ----------------------------------------------------------

        private void Conclude(LabOutcome outcome, string note)
        {
            Result.Outcome = outcome;
            Result.Seconds = (Core.TickCount - m_Started) / 1000.0;
            Result.Note = note;

            Result.TeamDeaths = m_TeamDeaths;
            Result.FoeDeaths = m_FoeDeaths;
            Result.BorrowedPoints = m_PeakBorrowed;
            Result.FoeBorrowedPoints = m_PeakFoeBorrowed;

            // Team totals, not just the first bot. A gang that wins by losing four
            // of five members has not won the way a single-bot row would read.
            int taken = 0, bandages = 0, potions = 0, spells = 0, misses = 0, hitsLeft = 0, disturbed = 0;

            foreach (var side in TeamA)
            {
                var bot = side.Bot;

                if (bot == null || bot.Deleted)
                {
                    continue;
                }

                taken += bot.DamageTaken;
                bandages += bot.BandagesUsed;
                potions += bot.PotionsUsed;
                spells += bot.SpellsCast;
                disturbed += bot.SpellsDisturbed;
                misses += bot.TargetMisses;
                hitsLeft += Math.Max(0, bot.Hits);
            }

            Result.DamageTaken = taken;
            Result.Bandages = bandages;
            Result.Potions = potions;
            Result.Spells = spells;
            Result.SpellsDisturbed = disturbed;
            Result.Breakdown = LabBot.Describe(TeamA);
            Result.FoeBreakdown = LabBot.Describe(TeamB);

            if (m_FoeHeldSince >= 0)
            {
                m_FoeHeldMs += Core.TickCount - m_FoeHeldSince;
                m_FoeHeldSince = -1;
            }

            Result.FoeParalyzedSeconds = m_FoeHeldMs / 1000.0;
            Result.TargetMisses = misses;
            Result.BotHitsLeft = hitsLeft;

            Result.BotHitsLow = m_BotHitsLow == int.MaxValue ? Result.BotHitsMax : Math.Max(0, m_BotHitsLow);
            Result.BotStamLow = m_BotStamLow == int.MaxValue ? 0 : Math.Max(0, m_BotStamLow);

            Result.Swings = m_Swings;
            Result.SwingsHit = m_SwingsLanded;

            // A bot that was supposed to be fighting and never scratched anything is
            // almost always a broken template rather than a balance result -- no
            // ammunition, no reagents, an unequippable weapon. Say so in the row,
            // because on its own it reads exactly like a legitimate hard loss.
            if (Tactic != null && Tactic.Attacks && Result.DamageDealt == 0
                && outcome != LabOutcome.Fault && String.IsNullOrEmpty(Result.Note))
            {
                Result.Note = "SUSPECT: dealt no damage";
            }

            Result.MeanDistance = m_DistanceSamples == 0 ? 0.0 : m_DistanceSum / m_DistanceSamples;

            Finished = true;
        }

        public void Fault(Exception ex)
        {
            if (!Finished)
            {
                Conclude(LabOutcome.Fault, ex == null ? "fault" : ex.GetType().Name + ": " + ex.Message);
            }
        }

        public void Abort()
        {
            if (!Finished)
            {
                Conclude(LabOutcome.Fault, "aborted");
            }
        }

        public void Teardown()
        {
            foreach (var side in Sides)
            {
                var bot = side.Bot;

                if (bot != null)
                {
                    bot.Trial = null;

                    var mount = bot.Mount;

                    if (mount != null)
                    {
                        mount.Rider = null;

                        var mob = mount as Mobile;

                        if (mob != null)
                        {
                            m_Spawned.Remove(mob);
                            mob.Delete();
                        }
                    }

                    m_Spawned.Remove(bot);
                    bot.Delete();
                    side.Bot = null;
                }

                // Summons and pets outlive their owner. A tamed dragon left behind
                // by a torn-down trial is a dragon loose on the live shard.
                foreach (var minion in side.Minions)
                {
                    if (minion != null)
                    {
                        m_Spawned.Remove(minion);

                        if (!minion.Deleted)
                        {
                            minion.Delete();
                        }
                    }
                }

                side.Minions.Clear();
                side.Bystanders.Clear();
            }

            Sides.Clear();
            A = null;
            B = null;

            foreach (var bc in Foes.Concat(Bystanders))
            {
                if (bc != null)
                {
                    m_Spawned.Remove(bc);

                    if (!bc.Deleted)
                    {
                        bc.Delete();
                    }
                }
            }

            Foes.Clear();
            Bystanders.Clear();

            ClearArenaLitter();

            ArenaPool.Release(Arena);
        }

        /// <summary>
        /// Corpses, loot and dropped reagents survive their owner. Left alone they
        /// accumulate across a few hundred trials and start costing real time in
        /// the item enumerations every spawn does.
        /// </summary>
        private void ClearArenaLitter()
        {
            if (Arena == null || Arena.Map == null)
            {
                return;
            }

            var eable = Arena.Map.GetItemsInRange(Arena.Center, Arena.Radius + 2);
            var doomed = new List<Item>();

            foreach (Item item in eable)
            {
                if (item is Corpse || item.Parent == null)
                {
                    doomed.Add(item);
                }
            }

            eable.Free();

            foreach (var item in doomed)
            {
                item.Delete();
            }
        }

        /// <summary>
        /// Is this mobile lab litter? Used by the startup sweep, which runs after a
        /// crash when the live registry is gone, so it falls back to geography: the
        /// arena grid is a dedicated patch of map that nothing else should be on.
        ///
        /// Controlled creatures used to be excluded here on the grounds that a pet
        /// belongs to somebody. That is no longer safe: the lab now tames its own,
        /// so a crash mid-trial can leave a controlled dragon standing in an arena
        /// with a dead owner, and excluding it would strand the thing permanently.
        /// The geography test is what makes this sound -- nothing that is not the
        /// lab has any business on the arena grid.
        /// </summary>
        public static bool IsLabSpawn(Mobile m)
        {
            if (m == null || m.Deleted)
            {
                return false;
            }

            if (m_Spawned.Contains(m))
            {
                return true;
            }

            var bc = m as BaseCreature;

            if (bc == null || bc.Map != CombatLab.ArenaMap || bc.Spawner != null)
            {
                return false;
            }

            var o = CombatLab.ArenaSearchOrigin;

            return bc.X >= o.X && bc.X < o.X + CombatLab.ArenaSearchWidth
                && bc.Y >= o.Y && bc.Y < o.Y + CombatLab.ArenaSearchHeight;
        }
    }
}
