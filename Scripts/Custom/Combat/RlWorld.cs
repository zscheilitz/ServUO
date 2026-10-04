using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using Server.Commands;
using Server.Items;
using Server.Mobiles;
using Server.Regions;

namespace Server.Custom.Combat
{
    /// <summary>
    /// A fight in the world, with as many sides as turn up.
    ///
    /// The field's encounter (RlField.cs) was the crew against whatever was
    /// on it: two sides, one of them known in advance. Out here nothing is
    /// known in advance. An orc band falls on a mining crew, the harpies on
    /// the ridge see the fighting and come for both, and the patrol arrives
    /// last; that is one fight with four sides, and every body in it wants
    /// the other three as enemies and its own kind as allies. So a fight is
    /// a list of sides keyed by what RlWorld.SideOf makes of a body, team n
    /// is the n-th side to appear, and Enemies(team) is everyone on the
    /// others. Side one is whoever was struck first, and the verdict is
    /// read from there: Win when they hold the field, Loss when they fell.
    ///
    /// The rest is the encounter's: a blow or a pointer within sight opens
    /// it, kin who can see it join, a body not engaged for a while is
    /// released, forty-five quiet seconds close a stand-off, the clock
    /// closes the rest. Under the policy a body's mind is swapped for the
    /// agent's and put back after.
    /// </summary>
    public sealed class RlWorldFight : RlFight
    {
        private static int m_NextId;

        private sealed class Side
        {
            public string Key;
            public readonly List<Mobile> Members = new List<Mobile>();
            public int AtStart;
            public int Dead;
            public int Left;

            // The ledger (protocol 19): everyone ever enlisted, by worth,
            // and what of it fell. A body that left alive stays in the
            // whole: it survived.
            public double WorthAll;
            public double WorthDead;
        }

        private readonly List<Side> m_Sides = new List<Side>();
        private readonly Dictionary<Mobile, int> m_TeamOf = new Dictionary<Mobile, int>();
        private readonly Dictionary<BaseCreature, AIType> m_WasAI = new Dictionary<BaseCreature, AIType>();
        private readonly Dictionary<BaseCreature, RlAgent> m_Agents = new Dictionary<BaseCreature, RlAgent>();
        private readonly Dictionary<Mobile, long> m_LastNear = new Dictionary<Mobile, long>();
        private readonly HashSet<Mobile> m_Counted = new HashSet<Mobile>();
        private readonly HashSet<Mobile> m_Released = new HashSet<Mobile>();
        private readonly Dictionary<Mobile, int> m_Hits = new Dictionary<Mobile, int>();
        private long m_LastBlow;
        private long m_LastBark = Int64.MinValue / 4;
        private readonly Dictionary<BaseCreature, long> m_Unreachable = new Dictionary<BaseCreature, long>();
        private readonly Dictionary<BaseCreature, long> m_Fleeing = new Dictionary<BaseCreature, long>();
        private int m_Barks;
        private readonly int[] m_MotiveTally = new int[RlMotives.Names.Length];
        private readonly Dictionary<BaseCreature, string> m_Titles = new Dictionary<BaseCreature, string>();
        private readonly Dictionary<Mobile, double> m_Worth = new Dictionary<Mobile, double>();
        private readonly Dictionary<BaseCreature, double[]> m_Dealt = new Dictionary<BaseCreature, double[]>();

        private LabOutcome m_Outcome = LabOutcome.Running;
        private string m_Note;
        private bool m_Aborted;

        public int Id { get; private set; }
        public Map Map { get; private set; }
        public Point3D Where { get; private set; }
        public long Started { get; private set; }
        public long Ended { get; private set; }

        /// <summary>The sides as they stood at the bell: "2 crews v 1 harpies".</summary>
        public string Kind { get; private set; }

        /// <summary>Bodies that arrived after the bell, and how many of those came as kin.</summary>
        public int Joined { get; private set; }
        public int Kin { get; private set; }

        /// <summary>Bodies the policy drove.</summary>
        public int Driven { get; private set; }

        /// <summary>Blows landed on anybody, read off the health bars.</summary>
        public int Blows { get; private set; }

        public RlWorldFight(Map map, Point3D where)
        {
            Id = ++m_NextId;
            Map = map;
            Where = where;
            Started = Core.TickCount;
            m_LastBlow = Started;
        }

        public override bool Finished { get { return m_Outcome != LabOutcome.Running; } }
        public override bool Aborted { get { return m_Aborted; } }
        public override LabOutcome Outcome { get { return m_Outcome; } }
        public override string Note { get { return m_Note; } }
        public override TimeSpan Timeout { get { return RlWorld.Timeout; } }
        public override Arena Arena { get { return null; } }
        public override LabTrial Trial { get { return null; } }
        public override int Sides { get { return m_Sides.Count; } }

        public double Seconds { get { return ((Finished ? Ended : Core.TickCount) - Started) / 1000.0; } }

        public override IEnumerable<Mobile> Members(int team)
        {
            if (team < 1 || team > m_Sides.Count)
            {
                yield break;
            }

            var list = m_Sides[team - 1].Members;

            for (int i = 0; i < list.Count; ++i)
            {
                var m = list[i];

                if (m != null && !m.Deleted && m.Alive)
                {
                    yield return m;
                }
            }
        }

        public override IEnumerable<Mobile> Enemies(int team)
        {
            for (int t = 1; t <= m_Sides.Count; ++t)
            {
                if (t == team)
                {
                    continue;
                }

                foreach (var m in Members(t))
                {
                    yield return m;
                }
            }
        }

        /// <summary>
        /// Whose field it is, from one side: a win for a side that stands
        /// with no enemy standing and an enemy fallen -- its fallen paid
        /// for the win their deaths bought, as in a party; a loss for a
        /// body that fell short of that; the draw for everyone else (the
        /// clock, a stand-off, a side that left).
        /// </summary>
        public override LabOutcome OutcomeFor(int team, bool alive)
        {
            if (m_Outcome == LabOutcome.Running || m_Aborted || team < 1 || team > m_Sides.Count)
            {
                return m_Outcome;
            }

            bool stands = Members(team).Any();
            bool enemyStands = Enemies(team).Any();
            bool enemyDead = m_Sides.Where((s, i) => i + 1 != team).Any(s => s.Dead > 0);

            if (stands && !enemyStands && enemyDead)
            {
                return LabOutcome.Win;
            }

            if (!alive)
            {
                return LabOutcome.Loss;
            }

            return LabOutcome.Timeout;
        }

        private double WorthOf(Mobile m)
        {
            double w;
            return m != null && m_Worth.TryGetValue(m, out w) ? w : RlFight.Worth(m);
        }

        /// <summary>
        /// The ledger's share of a side fallen, by worth, the body asking
        /// left out of both the whole and the fallen (protocol 19).
        /// </summary>
        public override double FallenShare(int team, Mobile except)
        {
            if (team < 1 || team > m_Sides.Count)
            {
                return 0.0;
            }

            var side = m_Sides[team - 1];
            double all = side.WorthAll, dead = side.WorthDead;

            if (except != null && m_Worth.ContainsKey(except) && TeamOf(except) == team)
            {
                double w = WorthOf(except);
                all -= w;

                if (m_Counted.Contains(except))
                {
                    dead -= w;
                }
            }

            return all > 0.0 ? Math.Max(0.0, Math.Min(1.0, dead / all)) : 0.0;
        }

        /// <summary>The share of every other side's worth that fell.</summary>
        public override double KilledShare(int team)
        {
            double all = 0.0, dead = 0.0;

            for (int t = 1; t <= m_Sides.Count; ++t)
            {
                if (t != team)
                {
                    all += m_Sides[t - 1].WorthAll;
                    dead += m_Sides[t - 1].WorthDead;
                }
            }

            return all > 0.0 ? Math.Max(0.0, Math.Min(1.0, dead / all)) : 0.0;
        }

        /// <summary>Every body ever enlisted and not released, dead or alive.</summary>
        public IEnumerable<Mobile> All
        {
            get { return m_Sides.SelectMany(s => s.Members).ToList(); }
        }

        public string KeyOf(int team)
        {
            return team >= 1 && team <= m_Sides.Count ? m_Sides[team - 1].Key : null;
        }

        public int TeamOf(Mobile m)
        {
            int team;
            return m != null && m_TeamOf.TryGetValue(m, out team) ? team : 0;
        }

        public int TeamOf(string key)
        {
            for (int i = 0; i < m_Sides.Count; ++i)
            {
                if (m_Sides[i].Key == key)
                {
                    return i + 1;
                }
            }

            return 0;
        }

        public int Count(int team)
        {
            return Members(team).Count();
        }

        public bool Has(Mobile m)
        {
            return m != null && m_TeamOf.ContainsKey(m);
        }

        public bool WasReleased(Mobile m)
        {
            return m != null && m_Released.Contains(m);
        }

        /// <summary>The bell: the sides as they stood when the fight was noticed.</summary>
        public void Begin()
        {
            foreach (var s in m_Sides)
            {
                s.AtStart = s.Members.Count;
            }

            Kind = String.Join(" v ", m_Sides.Select(s => s.AtStart + " " + s.Key).ToArray());
        }

        /// <summary>
        /// Puts a body on the side its key names, making the side if it is
        /// new. Under the policy (RlWorld.Drivable, and something to answer
        /// with) its mind is swapped for the agent's; otherwise, if it is a
        /// thing that fights, it is pointed at the nearest enemy, which is
        /// what kin aid means to a stock AI. A hand's errand is dropped so
        /// the routine's mover and the agent's never share one body.
        /// </summary>
        public int Enlist(Mobile m, string key, bool kin)
        {
            if (m == null || m.Deleted || !m.Alive || String.IsNullOrEmpty(key) || Has(m))
            {
                return TeamOf(m);
            }

            int team = TeamOf(key);

            if (team == 0)
            {
                m_Sides.Add(new Side { Key = key });
                team = m_Sides.Count;
            }

            m_Sides[team - 1].Members.Add(m);
            m_TeamOf[m] = team;
            m_Hits[m] = m.Hits;

            // Booked as it enlists: a creature's hit points are gone with
            // it once it is deleted.
            double worth = RlFight.Worth(m);
            m_Worth[m] = worth;
            m_Sides[team - 1].WorthAll += worth;
            m_LastNear[m] = Core.TickCount;
            RlWorld.Enter(m, this);

            if (Kind != null)
            {
                ++Joined;

                if (kin)
                {
                    ++Kin;
                }
            }

            var bc = m as BaseCreature;

            if (bc == null)
            {
                return team;
            }

            if (RlShard.IsCrewHand(bc) || RlShard.IsEnrolled(bc))
            {
                RlShard.ClearRoutine(bc);
            }

            if (RlWorld.Drivable(bc) && RlBridge.Enabled && RlBridge.HasBrain && (RlWorld.MaxDriven <= 0 || RlWorld.DrivenNow < RlWorld.MaxDriven))
            {
                Drive(bc, team);
            }
            else if (RlWorld.Fights(bc))
            {
                var current = bc.Combatant as Mobile;

                if (current == null || !current.Alive || !Has(current) || TeamOf(current) == team)
                {
                    var target = RlParty.Nearest(this, team, bc);

                    if (target != null)
                    {
                        bc.Combatant = target;
                        bc.Warmode = true;
                    }
                }
            }

            return team;
        }

        private void Drive(BaseCreature bc, int team)
        {
            var ranger = bc as Ranger;

            if (ranger != null)
            {
                ranger.Driven = true;
            }

            RlPacks.SetDriven(bc, true);
            m_WasAI[bc] = bc.AI;
            bc.AI = AIType.AI_Rl;

            var ai = bc.AIObject as RlCreatureAI;

            if (ai == null)
            {
                // A forced AI, or a creature that refuses the swap: it fights
                // as it was and is counted like the rest.
                m_WasAI.Remove(bc);

                if (ranger != null)
                {
                    ranger.Driven = false;
                }

                RlPacks.SetDriven(bc, false);
                return;
            }

            var body = new RlCreatureBody(bc, ai, this, team, true);
            var agent = new RlAgent(body, RlTactic.NextId() + "/" + bc.GetType().Name);

            agent.Skill = RlWorld.Skill;
            ai.Adopt(agent);
            ai.Activate();
            m_Agents[bc] = agent;
            RlBridge.Register(agent);
            RlWorld.DrivenNow++;
            ++Driven;

            // The deal (protocol 19): a pair drawn for the body as it is
            // driven, kept for the fight, in place of its kind's rule -- a
            // training world sees the spread the arena deals rather than
            // one pair a kind. Empty on the live shard.
            var deal = RlWorld.MotiveDeal;

            if (deal != null && deal.Length > 0)
            {
                double k, s;
                RlBridge.DrawMotive(deal, out k, out s);
                m_Dealt[bc] = new[] { k, s };
            }

            if (!bc.Warmode)
            {
                bc.Warmode = true;
            }
        }

