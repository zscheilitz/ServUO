using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Server.Items;
using Server.Mobiles;
using Server.Spells;
using Server.Spells.First;
using Server.Spells.Second;
using Server.Spells.Third;
using Server.Spells.Fourth;
using Server.Spells.Fifth;
using Server.Spells.Sixth;
using Server.Spells.Seventh;

namespace Server.Custom.Combat
{
    /// <summary>
    /// One duellist driven by an external policy instead of a script.
    ///
    /// The agent owns the encoding in both directions: it flattens a LabSide into
    /// the observation vector, and it turns an integer back into a game action.
    /// Keeping both halves in one type is what makes the mask trustworthy -- the
    /// legality test and the thing it authorises are written next to each other,
    /// so they cannot drift into disagreeing about what "can cast" means.
    ///
    /// Field order is defined by OBS_FIELDS in ml/uoduel/protocol.py and must
    /// match it exactly. Order is the contract; names exist only for humans.
    /// </summary>
    public class RlAgent
    {
        // The body under the policy: a bot on its side, or a creature
        // (RlBody.cs, RlCreature.cs). Everything below reads and acts through
        // it; the few verbs only a bot has ask m_Body.Bot and are masked off
        // for anything else.
        private readonly RlBody m_Body;

        // Not readonly: a random body (RlBuilds) puts its roll on the id at
        // the bell, before the first observation carries it out.
        private string m_Id;

        // -- the party, protocol 16 ------------------------------------------
        //
        // The target is the agent's: the trial's pick (LabTrial.AssignTargets,
        // the weakest enemy) when the fight opens and again when the target
        // falls, and whatever the target_* verbs chose in between. It sticks.
        // The trial re-reads the weakest enemy every tick, which in a party
        // fight flaps between two bars at once, and everything downstream --
        // the foe watched, the health differenced for the shaping, the motion
        // -- follows the target and starts over when it changes, so that a
        // switch is never read as the old foe leaping or healing.
        private Mobile m_Target;
        private Mobile m_FoeRef;

        // Not Int64.MinValue: the cooldown test subtracts it from the tick
        // count, which wrapped negative and read every bark as too soon --
        // the barks were never legal in the first three fleet runs, and
        // their rows never saw a gradient.
        private long m_LastBarkTick = Int64.MinValue / 4;
        private long m_LastRetargetTick = Int64.MinValue / 4;

        // The world's swing hold: the swing time advancing is the swing.
        private long m_LastNextCombat;
        private long m_HoldUntil;
        private int m_PartySize = 1;
        private int m_FoeCount = 1;

        /// <summary>The last few things said within earshot, newest first (RlParty).</summary>
        private readonly RlBark[] m_Heard = new RlBark[RlParty.HeardSlots];

        /// <summary>Whether the terminal step has gone out on the wire; RlBridge.Finish reads it.</summary>
        public bool Reported { get; private set; }

        // Fallen while the trial goes on (protocol 16): the death charged,
        // the body watching -- hold the only legal verb, nothing read off
        // the fight -- until the side's verdict at the end.
        private bool m_Dead;
        private long m_DeathTick;

        public bool Dead { get { return m_Dead; } }

        private double m_PrevSelfHp = 1.0;
        private double m_PrevFoeHp = 1.0;
        private double m_PendingReward;

        // The motive (protocol 17): what this body is for in this fight, as
        // kill and survive weights summing to one. Dealt at the bell in the
        // lab (RlBridge.DrawMotive), set each tick by the world's rule for
        // the body's kind (RlWorld). Observed, and the reward's weights:
        // twice the kill weight on the kill half, twice the survive weight
        // on the survive half, so 0.5/0.5 is the duel reward exactly, 1/0
        // is a body that pays nothing for dying and everything for a draw,
        // 0/1 one that pays nothing for a draw and everything for dying.
        private double m_Kill = 0.5;
        private double m_Survive = 0.5;
        private long m_ClockTick;

        // Protocol 19: whether the spell being cast, or held, is one of the
        // cast_*_ally verbs, so its cursor lands on the ally chosen as it
        // opens rather than on the caster; and (protocol 20) which ally
        // slot the verb named, or -1 for the worst-hurt rule.
        private bool m_AllyCast;
        private int m_AllySlot = -1;

        public double Kill { get { return m_Kill; } }
        public double Survive { get { return m_Survive; } }

        /// <summary>The scripted layer's pair for this body; normalised, and nothing at all when both are zero.</summary>
        public void SetOdds(double kill, double survive)
        {
            double sum = kill + survive;

            if (sum <= 0.0 || kill < 0.0 || survive < 0.0)
            {
                return;
            }

            m_Kill = kill / sum;
            m_Survive = survive / sum;
        }
        private int m_LastAction;
        private bool m_Done;
        private bool m_Started;
        private long m_StartTick;

        // Rate fields are per-observation deltas rather than per-second, because
        // the drive interval is fixed and a policy only ever sees them at that
        // cadence. Dividing by a wall-clock second would just scale the number.
        private double m_SelfHpRate;
        private double m_FoeHpRate;

        // Relative motion, protocol 3. Everything else about position is a
        // snapshot -- distance, dx, dy -- so three situations that demand
        // opposite actions are a single observation to the policy: a foe at four
        // tiles closing, one at four tiles fleeing, and one at four tiles
        // standing still. Against anything that has to be chased that is the
        // whole fight, and the evidence says it was: on the current combat code
        // the policy loses gm-alchy 26-96, gm-bowman 26-88 and gm-archer 29-89
        // while beating the same scripted tactic against every pure melee
        // template, and it takes roughly twice the damage in exactly the cells
        // it loses. Its mean engagement distance is 2.96 tiles against the
        // script's 1.80.
        //
        // Sampled per decision rather than per tick, like the health rates
        // above, because that is the only cadence the policy ever sees. At skip
        // 5 that is 500ms, over which a running mobile covers one to two tiles,
        // so the signal is large -- it was simply not being sent.
        private double m_PrevDist = -1.0;
        private Point3D m_PrevFoeLoc = Point3D.Zero;
        private double m_CloseRate;
        private double m_FoeMoveRate;

        // -- foe history, protocol 8 -----------------------------------------
        //
        // The policy has no memory: a two-layer MLP over the current vector,
        // nothing carried between decisions. Its own timers arrive as fractions
        // to ready, so it never has to remember that it swung; the foe's did not
        // arrive at all. It could see the foe casting and the foe's cursor, and
        // not that the foe swung a second ago and cannot again for three -- in
        // melee that gap is the whole opening, and a human reads it off the
        // swing animation without thinking.
        //
        // So the tactic keeps a short log of what the foe was seen to do, sampled
        // every lab tick from public state the way a player reads the screen: a
        // swing is an animation, a cast is words of power, the cast ending is the
        // bolt arriving or the fizzle, a potion is a bottle raised, a bandage is
        // a wrap begun. Nothing here is a number the foe's client would hide.
        // The four most recent, newest first, each with what it was and how long
        // ago. Skills, hidden timers and the foe's own mask stay hidden.
        private const int HistorySlots = 4;
        private const int HistoryWidth = 8;            // six kinds, a detail, an age
        private const double HistoryHorizon = 10000.0; // ms; older reads as "long ago"

        private enum FoeEvent { None, Swing, CastHarm, CastSelf, Release, Potion, Bandage }

        private readonly FoeEvent[] m_HistKind = new FoeEvent[HistorySlots];
        private readonly double[] m_HistDetail = new double[HistorySlots];
        private readonly long[] m_HistTick = new long[HistorySlots];

        private bool m_WatchStarted;
        private long m_FoeNextCombat;
        private ISpell m_FoeSpell;
        private bool m_FoeBandaging;
        private int m_FoeHeal, m_FoeCure, m_FoeRefresh, m_FoeExpl;

        /// <summary>
        /// Reads the foe once per lab tick and logs anything that changed.
        ///
        /// Per tick rather than per decision so that an event's age is right to
        /// a tenth of a second instead of a half, and so that a swing and a
        /// potion in the same window are two events, not one. The first call
        /// only takes baselines: a foe who arrives mid-cast has not just begun
        /// one.
        /// </summary>
        public void Watch()
        {
            var foe = m_Body.Foe;

            if (foe == null || foe.Deleted)
            {
                return;
            }

            long nextCombat = foe.NextCombatTime;
            var spell = foe.Spell;
            bool bandaging = BandageContext.GetContext(foe) != null;
            int heal = 0, cure = 0, refresh = 0, expl = 0;
            var pack = foe.Backpack;

            if (pack != null)
            {
                TallyFoe(pack, ref heal, ref cure, ref refresh, ref expl);
            }

            if (m_WatchStarted)
            {
                // The core sets NextCombatTime only when a swing actually
                // happens -- in range, in line of sight -- so a change is a
                // swing, and the new value is when the next one can come.
                if (nextCombat != m_FoeNextCombat && nextCombat - Core.TickCount > 0)
                {
                    Record(FoeEvent.Swing, 0.0);
                }

                if (!ReferenceEquals(spell, m_FoeSpell))
                {
                    var was = m_FoeSpell as Spell;
                    var now = spell as Spell;

                    if (was != null)
                    {
                        Record(FoeEvent.Release, CircleOf(was));
                    }

                    if (now != null)
                    {
                        int a = RlActions.ForSpell(now);

                        Record(a >= 18 && a < 29 ? FoeEvent.CastHarm : FoeEvent.CastSelf, CircleOf(now));
                    }
                }

                if (bandaging && !m_FoeBandaging)
                {
                    Record(FoeEvent.Bandage, 0.0);
                }

                // A bottle that left the pack was drunk or thrown; which shelf it
                // came off is the detail.
                if (heal < m_FoeHeal) Record(FoeEvent.Potion, 0.25);
                if (cure < m_FoeCure) Record(FoeEvent.Potion, 0.5);
                if (refresh < m_FoeRefresh) Record(FoeEvent.Potion, 0.75);
                if (expl < m_FoeExpl) Record(FoeEvent.Potion, 1.0);
            }

            m_WatchStarted = true;
            m_FoeNextCombat = nextCombat;
            m_FoeSpell = spell;
            m_FoeBandaging = bandaging;
            m_FoeHeal = heal;
            m_FoeCure = cure;
            m_FoeRefresh = refresh;
            m_FoeExpl = expl;
        }

        private void Record(FoeEvent kind, double detail)
        {
            for (int s = HistorySlots - 1; s > 0; --s)
            {
                m_HistKind[s] = m_HistKind[s - 1];
                m_HistDetail[s] = m_HistDetail[s - 1];
                m_HistTick[s] = m_HistTick[s - 1];
            }

            m_HistKind[0] = kind;
            m_HistDetail[0] = detail;
            m_HistTick[0] = Core.TickCount;
        }

        private static double CircleOf(Spell spell)
        {
            var magery = spell as MagerySpell;

            return magery == null ? 0.0 : Clamp01((1 + (int)magery.Circle) / 8.0);
        }

        private static void TallyFoe(Container c, ref int heal, ref int cure, ref int refresh, ref int expl)
        {
            var items = c.Items;

            for (int i = 0; i < items.Count; ++i)
            {
                var it = items[i];
                var sub = it as Container;

                if (sub != null)
                {
                    TallyFoe(sub, ref heal, ref cure, ref refresh, ref expl);
                }
                else if (it is GreaterHealPotion) heal += it.Amount;
                else if (it is GreaterCurePotion) cure += it.Amount;
                else if (it is TotalRefreshPotion) refresh += it.Amount;
                else if (it is GreaterExplosionPotion) expl += it.Amount;
            }
        }

        // -- terrain, protocol 9 ---------------------------------------------
        //
        // Walls arrive in two layers, and only one of them is the policy's.
        //
        // Whether the foe can be reached at all -- round a wall, through a door,
        // not through a locked one -- is a graph question with an exact answer,
        // and the shard's pathfinder has it. Inferring it from a wall pattern
        // is expensive to learn and wrong at the edges. So the policy gets the
        // pathfinder's answer as three fields, and approach becomes "one step
        // along that path" whenever a straight step is refused or the straight
        // line is out of sight. On open ground nothing changes: the straight
        // step is taken first, and the fields read reachable, no detour.
        //
        // What the policy does have to see is the local shape of the ground,
        // because what to do about a wall -- get behind it, cut the corner,
        // leave -- is a decision. Eight rays, one per step action, each saying
        // how many tiles are free that way (up to four) and whether the thing
        // that stops it also stops a bolt. That is what "there is cover to the
        // north-east" looks like to a net with no map.
        private const int RayReach = 4;

        // The plan being followed: the core pathfinder's steps, or RlPath's
        // way round when the core one found none (m_Detour). A detour is
        // followed without the straight step, which would pull the body
        // back to the bank it is walking round; and it is kept until the
        // foe has moved three tiles or it runs out, not re-planned on the
        // clock, since the core one would fail again and the wide search
        // is rationed (m_WideTick).
        private Direction[] m_Steps;
        private bool m_Detour;
        private int m_PathIndex;
        private Point3D m_PathGoal;
        private long m_PathTick;
        private long m_WideTick;
        private bool m_WideFailed;
        private bool m_PathFailed;

        /// <summary>
        /// A path to the foe, re-planned when the foe has moved two tiles from
        /// where the last one was aimed, when it ran out, or once a second at
        /// most. The one-tile case counts as reachable with no path: the
        /// pathfinder returns nothing for it and the swing needs no step.
        ///
        /// When the core pathfinder finds nothing -- its box is 38 tiles
        /// centred between the two bodies, so a way up a bank twenty
        /// tiles along is outside it -- RlPath looks wider, at most every
        /// two seconds, every six after it too found nothing. Only a foe
        /// neither can reach is a failed path (PathFailed, the world's
        /// give-up rule).
        /// </summary>
        private Direction[] PathTo(Mobile bot, Mobile foe)
        {
            if (bot == null || foe == null || bot.Map == null || foe.Map != bot.Map)
            {
                m_Steps = null;
                m_Detour = false;
                return null;
            }

            long now = Core.TickCount;
            bool stale;

            if (m_Steps == null)
            {
                stale = now - m_PathTick >= 1000;
            }
            else if (m_Detour)
            {
                stale = !Utility.InRange(m_PathGoal, foe.Location, 3) || m_PathIndex >= m_Steps.Length;
            }
            else
            {
                stale = now - m_PathTick >= 1000
                    || m_PathGoal != foe.Location
                    || m_PathIndex >= m_Steps.Length;
            }

            if (stale)
            {
                var core = new MovementPath(bot, foe.Location);

                m_Steps = core.Success ? core.Directions : null;
                m_Detour = false;

                bool adjacent = Utility.InRange(bot.Location, foe.Location, 1);

                if (m_Steps == null && !adjacent && now - m_WideTick >= (m_WideFailed ? 6000 : 2000))
                {
                    m_WideTick = now;

                    var wide = RlPath.Find(bot, bot.Map, bot.Location, foe.Location);

                    m_WideFailed = wide == null;

                    if (wide != null && wide.Length > 0)
                    {
                        m_Steps = wide;
                        m_Detour = true;
                    }
                }

                m_PathIndex = 0;
                m_PathGoal = foe.Location;
                m_PathTick = now;
                m_PathFailed = m_Steps == null && !adjacent;
            }

            return m_Steps;
        }