        public void Tick()
        {
            if (Finished)
            {
                return;
            }

            long now = Core.TickCount;

            foreach (var side in m_Sides)
            {
                foreach (var m in side.Members)
                {
                    if ((m.Deleted || !m.Alive) && m_Counted.Add(m))
                    {
                        ++side.Dead;
                        side.WorthDead += WorthOf(m);
                        Fell(m);
                    }

                    Bar(m, now);

                    if (m.Alive)
                    {
                        Tag(m);
                    }
                }
            }

            // A body not engaged with anybody for long enough -- on nobody
            // in the fight, nobody in the fight on it within sight -- has
            // left it, wherever it stands.
            foreach (var side in m_Sides)
            {
                for (int i = side.Members.Count - 1; i >= 0; --i)
                {
                    var m = side.Members[i];

                    if (m.Deleted || !m.Alive)
                    {
                        continue;
                    }

                    bool near = Engaged(m);
                    long last;

                    if (near || !m_LastNear.TryGetValue(m, out last))
                    {
                        m_LastNear[m] = now;
                    }
                    else if (now - last > RlWorld.LoseSeconds * 1000.0)
                    {
                        Release(m, side);
                    }
                }
            }

            Motivate();
            GiveUp(now);

            var standing = new List<int>();

            for (int t = 1; t <= m_Sides.Count; ++t)
            {
                if (Members(t).Any())
                {
                    standing.Add(t);
                }
            }

            if (standing.Count == 0)
            {
                End(m_Sides[0].Dead > 0 ? LabOutcome.Loss : LabOutcome.Timeout, m_Sides[0].Dead > 0 ? "all fell" : "everyone left");
            }
            else if (standing.Count == 1)
            {
                int t = standing[0];
                bool anyEnemyDead = m_Sides.Where((s, i) => i + 1 != t).Any(s => s.Dead > 0);

                if (t == 1)
                {
                    End(anyEnemyDead ? LabOutcome.Win : LabOutcome.Timeout,
                        anyEnemyDead ? (m_Sides.Skip(1).Any(s => s.Left > 0) ? "the rest left" : "the field is theirs") : "they left");
                }
                else
                {
                    End(m_Sides[0].Dead > 0 ? LabOutcome.Loss : LabOutcome.Timeout,
                        m_Sides[0].Dead > 0 ? m_Sides[0].Key + " fell" : m_Sides[0].Key + " left");
                }
            }
            else if (now - Started > Timeout.TotalMilliseconds)
            {
                End(LabOutcome.Timeout, "the clock");
            }
            else if (now - m_LastBlow > RlWorld.QuietSeconds * 1000.0)
            {
                Truce();
                End(LabOutcome.Timeout, "stand-off");
            }
        }

        /// <summary>
        /// On somebody in the fight within losing range, or somebody in the
        /// fight on it within sight. A pointer alone across rock is not a
        /// fight, which is what the losing range and the stand-off are for.
        /// </summary>
        private bool Engaged(Mobile m)
        {
            int team = TeamOf(m);
            var foe = m.Combatant as Mobile;

            if (foe != null && foe.Alive && Has(foe) && TeamOf(foe) != team && Utility.InRange(m.Location, foe.Location, RlWorld.LoseRange))
            {
                return true;
            }

            foreach (var e in Enemies(team))
            {
                if (ReferenceEquals(e.Combatant, m) && Utility.InRange(m.Location, e.Location, RlWorld.SightRange))
                {
                    return true;
                }
            }

            return false;
        }

        private void Bar(Mobile m, long now)
        {
            int was;
            int hits = m.Deleted ? 0 : m.Hits;

            if (m_Hits.TryGetValue(m, out was) && hits < was)
            {
                ++Blows;
                m_LastBlow = now;
            }

            m_Hits[m] = hits;
        }

        /// <summary>A member that died: its agent goes on watching (the bridge reaps it); its map entry goes now.</summary>
        private void Fell(Mobile m)
        {
            Tally(m as BaseCreature);
            Untag(m);
            RlWorld.Leave(m, this);
        }

        /// <summary>Released with the draw a fight still running pays (RlBridge.Retire), and given back its own mind.</summary>
        private void Release(Mobile m, Side side)
        {
            side.Members.Remove(m);
            m_TeamOf.Remove(m);
            m_LastNear.Remove(m);
            m_Released.Add(m);
            ++side.Left;

            var bc = m as BaseCreature;
            RlAgent agent;

            if (bc != null && m_Agents.TryGetValue(bc, out agent))
            {
                ++m_MotiveTally[agent.Motive];
                m_Agents.Remove(bc);
                RlBridge.Retire(agent);
            }

            Untag(m);
            Restore(bc);
            RlWorld.Leave(m, this);
        }

        private void End(LabOutcome outcome, string note)
        {
            m_Outcome = outcome;
            m_Note = note;
            Ended = Core.TickCount;

            // Terminals for every agent still live, while the bodies can be
            // read; then their own minds back.
            RlBridge.Finish(this);

            foreach (var agent in m_Agents.Values)
            {
                ++m_MotiveTally[agent.Motive];
            }

            m_Agents.Clear();

            foreach (var m in All)
            {
                Untag(m);
                Restore(m as BaseCreature);
                RlWorld.Leave(m, this);
            }

            RlWorld.Closed(this);
        }

        /// <summary>Switched off under it, or folded into another: nothing booked, everyone given back.</summary>
        public void Abort()
        {
            if (Finished)
            {
                return;
            }

            m_Aborted = true;
            m_Outcome = LabOutcome.Fault;
            m_Note = "aborted";
            Ended = Core.TickCount;
            m_Agents.Clear();

            foreach (var m in All)
            {
                Untag(m);
                Restore(m as BaseCreature);
                RlWorld.Leave(m, this);
            }
        }

        private void Restore(BaseCreature bc)
        {
            AIType was;

            if (bc == null || !m_WasAI.TryGetValue(bc, out was))
            {
                return;
            }

            m_WasAI.Remove(bc);
            RlWorld.DrivenNow = Math.Max(0, RlWorld.DrivenNow - 1);

            var ranger = bc as Ranger;

            if (ranger != null)
            {
                ranger.Driven = false;
            }

            RlPacks.SetDriven(bc, false);

            if (bc.Deleted || !bc.Alive)
            {
                return;
            }

            bc.AI = was;

            if (bc.AIObject != null)
            {
                bc.AIObject.Activate();
            }

            if (ranger != null)
            {
                ranger.Resume();
            }

            RlPacks.Resume(bc);

            // Cleared so a hand goes back to work and a monster back to its
            // range; either picks its next fight on its own terms.
            bc.Combatant = null;
            bc.Warmode = false;
        }

        public int DeadOf(int team)
        {
            return team >= 1 && team <= m_Sides.Count ? m_Sides[team - 1].Dead : 0;
        }

        public int LeftOf(int team)
        {
            return team >= 1 && team <= m_Sides.Count ? m_Sides[team - 1].Left : 0;
        }

        /// <summary>"crews:1 harpies:2" -- the dead by side, for the log.</summary>
        public string DeadBySide()
        {
            return String.Join(" ", m_Sides.Select(s => s.Key + ":" + s.Dead).ToArray());
        }

        /// <summary>The world's fights ration barks: one a fight every RlWorld.BarkSeconds, none at zero.</summary>
        public override bool MayBark()
        {
            return RlWorld.BarkSeconds > 0.0 && Core.TickCount - m_LastBark >= RlWorld.BarkSeconds * 1000.0;
        }

        public override void Barked()
        {
            m_LastBark = Core.TickCount;
            ++m_Barks;
        }

        /// <summary>Barks said in this fight.</summary>
        public int Barks { get { return m_Barks; } }

        /// <summary>The bodies the policy drives now, with their agents.</summary>
        public IEnumerable<KeyValuePair<BaseCreature, RlAgent>> Agents { get { return m_Agents; } }

        /// <summary>Bodies the policy drove that left the fight (released, ended, fell) under this motive.</summary>
        public int Tally(int motive)
        {
            return motive >= 0 && motive < m_MotiveTally.Length ? m_MotiveTally[motive] : 0;
        }

        private void Tally(BaseCreature bc)
        {
            RlAgent agent;

            if (bc != null && m_Agents.TryGetValue(bc, out agent))
            {
                ++m_MotiveTally[agent.Motive];
            }
        }

        // -- the tag, the motive, the truce ----------------------------------------------

        /// <summary>
        /// "<fighting a pig: chase>" on the name of every creature in the
        /// fight while it lasts (Mobile.Title, the name's suffix on screen),
        /// so whoever is watching sees who is in it, on whom, and what the
        /// policy is doing with it; the title it had comes back after.
        /// </summary>
        private void Tag(Mobile m)
        {
            var bc = m as BaseCreature;

            if (bc == null || bc.Deleted || !RlWorld.Tag)
            {
                return;
            }

            if (!m_Titles.ContainsKey(bc))
            {
                m_Titles[bc] = bc.Title;
            }

            var foe = bc.Combatant as Mobile;
            RlAgent agent;
            m_Agents.TryGetValue(bc, out agent);

            var sb = new StringBuilder();
            sb.Append(foe != null ? "<fighting " + (foe.Name ?? "?") : "<in a fight");

            if (agent != null)
            {
                sb.Append(": ").Append(agent.IntentName);

                if (agent.Motive != RlMotives.None)
                {
                    sb.Append(", motive ").Append(RlMotives.Name(agent.Motive));
                }
            }

            sb.Append('>');
            var tag = sb.ToString();

            if (bc.Title != tag)
            {
                bc.Title = tag;
            }
        }

        private void Untag(Mobile m)
        {
            var bc = m as BaseCreature;
            string had;

            if (bc == null || !m_Titles.TryGetValue(bc, out had))
            {
                return;
            }

            m_Titles.Remove(bc);

            if (!bc.Deleted && bc.Title != had)
            {
                bc.Title = had;
            }
        }

        /// <summary>
        /// The motive of every body the policy drives, read off the fight
        /// each tick by its rule (RlWorld.MotiveFor: its tribe's, else its
        /// kind's). A rule of kill k and survive s: press while the side's
        /// share of the hit points on the field is at least s/(k+s), stand
        /// below that, flee when hurt below FleeBelow scaled by 2s/(k+s) --
        /// never at s = 0, twice as soon at k = 0 -- and outweighed (an almost
        /// dead ettin does not run from a sheep); the fearless never flee. The four words (press, flee, stand, none) are themselves.
        /// </summary>
        private void Motivate()
        {
            if (m_Agents.Count == 0)
            {
                return;
            }

            // Lanchester's square: a side's fighting strength is its hit
            // points times its numbers, so three cougars on a troll (3 x 174
            // against 1 x 184) are the stronger side and press together.
            var strength = new double[m_Sides.Count + 1];
            double total = 0.0;

            for (int t = 1; t <= m_Sides.Count; ++t)
            {
                int count = 0;
                double hits = 0.0;

                foreach (var m in Members(t))
                {
                    hits += m.Hits;
                    ++count;
                }

                strength[t] = hits * count;
                total += strength[t];
            }

            foreach (var kv in m_Agents)
            {
                var bc = kv.Key;
                var agent = kv.Value;

                if (bc.Deleted || !bc.Alive)
                {
                    continue;
                }

                string rule = RlWorld.MotiveFor(bc);
                int motive = RlMotives.None;
                double kill, survive;
                double[] dealt;
                bool odds = RlWorld.Odds(rule, out kill, out survive);

                // The pair dealt (protocol 19) over the kind's rule; the
                // scripted layer's motive is read off it as before.
                if (m_Dealt.TryGetValue(bc, out dealt))
                {
                    kill = dealt[0];
                    survive = dealt[1];
                    odds = true;
                }

                // Fleeing a foe it cannot reach (GiveUp): all survive, and
                // the scripted Flee whatever the strengths say.
                long fleeUntil;

                if (m_Fleeing.TryGetValue(bc, out fleeUntil) && Core.TickCount < fleeUntil)
                {
                    agent.Motive = RlMotives.Flee;
                    agent.SetOdds(0.0, 1.0);
                    continue;
                }

                if (odds)
                {
                    int team = TeamOf(bc);
                    double own = team > 0 ? strength[team] : 0.0;
                    double share = total > 0.0 ? own / total : 1.0;
                    double sum = kill + survive;
                    double threshold = survive / sum;
                    double fleeAt = RlWorld.FleeBelow * 2.0 * survive / sum;

                    if (fleeAt > 0.0 && bc.HitsMax > 0 && bc.Hits < bc.HitsMax * fleeAt && share < threshold && !RlWorld.IsFearless(bc))
                    {
                        motive = RlMotives.Flee;
                    }
                    else if (share >= threshold)
                    {
                        motive = RlMotives.Press;
                    }
                    else
                    {
                        motive = RlMotives.Stand;
                    }
                }
                else
                {
                    motive = RlMotives.Parse(rule);
                    kill = motive == RlMotives.Press ? 1.0 : motive == RlMotives.Flee ? 0.0 : 0.5;
                    survive = 1.0 - kill;
                }

                agent.Motive = motive;

                // The pair is the body's input and its reward's weights
                // (protocol 17): what the mask does today the net is to
                // learn from these.
                agent.SetOdds(kill, survive);
            }
        }