        /// <summary>Whether the body is walking RlPath's way round rather than the direct one.</summary>
        public bool OnDetour { get { return m_Detour && m_Steps != null; } }

        /// <summary>
        /// Close on the foe: the straight step when it is in sight and the
        /// ground allows it, the next step of the planned path otherwise. A
        /// refused path step throws the plan away, since a plan that walked
        /// into something was made against ground that has since changed.
        /// </summary>
        private void Approach(Mobile foe)
        {
            var bot = m_Body.Mobile;

            if (foe == null || bot == null)
            {
                return;
            }

            // The movement throttle refuses most ticks of a held approach, and
            // a refused step is what sends the walk to the path -- and a
            // refused path step discards the plan. Without this guard every
            // throttled tick threw the plan away and the next one re-ran A*,
            // which is most of what protocol 9 cost the harness.
            if (!m_Body.CanStep)
            {
                return;
            }

            var path = PathTo(bot, foe);

            // The plan first. The straight step used to come first
            // whenever the foe was in sight and the ground allowed it,
            // and under a rim with the foe on top that is a step to the
            // foot of the wall on every tile of open floor: the plan led
            // a tile toward the ladder, the straight step pulled a tile
            // back, and the body stood "stuck below a ledge with stairs
            // nearby" (the keep's ophidians, 2026-09-29). In the open a
            // plan is the straight line anyway, re-made when the foe has
            // moved two tiles.
            if (path == null || m_PathIndex >= path.Length)
            {
                // No plan: the body stands. A straight step here was the
                // greedy step that leaned on walls; the net sees the
                // failed path (path_ok) and the world's give-up rule
                // reads it (PathFailed).
                return;
            }

            bool moved = m_Body.Step(path[m_PathIndex]);
            m_Body.Label(9);

            if (moved)
            {
                ++m_PathIndex;
                return;
            }

            // A refused step: the plan was made against ground that has
            // since changed (a body in the way). Dropped, and re-made on
            // the next decision rather than within the second.
            m_Steps = null;
            m_Detour = false;
            m_PathTick = 0;
        }

        private void EncodePath(Mobile bot, Mobile foe, double[] o, ref int i)
        {
            var path = PathTo(bot, foe);
            double dist = foe == null ? 0.0 : bot.GetDistanceToSqrt(foe);
            int len = path == null ? 0 : path.Length;

            o[i++] = foe == null || m_PathFailed ? 0.0 : 1.0;
            o[i++] = Clamp01(len / 28.0);
            o[i++] = Clamp01((len - dist) / 8.0);
        }

        /// <summary>
        /// Eight rays out to four tiles. A tile is free when a mobile could stand
        /// on it at the bot's height or on the ground there; the first tile that
        /// is not ends the ray, and the ray is cover when the tile beyond that
        /// one is out of the bot's line of sight.
        /// </summary>
        private static void EncodeRays(Mobile bot, double[] o, ref int i)
        {
            var map = bot.Map;

            for (int d = 0; d < 8; ++d)
            {
                int dx = 0, dy = 0;
                global::Server.Movement.Movement.Offset((Direction)d, ref dx, ref dy);

                int free = 0;
                bool cover = false;

                if (map != null && map != Map.Internal)
                {
                    while (free < RayReach)
                    {
                        int x = bot.X + dx * (free + 1);
                        int y = bot.Y + dy * (free + 1);

                        if (!Standable(map, x, y, bot.Z))
                        {
                            int bx = bot.X + dx * (free + 2);
                            int by = bot.Y + dy * (free + 2);

                            cover = !map.LineOfSight(bot.Location, new Point3D(bx, by, bot.Z));
                            break;
                        }

                        ++free;
                    }
                }

                o[i++] = free / (double)RayReach;
                o[i++] = cover ? 1.0 : 0.0;
            }
        }

        private static bool Standable(Map map, int x, int y, int z)
        {
            if (x < 0 || y < 0 || x >= map.Width || y >= map.Height)
            {
                return false;
            }

            if (map.CanFit(x, y, z, 16, false, false, true))
            {
                return true;
            }

            int ground = map.GetAverageZ(x, y);

            return Math.Abs(ground - z) <= 5 && map.CanFit(x, y, ground, 16, false, false, true);
        }

        /// <summary>Final observation, captured before the bots were torn down.</summary>
        private double[] m_TerminalObs;

        // -- cached inventory ------------------------------------------------
        //
        // Counted once per tick, in one pass, because the naive version was the
        // single most expensive thing in the whole harness. Legal() is called for
        // all 35 actions to build the mask, and 14 of those are casts that each
        // asked m_Reagents -- which walked the backpack eight times, once per
        // reagent type. That came to ~130 recursive container scans per agent per
        // step, over a pack holding 150 bandages, 40 potions and a reagent bag.
        //
        // Measured: the lab simulates 107,000 agent-ticks/sec with no bridge and
        // managed 1,100/sec with it. The engine was never the bottleneck; this was.
        private long m_InvStamp = Int64.MinValue;
        private int m_Bandages, m_Heal, m_Cure, m_Refresh, m_Expl, m_Reagents;

        private void RefreshInventory()
        {
            if (m_InvStamp == Core.TickCount)
            {
                return;
            }

            m_InvStamp = Core.TickCount;
            m_Bandages = m_Heal = m_Cure = m_Refresh = m_Expl = m_Reagents = 0;

            var bot = m_Body.Mobile;

            if (m_Body.Bot == null)
            {
                // A creature casts from nothing (Spell.ConsumeReagents stops
                // at Player): a caster's reagent shelf reads full, so the
                // mask and the field say what the game does. Its belt, if it
                // has one (a field hand's pack), is counted below like a
                // bot's.
                if (CanCast(bot))
                {
                    m_Reagents = 400;
                }

                if (!m_Body.HasKit)
                {
                    return;
                }
            }

            var pack = bot == null || bot.Deleted ? null : bot.Backpack;

            if (pack != null)
            {
                Tally(pack);
            }
        }

        private void Tally(Container c)
        {
            var items = c.Items;

            for (int i = 0; i < items.Count; ++i)
            {
                var it = items[i];
                var sub = it as Container;

                if (sub != null)
                {
                    Tally(sub);
                    continue;
                }

                int n = it.Amount;

                if (it is Bandage) m_Bandages += n;
                else if (it is GreaterHealPotion) m_Heal += n;
                else if (it is GreaterCurePotion) m_Cure += n;
                else if (it is TotalRefreshPotion) m_Refresh += n;
                else if (it is GreaterExplosionPotion) m_Expl += n;
                else
                {
                    var t = it.GetType();

                    for (int r = 0; r < m_ReagentTypes.Length; ++r)
                    {
                        if (t == m_ReagentTypes[r])
                        {
                            m_Reagents += n;
                            break;
                        }
                    }
                }
            }
        }

        public RlAgent(LabSide side, string id)
            : this(new RlBotBody(side), id)
        {
        }

        public RlAgent(RlBody body, string id)
        {
            m_Body = body;
            m_Id = id;
            DemoAction = -1;

            // What getting away is worth to this agent in this fight (protocol
            // 13): one of the configured stakes, or the single escape reward.
            var values = RlBridge.EscapeValues;
            m_Escape = values != null && values.Length > 0 ? values[Utility.Random(values.Length)] : RlBridge.EscapeReward;

            m_Repertoire = RlRepertoire.Draw();
            Skill = RlBridge.DefaultSkill;
            RlBridge.DrawMotive(out m_Kill, out m_Survive);

            RlParty.Register(this);
        }

        private readonly double m_Escape;

        // -- the target and the ears, protocol 16 ----------------------------

        /// <summary>
        /// The foe this tick: the agent's chosen target while it stands and is
        /// still an enemy, otherwise the trial's assignment, which becomes
        /// the target from here. Called by the tactic every tick, before the
        /// foe is watched or observed.
        /// </summary>
        public Mobile ResolveTarget(Mobile assigned)
        {
            if (m_Target != null && !m_Target.Deleted && m_Target.Alive && RlParty.IsEnemy(Fight, m_Body.Team, m_Target))
            {
                return m_Target;
            }

            if (!ReferenceEquals(m_Target, assigned))
            {
                m_Target = assigned;
                ForgetFoe();
            }

            return assigned;
        }

        /// <summary>A verb chose a target: the body turns to it now.</summary>
        private void Retarget(Mobile pick)
        {
            if (pick == null || ReferenceEquals(pick, m_Target) || !m_Body.SetFoe(pick))
            {
                return;
            }

            m_Target = pick;
            m_LastRetargetTick = Core.TickCount;
            ForgetFoe();

            var bot = m_Body.Mobile;

            if (bot != null && bot.Alive && bot.Combatant != pick)
            {
                bot.Combatant = pick;
            }
        }

        /// <summary>The scripted layer turns the body to a new target (RlWorld's hunt).</summary>
        public void Switch(Mobile pick)
        {
            Retarget(pick);
        }

        /// <summary>When the target last changed (the hunt keeps to the world's spacing).</summary>
        public long LastRetargetTick { get { return m_LastRetargetTick; } }

        /// <summary>
        /// A new foe has no history yet: the watch takes fresh baselines and
        /// the event slots empty, or the new foe's timers read as the old
        /// foe's swings.
        /// </summary>
        private void ForgetFoe()
        {
            m_WatchStarted = false;
            Array.Clear(m_HistKind, 0, m_HistKind.Length);
        }

        /// <summary>
        /// Forgotten without a terminal: the trial was aborted under it and
        /// there is no client to tell. Nothing is booked or logged.
        /// </summary>
        public void Discard()
        {
            m_Done = true;
            Reported = true;
            RlParty.Unregister(this);
        }

        /// <summary>Something was said within earshot. Newest first, the oldest falls off.</summary>
        public void Hear(RlBark bark)
        {
            for (int s = m_Heard.Length - 1; s > 0; --s)
            {
                m_Heard[s] = m_Heard[s - 1];
            }

            m_Heard[0] = bark;
        }

        /// <summary>
        /// The target of the newest focus bark from an ally, if it still
        /// stands and the bark is within the history horizon; else null.
        /// </summary>
        private Mobile Called()
        {
            long now = Core.TickCount;

            for (int k = 0; k < m_Heard.Length; ++k)
            {
                var b = m_Heard[k];

                if (b == null)
                {
                    continue;
                }

                if (now - b.Tick > HistoryHorizon)
                {
                    // Newest first: nothing behind this one is fresher.
                    break;
                }

                if (b.Kind != RlParty.Focus || b.Team != m_Body.Team)
                {
                    continue;
                }

                if (b.Target != null && RlParty.IsEnemy(Fight, m_Body.Team, b.Target))
                {
                    return b.Target;
                }
            }

            return null;
        }

        /// <summary>What a target verb would pick right now, or null.</summary>
        private Mobile Candidate(int action, Mobile bot)
        {
            switch (action)
            {
                case 53: return RlParty.Nearest(Fight, m_Body.Team, bot);
                case 54: return RlParty.Weakest(Fight, m_Body.Team, bot);
                case 55: return Called();
                case 56: return RlParty.Attacker(Fight, m_Body.Team, bot);
            }

            return null;
        }

        /// <summary>
        /// The party verbs: bots only, never in the window, a target verb
        /// only when it would change the target (so in a duel none is ever
        /// on, and the duel plays as it did), a bark only with somebody to
        /// hear it and a moment since the last.
        /// </summary>
        private bool LegalParty(int action, Mobile bot, Mobile foe, LabBot asBot)
        {
            // A lab creature keeps its nearest-enemy rule and says nothing; a
            // body whose targeting is the agent's -- a bot, or anything in
            // the field -- has all eight.
            if (!m_Body.Targeting || InPrecast)
            {
                return false;
            }

            if (action <= 56)
            {
                // The world spaces target changes (RlWorld.RetargetMs): each
                // is an anger sound and a pillage animation on a creature.
                if (RlWorld.RetargetMs > 0 && Fight is RlWorldFight && Core.TickCount - m_LastRetargetTick < RlWorld.RetargetMs)
                {
                    return false;
                }

                var pick = Candidate(action, bot);

                return pick != null && !ReferenceEquals(pick, foe);
            }

            if (Core.TickCount - m_LastBarkTick < RlParty.BarkCooldownMs)
            {
                return false;
            }

            // The world's fights ration barks (RlWorld.BarkSeconds).
            if (Fight != null && !Fight.MayBark())
            {
                return false;
            }

            if (!RlParty.Allies(Fight, m_Body.Team, bot).Any())
            {
                return false;
            }

            return action != 57 || (foe != null && foe.Alive);
        }

        // -- protocol 15: the repertoire, the level, the intent --------------
        //
        // The repertoire is dealt at construction (RlRepertoire.Draw) and a
        // persona may set it; the level is what the client is asked to play
        // this body at (ten is the policy's best, ml/uoduel/skill.py -- the
        // shard only asks); the intent and value come back from the client
        // with each action, read off its own head (ml/uoduel/intent.py), and
        // IntentChanged is the hook a bark layer subscribes to: the body that
        // is about to run says so as it turns.
        private int m_Repertoire;

        public int Repertoire { get { return m_Repertoire; } set { m_Repertoire = value; } }
        public int Skill { get; set; }

        /// <summary>The scripted layer's push on the draw (RlMotives): RlWorld sets it, RlNet tilts the logits by it.</summary>
        public int Motive { get; set; }

        /// <summary>The last verb executed, for whoever is watching (RlNet.ActionName).</summary>
        public int LastAction { get { return m_LastAction; } }

        /// <summary>Whether the last path to the foe found no way (the world's give-up rule reads it).</summary>
        public bool PathFailed { get { return m_PathFailed; } }

        /// <summary>
        /// Whether the body can strike at range: a bow, or magery enough to
        /// cast. A wall with a window is a fight for it and a stand-off for
        /// the rest (the world's give-up and retarget rules read it).
        /// </summary>
        public bool Ranged { get { return IsRanged(m_Body.Mobile); } }

        public static bool IsRanged(Mobile m)
        {
            return m != null && !m.Deleted && (m.Weapon is BaseRanged || m.Skills[SkillName.Magery].Value >= CreatureMagery);
        }

        /// <summary>Whether the feet are held for the swing's animation (RlWorld.SwingHoldMs): nothing that would cut it short.</summary>
        public bool FeetHeld { get { return RlWorld.SwingHoldMs > 0 && Fight is RlWorldFight && Core.TickCount - m_HoldUntil < 0; } }
        public int Intent { get; private set; }
        public double Value { get; private set; }
        public string IntentName { get { return RlIntents.Name(Intent); } }

        /// <summary>
        /// (agent, was, now) when the intent changes and holds, on the drive
        /// thread. The raw readout flips thirty times a fight for a mage
        /// (press, kite, recover, press) and nobody wants thirty barks; a
        /// new intent has to be read IntentDwell decisions running -- two
        /// seconds at skip five -- before it counts as a change. RawIntent
        /// is the tick's own reading.
        /// </summary>
        public static event Action<RlAgent, int, int> IntentChanged;

        public const int IntentDwell = 4;

        public int RawIntent { get; private set; }

        private int m_Candidate;
        private int m_CandidateRun;