        /// <summary>
        /// A body whose target is beyond any path for GiveUpSeconds -- out
        /// of sight, or in sight through a window with no bow and no spell
        /// to send through it: a farmer behind a wall, the undead against
        /// it -- lets it go: released with the truce, so it goes back to its
        /// round instead of leaning on the wall. The retarget (Drive) has
        /// had GiveUpSeconds to find it a foe it can reach first.
        /// </summary>
        private void GiveUp(long now)
        {
            if (RlWorld.GiveUpSeconds <= 0.0 || m_Agents.Count == 0)
            {
                return;
            }

            foreach (var kv in m_Agents.ToList())
            {
                var bc = kv.Key;
                var agent = kv.Value;

                if (bc.Deleted || !bc.Alive)
                {
                    continue;
                }

                var foe = bc.Combatant as Mobile;
                bool stuck = foe != null && agent.PathFailed && !bc.InRange(foe, 1) && (!bc.InLOS(foe) || !agent.Ranged);
                long since;

                if (!stuck)
                {
                    m_Unreachable.Remove(bc);
                    m_Fleeing.Remove(bc);
                    continue;
                }

                if (!m_Unreachable.TryGetValue(bc, out since))
                {
                    m_Unreachable[bc] = now;
                    continue;
                }

                if (now - since < RlWorld.GiveUpSeconds * 1000.0)
                {
                    continue;
                }

                // Out of reach and still being hit -- a caster on a perch
                // no path climbs -- is not a body to hand back to its own
                // mind where it stands: that mind has no path either, and
                // every bolt makes the caster its combatant again. It
                // flees first (Motivate: the scripted Flee, 0/1, for the
                // give-up time), and is let go from wherever that took it.
                long fled;

                if (RlAgent.IsRanged(foe) && foe.InLOS(bc) && foe.InRange(bc, 12) && !m_Fleeing.TryGetValue(bc, out fled))
                {
                    m_Fleeing[bc] = now + (long)(RlWorld.GiveUpSeconds * 1000.0);
                    m_Unreachable[bc] = now;

                    if (RlWorld.Verbose)
                    {
                        Console.WriteLine("RlWorld: {0} cannot reach {1} at {2},{3},{4} and is under fire; fleeing.",
                                          bc.Name, foe.Name, foe.X, foe.Y, foe.Z);
                    }

                    continue;
                }

                m_Unreachable.Remove(bc);
                m_Fleeing.Remove(bc);

                long until = now + (long)(RlWorld.TruceSeconds * 1000.0);

                if (bc.NextReacquireTime < until)
                {
                    bc.NextReacquireTime = until;
                }

                RlWorld.SetTruce(bc, until, foe.Location);

                int team = TeamOf(bc);

                if (team > 0)
                {
                    Release(bc, m_Sides[team - 1]);
                }
            }
        }

        /// <summary>
        /// A stand-off's truce: everybody still standing gets
        /// RlWorld.TruceSeconds in which its own AI does not look for a
        /// target and the world does not draw it into a neighbour's fight,
        /// so the pack wanders off instead of opening the same fight again
        /// ten seconds later.
        /// </summary>
        private void Truce()
        {
            long until = Core.TickCount + (long)(RlWorld.TruceSeconds * 1000.0);

            foreach (var m in All)
            {
                var bc = m as BaseCreature;

                if (bc == null || bc.Deleted || !bc.Alive)
                {
                    continue;
                }

                if (bc.NextReacquireTime < until)
                {
                    bc.NextReacquireTime = until;
                }

                // Where the nearest of the other sides stands: the pack
                // walks away from there first.
                int team = TeamOf(bc);
                Mobile nearest = null;
                double best = double.MaxValue;

                foreach (var o in All)
                {
                    if (o == null || o.Deleted || !o.Alive || TeamOf(o) == team)
                    {
                        continue;
                    }

                    double d = bc.GetDistanceToSqrt(o);

                    if (d < best)
                    {
                        best = d;
                        nearest = o;
                    }
                }

                if (nearest != null)
                {
                    RlWorld.SetTruce(bc, until, nearest.Location);
                }
                else
                {
                    RlWorld.SetTruce(bc, until);
                }
            }
        }

        /// <summary>Whether a side of that key is in the fight (the tour's filter).</summary>
        public bool HasSide(string key)
        {
            return !String.IsNullOrEmpty(key) && TeamOf(key) != 0;
        }

        public string Describe()
        {
            var sb = new StringBuilder();

            sb.AppendFormat(CultureInfo.InvariantCulture, "#{0} at {1},{2} {3:0}s {4} blow(s) {5} bark(s): ", Id, Where.X, Where.Y, Seconds, Blows, Barks);

            for (int t = 1; t <= m_Sides.Count; ++t)
            {
                if (t > 1)
                {
                    sb.Append(" v ");
                }

                var s = m_Sides[t - 1];
                sb.AppendFormat("{0} {1}", Count(t), s.Key);

                if (s.Dead > 0 || s.Left > 0)
                {
                    sb.AppendFormat(" ({0} dead, {1} left)", s.Dead, s.Left);
                }
            }

            if (Finished)
            {
                sb.AppendFormat(" -> {0} ({1})", Outcome, Note);
            }

            return sb.ToString();
        }

        private string Mind(BaseCreature bc)
        {
            RlAgent agent;

            if (bc == null || !m_Agents.TryGetValue(bc, out agent))
            {
                return "";
            }

            return " policy " + agent.IntentName + (agent.Motive != RlMotives.None ? "/" + RlMotives.Name(agent.Motive) : "") + " " + RlNet.ActionName(agent.LastAction);
        }

        public IEnumerable<string> Roster()
        {
            for (int t = 1; t <= m_Sides.Count; ++t)
            {
                foreach (var m in Members(t))
                {
                    var bc = m as BaseCreature;

                    yield return String.Format("    [{0} {1}] {2} at {3},{4} hp {5}/{6}{7}{8}", t, m_Sides[t - 1].Key,
                                               m.Name ?? m.GetType().Name, m.X, m.Y, m.Hits, m.HitsMax,
                                               Mind(bc),
                                               m.Combatant != null ? String.Format(CultureInfo.InvariantCulture, " on {0} at {1:0} tile(s)", m.Combatant.Name ?? "?", m.GetDistanceToSqrt(m.Combatant)) : "");
                }
            }
        }
    }

    /// <summary>
    /// The world's fights: opened when anything strikes anything, grown as
    /// the sides arrive, driven by the policy, scored, logged.
    ///
    /// The trigger is EventSink.AggressiveAction, raised from
    /// Mobile.DoHarmful for every swing and every harmful spell, so no core
    /// file is touched. The sides are RlWorld.SideOf: players and their
    /// pets one side, the crews and the patrols one side, a tribe
    /// (RlAggro) one side each, and anything else its own kind. Who picks a
    /// fight with whom is RlAggro's, by team; this only notices.
    ///
    /// Config/RlWorld.cfg. `[rlworld` in game, and the same verbs on
    /// Logs/RlWorld/control.txt for a shard nobody is logged into.
    /// </summary>
    public static class RlWorld
    {
        // -- config ------------------------------------------------------------

        public static bool AutoStart { get; set; }
        public static bool Enabled { get; private set; }
        public static string ModelPath { get; set; }
        public static int Skill { get; set; }
        public static bool KinAid { get; set; }
        public static int SightRange { get; set; }
        public static int LoseRange { get; set; }
        public static double LoseSeconds { get; set; }
        public static TimeSpan Timeout { get; set; }
        public static double QuietSeconds { get; set; }
        public static int MaxDriven { get; set; }
        public static int MaxSide { get; set; }
        public static int MaxFights { get; set; }
        public static bool Verbose { get; set; }
        public static bool KitHands { get; set; }

        /// <summary>Seconds after a stand-off in which a body neither looks for a target nor is drawn into a neighbour's fight.</summary>
        public static double TruceSeconds { get; set; }

        /// <summary>Seconds between barks in one fight; zero silences the world's fights.</summary>
        public static double BarkSeconds { get; set; }

        /// <summary>"<fighting a pig: chase>" on the names of everything in a fight.</summary>
        public static bool Tag { get; set; }

        /// <summary>Under "auto": flee below this fraction of health (the fearless never); press when the side's hit points are this many times everything against it.</summary>
        public static double FleeBelow { get; set; }

        /// <summary>The hunt's switch: a pressing body whose target is farther than HuntFar turns to the nearest enemy within HuntNear; zero disables.</summary>
        public static int HuntFar { get; set; }
        public static int HuntNear { get; set; }

        /// <summary>Milliseconds a body that has just swung stands before it steps again (the animation); zero off.</summary>
        public static int SwingHoldMs { get; set; }

        /// <summary>Milliseconds between one body's target changes (each an anger sound and a pillage animation on a creature); zero off.</summary>
        public static int RetargetMs { get; set; }

        /// <summary>Seconds a body keeps at a target that is out of sight and beyond any path before it lets it go; zero off.</summary>
        public static double GiveUpSeconds { get; set; }

        /// <summary>Whom the town guards answer for: "players" (the default) or "everyone" (stock).</summary>
        public static string GuardsAnswer { get; set; }

        /// <summary>Seconds between the tour's moves (go auto).</summary>
        public static int TourSeconds { get; set; }

        private static readonly Dictionary<string, string> m_Motive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> m_Fearless = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<BaseCreature, long> m_Truce = new Dictionary<BaseCreature, long>();
        private static readonly Dictionary<BaseCreature, Point3D> m_TruceFrom = new Dictionary<BaseCreature, Point3D>();
        public static string ControlPath { get; set; }

        /// <summary>What the policy drives, of hostiles, crews, patrols, prey, animals, pets, townsfolk.</summary>
        public static readonly HashSet<string> Drive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string> m_Kit = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static int DrivenNow { get; set; }

        public static void Configure()
        {
            AutoStart = Config.Get("RlWorld.Enabled", false);
            ModelPath = Config.Get("RlWorld.Model", "ml/runs/t-field-b/policy.rlnet");
            Skill = Config.Get("RlWorld.Skill", 10);
            KinAid = Config.Get("RlWorld.KinAid", true);
            SightRange = Config.Get("RlWorld.SightRange", 14);
            LoseRange = Config.Get("RlWorld.LoseRange", 30);
            LoseSeconds = Config.Get("RlWorld.LoseSeconds", 12.0);
            Timeout = TimeSpan.FromSeconds(Config.Get("RlWorld.TimeoutSeconds", 180.0));
            QuietSeconds = Config.Get("RlWorld.QuietSeconds", 25.0);
            MaxDriven = Config.Get("RlWorld.MaxDriven", 64);
            MaxSide = Config.Get("RlWorld.MaxSide", 8);
            MaxFights = Config.Get("RlWorld.MaxFights", 60);
            Verbose = Config.Get("RlWorld.Verbose", true);
            KitHands = Config.Get("RlWorld.KitHands", true);
            ControlPath = Config.Get("RlWorld.ControlFile", "Logs/RlWorld/control.txt");
            TruceSeconds = Config.Get("RlWorld.TruceSeconds", 60.0);
            BarkSeconds = Config.Get("RlWorld.BarkSeconds", 8.0);
            Tag = Config.Get("RlWorld.Tag", true);
            FleeBelow = Config.Get("RlWorld.FleeBelow", 0.2);
            HuntFar = Config.Get("RlWorld.HuntFar", 8);
            HuntNear = Config.Get("RlWorld.HuntNear", 6);
            SwingHoldMs = Config.Get("RlWorld.SwingHoldMs", 700);
            RetargetMs = Config.Get("RlWorld.RetargetMs", 4000);
            GiveUpSeconds = Config.Get("RlWorld.GiveUpSeconds", 10.0);
            GuardsAnswer = Config.Get("RlWorld.GuardsAnswer", "players").Trim().ToLowerInvariant();
            TourSeconds = Math.Max(5, Config.Get("RlWorld.TourSeconds", 30));
            RlNet.MotiveWeight = Config.Get("RlWorld.MotiveWeight", 4.0);
            RlNet.Compel = Config.Get("RlWorld.Compel", true);
            MotiveDeal = RlBridge.ParseMotiveDeal(Config.Get("RlWorld.MotiveDeal", ""));
            RlPace.Enabled = Config.Get("RlWorld.Pace", true);
            SetMotives(Config.Get("RlWorld.Motive", "hostiles:0.7/0.3,predators:0.5/0.5,crews:0.5/0.5,patrols:0.5/0.5,pets:0.5/0.5,townsfolk:0.3/0.7,prey:0.2/0.8,animals:0.2/0.8"));

            m_Fearless.Clear();

            foreach (var name in Config.Get("RlWorld.Fearless", "undead,daemons,elementals,plants,vermin").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                m_Fearless.Add(name.Trim());
            }

            Drive.Clear();

            foreach (var kind in Config.Get("RlWorld.Drive", "hostiles,crews,patrols").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                Drive.Add(kind.Trim());
            }

            m_Kit.Clear();

            foreach (var entry in Config.Get("RlWorld.Kit", "FieldMiner:gatherer-miner,FieldLumberjack:gatherer-woodsman,FieldFarmer:gatherer-farmer,FieldRancher:gatherer-farmer")
                                       .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var part = entry.Split(':');

                if (part.Length == 2)
                {
                    m_Kit[part[0].Trim()] = part[1].Trim();
                }
            }

            RlAggro.Configure();
            RlPatrols.Configure();
            RlFlocks.Configure();
            RlPacks.Configure();
            RlEncounters.Configure();
        }