        public void SetIntent(int intent, double value)
        {
            Value = value;
            RawIntent = intent;

            if (intent == Intent)
            {
                m_CandidateRun = 0;
                return;
            }

            if (intent == m_Candidate)
            {
                ++m_CandidateRun;
            }
            else
            {
                m_Candidate = intent;
                m_CandidateRun = 1;
            }

            if (m_CandidateRun < IntentDwell)
            {
                return;
            }

            int was = Intent;
            Intent = intent;
            m_CandidateRun = 0;

            var handler = IntentChanged;

            if (handler != null)
            {
                try
                {
                    handler(this, was, intent);
                }
                catch (Exception ex)
                {
                    // A bark that fails is not a reason to drop a fight.
                    Console.WriteLine("RlAgent: intent handler failed: {0}", ex.Message);
                }
            }
        }

        public RlBody Body { get { return m_Body; } }

        /// <summary>The side, for a bot; null for a creature.</summary>
        public LabSide Side { get { return m_Body.Side; } }

        public LabTrial Trial { get { return m_Body.Trial; } }

        /// <summary>The fight, whichever kind (RlFight.cs); what the party and the bridge key on.</summary>
        public RlFight Fight { get { return m_Body.Fight; } }

        public bool Done { get { return m_Done; } }

        /// <summary>
        /// Expert action for this tick, or -1 when the policy is driving.
        ///
        /// In demonstration mode a scripted tactic has already acted by the time
        /// the observation is written, so this carries the label and Execute
        /// becomes a no-op -- the trainer is watching, not steering.
        /// </summary>
        public int DemoAction { get; set; }

        /// <summary>
        /// The bell: the first tick's bookkeeping -- the clock, the window, the
        /// reflect, a random body's roll -- whether or not a trainer is on the
        /// bridge. It used to ride on the first observation, so a fight with no
        /// client attached rang its bell at ForceDone, on a body about to be
        /// deleted: the roll went on the id, nothing went on the bot.
        /// </summary>
        public void Begin()
        {
            if (!m_Started)
            {
                Accrue();
            }
        }

        /// <summary>
        /// Mark the episode terminal because the trial ended, rather than because
        /// somebody died. A timeout carries no win or loss term -- the shaping
        /// accrued so far is the whole reward, which is the honest signal for a
        /// fight that neither side could finish.
        ///
        /// The observation is snapshotted here rather than encoded later, because
        /// this runs in the narrow window between the trial finishing and
        /// LabTrial.Teardown deleting the bots. By the time the bridge flushes,
        /// there is nothing left to read -- encoding then threw a null reference
        /// and took the trainer connection down with it.
        ///
        /// It has to be the real final state, not zeros: a timeout is a truncation
        /// rather than a true terminal, and the value function bootstraps off this
        /// vector. Handing it zeros would teach that every stalemate ends in a
        /// state worth nothing.
        /// </summary>
        public void ForceDone()
        {
            if (m_TerminalObs != null)
            {
                return;
            }

            Accrue();

            // Accrue sets m_Done and books +-1 only when this body died or the
            // last enemy did. Still not done here and the trial called it for
            // this team (protocol 16: the last enemy fell to somebody else, or
            // a minion of theirs outlived them and the clock) is the win.
            // Otherwise the trial ran out of time, so this is the draw -- and
            // a draw has to cost something or disengaging dominates.
            //
            // Unless the trial ended it as a chase: then the note says which
            // team ran, and the runner and the chaser are scored apart. Both
            // knobs default to the draw penalty, so until they are set a chase
            // is a draw that ended early.
            if (!m_Done)
            {
                var fight = m_Body.Fight;
                var me = m_Body.Mobile;
                bool alive = me != null && !me.Deleted && me.Alive;
                var outcome = fight == null ? LabOutcome.Running : fight.OutcomeFor(m_Body.Team, alive);
                bool won = outcome == LabOutcome.Win;
                bool lost = outcome == LabOutcome.Loss || outcome == LabOutcome.Draw;

                // The side's verdict, paid to everyone on it, the fallen
                // included (protocol 16). A duel's loser is the fallen one,
                // so a duel pays what it always paid. The win and the draw
                // are the kill half of the reward, the loss the survive
                // half (protocol 17).
                if (won)
                {
                    m_PendingReward += Settle(2.0 * m_Kill * RlBridge.WinReward);
                    LogEnding("win");
                }
                else if (lost)
                {
                    m_PendingReward += Settle(2.0 * m_Survive * RlBridge.LossReward);
                    LogEnding("loss");
                }
                else
                {
                    string ending;
                    m_PendingReward += Settle(2.0 * m_Kill * ChaseReward(out ending));
                    LogEnding(ending);
                }
            }

            RlParty.Unregister(this);

            var o = new double[RlBridge.ObsDim];

            try
            {
                Encode(o);
            }
            catch
            {
                // Torn down harder than expected. A zero vector is wrong but
                // survivable; dropping the connection is not.
            }

            m_TerminalObs = o;
            m_Done = true;
        }

        // -- reward ----------------------------------------------------------

        /// <summary>
        /// Updates the two relative-motion fields from this decision's geometry.
        ///
        /// Both are signed the way the decision is: positive closing rate means
        /// the gap shrank, which is what pursuing is for. Foe movement is
        /// unsigned distance travelled, which is what separates a kiting archer
        /// from one standing its ground -- the two want opposite responses and
        /// look identical in every other field.
        ///
        /// Divided by two tiles because that is about what a running mobile
        /// covers between decisions at skip 5, so the useful range lands inside
        /// the clamp instead of saturating it.
        /// </summary>
        private void SampleMotion(Mobile bot, Mobile foe)
        {
            if (bot == null || foe == null || bot.Map == null || foe.Map != bot.Map)
            {
                m_CloseRate = 0.0;
                m_FoeMoveRate = 0.0;
                m_PrevDist = -1.0;
                return;
            }

            double dist = bot.GetDistanceToSqrt(foe);

            // A first sample has nothing to difference against, and a fabricated
            // delta is worse than none: it would read as a lunge on the step
            // where the policy has the least information.
            m_CloseRate = m_PrevDist < 0.0 ? 0.0 : m_PrevDist - dist;

            m_FoeMoveRate = m_PrevFoeLoc == Point3D.Zero
                ? 0.0
                : Math.Sqrt(Math.Pow(foe.X - m_PrevFoeLoc.X, 2) + Math.Pow(foe.Y - m_PrevFoeLoc.Y, 2));

            m_PrevDist = dist;
            m_PrevFoeLoc = foe.Location;
        }

        /// <summary>
        /// Damage traded, in fractions of a health bar, plus a terminal result.
        ///
        /// Fractions rather than raw damage so that a 100hp mage and a 150hp
        /// warrior are learning against the same scale -- otherwise the policy
        /// reads "hit the big target" as intrinsically more valuable than killing
        /// the small one, which is exactly backwards.
        ///
        /// The terminal term is deliberately large relative to the shaping. The
        /// shaping exists to make the early gradient non-zero; winning is the
        /// actual objective, and a shaped reward that rivals it in magnitude
        /// teaches damage-trading rather than killing. That distinction is the
        /// difference between a bot that farms a stalemate and one that wins.
        /// </summary>
        private void Accrue()
        {
            var bot = m_Body.Mobile;
            var foe = m_Body.Foe;

            if (foe != null)
            {
                m_LastFoe = foe;
            }

            double self = Health(bot);
            double other = foe == null ? 0.0 : Health(foe);

            if (!m_Started)
            {
                m_PrevSelfHp = self;
                m_PrevFoeHp = other;
                m_FoeRef = foe;
                m_StartTick = Core.TickCount;
                m_ClockTick = m_StartTick;
                m_Started = true;

                var fight = m_Body.Fight;
                m_PartySize = 1 + RlParty.Allies(fight, m_Body.Team, bot).Count();
                m_FoeCount = RlParty.Enemies(fight, m_Body.Team).Count();

                SampleMotion(bot, foe);
                OpenPrecast(bot, foe);

                // Everyone on the field, not only the pair (protocol 16): in
                // a party fight a scripted body nobody targeted would
                // otherwise walk in without its reflect.
                foreach (var m in RlParty.Everyone(fight).ToList())
                {
                    Prebuff(m);
                }

                Prebuff(bot);
                Prebuff(foe);
                return;
            }

            // Dead and watching (protocol 16): nothing more is read off the
            // fight. The side's verdict comes at the end, in ForceDone.
            if (m_Dead)
            {
                return;
            }

            // The clock (protocol 17): the fight's length charged as it
            // passes, over the fight's own timeout, to the kill half. A
            // body all survive pays nothing for lasting; one all kill pays
            // the whole cost for a fight that runs to the clock.
            if (RlBridge.TimeCost > 0.0)
            {
                long now = Core.TickCount;
                var clocked = m_Body.Fight;
                double limit = clocked == null ? 0.0 : clocked.Timeout.TotalMilliseconds;

                if (limit > 0.0 && now > m_ClockTick)
                {
                    m_PendingReward -= RlBridge.TimeCost * 2.0 * m_Kill * (now - m_ClockTick) / limit;
                }

                m_ClockTick = now;
            }

            // A new target since the last decision -- chosen, or assigned
            // after the last one fell. What the old one still had when it
            // fell is credited (the killing blow landed between decisions, as
            // it does in a duel); a switch between two standing foes credits
            // nothing, and the motion starts over. In a duel the target never
            // changes, so nothing here moves.
            if (!ReferenceEquals(foe, m_FoeRef))
            {
                if (m_FoeRef != null && (m_FoeRef.Deleted || !m_FoeRef.Alive) && m_PrevFoeHp > 0.0)
                {
                    m_PendingReward += RlBridge.ShapingScale * 2.0 * m_Kill * m_PrevFoeHp;
                }

                m_FoeRef = foe;
                m_PrevFoeHp = other;
                m_PrevDist = -1.0;
                m_PrevFoeLoc = Point3D.Zero;
            }

            SampleMotion(bot, foe);

            double dealt = m_PrevFoeHp - other;
            double taken = m_PrevSelfHp - self;

            m_SelfHpRate = -taken;
            m_FoeHpRate = -dealt;

            // Dealt is the kill half, taken the survive half (protocol 17):
            // at 0.5/0.5 the health differential as it always was.
            m_PendingReward += RlBridge.ShapingScale * (2.0 * m_Kill * dealt - 2.0 * m_Survive * taken);

            // The heal credit (RlHeals, 2026-10-01): what this body's heals
            // restored to an ally since the last decision, as a share of the
            // ally's maximum, on the survive half as damage dealt is on the
            // kill half. Only what was missing counts; a self-heal is in the
            // differential above already.
            double healed = RlHeals.Take(bot);

            if (healed > 0.0)
            {
                m_PendingReward += RlBridge.ShapingScale * 2.0 * m_Survive * healed;
            }

            m_PrevSelfHp = self;
            m_PrevFoeHp = other;

            // Fallen. In a duel the trial ends with it and its verdict -- the
            // loss -- is booked in ForceDone this same pass, as it always
            // was. In a party fight (protocol 16) the trial goes on: the
            // death is charged here, once, and the body watches to the end,
            // where it is paid its side's win or loss like everyone else.
            // That is the whole of the party's credit assignment: a body
            // that fell taking the enemy's mage down with it is paid for
            // the win it bought, and the value it learns for the charge is
            // the team's chance, less what the charge cost it. Without it
            // every weak body stood off -- four trained gatherers drew 1092
            // of 1500 against the fifteen kits where four scripted ones drew
            // 812 -- because under the duel reward a death is a full loss
            // and a draw is three quarters of one.
            if (bot == null || !bot.Alive)
            {
                var fight = m_Body.Fight;

                if (fight != null && !fight.Finished)
                {
                    m_PendingReward += 2.0 * m_Survive * RlBridge.DeathCost;
                    m_DeathTick = Core.TickCount;
                    m_Dead = true;
                }

                return;
            }

            // The last enemy, not merely this one (protocol 16): a party
            // fight goes on past the first kill, and the body turns to the
            // next foe; the win is booked when nothing hostile stands.
            bool foeDead = (foe == null || !foe.Alive) && !RlParty.Enemies(m_Body.Fight, m_Body.Team).Any();

            if (foeDead)
            {
                bool won = true;

                m_PendingReward += Settle(2.0 * m_Kill * RlBridge.WinReward);

                if (won && RlBridge.WinSpeedBonus != 0.0)
                {
                    // Fraction of the clock left at the kill. Reading the trial's
                    // own timeout rather than the global one matters: the melee
                    // curriculum runs at 150s against a 180s default, and scoring
                    // speed against the wrong limit would quietly compress the
                    // whole bonus into its top sixth.
                    double limit = m_Body.Fight.Timeout.TotalSeconds;
                    double elapsed = (Core.TickCount - m_StartTick) / 1000.0;

                    m_PendingReward += Settle(2.0 * m_Kill * RlBridge.WinSpeedBonus
                        * (limit <= 0.0 ? 0.0 : Clamp01(1.0 - elapsed / limit)));
                }

                m_Done = true;
                LogEnding(won ? "win" : "loss");
            }
        }

        /// <summary>
        /// The ledger's weighing of a terminal (protocol 19). A win is
        /// diminished by the share of the side's worth that fell, scaled
        /// by this body's survive weight: a side that won by spending its
        /// healer is paid less than one that did not, and a body all kill
        /// is paid in full whoever fell. A penalty -- the loss, the draw's,
        /// the failed chase's -- is mitigated by the share of the enemy's
        /// worth killed, scaled by the kill weight: a side that took the
        /// ogre lord and lost to the ogres is charged less than one that
        /// took nothing. Its own death stays its own charge (Accrue), and
        /// an escape paid above zero is a win to the runner and diminished
        /// like one.
        /// </summary>
        private double Settle(double r)
        {
            var fight = m_Body.Fight;

            if (fight == null || r == 0.0)
            {
                return r;
            }

            if (r > 0.0)
            {
                return r * (1.0 - m_Survive * Clamp01(fight.FallenShare(m_Body.Team, m_Body.Mobile)));
            }

            return r * (1.0 - m_Kill * Clamp01(fight.KilledShare(m_Body.Team)));
        }

        /// <summary>The last foe seen alive, for the log: a trial that ends on a kill re-targets to nobody first.</summary>
        private Mobile m_LastFoe;

        private void LogEnding(string ending)
        {
            var bot = m_Body.Mobile;
            var foe = m_Body.Foe ?? m_LastFoe;

            // The foe's template is its name (LabTemplate.Apply), which is what
            // lets flight be read against the kind of foe it was flight from;
            // a creature goes down by its type, "Cyclops" rather than "a cyclops".
            // A random body logs its roll beside its template.
            var name = m_Body.TemplateName ?? "?";

            if (m_Build != null)
            {
                name += ":" + m_Build.Label;
            }

            RlBridge.LogEnding(m_Id, name, m_Body.Team, m_Escape, ending,
                Health(bot), Health(foe), m_Started ? (Core.TickCount - m_StartTick) / 1000.0 : 0.0,
                foe == null ? "?" : foe is BaseCreature ? foe.GetType().Name : (foe.Name ?? "?").Replace(',', ' '),
                m_PartySize, m_FoeCount, m_Kill, m_Survive);
        }

        private static double Health(Mobile m)
        {
            if (m == null || m.HitsMax <= 0)
            {
                return 0.0;
            }

            return Clamp01(m.Hits / (double)m.HitsMax);
        }

        // -- observation -----------------------------------------------------

        /// <summary>
        /// The terminal term for a trial that ran out: the draw penalty, or on a
        /// chase the escape reward for the team that ran and the chase-fail
        /// reward for the team that could not catch it.
        /// </summary>
        private double ChaseReward(out string ending)
        {
            var fight = m_Body.Fight;
            var note = fight == null ? null : fight.Note;
            ending = "draw";

            if (note == null || !note.StartsWith("chase: team ", StringComparison.Ordinal))
            {
                return RlBridge.TimeoutPenalty;
            }

            int runner;

            if (!Int32.TryParse(note.Substring(12, 1), out runner))
            {
                return RlBridge.TimeoutPenalty;
            }

            // Team 3 is both sides walking out of contact: each escaped, each
            // at its own stakes. Otherwise this agent's own stakes if it ran,
            // the failed chase if it let the other go -- whether it chased or
            // not; a fight it did not keep is a fight it did not win.
            if (runner == m_Body.Team || runner == 3)
            {
                ending = "escape";
                return m_Escape;
            }

            ending = "chasefail";
            return RlBridge.ChaseFailReward;
        }

        /// <summary>
        /// The observation and the mask exactly as WriteJson puts them on the
        /// wire, for a policy run in-process (RlNet.Decide): the same
        /// bookkeeping -- the inventory refreshed, the reward accrued, a
        /// terminal snapshotted, the step charged -- so an agent decided
        /// here and one decided by a client are the same agent.
        /// </summary>
        public void Snapshot(double[] o, bool[] mask)
        {
            if (m_TerminalObs != null)
            {
                Array.Copy(m_TerminalObs, o, Math.Min(o.Length, m_TerminalObs.Length));
            }
            else
            {
                RefreshInventory();
                Accrue();
                Array.Clear(o, 0, o.Length);
                Encode(o);
            }

            for (int i = 0; i < mask.Length; ++i)
            {
                mask[i] = i == 0 || (m_TerminalObs == null && Legal(i));
            }

            m_PendingReward = 0.0;

            if (m_Done)
            {
                Reported = true;
            }
            else
            {
                m_PendingReward += RlBridge.StepCost;
            }
        }

        public void WriteJson(StringBuilder sb)
        {
            double[] o;

            if (m_TerminalObs != null)
            {
                // Already snapshotted by ForceDone; the bots may no longer exist.
                o = m_TerminalObs;
            }
            else
            {
                RefreshInventory();
                Accrue();
                o = new double[RlBridge.ObsDim];
                Encode(o);
            }

            // The role is what lets one trainer train one side: a bot or a
            // creature. The env slots the role it is training and drives the
            // other from a frozen checkpoint, so a mob-bashing win never
            // reaches the player model's gradient and the reverse.
            sb.Append("{\"id\":\"").Append(m_Id).Append("\",\"role\":\"")
              .Append(m_Body.Role).Append("\",\"skill\":").Append(Skill).Append(",\"obs\":[");

            for (int i = 0; i < o.Length; ++i)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(Num(o[i]));
            }

            sb.Append("],\"mask\":[");

            for (int i = 0; i < RlBridge.ActionDim; ++i)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                // Index 0 (hold) stays legal even at a terminal, so the mask can
                // never close completely. Nothing else is offered once the trial
                // is over -- there is no longer a bot to act with.
                sb.Append(i == 0 || (m_TerminalObs == null && Legal(i)) ? '1' : '0');
            }

            sb.Append("],\"reward\":").Append(Num(m_PendingReward));
            sb.Append(",\"done\":").Append(m_Done ? "true" : "false");

            if (DemoAction >= 0)
            {
                sb.Append(",\"demo\":").Append(DemoAction);
            }

            sb.Append('}');

            m_PendingReward = 0.0;

            if (m_Done)
            {
                Reported = true;
            }