        public static void Initialize()
        {
            CommandSystem.Register("RlWorld", AccessLevel.Administrator, OnCommand);
            EventSink.AggressiveAction += OnAggression;
            EventSink.ServerStarted += () =>
            {
                if (AutoStart)
                {
                    Start(s => Console.WriteLine("RlWorld: " + s));
                }

                StartControl();
            };
        }

        // -- state -----------------------------------------------------------------

        private static readonly List<RlWorldFight> m_Live = new List<RlWorldFight>();
        private static readonly List<RlWorldFight> m_Done = new List<RlWorldFight>();
        private static readonly Dictionary<Mobile, RlWorldFight> m_FightOf = new Dictionary<Mobile, RlWorldFight>();
        private static readonly HashSet<BaseCreature> m_Kitted = new HashSet<BaseCreature>();
        private static Timer m_Driver;
        private static bool m_Busy;
        private static long m_LastScan;
        private static long m_LastKit;
        private const int ScanMs = 500;

        public static int Wins { get; private set; }
        public static int Losses { get; private set; }
        public static int Draws { get; private set; }
        public static int Merged { get; private set; }

        public static IEnumerable<RlWorldFight> Live { get { return m_Live; } }
        public static IEnumerable<RlWorldFight> Done { get { return m_Done; } }

        public static void Start(Action<string> reply)
        {
            if (!Enabled)
            {
                Enabled = true;
            }

            string netNote = null;

            if (!RlNet.Loaded && !String.IsNullOrEmpty(ModelPath))
            {
                netNote = RlNet.Load(ModelPath);
            }

            ClearTags();
            SetGuards();

            if (m_Driver == null)
            {
                m_Driver = Timer.DelayCall(CombatLab.TickInterval, CombatLab.TickInterval, DriveTimer);
            }

            int sorted = RlAggro.Enabled ? RlAggro.Apply() : 0;
            var patrols = RlPatrols.Deploy();
            var flocks = RlFlocks.Adopt();
            var demo = RlEncounters.Enabled ? RlEncounters.Start() : "demo off";
            var packs = RlPacks.Deploy();

            if (reply != null)
            {
                reply(String.Format("rlworld on: policy {0}; drives {1}; aggro {2} ({3} creature(s) sorted); {4}; {5}; {6}; {7}",
                    RlNet.Loaded ? RlNet.Model : RlBridge.Connected ? "a trainer on the bridge" : "NONE (" + (netNote ?? "no model") + "), fights are watched only",
                    String.Join(",", Drive.ToArray()), RlAggro.Enabled ? "on" : "off", sorted, patrols, flocks, packs, demo));
            }
        }

        public static void Stop(Action<string> reply)
        {
            if (!Enabled)
            {
                return;
            }

            Enabled = false;

            foreach (var f in m_Live)
            {
                f.Abort();
            }

            m_Live.Clear();
            m_FightOf.Clear();
            m_Truce.Clear();
            ClearTags();
            GuardedRegion.Filter = null;

            foreach (var t in m_Tours.Values.ToList())
            {
                StopTour(t.Who);
            }

            DrivenNow = 0;

            if (m_Driver != null)
            {
                m_Driver.Stop();
                m_Driver = null;
            }

            if (reply != null)
            {
                reply("rlworld off: fights released; aggro, patrols and flocks stand until told otherwise");
            }
        }

        /// <summary>
        /// The lab's pass when the lab is not driving one: nobody else asks
        /// the bridge on a shard with no batch running. One pass, one
        /// exchange, as CombatLab.Tick does it.
        /// </summary>
        private static void DriveTimer()
        {
            if (!Enabled || CombatLab.IsRunning || RlShard.FieldEnabled())
            {
                return;
            }

            try
            {
                RlBridge.BeginPass();
                RlBridge.Flush();

                if (RlBridge.Connected && RlBridge.IdleSeconds > 45.0)
                {
                    RlBridge.Heartbeat();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlWorld: drive pass failed: {0}", ex);
            }
        }

        /// <summary>Once a pass, from RlBridge.BeginPass, whoever is driving.</summary>
        public static void Tick()
        {
            if (!Enabled || m_Busy)
            {
                return;
            }

            m_Busy = true;

            try
            {
                TickInner();
            }
            finally
            {
                m_Busy = false;
            }
        }

        private static void TickInner()
        {
            for (int i = m_Live.Count - 1; i >= 0; --i)
            {
                var f = m_Live[i];

                f.Tick();

                if (f.Finished)
                {
                    m_Live.RemoveAt(i);
                }
            }

            long now = Core.TickCount;

            if (now - m_LastScan < ScanMs)
            {
                return;
            }

            m_LastScan = now;

            for (int i = 0; i < m_Live.Count; ++i)
            {
                Recruit(m_Live[i]);
                Hunt(m_Live[i]);
            }

            if (KitHands && now - m_LastKit > 10000)
            {
                m_LastKit = now;

                foreach (var hand in RlShard.CrewHands())
                {
                    Kit(hand);
                }
            }

            RlPatrols.Tick(now);
            RlFlocks.Tick(now);
            RlPacks.Tick(now);
            RlAggro.Tick(now);
        }

        // -- the trigger --------------------------------------------------------------

        private static void OnAggression(AggressiveActionEventArgs e)
        {
            if (!Enabled)
            {
                return;
            }

            try
            {
                Note(e.Aggressor, e.Aggressed);
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlWorld: aggression handler failed: {0}", ex);
            }
        }

        /// <summary>
        /// Something struck at something. If either is in a fight the other
        /// joins it (two fights struck together become one); else a fight
        /// opens with the victim's side first.
        /// </summary>
        public static void Note(Mobile a, Mobile d)
        {
            if (a == null || d == null || ReferenceEquals(a, d) || a.Deleted || d.Deleted || !a.Alive || !d.Alive)
            {
                return;
            }

            if (a.Map == null || a.Map != d.Map || a.Map == Map.Internal)
            {
                return;
            }

            if (a.IsStaff() || d.IsStaff() || a is BaseGuard || d is BaseGuard)
            {
                return;
            }

            var ac = a as BaseCreature;
            var dc = d as BaseCreature;

            if (ac == null && dc == null)
            {
                // Players on players: not this module's business.
                return;
            }

            if ((ac != null && !Counts(ac)) || (dc != null && !Counts(dc)))
            {
                return;
            }

            var ka = SideOf(a);
            var kd = SideOf(d);

            if (ka == null || kd == null || ka == kd)
            {
                return;
            }

            RlWorldFight fa, fd;
            m_FightOf.TryGetValue(a, out fa);
            m_FightOf.TryGetValue(d, out fd);

            if (fa != null && fd != null)
            {
                if (!ReferenceEquals(fa, fd))
                {
                    Merge(fa, fd);
                }

                return;
            }

            var fight = fa ?? fd;

            if (fight == null)
            {
                if (MaxFights > 0 && m_Live.Count >= MaxFights)
                {
                    return;
                }

                fight = new RlWorldFight(d.Map, d.Location);
                fight.Enlist(d, kd, false);
                fight.Enlist(a, ka, false);
                fight.Begin();
                m_Live.Add(fight);

                if (Verbose)
                {
                    Console.WriteLine("RlWorld: fight #{0} at {1},{2}: {3}", fight.Id, d.X, d.Y, fight.Kind);
                }

                return;
            }

            var newcomer = fa == null ? a : d;
            var key = fa == null ? ka : kd;

            if (MaxSide > 0 && fight.Count(fight.TeamOf(key)) >= MaxSide && fight.TeamOf(key) != 0)
            {
                return;
            }

            fight.Enlist(newcomer, key, false);
        }

        /// <summary>Two fights struck together: the younger folds into the older, its bodies re-enlisted where they stood.</summary>
        private static void Merge(RlWorldFight x, RlWorldFight y)
        {
            var keep = x.Id < y.Id ? x : y;
            var drop = ReferenceEquals(keep, x) ? y : x;

            var moved = new List<KeyValuePair<Mobile, string>>();

            foreach (var m in drop.All)
            {
                if (m != null && !m.Deleted && m.Alive)
                {
                    moved.Add(new KeyValuePair<Mobile, string>(m, drop.KeyOf(drop.TeamOf(m))));
                }
            }

            drop.Abort();
            m_Live.Remove(drop);
            ++Merged;

            foreach (var kvp in moved)
            {
                keep.Enlist(kvp.Key, kvp.Value, false);
            }

            if (Verbose)
            {
                Console.WriteLine("RlWorld: fight #{0} folded into #{1}: {2}", drop.Id, keep.Id, keep.Describe());
            }
        }

        internal static void Enter(Mobile m, RlWorldFight f)
        {
            m_FightOf[m] = f;
        }

        internal static void Leave(Mobile m, RlWorldFight f)
        {
            RlWorldFight had;

            if (m != null && m_FightOf.TryGetValue(m, out had) && ReferenceEquals(had, f))
            {
                m_FightOf.Remove(m);
            }
        }

        public static RlWorldFight FightOf(Mobile m)
        {
            RlWorldFight f;
            return m != null && m_FightOf.TryGetValue(m, out f) ? f : null;
        }

        // -- who is who ------------------------------------------------------------------

        /// <summary>A creature a fight can be about: something that can be hurt and is not a shopkeeper.</summary>
        public static bool Counts(BaseCreature bc)
        {
            return bc != null && !bc.Deleted && bc.Alive && !bc.Blessed && !bc.IsInvulnerable && !bc.IsPrisoner && !(bc is BaseVendor) && bc.CanBeDamaged();
        }

        /// <summary>
        /// The side a body belongs to. Players and everything they own are
        /// one side; the crews and the patrols one; a tribe one each; a
        /// creature of no tribe on a spawner's team its team; anything else
        /// its own kind.
        /// </summary>
        public static string SideOf(Mobile m)
        {
            if (m == null)
            {
                return null;
            }

            if (m is PlayerMobile)
            {
                return "players";
            }

            var bc = m as BaseCreature;

            if (bc == null)
            {
                return m is BaseGuard ? "town" : "other";
            }

            var master = bc.GetMaster();

            if (master != null)
            {
                return master is PlayerMobile ? "players" : SideOf(master);
            }

            var packSide = RlPacks.SideOf(bc);

            if (packSide != null)
            {
                return packSide;
            }

            if (RlShard.IsCrewHand(bc) || bc is Ranger || bc.Team == RlShard.CrewTeam)
            {
                return "crews";
            }

            var tribe = RlAggro.TribeOf(bc);

            if (tribe != null)
            {
                return tribe.Name;
            }

            if (bc.Team != 0)
            {
                return "team" + bc.Team;
            }

            return bc.GetType().Name.ToLowerInvariant();
        }

        // -- the guards -----------------------------------------------------------------

        /// <summary>
        /// Whom the town guards answer for. Stock, every criminal act in
        /// town brings a guard who kills on the spot, monsters and NPCs
        /// included; with GuardsAnswer=players the hook in GuardedRegion
        /// (the one core line this module has) lets only a player, or a
        /// player's pet, bring them. The standing guards fight as before.
        /// </summary>
        public static void SetGuards()
        {
            if (GuardsAnswer == "players")
            {
                GuardedRegion.Filter = m =>
                {
                    if (m == null || m.Player)
                    {
                        return true;
                    }

                    var bc = m as BaseCreature;
                    return bc != null && bc.GetMaster() is PlayerMobile;
                };
            }
            else
            {
                GuardedRegion.Filter = null;
            }
        }

        // -- the tour (go auto) -------------------------------------------------------

        private sealed class Tour
        {
            public Mobile Who;
            public string Filter;
            public int FightId = -1;
            public Timer Timer;
        }

        private static readonly Dictionary<Mobile, Tour> m_Tours = new Dictionary<Mobile, Tour>();

        /// <summary>
        /// Whether a fight is of a kind: packs (a monster pack's member in
        /// it), squads or parties (an adventurer), patrols (a ranger), crews
        /// (a field hand), players, big (four bodies or more), any side's
        /// key (orcs, giants, crews...), or nothing for all.
        /// </summary>
        private static bool Matches(RlWorldFight f, string kind)
        {
            if (f == null || f.Finished)
            {
                return false;
            }

            if (String.IsNullOrEmpty(kind) || kind == "any" || kind == "all")
            {
                return true;
            }

            var all = f.Everyone().ToList();

            switch (kind)
            {
                case "packs": case "pack": case "mobs": case "mob":
                    return all.Any(m => m is BaseCreature && !(m is Adventurer) && RlPacks.Of((BaseCreature)m) != null);
                case "squads": case "squad": case "parties": case "party": case "npcs":
                    return all.Any(m => m is Adventurer);
                case "patrols": case "patrol": case "rangers":
                    return all.Any(m => m is Ranger);
                case "hands": case "gatherers":
                    return all.Any(m => RlShard.CrewHand(m));
                case "players":
                    return all.Any(m => m is PlayerMobile);
                case "big":
                    return all.Count >= 4;
            }

            return f.HasSide(kind);
        }

        private static Point3D SpotOf(RlWorldFight f)
        {
            var m = f.Everyone().FirstOrDefault();
            return m != null ? m.Location : f.Where;
        }

        private static void StartTour(Mobile who, string kind, Action<string> reply)
        {
            StopTour(who);

            var tour = new Tour { Who = who, Filter = kind };
            tour.Timer = Timer.DelayCall(TimeSpan.Zero, TimeSpan.FromSeconds(TourSeconds), () => TourTick(tour));
            m_Tours[who] = tour;

            reply(String.Format("touring {0} fights, the newest every {1}s; go stop ends it", String.IsNullOrEmpty(kind) ? "all" : kind, TourSeconds));
        }

        private static bool StopTour(Mobile who)
        {
            Tour t;

            if (who == null || !m_Tours.TryGetValue(who, out t))
            {
                return false;
            }

            if (t.Timer != null)
            {
                t.Timer.Stop();
            }

            m_Tours.Remove(who);
            return true;
        }

        /// <summary>Every TourSeconds: to the newest fight of the kind, unless it is the one already at.</summary>
        private static void TourTick(Tour t)
        {
            var who = t.Who;

            if (who == null || who.Deleted || who.NetState == null || !Enabled)
            {
                StopTour(who);
                return;
            }

            var f = m_Live.LastOrDefault(x => Matches(x, t.Filter));

            if (f == null)
            {
                who.SendMessage(0x3B2, "rlworld: no {0} fight is on; still touring.", String.IsNullOrEmpty(t.Filter) ? "" : t.Filter + " ");
                return;
            }

            if (f.Id == t.FightId)
            {
                return;
            }

            t.FightId = f.Id;
            who.MoveToWorld(SpotOf(f), f.Map);
            who.SendMessage(0x3B2, "rlworld: " + f.Describe());
        }

        // -- motives, the truce, the tags ---------------------------------------------

        /// <summary>
        /// The world's own deal (protocol 19): "k/s:w,..." as the arena's
        /// (RlBridge.ParseMotiveDeal); a body driven in a fight draws its
        /// pair from it in place of its kind's rule. Empty, the rules
        /// stand, which is the live shard.
        /// </summary>
        public static double[][] MotiveDeal { get; set; }

        public static void SetMotives(string spec)
        {
            m_Motive.Clear();

            foreach (var entry in (spec ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var part = entry.Split(':');

                if (part.Length == 2)
                {
                    m_Motive[part[0].Trim()] = part[1].Trim().ToLowerInvariant();
                }
            }
        }

        /// <summary>The rule for a kind or a tribe: kill/survive, press, flee, stand or none; 0.5/0.5 when unset.</summary>
        public static string MotiveFor(string key)
        {
            string rule;
            return key != null && m_Motive.TryGetValue(key, out rule) ? rule : "0.5/0.5";
        }

        /// <summary>A body's rule: its tribe's entry when there is one, else its kind's.</summary>
        public static string MotiveFor(BaseCreature bc)
        {
            var tribe = RlAggro.TribeOf(bc);
            string rule;

            if (tribe != null && m_Motive.TryGetValue(tribe.Name, out rule))
            {
                return rule;
            }

            return MotiveFor(KindOf(bc));
        }

        /// <summary>A rule read as kill/survive weights ("0.7/0.3"; "auto" is 0.5/0.5); false for the four words.</summary>
        public static bool Odds(string rule, out double kill, out double survive)
        {
            kill = survive = 0.5;

            if (String.IsNullOrEmpty(rule) || rule == "auto")
            {
                return true;
            }

            var part = rule.Split('/');
            double k, s;

            if (part.Length == 2
                && Double.TryParse(part[0], NumberStyles.Float, CultureInfo.InvariantCulture, out k)
                && Double.TryParse(part[1], NumberStyles.Float, CultureInfo.InvariantCulture, out s)
                && k >= 0.0 && s >= 0.0 && k + s > 0.0)
            {
                kill = k;
                survive = s;
                return true;
            }

            return false;
        }

        /// <summary>One character a step, for the path verb's reply.</summary>
        private static string Arrow(Direction d)
        {
            switch (d & Direction.Mask)
            {
                case Direction.North: return "N";
                case Direction.Right: return "n";
                case Direction.East: return "E";
                case Direction.Down: return "e";
                case Direction.South: return "S";
                case Direction.Left: return "s";
                case Direction.West: return "W";
                case Direction.Up: return "w";
            }

            return "?";
        }

        public static string MotiveLine()
        {
            return String.Format(CultureInfo.InvariantCulture, "motives {0} (others 0.5/0.5); weight {1:0.##}; compel {4}; flee below {2:0%} x 2s/(k+s); fearless {3}; deal {5}",
                String.Join(",", m_Motive.Select(kv => kv.Key + ":" + kv.Value).ToArray()), RlNet.MotiveWeight, FleeBelow, String.Join(",", m_Fearless.ToArray()),
                RlNet.Compel ? "on" : "off", MotiveDeal == null || MotiveDeal.Length == 0 ? "off (the rules)" : RlBridge.DescribeMotiveDeal(MotiveDeal));
        }

        public static bool IsFearless(BaseCreature bc)
        {
            var tribe = RlAggro.TribeOf(bc);
            return tribe != null && m_Fearless.Contains(tribe.Name);
        }

        internal static void SetTruce(BaseCreature bc, long until)
        {
            m_Truce[bc] = until;
        }

        /// <summary>The truce, and where the other side stood: the pack's walk keeps away from it (PackWalker).</summary>
        internal static void SetTruce(BaseCreature bc, long until, Point3D from)
        {
            m_Truce[bc] = until;
            m_TruceFrom[bc] = from;
        }

        /// <summary>Where the other side stood at the stand-off, while the truce lasts.</summary>
        public static bool TruceAway(BaseCreature bc, out Point3D from)
        {
            from = Point3D.Zero;
            return InTruce(bc) && m_TruceFrom.TryGetValue(bc, out from);
        }

        /// <summary>The truce is over for this body: it looks for a target again now.</summary>
        public static void BreakTruce(BaseCreature bc)
        {
            if (bc == null)
            {
                return;
            }

            m_Truce.Remove(bc);
            m_TruceFrom.Remove(bc);

            if (bc.NextReacquireTime > Core.TickCount)
            {
                bc.NextReacquireTime = Core.TickCount;
            }
        }

        /// <summary>An enemy body of another side at arm's length: what breaks a truce.</summary>
        public static bool EnemyAdjacent(BaseCreature bc)
        {
            if (bc == null || bc.Map == null || bc.Map == Map.Internal)
            {
                return false;
            }

            var side = SideOf(bc);

            if (side == null)
            {
                return false;
            }

            bool found = false;
            var eable = bc.Map.GetMobilesInRange(bc.Location, 1);

            foreach (var o in eable)
            {
                var k = o as BaseCreature;

                if (k == null || ReferenceEquals(k, bc) || k.Deleted || !k.Alive || !Counts(k) || !Fights(k))
                {
                    continue;
                }

                var other = SideOf(k);

                if (other == null || other == side || !bc.IsEnemy(k) || !bc.CanBeHarmful(k, false))
                {
                    continue;
                }

                found = true;
                break;
            }

            eable.Free();
            return found;
        }

        /// <summary>Whether a body is still under a stand-off's truce; an entry that has run out goes as it is read.</summary>
        public static bool InTruce(BaseCreature bc)
        {
            long until;

            if (bc == null || !m_Truce.TryGetValue(bc, out until))
            {
                return false;
            }

            if (Core.TickCount - until >= 0 || bc.Deleted)
            {
                m_Truce.Remove(bc);
                m_TruceFrom.Remove(bc);
                return false;
            }

            return true;
        }

        private static void PruneTruce()
        {
            var gone = m_Truce.Where(kv => Core.TickCount - kv.Value >= 0 || kv.Key.Deleted).Select(kv => kv.Key).ToList();

            foreach (var bc in gone)
            {
                m_Truce.Remove(bc);
                m_TruceFrom.Remove(bc);
            }
        }

        /// <summary>Tags left on names by a fight that never closed (a crash, a save mid-fight) taken off.</summary>
        private static int ClearTags()
        {
            int n = 0;

            foreach (var m in World.Mobiles.Values)
            {
                var bc = m as BaseCreature;

                if (bc != null && bc.Title != null && (bc.Title.StartsWith("<fighting ") || bc.Title.StartsWith("<in a fight")))
                {
                    bc.Title = null;
                    ++n;
                }
            }

            return n;
        }

        /// <summary>What kind of body this is to the Drive list.</summary>
        public static string KindOf(BaseCreature bc)
        {
            if (bc.GetMaster() != null)
            {
                return "pets";
            }

            if (RlShard.IsCrewHand(bc))
            {
                return "crews";
            }

            if (bc is Ranger || bc is Adventurer)
            {
                return "patrols";
            }

            var tribe = RlAggro.TribeOf(bc);

            if (tribe != null)
            {
                return tribe.Role == TribeRole.Prey ? "prey" : "hostiles";
            }

            if (RlShard.IsEnrolled(bc))
            {
                return "townsfolk";
            }

            return RlAggro.IsHunter(bc) ? "hostiles" : "animals";
        }

        /// <summary>Whether the policy takes this body when it is in a fight.</summary>
        public static bool Drivable(BaseCreature bc)
        {
            return Counts(bc) && bc.AIObject != null && Drive.Contains(KindOf(bc));
        }

        /// <summary>
        /// Whether a body may be brought into a fight by sight -- as kin, or
        /// because it is pointing at somebody in it -- and pointed at an
        /// enemy. A pet takes its orders from its master; a townsman and a
        /// deer do not fight; the rest do.
        /// </summary>
        public static bool Fights(BaseCreature bc)
        {
            if (bc == null || bc.GetMaster() != null)
            {
                return false;
            }

            if (RlShard.IsCrewHand(bc) || bc is Ranger || bc.Team == RlShard.CrewTeam)
            {
                return true;
            }

            var tribe = RlAggro.TribeOf(bc);

            if (tribe != null)
            {
                return tribe.Role != TribeRole.Prey;
            }

            if (RlShard.IsEnrolled(bc) || bc is BaseVendor)
            {
                return false;
            }

            return bc.FightMode != FightMode.Aggressor && bc.FightMode != FightMode.None;
        }

        /// <summary>
        /// Who else is in it: anything within sight of a fighting member
        /// that is pointing at somebody in the fight, and with kin aid
        /// anything of a fighting member's own side that can see it.
        /// </summary>
        /// <summary>
        /// The hunt's switch: a pressing body whose target has got away --
        /// farther than HuntFar -- turns to the nearest enemy within HuntNear,
        /// enlisting it on its own side first. The wolf whose goat has run
        /// takes the sheep beside it instead of trailing the goat out of the
        /// fight; a body already in another fight is left to it.
        /// </summary>
        private static void Hunt(RlWorldFight f)
        {
            if (f.Finished || HuntFar <= 0 || HuntNear <= 0)
            {
                return;
            }

            foreach (var kv in f.Agents.ToList())
            {
                var bc = kv.Key;
                var agent = kv.Value;

                if (agent.Motive != RlMotives.Press || bc.Deleted || !bc.Alive || bc.Map == null)
                {
                    continue;
                }

                if (RetargetMs > 0 && Core.TickCount - agent.LastRetargetTick < RetargetMs)
                {
                    continue;
                }

                var target = bc.Combatant as Mobile;

                // A quarry it can reach and still see off: kept. One beyond
                // any path, for a body with nothing to send through a window,
                // is given up for the nearest enemy it can walk to.
                bool blocked = agent.PathFailed && !agent.Ranged && target != null && !bc.InRange(target, 1);

                if (!blocked && target != null && !target.Deleted && target.Alive && bc.InRange(target, HuntFar))
                {
                    continue;
                }

                var key = f.KeyOf(f.TeamOf(bc));
                Mobile best = null;
                double bestDist = double.MaxValue;
                var eable = bc.Map.GetMobilesInRange(bc.Location, HuntNear);

                foreach (var o in eable)
                {
                    var k = o as BaseCreature;

                    if (k == null || ReferenceEquals(k, bc) || ReferenceEquals(k, target) || !Counts(k) || !Fights(k) || InTruce(k))
                    {
                        continue;
                    }

                    var side = SideOf(k);

                    if (side == null || side == key || !bc.IsEnemy(k) || !bc.CanBeHarmful(k, false) || !bc.InLOS(k))
                    {
                        continue;
                    }

                    RlWorldFight other;

                    if (m_FightOf.TryGetValue(k, out other) && !ReferenceEquals(other, f))
                    {
                        continue;
                    }

                    if (blocked && !bc.InRange(k, 1) && !new MovementPath(bc, k.Location).Success)
                    {
                        continue;
                    }

                    double dist = bc.GetDistanceToSqrt(k);

                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = k;
                    }
                }

                eable.Free();

                if (best == null)
                {
                    continue;
                }

                if (!f.Has(best))
                {
                    f.Enlist(best, SideOf(best), false);
                }

                agent.Switch(best);
            }
        }

        private static void Recruit(RlWorldFight f)
        {
            if (f.Finished)
            {
                return;
            }

            foreach (var m in f.Everyone().ToList())
            {
                if (m.Combatant == null || m.Map == null)
                {
                    continue;
                }

                int team = f.TeamOf(m);
                var key = f.KeyOf(team);
                bool room = MaxSide <= 0 || f.Count(team) < MaxSide;
                var eable = m.Map.GetMobilesInRange(m.Location, SightRange);

                foreach (var o in eable)
                {
                    var k = o as BaseCreature;

                    if (k == null || ReferenceEquals(k, m) || k.Deleted || !k.Alive || f.Has(k) || f.WasReleased(k) || m_FightOf.ContainsKey(k) || InTruce(k))
                    {
                        continue;
                    }

                    if (!Counts(k) || !Fights(k))
                    {
                        continue;
                    }

                    var kk = SideOf(k);

                    if (kk == key)
                    {
                        if (KinAid && room && k.InLOS(m))
                        {
                            f.Enlist(k, kk, true);
                            room = MaxSide <= 0 || f.Count(team) < MaxSide;
                        }
                    }
                    else
                    {
                        var target = k.Combatant as Mobile;

                        if (target != null && f.Has(target) && k.InLOS(target) && f.TeamOf(target) != f.TeamOf(kk))
                        {
                            int kt = f.TeamOf(kk);

                            if (kt == 0 || MaxSide <= 0 || f.Count(kt) < MaxSide)
                            {
                                f.Enlist(k, kk, false);
                            }
                        }
                    }
                }

                eable.Free();
            }
        }

        // -- the kit -----------------------------------------------------------------------

        /// <summary>
        /// Once per hand: the lab template its type is assigned (RlWorld.Kit)
        /// -- skills raised where the template has more, the suit over the
        /// shirt, bandages and potions in the pack. A hand that already
        /// carries bandages was kitted before a restart and gets its skills
        /// only.
        /// </summary>
        private static void Kit(BaseCreature hand)
        {
            if (hand == null || hand.Deleted)
            {
                return;
            }

            // A hand kitted before the loot fix carries blessed leather.
            RlPacks.Unbless(hand);

            if (!m_Kitted.Add(hand))
            {
                return;
            }

            string templateName;

            if (!m_Kit.TryGetValue(hand.GetType().Name, out templateName))
            {
                return;
            }

            var t = LabTemplate.Find(templateName);

            if (t == null)
            {
                Console.WriteLine("RlWorld: no template '{0}' for {1}.", templateName, hand.GetType().Name);
                return;
            }

            foreach (var kvp in t.Skills)
            {
                var sk = hand.Skills[kvp.Key];

                if (sk.Base < kvp.Value)
                {
                    sk.Cap = Math.Max(sk.Cap, kvp.Value);
                    sk.Base = kvp.Value;
                }
            }

            var pack = hand.Backpack;

            if (pack != null && pack.GetAmount(typeof(Bandage)) > 0)
            {
                return;
            }

            if (t.Bandages > 0)
            {
                hand.PackItem(new Bandage(t.Bandages));
            }

            for (int i = 0; i < t.HealPotions; ++i)
            {
                hand.PackItem(new GreaterHealPotion());
            }

            for (int i = 0; i < t.CurePotions; ++i)
            {
                hand.PackItem(new GreaterCurePotion());
            }

            if (t.Suit != null && LabGear.HasSuit(t.Suit))
            {
                foreach (var piece in LabGear.BuildSuit(t.Suit))
                {
                    piece.LootType = LootType.Regular;
                    var worn = hand.FindItemOnLayer(piece.Layer);

                    if (worn != null && !(worn is BaseArmor))
                    {
                        worn.Delete();
                    }

                    if (!hand.EquipItem(piece))
                    {
                        piece.Delete();
                    }
                }
            }
        }

        // -- the books --------------------------------------------------------------------

        internal static void Closed(RlWorldFight f)
        {
            PruneTruce();
            m_Done.Add(f);

            if (m_Done.Count > 400)
            {
                m_Done.RemoveRange(0, m_Done.Count - 400);
            }

            switch (f.Outcome)
            {
                case LabOutcome.Win: ++Wins; break;
                case LabOutcome.Loss: ++Losses; break;
                default: ++Draws; break;
            }

            Log(f);

            if (Verbose)
            {
                Console.WriteLine("RlWorld: fight {0}", f.Describe());
            }
        }

        private static readonly object m_LogSync = new object();
        private static bool m_BookChecked;
        private const string BookHeader = "time,id,map,x,y,kind,sides,joined,kin,driven,outcome,note,seconds,dead,blows,policy,barks,press,stand,flee";

        private static void Log(RlWorldFight f)
        {
            try
            {
                var dir = Path.Combine(Core.BaseDirectory, "Logs", "RlWorld");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "fights.csv");

                lock (m_LogSync)
                {
                    // A book with another header (an older column set) is set
                    // aside under the date and a new one begun.
                    if (!m_BookChecked && File.Exists(path))
                    {
                        m_BookChecked = true;
                        string first;

                        using (var reader = new StreamReader(path))
                        {
                            first = reader.ReadLine();
                        }

                        if (first != null && first.Trim() != BookHeader)
                        {
                            File.Move(path, Path.Combine(dir, "fights." + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".csv"));
                        }
                    }

                    if (!File.Exists(path))
                    {
                        File.AppendAllText(path, BookHeader + "\r\n");
                    }

                    File.AppendAllText(path, String.Format(CultureInfo.InvariantCulture,
                        "{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12:0.#},{13},{14},{15},{16},{17},{18},{19}\r\n",
                        DateTime.Now, f.Id, f.Map, f.Where.X, f.Where.Y, (f.Kind ?? "").Replace(',', ' '), f.Sides, f.Joined, f.Kin, f.Driven,
                        f.Outcome, (f.Note ?? "").Replace(',', ' '), f.Seconds, f.DeadBySide(), f.Blows, RlNet.Loaded ? RlNet.Model : RlBridge.Connected ? "client" : "none",
                        f.Barks, f.Tally(RlMotives.Press), f.Tally(RlMotives.Stand), f.Tally(RlMotives.Flee)));
                }
            }
            catch
            {
                // A log that cannot be written is not a reason to lose a fight.
            }
        }