            // Charged here rather than in Accrue because this is what "a step"
            // means to the learner: one observation, one decision. Accrue runs on
            // skipped ticks too, and charging there would make the cost depend on
            // the frame-skip setting instead of on the number of choices made.
            if (!m_Done)
            {
                m_PendingReward += RlBridge.StepCost;
            }
        }

        private void Encode(double[] o)
        {
            var bot = m_Body.Mobile;
            var foe = m_Body.Foe;

            Settle();

            int i = 0;

            // -- self (12)
            o[i++] = Health(bot);
            o[i++] = bot.ManaMax <= 0 ? 0.0 : Clamp01(bot.Mana / (double)bot.ManaMax);
            o[i++] = bot.StamMax <= 0 ? 0.0 : Clamp01(bot.Stam / (double)bot.StamMax);
            o[i++] = bot.Poisoned ? 1.0 : 0.0;
            o[i++] = bot.Paralyzed || bot.Frozen ? 1.0 : 0.0;
            o[i++] = IsCasting(bot) ? 1.0 : 0.0;
            o[i++] = BandageContext.GetContext(bot) != null ? 1.0 : 0.0;
            o[i++] = bot.Warmode ? 1.0 : 0.0;
            o[i++] = bot.Mounted ? 1.0 : 0.0;
            o[i++] = Clamp01(bot.HitsMax / 150.0);
            o[i++] = Clamp01(bot.Str / 125.0);
            o[i++] = Clamp01(bot.Dex / 125.0);

            // -- foe (10)
            int dx = foe == null ? 0 : foe.X - bot.X;
            int dy = foe == null ? 0 : foe.Y - bot.Y;

            o[i++] = Health(foe);
            o[i++] = foe == null ? 1.0 : Clamp01((int)bot.GetDistanceToSqrt(foe) / 16.0);
            o[i++] = Clamp(dx / 16.0, -1.0, 1.0);
            o[i++] = Clamp(dy / 16.0, -1.0, 1.0);
            o[i++] = foe != null && foe.Poisoned ? 1.0 : 0.0;
            o[i++] = foe != null && (foe.Paralyzed || foe.Frozen) ? 1.0 : 0.0;
            o[i++] = foe != null && IsCasting(foe) ? 1.0 : 0.0;
            o[i++] = foe != null && foe.Mounted ? 1.0 : 0.0;
            o[i++] = foe != null && foe.Warmode ? 1.0 : 0.0;
            o[i++] = foe != null && bot.InLOS(foe) ? 1.0 : 0.0;

            // -- timers (8)
            o[i++] = Ready(bot.NextCombatTime, 2000);
            o[i++] = Ready(bot.NextSpellTime, 2000);
            o[i++] = m_Body.CanStep ? 1.0 : 0.0;
            o[i++] = Ready(bot.NextSkillTime, 2000);
            o[i++] = CanBandage() ? 1.0 : 0.0;
            o[i++] = Ready(bot.NextActionTime, 1000);
            o[i++] = Clamp01(bot.Mana / 50.0);
            o[i++] = WeaponSpeed(bot);

            // -- inventory (8)
            o[i++] = Clamp01(m_Bandages / 150.0);
            o[i++] = Clamp01(m_Heal / 15.0);
            o[i++] = Clamp01(m_Cure / 10.0);
            o[i++] = Clamp01(m_Refresh / 10.0);
            o[i++] = Clamp01(m_Expl / 15.0);
            o[i++] = Clamp01(m_Reagents / 400.0);
            o[i++] = Clamp01(Reach(bot) / 10.0);
            o[i++] = CastableFraction(bot);

            // -- context (10)
            // The trial's clock is the lab's one setting; a fight in the field
            // (RlField) runs on its own.
            var fightClock = m_Body.Fight;
            double timeout = fightClock != null && fightClock.Trial == null
                ? fightClock.Timeout.TotalMilliseconds : CombatLab.TrialTimeout.TotalMilliseconds;

            o[i++] = timeout <= 0 ? 0.0 : Clamp01((Core.TickCount - m_StartTick) / timeout);
            o[i++] = m_Body.Team == 1 ? 0.0 : 1.0;

            var arena = m_Body.Arena;

            o[i++] = arena == null ? 0.0 : Clamp((bot.X - arena.Center.X) / (double)Math.Max(1, arena.Radius), -1.0, 1.0);
            o[i++] = arena == null ? 0.0 : Clamp((bot.Y - arena.Center.Y) / (double)Math.Max(1, arena.Radius), -1.0, 1.0);
            o[i++] = Clamp(m_SelfHpRate, -1.0, 1.0);
            o[i++] = Clamp(m_FoeHpRate, -1.0, 1.0);
            o[i++] = Clamp01(m_Body.DamageDealt / 200.0);
            o[i++] = Clamp01(m_Body.DamageTaken / 200.0);
            o[i++] = foe != null && foe.Skills[SkillName.Magery].Value >= 50.0 ? 1.0 : 0.0;
            o[i++] = foe != null && Reach(foe) > 2 ? 1.0 : 0.0;

            // -- intoxication (4), protocol 2
            o[i++] = Clamp01(bot.BAC / 30.0);
            o[i++] = Clamp01(RlShard.DrunkPenalty(bot) / 30.0);
            o[i++] = foe == null ? 0.0 : Clamp01(foe.BAC / 30.0);
            o[i++] = foe == null ? 0.0 : Clamp01(RlShard.DrunkPenalty(foe) / 30.0);

            // -- relative motion (2), protocol 3
            //
            // Width is fixed by the protocol, so the ablation sends zeros rather
            // than dropping the columns: the client, the checkpoint and the
            // handshake all stay valid either way.
            o[i++] = RlBridge.MotionFields ? Clamp(m_CloseRate / 2.0, -1.0, 1.0) : 0.0;
            o[i++] = RlBridge.MotionFields ? Clamp01(m_FoeMoveRate / 2.0) : 0.0;

            // -- held spell (4), protocol 4
            //
            // A cast now completes onto a standing cursor and lands when the
            // policy says so. The foe's cursor is public knowledge in the same
            // sense a human has it: the words of power were spoken and nothing
            // has arrived yet.
            var held = HeldSpell(bot);
            var heldMagery = held as MagerySpell;

            o[i++] = held != null ? 1.0 : 0.0;
            o[i++] = heldMagery == null ? 0.0 : Clamp01((1 + (int)heldMagery.Circle) / 8.0);
            o[i++] = held != null && RlActions.ForSpell(held) < 29 ? 1.0 : 0.0;
            o[i++] = HeldSpell(foe) != null ? 1.0 : 0.0;

            // -- own kit (4), protocol 4
            //
            // The policy could see how fast its weapon swung and how far it
            // reached, and not how hard it hit. Dropped into a war fork from a
            // halberd it kept the halberd's plan: a short race, potions for
            // sustain. Half the damage a swing makes that a long fight, and it
            // had no field that said so. (A creature's is its bite: DamageOf.)
            var weapon = Wielded(bot);

            o[i++] = DamageOf(bot);
            o[i++] = weapon != null && weapon.Layer == Layer.TwoHanded ? 1.0 : 0.0;
            o[i++] = bot.FindItemOnLayer(Layer.TwoHanded) is BaseShield ? 1.0 : 0.0;
            o[i++] = Clamp01(ArmorOf(bot) / 60.0);

            // -- own skills (10), protocol 4
            //
            // One model plays every body, and a body is its skills as much as
            // its kit: whether a Greater Heal is worth its mana, whether a
            // bandage will ever land, whether the eighth circle fizzles. Only
            // the bot's own; the foe's are hidden by design.
            o[i++] = SkillOf(bot, weapon == null ? SkillName.Wrestling : weapon.Skill);
            o[i++] = SkillOf(bot, SkillName.Tactics);
            o[i++] = SkillOf(bot, SkillName.Anatomy);
            o[i++] = SkillOf(bot, SkillName.Healing);
            o[i++] = SkillOf(bot, SkillName.Magery);
            o[i++] = SkillOf(bot, SkillName.EvalInt);
            o[i++] = SkillOf(bot, SkillName.Meditation);
            o[i++] = SkillOf(bot, SkillName.MagicResist);
            o[i++] = SkillOf(bot, SkillName.Poisoning);
            o[i++] = SkillOf(bot, SkillName.Parry);

            // -- foe kit (4), protocol 4: what the paperdoll shows -- and for
            // a creature, what its kind is known to hit for.
            var foeWeapon = Wielded(foe);

            o[i++] = DamageOf(foe);
            o[i++] = foeWeapon != null && foeWeapon.Layer == Layer.TwoHanded ? 1.0 : 0.0;
            o[i++] = foe != null && foe.FindItemOnLayer(Layer.TwoHanded) is BaseShield ? 1.0 : 0.0;
            o[i++] = foe == null ? 0.0 : Clamp01(ArmorOf(foe) / 60.0);

            // -- trance (1), protocol 6. On this shard a GM mage in leather holds
            // a meditation trance through walking and casting and loses it to
            // damage by a roll (Custom/Magic/FocusedMeditation.cs): two mana a
            // second for the price of one action. The scripted mage takes it;
            // the policy had no verb for it.
            o[i++] = bot.Meditating ? 1.0 : 0.0;

            // -- precast window (1), protocol 7: fraction of it left, 0 once the
            // fight is live (or when there is no window at all).
            double window = RlBridge.PrecastSeconds * 1000.0;

            // Floored while the window is open: zero means closed, and only
            // that. The clock can reach its end a decision before the timer
            // that dresses and unfreezes the pair, and a zero there labelled
            // a frozen, undressed body as live.
            o[i++] = !InPrecast ? 0.0 : Math.Max(0.05, Clamp01((m_PrecastEnd - Core.TickCount) / Math.Max(1.0, window)));

            // -- swing cycles (3), protocol 8
            //
            // swing_ready above counts up over the last two seconds before the
            // swing; a halberd waits nearly four, so for the first half of every
            // cycle it reads a flat zero and "just swung" is the same observation
            // as "halfway there". A four-second window for both sides. The foe's
            // is public: the swing was seen, the weapon is on the paperdoll.
            o[i++] = Ready(bot.NextCombatTime, 4000);
            o[i++] = foe == null ? 0.0 : Ready(foe.NextCombatTime, 4000);
            o[i++] = WeaponSpeed(foe);

            // -- foe history (32), protocol 8: four slots, newest first. An
            // empty slot is all zeros with an age of one -- as long ago as the
            // window can say.
            for (int s = 0; s < HistorySlots; ++s)
            {
                var kind = m_HistKind[s];

                o[i++] = kind == FoeEvent.Swing ? 1.0 : 0.0;
                o[i++] = kind == FoeEvent.CastHarm ? 1.0 : 0.0;
                o[i++] = kind == FoeEvent.CastSelf ? 1.0 : 0.0;
                o[i++] = kind == FoeEvent.Release ? 1.0 : 0.0;
                o[i++] = kind == FoeEvent.Potion ? 1.0 : 0.0;
                o[i++] = kind == FoeEvent.Bandage ? 1.0 : 0.0;
                o[i++] = kind == FoeEvent.None ? 0.0 : m_HistDetail[s];
                o[i++] = kind == FoeEvent.None ? 1.0 : Clamp01((Core.TickCount - m_HistTick[s]) / HistoryHorizon);
            }

            // -- terrain (19), protocol 9: eight rays of (free tiles, cover),
            // then the pathfinder's word on the foe.
            EncodeRays(bot, o, ref i);
            EncodePath(bot, foe, o, ref i);

            // -- open build (1), protocol 10: points still to spend, over the
            // 500 an open template leaves. Zero for every ordinary body, and
            // zero once the window has closed on an open one. The skills the
            // points went into are already in the own-skills block above.
            o[i++] = Clamp01(m_Pool / 500.0);

            // -- the rest of the build (7), protocol 11. The own-skills block
            // folds the weapon skills into one field by what is in hand,
            // which for a body not yet dressed is nothing; an open-all body
            // choosing between four of them needs to see all four, and
            // Wrestling, which was on the menu with no field. Then own
            // intelligence beside strength and dexterity above, and the
            // stat points still to place over the 150 open-all starts with.
            // (The skill pool above stays over 500: open-all's 700 saturates
            // it for the first eight picks, and the skill fields say the
            // rest. Rescaling it would move the ground under three bodies
            // that already learned their sequence on it.)
            o[i++] = SkillOf(bot, SkillName.Fencing);
            o[i++] = SkillOf(bot, SkillName.Swords);
            o[i++] = SkillOf(bot, SkillName.Macing);
            o[i++] = SkillOf(bot, SkillName.Archery);
            o[i++] = SkillOf(bot, SkillName.Wrestling);
            o[i++] = Clamp01(bot.Int / 125.0);
            o[i++] = Clamp01(m_StatPool / 150.0);

            // -- the stakes (1), protocol 13: what getting away is worth to
            // this agent in this fight, on the reward's own scale. Constant
            // for the fight, drawn at the start, the foe's hidden.
            o[i++] = Clamp(m_Escape, -1.0, 1.0);

            // -- own pace (1), protocol 14: seconds a tile, over the slowest a
            // wild creature is allowed (SpeedInfo.MaxDelayWild). A running
            // player reads a quarter, a monster half or more, and the field
            // is read off the mover rather than assumed, so the pursuit
            // levers and any later speed change reach the policy through it.
            o[i++] = Clamp01(m_Body.StepDelay / 0.8);

            // -- the rest of the sheet (5), protocol 15. A body that may one
            // day be a player's, on autopilot, sees the whole of what it is,
            // whether or not it can change any of it: the reflect standing
            // on it (circles left, over the fifteen a GM scribe-mage puts
            // up), the poison in it by level, its load over what it can
            // carry, and the two skills the potions and the reflect draw on
            // that the own-skills block did not carry.
            o[i++] = Clamp01(bot.MagicDamageAbsorb / 15.0);
            o[i++] = bot.Poisoned && bot.Poison != null ? Clamp01((bot.Poison.Level + 1) / 5.0) : 0.0;
            o[i++] = bot.MaxWeight <= 0 || bot.MaxWeight == Int32.MaxValue ? 0.0 : Clamp01(bot.TotalWeight / (double)bot.MaxWeight);
            o[i++] = SkillOf(bot, SkillName.Inscribe);
            o[i++] = SkillOf(bot, SkillName.Alchemy);

            // -- repertoire (8), protocol 15: the verb groups this body was
            // dealt (RlRepertoire), in flag order. The mask says no; these
            // say why, which is what the plan has to change on.
            for (int k = 0; k < RlRepertoire.Count; ++k)
            {
                o[i++] = (m_Repertoire & (1 << k)) != 0 ? 1.0 : 0.0;
            }

            // -- the party (69), protocol 16: the field beyond the one foe.
            EncodeParty(bot, foe, o, ref i);
        }

        /// <summary>
        /// What a body sees of its side and of the enemies it is not fighting
        /// (protocol 16). Counts first: living allies over seven, living
        /// enemies over eight, enemies whose combatant is this body over
        /// four, allies fighting this body's foe over seven, whether the foe
        /// is fighting this body and whether it is fighting an ally. Then the
        /// three nearest allies and the three nearest other enemies, each as
        /// presence, offset over sixteen, health, and one fact of theirs --
        /// an ally under attack and whether it casts (a friend's sheet is
        /// known to its party), an enemy fighting this body and whether it
        /// is casting (what the screen shows). Then the three newest barks
        /// heard: the kind, whether an ally said it, where the speaker stood
        /// over sixteen, its age over ten seconds, and for a focus bark
        /// whether what it named is this body's foe already.
        /// </summary>
        private void EncodeParty(Mobile bot, Mobile foe, double[] o, ref int i)
        {
            var fight = m_Body.Fight;
            int team = m_Body.Team;
            var allies = SortedAllies(bot);
            var enemies = new List<Mobile>(RlParty.Enemies(fight, team));

            int onMe = 0, alliesOnFoe = 0;

            foreach (var e in enemies)
            {
                if (ReferenceEquals(e.Combatant, bot))
                {
                    ++onMe;
                }
            }

            foreach (var a in allies)
            {
                if (foe != null && ReferenceEquals(a.Combatant, foe))
                {
                    ++alliesOnFoe;
                }
            }

            o[i++] = Clamp01(allies.Count / 7.0);
            o[i++] = Clamp01(enemies.Count / 8.0);
            o[i++] = Clamp01(onMe / 4.0);
            o[i++] = Clamp01(alliesOnFoe / 7.0);
            o[i++] = foe != null && ReferenceEquals(foe.Combatant, bot) ? 1.0 : 0.0;
            o[i++] = foe != null && foe.Combatant != null && !ReferenceEquals(foe.Combatant, bot) && allies.Contains(foe.Combatant) ? 1.0 : 0.0;

            for (int k = 0; k < RlParty.AllySlots; ++k)
            {
                var a = k < allies.Count ? allies[k] : null;

                o[i++] = a != null ? 1.0 : 0.0;
                o[i++] = a == null ? 0.0 : Clamp((a.X - bot.X) / 16.0, -1.0, 1.0);
                o[i++] = a == null ? 0.0 : Clamp((a.Y - bot.Y) / 16.0, -1.0, 1.0);
                o[i++] = Health(a);
                o[i++] = a != null && UnderAttack(enemies, a) ? 1.0 : 0.0;
                o[i++] = a != null && a.Skills[SkillName.Magery].Value >= 50.0 ? 1.0 : 0.0;
            }

            var others = new List<Mobile>();

            foreach (var e in enemies)
            {
                if (!ReferenceEquals(e, foe))
                {
                    others.Add(e);
                }
            }

            others.Sort((a, b) => bot.GetDistanceToSqrt(a).CompareTo(bot.GetDistanceToSqrt(b)));

            for (int k = 0; k < RlParty.EnemySlots; ++k)
            {
                var e = k < others.Count ? others[k] : null;

                o[i++] = e != null ? 1.0 : 0.0;
                o[i++] = e == null ? 0.0 : Clamp((e.X - bot.X) / 16.0, -1.0, 1.0);
                o[i++] = e == null ? 0.0 : Clamp((e.Y - bot.Y) / 16.0, -1.0, 1.0);
                o[i++] = Health(e);
                o[i++] = e != null && ReferenceEquals(e.Combatant, bot) ? 1.0 : 0.0;
                o[i++] = e != null && IsCasting(e) ? 1.0 : 0.0;
            }

            long now = Core.TickCount;

            for (int k = 0; k < RlParty.HeardSlots; ++k)
            {
                var b = m_Heard[k];

                for (int kind = 0; kind < RlParty.BarkKinds; ++kind)
                {
                    o[i++] = b != null && b.Kind == kind ? 1.0 : 0.0;
                }

                o[i++] = b != null && b.Team == team ? 1.0 : 0.0;
                o[i++] = b == null ? 0.0 : Clamp((b.Where.X - bot.X) / 16.0, -1.0, 1.0);
                o[i++] = b == null ? 0.0 : Clamp((b.Where.Y - bot.Y) / 16.0, -1.0, 1.0);
                o[i++] = b == null ? 1.0 : Clamp01((now - b.Tick) / HistoryHorizon);
                o[i++] = b != null && b.Target != null && ReferenceEquals(b.Target, foe) ? 1.0 : 0.0;
            }

            // -- the motive (2), protocol 17: what this body is for in this
            // fight, the kill weight and the survive weight, summing to one.
            // Dealt at the bell in the lab, set by the world's rule for the
            // body's kind in the world; the reward is weighted by the same
            // pair, so the net can learn to close on 1/0 and to run on 0/1
            // without a mask telling it to.
            o[i++] = m_Kill;
            o[i++] = m_Survive;

            // -- the bow (3), protocol 18. A ranged body could not see the
            // three things that decide how it should move. Whether it holds
            // a bow at all: every other kit field is shared with a halberd
            // (two-handed, the skill in the weapon's own slot, the damage),
            // so nothing said "this reaches ten tiles". Whether the shot is
            // ready: the shard's stand-still rule (Custom/Archery) will not
            // loose an arrow until the body has stood for one step's delay,
            // so a step is a shot given up and the net was stepping blind.
            // And whether a squadmate is shooting the same foe: with the
            // aggro on it, an archer that keeps the foe walking is worth
            // more than one that stands to shoot it, but only if somebody
            // else is shooting.
            o[i++] = Bow(bot) ? 1.0 : 0.0;
            o[i++] = ShotReady(bot);
            o[i++] = Clamp01(RangedAlliesOn(allies, foe) / 3.0);

            // -- the squad's ledger (5), protocol 19. The heal-ally verbs
            // need a target the net can see: the worst-hurt ally within
            // spell reach and sight, how far it stands, and whether an
            // ally in reach is poisoned. Then what the terminal is now
            // weighed by (Settle): the share of the side's worth that has
            // fallen, this body left out, and the share of the enemy's it
            // has killed. Without those the value head could not price a
            // fight half won.
            var hurt = AllyTarget(bot, false);
            var sick = AllyTarget(bot, true);
            o[i++] = hurt == null ? 0.0 : 1.0 - Health(hurt);
            o[i++] = hurt == null ? 1.0 : Clamp01(bot.GetDistanceToSqrt(hurt) / 12.0);
            o[i++] = sick != null && sick.Poisoned ? 1.0 : 0.0;
            o[i++] = fight == null ? 0.0 : Clamp01(fight.FallenShare(team, bot));
            o[i++] = fight == null ? 0.0 : Clamp01(fight.KilledShare(team));

            // -- the slots' poison (3), protocol 20: the cure-on-a-slot verbs
            // need to know which slot is poisoned; the slot block above
            // predates the field and is not reordered.
            for (int k = 0; k < RlParty.AllySlots; ++k)
            {
                var a = k < allies.Count ? allies[k] : null;
                o[i++] = a != null && a.Poisoned ? 1.0 : 0.0;
            }
        }

        /// <summary>
        /// The allies as the observation orders them, nearest first: the
        /// slot verbs (protocol 20) name an ally by this order, so the
        /// observation and the verb have to agree on it.
        /// </summary>
        private List<Mobile> SortedAllies(Mobile bot)
        {
            var allies = new List<Mobile>(RlParty.Allies(Fight, m_Body.Team, bot));

            if (bot != null)
            {
                allies.Sort((a, b) => bot.GetDistanceToSqrt(a).CompareTo(bot.GetDistanceToSqrt(b)));
            }

            return allies;
        }

        /// <summary>
        /// The ally in slot k as a spell target (protocol 20): present,
        /// alive, within spell reach and sight; else null and the slot's
        /// verbs are off.
        /// </summary>
        private Mobile SlotAlly(Mobile bot, int k)
        {
            if (bot == null || bot.Deleted || bot.Map == null || k < 0)
            {
                return null;
            }

            var allies = SortedAllies(bot);

            if (k >= allies.Count)
            {
                return null;
            }

            var a = allies[k];

            if (a == null || a.Deleted || !a.Alive || a.Map != bot.Map || !bot.InRange(a, 12) || !bot.InLOS(a))
            {
                return null;
            }

            return a;
        }

        /// <summary>
        /// Whom a heal-ally verb lands on (protocol 19): the ally in spell
        /// reach and sight with the least of its bar -- for the cure, a
        /// poisoned one first -- and the nearest in reach when none is
        /// hurt, so the verb stays open for a heal ahead of a blow and the
        /// net learns where a heal is wasted rather than being told. Null
        /// with no ally in reach, and the verb is off: a duel plays as it did.
        /// </summary>
        private Mobile AllyTarget(Mobile bot, bool cure)
        {
            if (bot == null || bot.Deleted || bot.Map == null)
            {
                return null;
            }

            Mobile best = null;
            double bestScore = double.MaxValue;

            foreach (var a in RlParty.Allies(Fight, m_Body.Team, bot))
            {
                if (a == null || a.Deleted || !a.Alive || a.Map != bot.Map || !bot.InRange(a, 12) || !bot.InLOS(a))
                {
                    continue;
                }

                // Health first, distance the tie-break; a poisoned ally
                // sits below every whole one for the cure.
                double score = Health(a) + bot.GetDistanceToSqrt(a) / 1000.0;

                if (cure && a.Poisoned)
                {
                    score -= 1.0;
                }

                if (score < bestScore)
                {
                    bestScore = score;
                    best = a;
                }
            }

            return best;
        }

        /// <summary>A bow in hand (not a thrown weapon's reach: the stand-still rule is the bow's).</summary>
        private static bool Bow(Mobile m)
        {
            return m != null && Wielded(m) is BaseRanged;
        }

        /// <summary>
        /// How ready the shot is: one when the arrow can go now, and the
        /// fraction of the wait already stood otherwise. One for a body with
        /// no bow, which has no such gate.
        /// </summary>
        private static double ShotReady(Mobile m)
        {
            if (!Bow(m))
            {
                return 1.0;
            }

            long next = RlShard.NextShoot(m);
            long now = Core.TickCount;

            if (next - now <= 0)
            {
                return 1.0;
            }

            double wait = Math.Max(1.0, next - m.LastMoveTime);

            return Clamp01(1.0 - (next - now) / wait);
        }

        /// <summary>Allies with a bow or the magery to cast, fighting this body's foe.</summary>
        private static int RangedAlliesOn(List<Mobile> allies, Mobile foe)
        {
            if (foe == null)
            {
                return 0;
            }

            int n = 0;

            foreach (var a in allies)
            {
                if (ReferenceEquals(a.Combatant, foe) && IsRanged(a))
                {
                    ++n;
                }
            }

            return n;
        }

        private static bool UnderAttack(List<Mobile> enemies, Mobile ally)
        {
            for (int k = 0; k < enemies.Count; ++k)
            {
                if (ReferenceEquals(enemies[k].Combatant, ally))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>A spell that has finished casting and is waiting on its cursor.</summary>
        private static Spell HeldSpell(Mobile m)
        {
            var spell = m == null || m.Deleted ? null : m.Spell as Spell;

            return spell != null && !spell.IsCasting && m.Target != null ? spell : null;
        }

        /// <summary>
        /// What a body hits for, over eighty: the weapon in hand, or for a
        /// creature with none its own damage range -- an ettin's fists are
        /// not a mage's.
        /// </summary>
        private static double DamageOf(Mobile m)
        {
            var weapon = Wielded(m);

            if (weapon != null)
            {
                return WeaponDamage(weapon);
            }

            var bc = m as BaseCreature;

            return bc == null ? 0.0 : Clamp01((bc.DamageMin + bc.DamageMax) / 80.0);
        }

        /// <summary>
        /// Armour as this era counts it: the suit's rating for a body in one,
        /// the hide's for a creature -- which wears nothing and read as naked.
        /// </summary>
        private static double ArmorOf(Mobile m)
        {
            return m == null || m.Deleted ? 0.0 : Math.Max((double)m.ArmorRating, m.VirtualArmor);
        }

        private static BaseWeapon Wielded(Mobile m)
        {
            if (m == null || m.Deleted)
            {
                return null;
            }

            return (m.FindItemOnLayer(Layer.OneHanded) as BaseWeapon) ?? (m.FindItemOnLayer(Layer.TwoHanded) as BaseWeapon);
        }

        private static double WeaponDamage(BaseWeapon w)
        {
            return w == null ? 0.0 : Clamp01((w.MinDamage + w.MaxDamage) / 80.0);
        }

        private static double SkillOf(Mobile m, SkillName skill)
        {
            return m == null ? 0.0 : Clamp01(m.Skills[skill].Value / 120.0);
        }

        // -- action legality -------------------------------------------------

        /// <summary>
        /// Whether the shard would actually honour this action right now.
        ///
        /// Masking is not a nicety. Unmasked, most of early training is spent
        /// proposing casts the bot cannot afford, and the only signal that comes
        /// back is "nothing happened" -- a far weaker teacher than never sampling
        /// the action at all. Index 0 (hold) is always legal, which is what
        /// guarantees the mask can never be entirely closed.
        /// </summary>
        public bool Legal(int action)
        {
            if (action == 0)
            {
                return true;
            }

            RefreshInventory();

            var bot = m_Body.Mobile;

            if (bot == null || bot.Deleted || !bot.Alive)
            {
                return false;
            }

            var foe = m_Body.Foe;

            // The world's swing hold (RlWorld.SwingHoldMs): a body that has
            // just swung stands for the animation before it steps again. The
            // hit lands when the combat timer says; only the feet wait.
            if (bot.NextCombatTime != m_LastNextCombat)
            {
                m_LastNextCombat = bot.NextCombatTime;
                m_HoldUntil = Core.TickCount + RlWorld.SwingHoldMs;
            }

            if (action >= 1 && action <= 11)
            {
                if (RlWorld.SwingHoldMs > 0 && Fight is RlWorldFight && Core.TickCount - m_HoldUntil < 0)
                {
                    return false;
                }

                return m_Body.CanStep && !LeavesArena(bot, action);
            }

            // The belt, the trance and the open build are a bot's. A creature
            // has none of them and is never offered them: the mask says so,
            // and the policy sees why in the inventory and pool fields.
            var asBot = m_Body.Bot;

            if (!m_Body.HasKit && action >= 13 && action <= 17)
            {
                return false;
            }

            // A throw needs a bot's cursor handling; the trance's floor and
            // the open build are a bot's too.
            if (asBot == null && (action == 17 || action >= 35 && action <= 51))
            {
                return false;
            }

            // Protocol 15: a verb group this body was not dealt is off, and
            // the policy can see which (the rep_* fields).
            if (!RlRepertoire.Allows(m_Repertoire, action))
            {
                return false;
            }

            if (action == 12)
            {
                // Illegal once the foe is already the combatant, which under the
                // tactic above is nearly always. Kept in the space rather than
                // removed so the protocol and every trained checkpoint stay valid.
                return foe != null && foe.Alive && bot.Combatant != foe && !InPrecast;
            }

            if (action == 13)
            {
                return CanBandage();
            }

            // In the world a potion only when it is needed: a bow needs a free
            // hand, so every needless drink was a bow off and on again.
            bool world = Fight is RlWorldFight;

            if (action == 14)
            {
                return m_Heal > 0 && (!world || bot.Hits < bot.HitsMax - 20);
            }

            if (action == 15)
            {
                return m_Cure > 0 && (!world || bot.Poisoned);
            }

            if (action == 16)
            {
                return m_Refresh > 0 && (!world || bot.Stam < bot.StamMax / 2);
            }

            if (action == 17)
            {
                // A throw opens a cursor of its own, and a second cursor cancels
                // the first: the held spell would be lost with its mana.
                return foe != null && m_Expl > 0 && !IsCasting(bot) && !m_Body.CursorOpen && !InPrecast;
            }

            if (action == 32)
            {
                var held = HeldSpell(bot);

                // Nothing lands during the precast window; that is the window.
                if (held == null || InPrecast)
                {
                    return false;
                }

                // A harmful release needs the foe in spell range as well as in
                // sight: fights now open at 18 tiles, spells reach 12, and a
                // spell held through the window and released at its close was
                // fizzling out of range -- the one behaviour the window exists
                // to test, masked as legal and then punished.
                return RlActions.ForSpell(held) >= 29
                       || (foe != null && foe.Alive && bot.InLOS(foe) && bot.InRange(foe, 12));
            }

            if (action == 33)
            {
                // Only while the words are still being spoken, and only once.
                return IsCasting(bot) && !m_Body.HoldTarget;
            }

            if (action >= 35 && action <= 44)
            {
                // Spending the open build's points: only in the pre-fight
                // window, only while there are points, only below GM.
                return InPrecast && m_Pool >= TrainStep
                       && bot.Skills[TrainSkills[action - 35]].Base < LabTemplate.GmPerSkill;
            }

            if (action >= 45 && action <= 48)
            {
                // A weapon skill, protocol 11: the same rule, and only for a
                // body whose kit is still to be decided -- a halberd with a
                // hundred in Swords is a halberd that wasted a hundred points.
                return m_KitOpen && InPrecast && m_Pool >= TrainStep
                       && bot.Skills[WeaponTrainSkills[action - 45]].Base < LabTemplate.GmPerSkill;
            }

            if (action >= 49 && action <= 51)
            {
                // Twenty-five stat points, protocol 11: in the window, while
                // the stat pool has them, below the cap.
                return InPrecast && m_StatPool >= StatStep && StatOf(asBot, action - 49) < StatCap;
            }

            if (action == 34)
            {
                // Entering the trance is a skill use; staying in it is the roll.
                return !bot.Meditating && bot.Skills[SkillName.Meditation].Base >= (asBot != null ? 0.1 : CreatureMeditation)
                       && bot.Mana < bot.ManaMax && !IsCasting(bot)
                       && Core.TickCount - bot.NextSkillTime >= 0;
            }

            if (action >= 18 && action <= 31 || action == 52 || action >= 61 && action <= 72)
            {
                // One spell at a time: a new cast over a standing cursor takes
                // the cursor with it, so the held spell has to be released first.
                if (IsCasting(bot) || m_Body.CursorOpen || !CanCast(bot))
                {
                    return false;
                }

                // An ally verb (protocol 19) needs an ally in reach to land
                // on; a heal on a whole one is the net's to learn, not the
                // mask's to refuse (the self-casts were never refused).
                if (action >= 64 && SlotAlly(bot, (action - 64) % 3) == null)
                {
                    return false;
                }

                if (action >= 61 && action <= 63 && AllyTarget(bot, action == 63) == null)
                {
                    return false;
                }

                if (Core.TickCount - bot.NextSpellTime < 0)
                {
                    return false;
                }

                // Magic reflection (protocol 15): not while one stands, and
                // not while reactive armour or protection holds the one
                // defensive slot this era allows.
                if (action == 52 && (bot.MagicDamageAbsorb > 0 || !bot.CanBeginAction(typeof(DefensiveSpell))))
                {
                    return false;
                }

                bool self = action >= 29;

                if (!self && (foe == null || !foe.Alive || !bot.InLOS(foe)))
                {
                    return false;
                }

                return bot.Mana >= ManaCost(action) && m_Reagents > 0;
            }

            if (action >= 53 && action <= 60)
            {
                return LegalParty(action, bot, foe, asBot);
            }

            return false;
        }

        // -- action execution ------------------------------------------------

        /// <summary>
        /// Re-issues the standing action on a tick where no decision was taken.
        ///
        /// Only the positioning actions repeat. Those are the ones whose effect is
        /// per-tick -- a single Step is one tile, so without the repeat a policy on
        /// frame-skip 5 would walk at a fifth of the speed the scripted tactics do
        /// and the comparison would be measuring latency, not tactics. Everything
        /// from index 13 up is a discrete event guarded by its own game timer, and
        /// repeating those would drink five potions where the policy asked for one.
        /// </summary>
        public void Repeat()
        {
            if (m_LastAction >= 1 && m_LastAction <= 12)
            {
                Execute(m_LastAction);
            }
        }

        public void Execute(int action)
        {
            var bot = m_Body.Mobile;
            var foe = m_Body.Foe;

            m_LastAction = action;

            // In demonstration mode the scripted tactic has already acted; the
            // policy's choice is recorded for comparison but must not be applied,
            // or the bot would take two actions in one tick.
            if (DemoAction >= 0 || bot == null || !bot.Alive || action == 0)
            {
                return;
            }

            Settle();

            if (!Legal(action))
            {
                // Illegal actions are held rather than clamped to a neighbour.
                // Substituting a different action would teach the policy that the
                // mask is advisory, and the mask is the only thing keeping the
                // action space tractable.
                return;
            }

            if (action >= 1 && action <= 8)
            {
                m_Body.Step((Direction)(action - 1));
                return;
            }

            // Legal has already refused the bot-only verbs for anything else.
            var asBot = m_Body.Bot;

            switch (action)
            {
                case 9: Approach(foe); return;
                case 10: m_Body.StepAwayFrom(foe); return;
                case 11: Strafe(bot, foe); return;
                case 12: Engage(foe); return;
                case 13: m_Body.Bandage(); return;
                case 14: m_Body.Drink<GreaterHealPotion>(); return;
                case 15: m_Body.Drink<GreaterCurePotion>(); return;
                case 16: m_Body.Drink<TotalRefreshPotion>(); return;
                case 17: asBot.ThrowPotion<GreaterExplosionPotion>(foe); return;
                case 32: Release(foe); return;
                case 33: m_Body.HoldTarget = true; return;
                case 34: bot.UseSkill(SkillName.Meditation); return;
            }

            if (action >= 35 && action <= 44)
            {
                Train(asBot, TrainSkills[action - 35]);
                m_Pool -= TrainStep;
                return;
            }

            if (action >= 45 && action <= 48)
            {
                Train(asBot, WeaponTrainSkills[action - 45]);
                m_Pool -= TrainStep;

                // When each weapon skill was first bought: Outfit breaks a
                // tie between two at the same level in favour of the earlier.
                if (m_WeaponTrainTick[action - 45] == Int64.MinValue)
                {
                    m_WeaponTrainTick[action - 45] = Core.TickCount;
                }

                return;
            }

            if (action >= 49 && action <= 51)
            {
                Raise(asBot, action - 49);
                m_StatPool -= StatStep;
                return;
            }

            // Protocol 16: a new target, or something said out loud.
            if (action >= 53 && action <= 56)
            {
                Retarget(Candidate(action, bot));
                return;
            }

            if (action >= 57 && action <= 60)
            {
                m_LastBarkTick = Core.TickCount;

                if (Fight != null)
                {
                    Fight.Barked();
                }

                RlParty.Bark(this, action - 57, foe);
                return;
            }

            var spell = SpellFor(action, bot);

            if (spell != null)
            {
                // A cast lands the moment it completes, as it always has, unless
                // hold_cast (33) is taken while the words are being spoken: then
                // the cursor stands until release (32). The first version of
                // this protocol held every cast and made release a separate
                // decision, at a bias high enough that a spell was never left
                // to lapse -- and after 27M steps the policy had held for zero
                // decisions, in every body. It had paid half a decision of
                // latency on every spell for a choice it could not sample. So
                // the default is the old behaviour at no cost, and holding is a
                // choice made during the cast, where the policy has three to
                // five decisions to try it.
                m_AllyCast = action >= 61;
                m_AllySlot = action >= 64 ? (action - 64) % 3 : -1;
                m_Body.Cast(spell, action >= 64 ? (object)SlotAlly(bot, m_AllySlot)
                                   : action >= 61 ? (object)AllyTarget(bot, action == 63)
                                   : action >= 29 ? (object)bot : foe);
            }
        }

        /// <summary>
        /// Lands the held spell: harmful ones on the foe, the rest on the caster.
        ///
        /// This is the half of casting the policy never had. A cast used to land
        /// the instant it finished, so precasting -- pay for the spell out of
        /// reach, walk in holding it, land it with no delay for the victim to
        /// answer -- and every burst built on it were outside the action space.
        /// The scripted precast tactic could do it; the learner could not.
        /// </summary>
        private void Release(Mobile foe)
        {
            var bot = m_Body.Mobile;
            var held = HeldSpell(bot);

            if (held == null)
            {
                return;
            }

            m_Body.HoldTarget = false;

            int kind = RlActions.ForSpell(held);

            // A held ally cast (protocol 19) lands on the ally chosen now,
            // the caster if none stands in reach any more.
            if (kind >= 29 && m_AllyCast)
            {
                var ally = m_AllySlot >= 0 ? SlotAlly(bot, m_AllySlot) : AllyTarget(bot, kind == 31);
                m_Body.Release((object)ally ?? bot);
                return;
            }

            m_Body.Release(kind >= 29 ? (object)bot : foe);
        }

        // -- the precast window ----------------------------------------------
        //
        // RlBridge.PrecastSeconds of every trial in which both duellists stand
        // frozen and blessed: nobody moves, nobody is harmed, and a spell can be
        // finished and held. The fight proper begins when it closes. The foe is
        // frozen too because the alternative -- a scripted archer shooting a
        // mage that cannot move -- is not a precast, it is an execution.
        private long m_PrecastEnd = Int64.MinValue;

        // Set by OpenPrecast, cleared by the timer that unfreezes the pair --
        // after it has dressed a kit-open body. The clock comparison alone ran
        // a beat ahead of the timer: the first "live" decision of a dump-stat
        // body read armour 0, a body observed between the bell and its suit.
        private bool m_WindowOpen;

        private bool InPrecast { get { return m_WindowOpen; } }

        // -- the open build, protocol 10 -------------------------------------
        //
        // An open template (RlVariants: open-halberd, open-archer, open-mage)
        // fixes the stats, the kit and the two skills that make the class and
        // leaves 500 points unspent. The policy spends them here, a skill at
        // a time, with the train_* actions, in the pre-fight window -- which
        // is sized to the pool so there is time to spend all of it. A build
        // is a decision made before the fight, and this is the first time
        // the policy makes one; what a class carries when nobody chose for
        // it is the question, and a class that keeps running away gets to
        // answer it before its build is rewritten by hand.
        //
        // A skill is bought whole (protocol 12). Protocol 10 and 11 sold
        // them 25 points a pick, and the builds came out as GM sets anyway;
        // what the small step cost was the weapon skills: a halberd at 25
        // Fencing is worse than fists, so the first three of the four picks
        // a weapon skill needs were punished and no whole-character body
        // ever got one to GM in ten million steps -- the 100/100/25 body,
        // the natural warrior line, ended a mage on 25 mana. One pick, one
        // skill, and the first sample of "Fencing" is a working halberd.
        public const int TrainStep = 100;

        public static readonly SkillName[] TrainSkills =
        {
            SkillName.Tactics, SkillName.Anatomy, SkillName.Healing, SkillName.Parry,
            SkillName.MagicResist, SkillName.Magery, SkillName.EvalInt, SkillName.Meditation,
            SkillName.Poisoning, SkillName.Wrestling,
        };

        private int m_Pool;

        private static void Train(LabBot bot, SkillName s)
        {
            var sk = bot.Skills[s];

            if (sk.Cap < LabTemplate.GmPerSkill)
            {
                sk.Cap = LabTemplate.GmPerSkill;
            }

            sk.Base = Math.Min(LabTemplate.GmPerSkill, sk.Base + TrainStep);
        }

        private void OpenPrecast(Mobile me, Mobile foe)
        {
            double secs = RlBridge.PrecastSeconds;

            // No window in the field (RlField): a fight that broke out is not
            // a duel that was arranged, and nobody stands frozen at its bell.
            if (me == null || foe == null || DemoAction >= 0 || m_Body.Trial == null)
            {
                return;
            }

            // A creature has no template and so no pool: it stands the window
            // like everyone else and buys nothing in it.
            var bot = m_Body.Bot;
            var template = LabTemplate.Find(m_Body.TemplateName);

            m_Pool = RlVariants.OpenPool(template);
            m_StatPool = RlVariants.StatPool(template);
            m_KitOpen = RlVariants.KitOpen(template);

            // A random player body (RlBuilds): the dice spend the pool the
            // policy would have, before the window, and the bell dresses it
            // in what they chose. The roll goes on the id, so a trace and
            // the endings read by build.
            if (bot != null && RlBuilds.IsRandom(template))
            {
                m_Build = RlBuilds.Roll(RlBuilds.KindOf(template));
                RlBuilds.ApplySkills(m_Build, bot);
                RlBuilds.ApplyStats(m_Build, bot);
                m_Pool = 0;
                m_StatPool = 0;
                m_KitOpen = true;
                m_Id += ":" + m_Build.Label;
            }

            int picks = m_Pool / TrainStep + m_StatPool / StatStep;

            if (picks > 0)
            {
                // One decision per pick at skip 5 (half a second each), plus
                // a second's slack; never shorter than the configured window.
                secs = Math.Max(secs, picks * 0.5 + 1.0);
            }

            if (secs <= 0.0)
            {
                return;
            }

            m_PrecastEnd = Core.TickCount + (long)(secs * 1000.0);
            m_WindowOpen = true;

            foreach (var m in new[] { me, foe })
            {
                m.Frozen = true;
                m.Blessed = true;
            }

            Timer.DelayCall(TimeSpan.FromSeconds(secs), () =>
            {
                // Dressed before the bell rings, so the first live tick sees
                // a body in its kit, not a body pulling plate on under fire.
                if (m_KitOpen && bot != null && !bot.Deleted && bot.Alive)
                {
                    if (m_Build != null)
                    {
                        OutfitRandom(bot, m_Build);
                        RlBridge.LogBuild(m_Id, m_Build);
                    }
                    else
                    {
                        Outfit(bot);
                    }
                }

                // And reflected, if the window is where it bought its Magery:
                // an open body had none at the first tick, when the bell's
                // reflect was put up, and t-rep1 sent every open body into
                // fights against reflecting foes with none of its own.
                Prebuff(me);

                foreach (var m in new[] { me, foe })
                {
                    if (m != null && !m.Deleted)
                    {
                        m.Frozen = false;
                        m.Blessed = false;
                    }
                }

                m_WindowOpen = false;
            });
        }

        /// <summary>
        /// Magic reflection up at the bell for any bot that can cast it
        /// (protocol 15).
        ///
        /// A T2A duellist did not walk into a fight without it, and the prep
        /// time -- the minutes before, the mana regained since -- is assumed
        /// rather than simulated: the spell's own effect at the spell's own
        /// skill floor (fifth circle, 51 Magery), no mana charged, no cursor.
        /// Both sides, the scripted foe included, so the policy learns the
        /// fight everyone actually has, in which the first bolt comes back
        /// and a cheap spell to pop the reflect is the opening. The one
        /// defensive spell at a time this era allows, and the value the spell
        /// itself computes, integer division and all: eight circles for
        /// anything under two hundred combined Magery and Inscription,
        /// fifteen at the cap. Creatures keep their own AI's habits; the meer
        /// captain aside, none puts it up. cast_magic_reflect puts it back.
        /// </summary>
        private static void Prebuff(Mobile m)
        {
            if (!RlBridge.PrebuffReflect || !(m is LabBot) || m.Deleted || !m.Alive || m.MagicDamageAbsorb > 0)
            {
                return;
            }

            double min, max;
            new MagicReflectSpell(m, null).GetCastSkills(out min, out max);

            if (m.Skills[SkillName.Magery].Value < min || !m.CanBeginAction(typeof(DefensiveSpell)))
            {
                return;
            }

            if (!m.BeginAction(typeof(DefensiveSpell)))
            {
                return;
            }

            int value = (int)(m.Skills[SkillName.Magery].Value + m.Skills[SkillName.Inscribe].Value);

            m.MagicDamageAbsorb = (int)(8 + (value / 200) * 7.0);
        }

        // -- protocol 11: the weapon skills, the stats and the kit ----------
        //
        // An open-all body (RlVariants.Whole) has no class: the four weapon
        // skills are on the menu too, bought whole like the rest, and the kit
        // is decided by what it bought when the window closes. Stats for the
        // one body that has them open: 25 a pick from a 25/25/25 floor to
        // the hundred cap, 150 to place.
        public static readonly SkillName[] WeaponTrainSkills =
        {
            SkillName.Fencing, SkillName.Swords, SkillName.Macing, SkillName.Archery,
        };

        public const int StatStep = 25;

        /// <summary>PlayerCaps.cfg StatCap: no stat above a hundred.</summary>
        public const int StatCap = 100;

        private int m_StatPool;
        private bool m_KitOpen;
        private readonly long[] m_WeaponTrainTick = { Int64.MinValue, Int64.MinValue, Int64.MinValue, Int64.MinValue };
        private List<Item> m_Arms;

        /// <summary>The roll, for a random player body; null for everyone else.</summary>
        private RlBuild m_Build;

        public RlBuild Build { get { return m_Build; } }

        /// <summary>
        /// Dresses a random body in what its roll chose: the suit if the
        /// strength carries it (stepping down as Outfit does), the weapon of
        /// its weapon skill, the belt at the rolled counts in place of the
        /// mage's bag the chassis spawned with, reagents only for a caster.
        /// What actually went on is written back to the roll for the log.
        /// </summary>
        private void OutfitRandom(LabBot bot, RlBuild build)
        {
            string worn = null;

            foreach (var suit in new[] { build.Suit, "studded", "leather" })
            {
                if (suit != null && Wear(bot, suit))
                {
                    worn = suit;
                    break;
                }
            }

            build.Suit = worn ?? "none";
            m_Arms = new List<Item>();

            // A non-caster does not carry the chassis's spellbook; a caster
            // keeps it, and the book would block a one-handed weapon's slot
            // either way, so it goes to the pack before the weapon goes on.
            var book = bot.FindItemOnLayer(Layer.OneHanded) as Spellbook;

            if (book != null)
            {
                if (build.Reagents > 0 && bot.Backpack != null)
                {
                    bot.Backpack.DropItem(book);
                }
                else
                {
                    book.Delete();
                }
            }

            var weapon = build.Weapon == null ? null : LabGear.BuildWeapon(build.Weapon);

            if (weapon != null)
            {
                if (weapon.Layer == Layer.TwoHanded)
                {
                    var held = bot.FindItemOnLayer(Layer.TwoHanded);

                    if (held != null)
                    {
                        held.Delete();
                    }
                }

                if (bot.EquipItem(weapon))
                {
                    m_Arms.Add(weapon);
                    StockAmmo(bot, weapon as BaseRanged);
                }
                else
                {
                    weapon.Delete();
                    build.Weapon = null;
                }
            }

            var off = bot.FindItemOnLayer(Layer.TwoHanded);

            if (off is BaseShield)
            {
                m_Arms.Add(off);
            }

            SetBelt(bot, build);
            Trim(bot);

            bot.Hits = bot.HitsMax;
            bot.Mana = bot.ManaMax;
            bot.Stam = bot.StamMax;
        }

        private static readonly Type[] BeltTypes =
        {
            typeof(Bandage), typeof(GreaterHealPotion), typeof(GreaterCurePotion), typeof(TotalRefreshPotion),
            typeof(RefreshPotion), typeof(GreaterExplosionPotion), typeof(BagOfAllReagents),
        };

        /// <summary>The belt at the rolled counts, each item only while it fits under the strength's limit.</summary>
        private static void SetBelt(LabBot bot, RlBuild build)
        {
            var pack = bot.Backpack;

            if (pack == null)
            {
                return;
            }

            foreach (var type in BeltTypes)
            {
                foreach (var it in pack.FindItemsByType(type, true))
                {
                    it.Delete();
                }
            }

            if (build.Reagents > 0)
            {
                Give(bot, new BagOfAllReagents(build.Reagents));
            }

            if (build.Bandages > 0)
            {
                Give(bot, new Bandage(build.Bandages));
            }

            for (int n = 0; n < build.Heal; ++n)
            {
                if (!Give(bot, new GreaterHealPotion())) break;
            }

            for (int n = 0; n < build.Cure; ++n)
            {
                if (!Give(bot, new GreaterCurePotion())) break;
            }

            for (int n = 0; n < build.Refresh; ++n)
            {
                if (!Give(bot, new TotalRefreshPotion())) break;
            }

            for (int n = 0; n < build.Explosion; ++n)
            {
                if (!Give(bot, new GreaterExplosionPotion())) break;
            }
        }

        private static int StatOf(LabBot bot, int k)
        {
            return k == 0 ? bot.RawStr : k == 1 ? bot.RawDex : bot.RawInt;
        }

        private static void Raise(LabBot bot, int k)
        {
            if (k == 0)
            {
                bot.RawStr = Math.Min(StatCap, bot.RawStr + StatStep);
            }
            else if (k == 1)
            {
                bot.RawDex = Math.Min(StatCap, bot.RawDex + StatStep);
            }
            else
            {
                bot.RawInt = Math.Min(StatCap, bot.RawInt + StatStep);
            }

            // A bar that just grew is full: the window is blessed, nothing
            // has been lost yet.
            bot.Hits = bot.HitsMax;
            bot.Mana = bot.ManaMax;
            bot.Stam = bot.StamMax;
        }

        /// <summary>
        /// Dresses a kit-open body for what it bought.
        ///
        /// The weapon is the one of the highest weapon skill, the earliest
        /// bought on a tie, and the suit is what that weapon's class fights in
        /// (RlVariants.KitFor); no weapon skill at all is a mage in leather. A
        /// suit the body is not strong enough for -- plate wants sixty at this
        /// era, studded thirty-five -- steps down to the next lighter one
        /// rather than going on in pieces, and a weapon it cannot lift stays
        /// in the pack: a 25-strength body that bought Fencing fights with its
        /// fists, which is the lesson. What goes in hand is noted for Rearm,
        /// because LabSide took its inventory of the hands on the first tick,
        /// when they were empty.
        /// </summary>
        private void Outfit(LabBot bot)
        {
            int best = -1;
            double bestBase = 0.0;

            for (int k = 0; k < WeaponTrainSkills.Length; ++k)
            {
                double b = bot.Skills[WeaponTrainSkills[k]].Base;

                if (b <= 0.0)
                {
                    continue;
                }

                if (best < 0 || b > bestBase || (b == bestBase && m_WeaponTrainTick[k] < m_WeaponTrainTick[best]))
                {
                    best = k;
                    bestBase = b;
                }
            }

            string weaponName, suitName;
            RlVariants.KitFor(best < 0 ? SkillName.Wrestling : WeaponTrainSkills[best], out weaponName, out suitName);

            foreach (var suit in new[] { suitName, "studded", "leather" })
            {
                if (suit != null && Wear(bot, suit))
                {
                    break;
                }
            }

            m_Arms = new List<Item>();

            var weapon = LabGear.BuildWeapon(weaponName);

            if (weapon != null)
            {
                // A two-handed weapon needs the shield hand, as in
                // LabTemplate.EquipWeapon; the kits here never pair the two,
                // but a suit that fell back might have.
                if (weapon.Layer == Layer.TwoHanded)
                {
                    var held = bot.FindItemOnLayer(Layer.TwoHanded);

                    if (held != null)
                    {
                        held.Delete();
                    }
                }

                if (bot.EquipItem(weapon))
                {
                    m_Arms.Add(weapon);
                    StockAmmo(bot, weapon as BaseRanged);
                }
                else
                {
                    weapon.Delete();
                }
            }

            // The shield goes to the pack with the sword on a cast.
            var off = bot.FindItemOnLayer(Layer.TwoHanded);

            if (off is BaseShield)
            {
                m_Arms.Add(off);
            }

            // The belt follows the kit, as it does on the class templates: a
            // body that armed itself gets the warrior's (150 bandages, 15
            // heal, 8 cure, 8 total refresh) on top of the mage's it was
            // spawned with, each item only while it fits under the strength's
            // limit. And if the suit and weapon alone tipped it over,
            // bandages come out first, then cure potions: a body blocked at
            // zero stamina is worse than one short a few dressings.
            if (m_Arms.Count > 0 && Wielded(bot) != null)
            {
                TopUp(bot, LabTemplate.Find("gm-halberd"));
            }

            Trim(bot);

            bot.Hits = bot.HitsMax;
            bot.Mana = bot.ManaMax;
            bot.Stam = bot.StamMax;
        }

        private static bool Fits(LabBot bot, Item it)
        {
            return Mobile.BodyWeight + bot.TotalWeight + (int)Math.Ceiling(it.Weight * Math.Max(1, it.Amount)) <= bot.MaxWeight;
        }

        private static bool Give(LabBot bot, Item it)
        {
            if (!Fits(bot, it))
            {
                it.Delete();
                return false;
            }

            it.LootType = LootType.Blessed;
            bot.Backpack.DropItem(it);
            return true;
        }

        private static void TopUp(LabBot bot, LabTemplate belt)
        {
            var pack = bot.Backpack;

            if (pack == null || belt == null)
            {
                return;
            }

            int need = belt.Bandages - pack.GetAmount(typeof(Bandage), true);

            if (need > 0)
            {
                Give(bot, new Bandage(need));
            }

            for (int n = pack.GetAmount(typeof(GreaterHealPotion), true); n < belt.HealPotions; ++n)
            {
                if (!Give(bot, new GreaterHealPotion())) break;
            }

            for (int n = pack.GetAmount(typeof(GreaterCurePotion), true); n < belt.CurePotions; ++n)
            {
                if (!Give(bot, new GreaterCurePotion())) break;
            }

            for (int n = pack.GetAmount(typeof(TotalRefreshPotion), true); n < belt.TotalRefreshPotions; ++n)
            {
                if (!Give(bot, new TotalRefreshPotion())) break;
            }
        }

        private static void Trim(LabBot bot)
        {
            var pack = bot.Backpack;

            if (pack == null)
            {
                return;
            }

            foreach (var type in new[] { typeof(Bandage), typeof(GreaterCurePotion), typeof(GreaterHealPotion) })
            {
                while (Mobile.BodyWeight + bot.TotalWeight > bot.MaxWeight)
                {
                    var it = pack.FindItemByType(type, true);

                    if (it == null)
                    {
                        break;
                    }

                    if (it.Amount > 10)
                    {
                        it.Amount -= 10;
                    }
                    else
                    {
                        it.Delete();
                    }
                }
            }
        }

        /// <summary>The whole suit or none of it; false if a piece refused.</summary>
        private static bool Wear(LabBot bot, string suit)
        {
            var worn = new List<Item>();

            foreach (var piece in LabGear.BuildSuit(suit))
            {
                if (bot.EquipItem(piece))
                {
                    worn.Add(piece);
                    continue;
                }

                piece.Delete();

                foreach (var w in worn)
                {
                    w.Delete();
                }

                return false;
            }

            return worn.Count > 0;
        }

        /// <summary>
        /// LabTemplate.StockAmmo, smaller. Two hundred bolts is more than a
        /// duel fires and twenty stones where five hundred is fifty -- and a
        /// forty-strength body that bought Archery is at 180 stones of limit
        /// with its bag already near a hundred.
        /// </summary>
        private static void StockAmmo(LabBot bot, BaseRanged ranged)
        {
            if (ranged == null || ranged.AmmoType == null || bot.Backpack == null)
            {
                return;
            }

            var ammo = Activator.CreateInstance(ranged.AmmoType) as Item;

            if (ammo == null)
            {
                return;
            }

            ammo.Amount = 200;
            ammo.LootType = LootType.Blessed;
            bot.Backpack.DropItem(ammo);
        }

        /// <summary>
        /// LabSide.Rearm for a body dressed at the bell. LabSide notes what is
        /// in hand on its first tick, which for a kit-open body is nothing, so
        /// the first cast or potion would clear the hands for the rest of the
        /// fight. Same pacing as there: not while a drink is pending, not
        /// mid-cast or under an unheld cursor, one item per action delay.
        /// </summary>
        public void Rearm()
        {
            var bot = m_Body.Bot;

            if (m_Arms == null || m_Arms.Count == 0 || bot == null || bot.Deleted || !bot.Alive || bot.DrinkPending)
            {
                return;
            }

            if (IsCasting(bot) || (bot.CursorOpen && !bot.HoldTarget) || Core.TickCount - bot.NextActionTime < 0)
            {
                return;
            }

            foreach (var item in m_Arms)
            {
                if (item.Deleted || item.Parent == bot || item.RootParent != bot)
                {
                    continue;
                }

                if (bot.EquipItem(item))
                {
                    bot.NextActionTime = Core.TickCount + Mobile.ActionDelay;
                }

                return;
            }
        }

        /// <summary>
        /// Drops the hold once there is nothing to hold.
        ///
        /// A cast that fizzled or was disturbed never opens a cursor, and a
        /// cursor left standing thirty seconds is cancelled by the core. Either
        /// way HoldTarget would stay up, and the next potion thrown would sit
        /// on its cursor until the fuse went off in the bot's hand.
        /// </summary>
        private void Settle()
        {
            var bot = m_Body.Mobile;

            if (DemoAction < 0 && bot != null && !bot.Deleted && m_Body.HoldTarget && !IsCasting(bot) && !m_Body.CursorOpen)
            {
                m_Body.HoldTarget = false;
            }
        }

        /// <summary>
        /// A bandage that can land. Bandaging is not a combat action on this
        /// shard: inside the combat window the delay is floored at twelve seconds
        /// and either side's swing ends the attempt. Offered anyway, the policy
        /// tried it four to six times a fight and healed under a hit point --
        /// a free action with nothing behind it.
        /// </summary>
        private bool CanBandage()
        {
            var bot = m_Body.Mobile;

            return m_Body.HasKit && bot != null && BandageContext.GetContext(bot) == null && m_Bandages > 0
                   && !RlShard.BandagingLocked(bot);
        }

        // Compass offsets in Direction order, which is also the order of the
        // step_n .. step_nw actions.
        private static readonly int[] m_StepX = { 0, 1, 1, 1, 0, -1, -1, -1 };
        private static readonly int[] m_StepY = { -1, -1, 0, 1, 1, 1, 0, -1 };

        /// <summary>
        /// Whether a movement action would carry the bot out of its own arena.
        ///
        /// An arena is a patch of open ground with nothing at its edge, and a
        /// draw costs less than a loss. Put together, the best answer to a fight
        /// that is going badly was to leave: in 75 percent of its duels with the
        /// tank mage the 25-hit-point mage ended at a mean distance over twenty
        /// tiles from a foe in a field fourteen across, one of them at 91,
        /// "completing" a dozen energy bolts from far outside their range. It
        /// read as a timeout-heavy matchup. It was the policy walking off the
        /// board.
        ///
        /// Only outward steps are refused, and only at the edge. A bot that is
        /// already outside -- spawned there, or carried there by a script -- can
        /// always walk back in or along, and approach is never refused, so the
        /// mask cannot trap anything. Retreat and strafe pick their own
        /// direction, so at the edge they are simply off; the compass steps
        /// remain for moving along it.
        /// </summary>
        private bool LeavesArena(Mobile bot, int action)
        {
            var arena = m_Body.Arena;

            if (arena == null || action == 9)
            {
                return false;
            }

            int dx = bot.X - arena.Center.X;
            int dy = bot.Y - arena.Center.Y;
            int now = Math.Max(Math.Abs(dx), Math.Abs(dy));

            if (action >= 10)
            {
                return now >= arena.Radius;
            }

            int next = Math.Max(Math.Abs(dx + m_StepX[action - 1]), Math.Abs(dy + m_StepY[action - 1]));

            return next > arena.Radius && next > now;
        }

        /// <summary>
        /// Same two assignments as LabTactic.Engage, which is protected and so
        /// out of reach from here. Warmode plus a combatant is what makes the
        /// core swing timer run at all.
        /// </summary>
        private void Engage(Mobile foe)
        {
            var bot = m_Body.Mobile;

            if (foe == null || !foe.Alive)
            {
                return;
            }

            if (!bot.Warmode)
            {
                bot.Warmode = true;
            }

            if (bot.Combatant != foe)
            {
                bot.Combatant = foe;
            }
        }

        private void Strafe(Mobile bot, Mobile foe)
        {
            if (foe == null)
            {
                return;
            }

            int facing = (int)bot.GetDirectionTo(foe) & 0x7;
            int perp = (facing + 2) & 0x7;

            m_Body.Step((Direction)perp);
        }

        private static Spell SpellFor(int action, Mobile bot)
        {
            switch (action)
            {
                case 18: return new MagicArrowSpell(bot, null);
                case 19: return new HarmSpell(bot, null);
                case 20: return new FireballSpell(bot, null);
                case 21: return new LightningSpell(bot, null);
                case 22: return new MindBlastSpell(bot, null);
                case 23: return new EnergyBoltSpell(bot, null);
                case 24: return new ExplosionSpell(bot, null);
                case 25: return new FlameStrikeSpell(bot, null);
                case 26: return new PoisonSpell(bot, null);
                case 27: return new CurseSpell(bot, null);
                case 28: return new ParalyzeSpell(bot, null);
                case 29: return new RlHealSpell(bot, null);
                case 30: return new RlGreaterHealSpell(bot, null);
                case 31: return new RlCureSpell(bot, null);
                case 52: return new MagicReflectSpell(bot, null);
                // Protocol 19: the same three, landed on an ally (AllyTarget).
                case 61: return new RlHealSpell(bot, null);
                case 62: return new RlGreaterHealSpell(bot, null);
                case 63: return new RlCureSpell(bot, null);
                // Protocol 20: the same three on the ally slot named (SlotAlly).
                case 64: case 65: case 66: return new RlHealSpell(bot, null);
                case 67: case 68: case 69: return new RlGreaterHealSpell(bot, null);
                case 70: case 71: case 72: return new RlCureSpell(bot, null);
            }

            return null;
        }

        /// <summary>Circle mana costs, in the same order as SpellFor.</summary>
        private static int ManaCost(int action)
        {
            switch (action)
            {
                case 18: return 4;   // 1st
                case 19: return 6;   // 2nd
                case 20: return 9;   // 3rd
                case 21: return 11;  // 4th
                case 22: return 14;  // 5th
                case 23: return 20;  // 6th
                case 24: return 20;  // 6th
                case 25: return 40;  // 7th
                case 26: return 9;   // 3rd
                case 27: return 11;  // 4th
                case 28: return 14;  // 5th
                case 29: return 4;   // 1st
                case 30: return 11;  // 4th
                case 31: return 6;   // 2nd
                case 52: return 14;  // 5th, magic reflection
                case 61: return 4;   // the three on an ally (protocol 19)
                case 62: return 11;
                case 63: return 6;
                case 64: case 65: case 66: return 4;   // on a slot (protocol 20)
                case 67: case 68: case 69: return 11;
                case 70: case 71: case 72: return 6;
            }

            return Int32.MaxValue;
        }

        /// <summary>
        /// The least Magery a creature casts with. A bot needs ten, the first
        /// circle's; a creature's cast never fizzles (Spell.CheckFizzle stops at
        /// BaseCreature), and the lab's spawns arrive with a few points of
        /// Magery they never scripted -- a drake with fifteen -- so at ten
        /// every brute became a wizard, casting greater heal and lightning
        /// with a skill that could not hold a candle. Fifty is the least any
        /// stock caster carries (the gazer), so this is the line between a
        /// creature its own AI would have casting and one it would not; a
        /// creature given a mage's skill list by RlCreatureSkills crosses it.
        /// </summary>
        public const double CreatureMagery = 50.0;

        /// <summary>The same line for the trance: not a point or two of Meditation gained mid-fight.</summary>
        public const double CreatureMeditation = 10.0;

        private bool CanCast(Mobile m)
        {
            return m != null && !m.Deleted
                   && m.Skills[SkillName.Magery].Value >= (m_Body.Bot != null ? 10.0 : CreatureMagery);
        }

        private double CastableFraction(Mobile bot)
        {
            if (!CanCast(bot))
            {
                return 0.0;
            }

            int can = 0;

            for (int a = 18; a <= 31; ++a)
            {
                if (bot.Mana >= ManaCost(a))
                {
                    ++can;
                }
            }

            return can / 14.0;
        }

        // -- small helpers ---------------------------------------------------

        private static bool IsCasting(Mobile m)
        {
            return m != null && m.Spell != null && m.Spell.IsCasting;
        }

        private static double Ready(long next, double window)
        {
            long left = next - Core.TickCount;

            if (left <= 0)
            {
                return 1.0;
            }

            return Clamp01(1.0 - left / window);
        }

        private static int Reach(Mobile m)
        {
            var w = m == null ? null : m.Weapon;
            return w == null ? 1 : w.MaxRange;
        }

        private static double WeaponSpeed(Mobile m)
        {
            var w = m == null ? null : m.Weapon as BaseWeapon;
            return w == null ? 0.0 : Clamp01(w.Speed / 60.0);
        }

        private static int Count(Container pack, Type type)
        {
            return pack == null ? 0 : pack.GetAmount(type, true);
        }

        private static readonly Type[] m_ReagentTypes =
        {
            typeof(BlackPearl), typeof(Bloodmoss), typeof(Garlic), typeof(Ginseng),
            typeof(MandrakeRoot), typeof(Nightshade), typeof(SulfurousAsh), typeof(SpidersSilk),
        };


        private static double Clamp01(double v)
        {
            return Clamp(v, 0.0, 1.0);
        }

        private static double Clamp(double v, double lo, double hi)
        {
            if (Double.IsNaN(v))
            {
                return 0.0;
            }

            return v < lo ? lo : v > hi ? hi : v;
        }

        private static string Num(double v)
        {
            return Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The tactic side of the bridge: submit an observation every drive pass and
    /// let RlBridge.Flush apply whatever the policy sends back.
    ///
    /// There is deliberately no fallback behaviour here. A scripted "do something
    /// sensible when the trainer is quiet" would contaminate exactly the measure
    /// this whole rig exists to produce -- you would no longer know which of the
    /// bot's wins were the policy's. With no trainer attached the agent holds, and
    /// a row of zero-damage losses is the correct and legible signal that nobody
    /// was driving.
    /// </summary>
    public class RlTactic : LabTactic
    {
        private RlAgent m_Agent;

        private static int m_NextId;

        /// <summary>
        /// Ids exist for the trainer's logs, not for routing -- actions come back
        /// positionally. A bare counter is therefore enough, and is stable across
        /// the reconnect that a crashed trainer performs.
        /// </summary>
        public static string NextId()
        {
            return (++m_NextId).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The id with the body's template on it, for the trace. Which build
        /// a fight was is otherwise only inferable from the paperdoll fields,
        /// and an open-all body's paperdoll is the thing being asked about.
        /// The bridge routes actions by slot, so the id is the client's alone.
        /// </summary>
        public static string NextId(LabSide t)
        {
            return NextId() + "/" + (t == null || t.TemplateName == null ? "?" : t.TemplateName);
        }

        public override string Name { get { return "rl"; } }

        public override string Purpose
        {
            get { return "Driven by an external policy over RlBridge. Holds if no trainer is attached."; }
        }

        public override void Setup(LabSide t)
        {
            base.Setup(t);

            m_Agent = new RlAgent(t, NextId(t));
            RlBridge.Register(m_Agent);
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;

            if (bot == null || !bot.Alive)
            {
                // Not reached in practice: LabSide.Tick skips a dead bot's
                // tactic. A body that falls while its trial goes on (a party
                // fight, protocol 16) is reaped by RlBridge.ReapFallen.
                return;
            }

            if (m_Agent == null)
            {
                m_Agent = new RlAgent(t, NextId(t));
            RlBridge.Register(m_Agent);
            }

            // Warmode has to be on for the core swing timer to run at all, and
            // leaving that to the policy would make "attack" mean two different
            // things depending on history. The policy chooses targets and timing;
            // it does not choose whether the weapon is drawn.
            if (!bot.Warmode)
            {
                bot.Warmode = true;
            }

            // Same for the combatant, and for the same reason. Every scripted duel
            // tactic calls Engage on every tick for free and spends its turn on
            // footwork; this agent had to spend a whole decision on "attack" to
            // get the same thing, and could not even observe whether it already
            // had. The result was a policy that chose attack nine times in ten and
            // stood at two tiles on a reach-one weapon, because a decision spent
            // attacking is a decision not spent stepping in. In a duel there is
            // one foe, so there is no target choice being taken away.
            //
            // In a party fight there is (protocol 16): the agent's target is
            // its own once chosen, and sticks until it falls; the trial's
            // tick-by-tick pick of the weakest enemy is what it starts from.
            var foe = m_Agent.ResolveTarget(t.Foe);

            if (!ReferenceEquals(foe, t.Foe))
            {
                t.Foe = foe;
            }

            if (foe != null && foe.Alive && bot.Combatant != foe)
            {
                bot.Combatant = foe;
            }

            m_Agent.Begin();
            m_Agent.Rearm();
            m_Agent.Watch();

            if (!RlBridge.DecisionPass)
            {
                m_Agent.Repeat();
                return;
            }

            RlBridge.Submit(m_Agent);
        }
    }

    public static class RlTactics
    {
        /// <summary>Invoked by ScriptCompiler at boot.</summary>
        public static void Initialize()
        {
            LabTactic.Registry["rl"] = () => new RlTactic();

            RlBridge.Configure();
            RlCreatures.Configure();
            RlParty.Configure();
            RlShard.FieldConfigure();
            RlBridge.Start();
        }
    }
}