        public static IEnumerable<string> Status()
        {
            yield return String.Format(CultureInfo.InvariantCulture,
                "rlworld {0}; policy {1} (skill {2}); {3} fight(s) live, {4} closed (W {5} L {6} T {7}), {8} folded; {9} body(ies) under the policy now, cap {10}; drives {11}; kin aid {12}; kit {13}; {14}; truce {15}s, stand-off {16}s, bark {17}s, tags {18}",
                Enabled ? "on" : "off",
                RlNet.Loaded ? RlNet.Model : RlBridge.Connected ? "trainer on the bridge" : "none",
                Skill, m_Live.Count, m_Done.Count, Wins, Losses, Draws, Merged, DrivenNow, MaxDriven > 0 ? MaxDriven.ToString() : "none",
                String.Join(",", Drive.ToArray()), KinAid ? "on" : "off", KitHands ? "on" : "off",
                MotiveLine(), TruceSeconds, QuietSeconds, BarkSeconds, Tag ? "on" : "off");

            yield return RlAggro.Describe();
            yield return RlHeals.Describe();

            foreach (var line in RlPatrols.Status().Take(1))
            {
                yield return line;
            }

            yield return RlFlocks.Describe();
            yield return RlPacks.Describe();
            yield return RlEncounters.Describe();

            foreach (var f in m_Live)
            {
                yield return "  " + f.Describe();
            }
        }

        public static IEnumerable<string> Report()
        {
            var done = m_Done.ToList();

            yield return String.Format("{0} fight(s) closed: {1} won, {2} lost, {3} drawn; {4} live", done.Count, Wins, Losses, Draws, m_Live.Count);

            var byKind = new Dictionary<string, int[]>();
            var deadBy = new Dictionary<string, int>();

            foreach (var f in done)
            {
                var kind = String.Join(" v ", (f.Kind ?? "?").Split(new[] { " v " }, StringSplitOptions.None)
                                               .Select(s => s.Substring(s.IndexOf(' ') + 1)).OrderBy(s => s).ToArray());
                int[] row;

                if (!byKind.TryGetValue(kind, out row))
                {
                    byKind[kind] = row = new int[5];
                }

                ++row[0];

                if (f.Outcome == LabOutcome.Win) ++row[1];
                else if (f.Outcome == LabOutcome.Loss) ++row[2];
                else ++row[3];

                row[4] += f.Blows;

                foreach (var part in f.DeadBySide().Split(' '))
                {
                    var kv = part.Split(':');
                    int n;

                    if (kv.Length == 2 && Int32.TryParse(kv[1], out n) && n > 0)
                    {
                        int had;
                        deadBy.TryGetValue(kv[0], out had);
                        deadBy[kv[0]] = had + n;
                    }
                }
            }

            foreach (var kvp in byKind.OrderByDescending(k => k.Value[0]))
            {
                yield return String.Format("  {0,-30} {1,4} fights  W {2,3} L {3,3} T {4,3}  blows {5}", kvp.Key, kvp.Value[0], kvp.Value[1], kvp.Value[2], kvp.Value[3], kvp.Value[4]);
            }

            yield return "  fallen: " + String.Join(", ", deadBy.OrderByDescending(k => k.Value).Select(k => k.Key + " " + k.Value).ToArray());
        }

        public static IEnumerable<string> Census(Map map, Point3D at, int range)
        {
            var counts = new Dictionary<string, int[]>();
            var eable = map.GetMobilesInRange(at, range);

            foreach (var m in eable)
            {
                var bc = m as BaseCreature;

                if (bc == null || bc.Deleted)
                {
                    continue;
                }

                var key = bc.GetType().Name + (bc.Team != 0 ? " t" + bc.Team : "") + " " + SideOf(bc);
                int[] row;

                if (!counts.TryGetValue(key, out row))
                {
                    counts[key] = row = new int[3];
                }

                ++row[0];

                if (bc.Combatant != null) ++row[1];
                if (m_FightOf.ContainsKey(bc)) ++row[2];
            }

            eable.Free();

            yield return String.Format("within {0} of {1},{2} on {3}: {4} kind(s)", range, at.X, at.Y, map, counts.Count);

            foreach (var kvp in counts.OrderByDescending(k => k.Value[0]))
            {
                yield return String.Format("  {0,-40} {1,4}  fighting {2,3}  in a fight {3,3}", kvp.Key, kvp.Value[0], kvp.Value[1], kvp.Value[2]);
            }
        }

        // -- the verbs ---------------------------------------------------------------------

        private static void OnCommand(CommandEventArgs e)
        {
            var arg = new string[e.Length + 1];
            arg[0] = "rlworld";
            Array.Copy(e.Arguments, 0, arg, 1, e.Length);
            Run(arg, s => e.Mobile.SendMessage(0x40, s), e.Mobile);
        }

        public static void Run(string[] arg, Action<string> reply)
        {
            Run(arg, reply, null);
        }

        /// <summary>
        /// status | on | off | fights | log [n] | report | go [id | kind | auto [kind] | stop] | census [x y [r]] |
        /// aggro on|off|status|table|sweep|area x1 y1 x2 y2|area all | patrol status|deploy|recall |
        /// flock Type n x y [range] | flocks | flock clear | kit on|off | drive a,b,c | skill n | cap [side|fights] n |
        /// kin on|off | motive [kind rule | weight n] | truce s | quiet s | bark s | tag on|off | net ... | reset
        /// </summary>
        public static void Run(string[] arg, Action<string> reply, Mobile from)
        {
            var verb = arg.Length > 1 ? arg[1].ToLowerInvariant() : "status";

            try
            {
                switch (verb)
                {
                    case "status":
                        foreach (var line in Status()) reply(line);
                        break;

                    case "on":
                        Start(reply);
                        break;

                    case "off":
                        Stop(reply);
                        break;

                    case "fights":
                        if (m_Live.Count == 0)
                        {
                            reply("no fight is on");
                        }

                        foreach (var f in m_Live)
                        {
                            reply(f.Describe());

                            foreach (var line in f.Roster())
                            {
                                reply(line);
                            }
                        }
                        break;

                    case "log":
                        {
                            int n = arg.Length > 2 ? Math.Max(1, Int32.Parse(arg[2])) : 10;

                            foreach (var f in m_Done.Skip(Math.Max(0, m_Done.Count - n)))
                            {
                                reply(f.Describe());
                            }
                        }
                        break;

                    case "report":
                        foreach (var line in Report()) reply(line);
                        break;

                    case "go":
                        {
                            if (from == null)
                            {
                                reply("go needs a body");
                                break;
                            }

                            string what = arg.Length > 2 ? arg[2].ToLowerInvariant() : "";
                            int id;

                            if (what == "stop")
                            {
                                reply(StopTour(from) ? "tour stopped" : "no tour is on");
                                break;
                            }

                            if (what == "auto" || what == "tour")
                            {
                                StartTour(from, arg.Length > 3 ? arg[3].ToLowerInvariant() : "", reply);
                                break;
                            }

                            RlWorldFight f = null;

                            if (what.Length > 0 && Int32.TryParse(what, out id))
                            {
                                f = m_Live.FirstOrDefault(x => x.Id == id) ?? m_Done.FirstOrDefault(x => x.Id == id);
                            }
                            else
                            {
                                f = m_Live.LastOrDefault(x => Matches(x, what));
                            }

                            if (f == null)
                            {
                                reply(what.Length > 0 ? "no fight of that kind is on" : "no fight is on");
                                break;
                            }

                            from.MoveToWorld(SpotOf(f), f.Map);
                            reply("at fight " + f.Describe());
                        }
                        break;

                    case "census":
                        {
                            Map map = from != null ? from.Map : Map.Felucca;
                            Point3D at = from != null ? from.Location : new Point3D(1344, 1520, 0);
                            int range = 40;

                            if (arg.Length > 3)
                            {
                                at = new Point3D(Int32.Parse(arg[2]), Int32.Parse(arg[3]), 0);
                                map = Map.Felucca;
                            }

                            if (arg.Length > 4)
                            {
                                range = Int32.Parse(arg[4]);
                            }

                            foreach (var line in Census(map, at, range)) reply(line);
                        }
                        break;

                    case "aggro":
                        {
                            var sub = arg.Length > 2 ? arg[2].ToLowerInvariant() : "status";

                            switch (sub)
                            {
                                case "on":
                                    RlAggro.Enabled = true;
                                    reply("aggro on: " + RlAggro.Apply() + " creature(s) sorted");
                                    break;

                                case "off":
                                    RlAggro.Enabled = false;
                                    reply("aggro off: " + RlAggro.Revoke() + " creature(s) put back");
                                    break;

                                case "sweep":
                                    reply("aggro sweep: " + (RlAggro.Applied ? RlAggro.Apply() : 0) + " creature(s) sorted");
                                    break;

                                case "table":
                                    foreach (var line in RlAggro.Table()) reply(line);
                                    break;

                                case "dungeons":
                                    RlAggro.Dungeons = Flag(arg, 3, RlAggro.Dungeons);
                                    reply("aggro dungeons " + (RlAggro.Dungeons ? "on" : "off"));
                                    break;

                                case "area":
                                    if (arg.Length > 3)
                                    {
                                        RlAggro.Area = RlAggro.ParseArea(String.Join(",", arg.Skip(3).ToArray()));
                                    }

                                    reply("aggro area " + (RlAggro.Area == null ? "all" : RlAggro.Area.Value.ToString()));
                                    break;

                                default:
                                    reply(RlAggro.Describe());
                                    break;
                            }
                        }
                        break;

                    case "pack":
                    case "packs":
                        {
                            var sub = arg.Length > 2 ? arg[2].ToLowerInvariant() : "status";

                            switch (sub)
                            {
                                case "deploy":
                                    reply("packs: " + RlPacks.Deploy());
                                    break;

                                case "recall":
                                    reply("packs: " + RlPacks.Recall() + " member(s) recalled");
                                    break;

                                case "roles":
                                    reply("roles: " + String.Join(", ", PartyRole.Names.ToArray()));
                                    break;

                                default:
                                    foreach (var line in RlPacks.Status()) reply(line);
                                    break;
                            }
                        }
                        break;

                    case "demo":
                    case "encounter":
                    case "encounters":
                        RlEncounters.Run(arg, reply);
                        break;

                    case "patrol":
                    case "patrols":
                        {
                            var sub = arg.Length > 2 ? arg[2].ToLowerInvariant() : "status";

                            switch (sub)
                            {
                                case "deploy":
                                    reply("patrols: " + RlPatrols.Deploy());
                                    break;

                                case "recall":
                                    reply("patrols: " + RlPatrols.Recall() + " ranger(s) recalled");
                                    break;

                                default:
                                    foreach (var line in RlPatrols.Status()) reply(line);
                                    break;
                            }
                        }
                        break;

                    case "flock":
                        if (arg.Length > 2 && arg[2].Equals("clear", StringComparison.OrdinalIgnoreCase))
                        {
                            reply("flocks: " + RlFlocks.Clear() + " creature(s) cleared");
                        }
                        else if (arg.Length >= 6)
                        {
                            reply(RlFlocks.Add(arg[2], Int32.Parse(arg[3]), Int32.Parse(arg[4]), Int32.Parse(arg[5]),
                                               arg.Length > 6 ? Int32.Parse(arg[6]) : 20, Map.Felucca));
                        }
                        else
                        {
                            reply("flock Type count x y [range] | flock clear");
                        }
                        break;

                    case "flocks":
                        foreach (var line in RlFlocks.Status()) reply(line);
                        break;

                    case "kit":
                        KitHands = Flag(arg, 2, KitHands);
                        reply("kit " + (KitHands ? "on" : "off"));
                        break;

                    case "kin":
                        KinAid = Flag(arg, 2, KinAid);
                        reply("kin aid " + (KinAid ? "on" : "off"));
                        break;

                    case "drive":
                        if (arg.Length > 2)
                        {
                            Drive.Clear();

                            foreach (var kind in String.Join(",", arg.Skip(2).ToArray()).Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                Drive.Add(kind.Trim());
                            }
                        }

                        reply("drives " + String.Join(",", Drive.ToArray()) + " (of hostiles, crews, patrols, prey, animals, pets, townsfolk)");
                        break;

                    case "skill":
                        if (arg.Length > 2)
                        {
                            Skill = Math.Max(0, Math.Min(10, Int32.Parse(arg[2])));
                        }

                        reply("skill " + Skill + " for bodies enlisted from now");
                        break;

                    case "motive":
                        if (arg.Length > 3)
                        {
                            // motive weight n | flee n: the knobs; else motive <kind|tribe> <rule>.
                            string knob = arg[2].ToLowerInvariant();
                            string val = arg[3].ToLowerInvariant();
                            double n, k, s;

                            if (knob == "compel")
                            {
                                RlNet.Compel = val == "on" || val == "true" || val == "1";
                            }
                            else if (knob == "deal")
                            {
                                // motive deal k/s:w,... | off: the world's own spread (protocol 19).
                                MotiveDeal = val == "off" || val == "none" ? null : RlBridge.ParseMotiveDeal(arg[3]);
                            }
                            else if ((knob == "weight" || knob == "flee") && Double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                            {
                                if (knob == "weight")
                                {
                                    RlNet.MotiveWeight = Math.Max(0.0, n);
                                }
                                else
                                {
                                    FleeBelow = Math.Max(0.0, Math.Min(1.0, n));
                                }
                            }
                            else if (Odds(val, out k, out s) || val == "press" || val == "flee" || val == "stand" || val == "none")
                            {
                                m_Motive[knob] = val;
                            }
                            else
                            {
                                reply("motive: a rule is k/s (kill/survive), press, flee, stand or none");
                            }
                        }

                        reply(MotiveLine());
                        break;

                    case "pace":
                        if (arg.Length > 2)
                        {
                            RlPace.Enabled = arg[2] == "on" || arg[2] == "true" || arg[2] == "1";
                        }

                        reply(RlPace.Enabled
                            ? "pace on: the classic table's class at the client's stride, walk " + Mobile.WalkFoot + " ms, run " + Mobile.RunFoot
                            : "pace off: the stock stride");
                        break;

                    case "path":
                        // path x,y x2,y2 [margin [budget]]: the fight's wide search
                        // (RlPath) between two spots, as a bare mobile -- for a ledge
                        // to be read, and a long way round with a wider box.
                        if (arg.Length > 3)
                        {
                            var a = arg[2].Split(',');
                            var b = arg[3].Split(',');
                            int ax, ay, bx, by, margin = RlPath.Margin, budget = RlPath.MaxNodes;

                            if (arg.Length > 4)
                            {
                                Int32.TryParse(arg[4], out margin);
                            }

                            if (arg.Length > 5)
                            {
                                Int32.TryParse(arg[5], out budget);
                            }

                            if (a.Length >= 2 && b.Length >= 2 && Int32.TryParse(a[0], out ax) && Int32.TryParse(a[1], out ay)
                                && Int32.TryParse(b[0], out bx) && Int32.TryParse(b[1], out by))
                            {
                                var map = Map.Felucca;
                                int az = a.Length > 2 ? Int32.Parse(a[2]) : map.GetAverageZ(ax, ay);
                                int bz = b.Length > 2 ? Int32.Parse(b[2]) : map.GetAverageZ(bx, by);
                                var here = new Point3D(ax, ay, az);
                                var there = new Point3D(bx, by, bz);
                                var core = new MovementPath(here, there, map);
                                int wasMargin = RlPath.Margin, wasBudget = RlPath.MaxNodes;
                                RlPath.Margin = Math.Max(1, margin);
                                RlPath.MaxNodes = Math.Max(1, budget);
                                Direction[] wide;

                                try
                                {
                                    wide = RlPath.Find(here, map, here, there);
                                }
                                finally
                                {
                                    RlPath.Margin = wasMargin;
                                    RlPath.MaxNodes = wasBudget;
                                }

                                reply(String.Format("path {0} -> {1}: core {2}; wide {3} ({4:0.0} ms, {6} expansions, margin {7}, budget {8}){5}",
                                    here, there,
                                    core.Success ? core.Directions.Length + " steps" : "none",
                                    wide == null ? "none" : wide.Length + " steps", RlPath.LastMs,
                                    wide == null ? "" : ": " + String.Join("", Array.ConvertAll(wide, d => Arrow(d))),
                                    RlPath.LastExpansions, margin, budget));
                            }
                            else
                            {
                                reply("path x,y[,z] x2,y2[,z]");
                            }
                        }
                        else
                        {
                            reply(RlPath.Describe());
                        }

                        break;

                    case "spot":
                        // spot x,y [r]: what stands within r tiles -- mobiles with
                        // their z, and items that are a surface, a bridge or a block,
                        // with z and height -- so a staircase that is an item rather
                        // than a static, or a caster's perch, can be found.
                        if (arg.Length > 2)
                        {
                            var a = arg[2].Split(',');
                            int ax, ay, r = 12;

                            if (a.Length >= 2 && Int32.TryParse(a[0], out ax) && Int32.TryParse(a[1], out ay))
                            {
                                if (arg.Length > 3)
                                {
                                    Int32.TryParse(arg[3], out r);
                                }

                                var map = Map.Felucca;
                                var at = new Point3D(ax, ay, map.GetAverageZ(ax, ay));
                                var sb = new StringBuilder();
                                int mobs = 0, items = 0;

                                foreach (var m in map.GetMobilesInRange(at, r))
                                {
                                    if (mobs++ < 24)
                                    {
                                        sb.AppendFormat("  {0} at {1},{2},{3}{4}\n", m.Name, m.X, m.Y, m.Z, m.Alive ? "" : " (dead)");
                                    }
                                }

                                foreach (var it in map.GetItemsInRange(at, r))
                                {
                                    var data = it.ItemData;
                                    bool surface = (data.Flags & TileFlag.Surface) != 0;
                                    bool bridge = (data.Flags & TileFlag.Bridge) != 0;
                                    bool block = (data.Flags & TileFlag.Impassable) != 0;

                                    if (!surface && !bridge && !block)
                                    {
                                        continue;
                                    }

                                    if (items++ < 40)
                                    {
                                        sb.AppendFormat("  {0} (0x{1:X}) at {2},{3},{4} h{5}{6}{7}{8}\n", data.Name, it.ItemID, it.X, it.Y, it.Z, data.Height,
                                            surface ? " surface" : "", bridge ? " bridge" : "", block ? " block" : "");
                                    }
                                }

                                reply(String.Format("spot {0},{1} r{2}: {3} mobile(s), {4} standing/blocking item(s)\n{5}", ax, ay, r, mobs, items, sb.ToString().TrimEnd()));
                            }
                            else
                            {
                                reply("spot x,y [r]");
                            }
                        }
                        else
                        {
                            reply("spot x,y [r]");
                        }

                        break;

                    case "truce":
                        if (arg.Length > 2)
                        {
                            TruceSeconds = Math.Max(0.0, Double.Parse(arg[2], CultureInfo.InvariantCulture));
                        }

                        reply("truce " + TruceSeconds + "s after a stand-off");
                        break;

                    case "quiet":
                        if (arg.Length > 2)
                        {
                            QuietSeconds = Math.Max(1.0, Double.Parse(arg[2], CultureInfo.InvariantCulture));
                        }

                        reply("a stand-off after " + QuietSeconds + "s without a blow");
                        break;

                    case "bark":
                        if (arg.Length > 2)
                        {
                            BarkSeconds = Math.Max(0.0, Double.Parse(arg[2], CultureInfo.InvariantCulture));
                        }

                        reply(BarkSeconds > 0.0 ? "one bark a fight every " + BarkSeconds + "s" : "the world's fights are silent");
                        break;

                    case "tag":
                        Tag = Flag(arg, 2, Tag);

                        if (!Tag)
                        {
                            ClearTags();
                        }

                        reply("tags " + (Tag ? "on" : "off"));
                        break;

                    case "cap":
                        {
                            // cap [n] | cap side n | cap fights n; 0 is no cap.
                            string which = arg.Length > 3 ? arg[2].ToLowerInvariant() : "driven";
                            string num = arg.Length > 3 ? arg[3] : (arg.Length > 2 ? arg[2] : null);

                            if (num != null)
                            {
                                int n = Math.Max(0, Int32.Parse(num));

                                if (which == "side")
                                {
                                    MaxSide = n;
                                }
                                else if (which == "fights")
                                {
                                    MaxFights = n;
                                }
                                else
                                {
                                    MaxDriven = n;
                                }
                            }

                            reply(String.Format("caps: {0} bodies under the policy at once, {1} a side, {2} fights at once (0 is none)", MaxDriven, MaxSide, MaxFights));
                        }
                        break;

                    case "net":
                        RlNet.Run(arg.Skip(1).ToArray(), reply);
                        break;

                    case "reset":
                        m_Done.Clear();
                        Wins = Losses = Draws = Merged = 0;
                        reply("books cleared");
                        break;

                    default:
                        reply("rlworld: status | on | off | fights | log [n] | report | go [id | kind | auto [kind] | stop] | census [x y [r]] | aggro on|off|sweep|table|area ... | patrol status|deploy|recall | pack status|deploy|recall|roles | demo on|off|list|status|check|deploy|recall|clear|tier t|<name> | flock ... | flocks | kit on|off | kin on|off | drive kinds | skill n | cap [side|fights] n | motive [kind|tribe k/s|press|flee|stand|none | weight|flee n] | truce s | quiet s | bark s | tag on|off | net ... | reset");
                        break;
                }
            }
            catch (Exception ex)
            {
                reply("rlworld " + verb + " failed: " + ex.Message);
            }
        }

        private static bool Flag(string[] arg, int at, bool current)
        {
            if (arg.Length <= at)
            {
                return !current;
            }

            var v = arg[at].ToLowerInvariant();
            return v == "on" || v == "true" || v == "1" || v == "yes";
        }

        // -- the control file ---------------------------------------------------------------

        private static Timer m_Watcher;
        private static int m_Consumed;

        /// <summary>
        /// The same verbs on a file, for a shard nobody is logged into:
        /// lines appended to Logs/RlWorld/control.txt are run once each and
        /// answered in control.txt.out (LabControl's arrangement, on a file
        /// of this module's own so the lab's channel is not shared).
        /// </summary>
        private static void StartControl()
        {
            if (m_Watcher != null || String.IsNullOrEmpty(ControlPath))
            {
                return;
            }

            var full = Path.Combine(Core.BaseDirectory, ControlPath);
            var dir = Path.GetDirectoryName(full);

            if (!String.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            m_Consumed = File.Exists(full) ? File.ReadAllLines(full).Length : 0;
            m_Watcher = Timer.DelayCall(TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(1.0), PollControl);
            Reply("# ready. verbs: " + "status on off fights log report census aggro patrol flock flocks kit kin drive skill cap net demo reset");
        }

        private static void PollControl()
        {
            var full = Path.Combine(Core.BaseDirectory, ControlPath);

            if (!File.Exists(full))
            {
                return;
            }

            string[] lines;

            try
            {
                lines = File.ReadAllLines(full);
            }
            catch
            {
                return;
            }

            for (; m_Consumed < lines.Length; ++m_Consumed)
            {
                var line = lines[m_Consumed].Trim();

                if (line.Length == 0 || line.StartsWith("#"))
                {
                    continue;
                }

                Reply("> " + line);

                var arg = ("rlworld " + line).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

                Run(arg, Reply, null);
            }
        }

        private static void Reply(string text)
        {
            try
            {
                var full = Path.Combine(Core.BaseDirectory, ControlPath) + ".out";
                File.AppendAllText(full, DateTime.Now.ToString("HH:mm:ss") + " RlWorld| " + text + Environment.NewLine);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// A flock: something hostile kept up near a spot -- wolves in a wood
    /// with no wolves, for the prey and the crews to meet -- spawned where
    /// a creature can stand, given the spot for a home, the fallen replaced
    /// one at a time. Config/RlWorld.cfg Flock1..Flock16 =
    /// Type:count:x,y:range. Flock creatures are saved with the world and
    /// claimed again after a restart by type and distance from home.
    /// </summary>
    public static class RlFlocks
    {
        private sealed class Flock
        {
            public Type Type;
            public int Count;
            public int X, Y;
            public int Range;
            public string MapName;
            public long LastSpawn;
            public int Spawned;
            public readonly List<BaseCreature> Members = new List<BaseCreature>();

            private Map m_Map;
            private Point3D m_Home;

            /// <summary>The facet, looked up when first asked: Configure runs before the maps exist.</summary>
            public Map Map
            {
                get { return m_Map ?? (m_Map = Map.Parse(MapName) ?? Map.Felucca); }
            }

            public Point3D Home
            {
                get
                {
                    if (m_Home == Point3D.Zero && Map != null)
                    {
                        m_Home = new Point3D(X, Y, Map.GetAverageZ(X, Y));
                    }

                    return m_Home;
                }
            }

            public void Prune()
            {
                Members.RemoveAll(m => m == null || m.Deleted || !m.Alive);
            }
        }

        private static readonly List<Flock> m_Flocks = new List<Flock>();
        private static bool m_Adopted;
        private static long m_LastTick;

        public static double RespawnSeconds { get; set; }

        public static void Configure()
        {
            RespawnSeconds = Math.Max(5.0, Config.Get("RlWorld.FlockRespawnSeconds", 90.0));
            m_Flocks.Clear();

            for (int i = 1; i <= 16; ++i)
            {
                var line = Config.Get("RlWorld.Flock" + i, "");

                if (String.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var part = line.Split(':');
                var xy = part.Length > 2 ? part[2].Split(',') : new string[0];
                int count, x, y, range = 20;

                if (part.Length < 3 || !Int32.TryParse(part[1], out count) || xy.Length < 2
                    || !Int32.TryParse(xy[0], out x) || !Int32.TryParse(xy[1], out y)
                    || (part.Length > 3 && !Int32.TryParse(part[3], out range)))
                {
                    Console.WriteLine("RlFlocks: bad flock '{0}' (Type:count:x,y:range)", line);
                    continue;
                }

                var note = Add(part[0].Trim(), count, x, y, range, "Felucca", false);

                if (note != null)
                {
                    Console.WriteLine("RlFlocks: " + note);
                }
            }
        }

        public static string Add(string typeName, int count, int x, int y, int range, Map map)
        {
            return Add(typeName, count, x, y, range, map == null ? "Felucca" : map.Name, true)
                   ?? String.Format("flock of {0} {1} at {2},{3} range {4}", count, typeName, x, y, range);
        }

        private static string Add(string typeName, int count, int x, int y, int range, string mapName, bool now)
        {
            var type = ScriptCompiler.FindTypeByName(typeName, true);

            if (type == null || !typeof(BaseCreature).IsAssignableFrom(type))
            {
                return "no such creature: " + typeName;
            }

            var f = new Flock
            {
                Type = type,
                Count = Math.Max(0, count),
                X = x,
                Y = y,
                Range = Math.Max(2, range),
                MapName = mapName,
            };

            m_Flocks.Add(f);

            if (now)
            {
                AdoptOne(f);
                Fill(f, Core.TickCount, f.Count);
            }

            return null;
        }

        /// <summary>Flock creatures already in the world (a restart), claimed by type near home; then each flock filled.</summary>
        public static string Adopt()
        {
            if (!m_Adopted)
            {
                m_Adopted = true;

                foreach (var f in m_Flocks)
                {
                    AdoptOne(f);
                }
            }

            int made = 0;

            foreach (var f in m_Flocks)
            {
                made += Fill(f, Core.TickCount, f.Count);
            }

            return String.Format("{0} flock(s), {1} spawned, {2} up", m_Flocks.Count, made, m_Flocks.Sum(f => { f.Prune(); return f.Members.Count; }));
        }

        private static void AdoptOne(Flock f)
        {
            var eable = f.Map.GetMobilesInRange(f.Home, f.Range * 2);

            foreach (var m in eable)
            {
                var bc = m as BaseCreature;

                if (bc != null && bc.GetType() == f.Type && !bc.Deleted && bc.Alive && !bc.Controlled && !f.Members.Contains(bc)
                    && f.Members.Count < f.Count)
                {
                    f.Members.Add(bc);
                }
            }

            eable.Free();
        }

        public static void Tick(long now)
        {
            if (m_Flocks.Count == 0 || now - m_LastTick < 5000)
            {
                return;
            }

            m_LastTick = now;

            foreach (var f in m_Flocks)
            {
                f.Prune();

                if (f.Members.Count < f.Count && now - f.LastSpawn > RespawnSeconds * 1000.0)
                {
                    Fill(f, now, 1);
                }
            }
        }

        private static int Fill(Flock f, long now, int allowed)
        {
            f.Prune();
            int made = 0;

            while (f.Members.Count < f.Count && made < allowed)
            {
                BaseCreature bc;

                try
                {
                    bc = Activator.CreateInstance(f.Type) as BaseCreature;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("RlFlocks: could not make a {0}: {1}", f.Type.Name, ex.Message);
                    return made;
                }

                if (bc == null)
                {
                    return made;
                }

                var spot = Spot(f.Map, f.Home, f.Range);

                bc.Home = f.Home;
                bc.RangeHome = f.Range;
                bc.MoveToWorld(spot, f.Map);

                if (bc.AIObject != null)
                {
                    bc.AIObject.Activate();
                }

                f.Members.Add(bc);
                f.LastSpawn = now;
                ++f.Spawned;
                ++made;
            }

            return made;
        }

        private static Point3D Spot(Map map, Point3D home, int range)
        {
            for (int i = 0; i < 40; ++i)
            {
                int x = home.X + Utility.RandomMinMax(-range, range);
                int y = home.Y + Utility.RandomMinMax(-range, range);
                int z = map.GetAverageZ(x, y);

                if (map.CanSpawnMobile(x, y, z))
                {
                    return new Point3D(x, y, z);
                }
            }

            return home;
        }

        public static int Clear()
        {
            int gone = 0;

            foreach (var f in m_Flocks)
            {
                foreach (var bc in f.Members)
                {
                    if (bc != null && !bc.Deleted)
                    {
                        bc.Delete();
                        ++gone;
                    }
                }

                f.Members.Clear();
            }

            m_Flocks.Clear();
            return gone;
        }

        public static string Describe()
        {
            if (m_Flocks.Count == 0)
            {
                return "flocks: none";
            }

            return "flocks: " + String.Join("; ", m_Flocks.Select(f => { f.Prune(); return String.Format("{0} x{1} at {2},{3} ({4} up, {5} spawned)", f.Type.Name, f.Count, f.Home.X, f.Home.Y, f.Members.Count, f.Spawned); }).ToArray());
        }

        public static IEnumerable<string> Status()
        {
            yield return Describe();

            foreach (var f in m_Flocks)
            {
                foreach (var bc in f.Members)
                {
                    yield return String.Format("  {0} at {1},{2} hp {3}/{4}{5}", bc.GetType().Name, bc.X, bc.Y, bc.Hits, bc.HitsMax,
                                               bc.Combatant != null ? " on " + (bc.Combatant.Name ?? "?") : "");
                }
            }
        }
    }
}
