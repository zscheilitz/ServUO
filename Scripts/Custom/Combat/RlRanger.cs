using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Server.Custom.Pathing;
using Server.Items;
using Server.Mobiles;

namespace Server.Custom.Combat
{
    /// <summary>
    /// A ranger of the crown's country patrol: a bowman who walks a round
    /// through the fields and hills outside a town and takes on whatever is
    /// hunting there.
    ///
    /// On the crews' team (FieldHand.CrewTeam), so a monster that hunts a
    /// miner hunts a ranger the same way and the two sides count as one
    /// (RlWorld.SideOf): a patrol that sees the crew fighting comes, and a
    /// crew that sees the patrol fighting comes. What a ranger itself picks
    /// a fight with is its own IsEnemy: anything that hunts (RlAggro.IsHunter)
    /// and nothing else -- never a player, a pet, a townsman, a deer.
    ///
    /// The round is walked inside the AI's own tick, the way the castle's
    /// PatrolGuard does it (Castles/PatrolGuard.cs) and for the reason it
    /// gives: one driver per body. A patrol is a leader on the route and the
    /// rest following it, so the band stays a band on the road; in a fight
    /// every one of them is enlisted on its own. Under the policy the
    /// patrol AI is set aside (Driven) and the swap to AI_Rl goes through,
    /// and it comes back when the fight ends.
    /// </summary>
    public class Ranger : BaseCreature
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(240.0);
        private static readonly TimeSpan CloseEnough = TimeSpan.FromSeconds(20.0);
        private const int LostLimit = 2;
        private const double StepSeconds = 0.4;
        private const int StepMs = (int)(StepSeconds * 1000);

        private RangerAI m_PatrolAI;
        private readonly ShortPath m_Short = new ShortPath();
        private bool m_Driven;
        private string m_Patrol;
        private int m_Station;

        // the leg
        private Point3D m_Goal;
        private RoadWalker m_Leg;
        private bool m_LegSpent;
        private DateTime m_Since;
        private DateTime m_Rest;
        private int m_Lost;
        private long m_NextStep;
        private int m_Missed;
        private int m_Recovered;
        private int m_Rounds;

        [Constructable]
        public Ranger()
            : this(null)
        {
        }

        public Ranger(string patrol)
            : base(AIType.AI_Archer, FightMode.Closest, 12, 1, 0.25, 0.5)
        {
            m_Patrol = patrol;

            SpeechHue = Utility.RandomDyedHue();
            Hue = Utility.RandomSkinHue();

            if (Female = Utility.RandomBool())
            {
                Body = 0x191;
                Name = NameList.RandomName("female");
            }
            else
            {
                Body = 0x190;
                Name = NameList.RandomName("male");
            }

            Title = "the ranger";
            HairItemID = Race.RandomHair(Female);
            HairHue = Race.RandomHairHue();
            Race.RandomFacialHair(this);

            SetStr(85, 95);
            SetDex(90, 100);
            SetInt(35, 45);

            SetSkill(SkillName.Archery, 85.0, 95.0);
            SetSkill(SkillName.Tactics, 75.0, 85.0);
            SetSkill(SkillName.Anatomy, 60.0, 70.0);
            SetSkill(SkillName.Healing, 65.0, 75.0);
            SetSkill(SkillName.MagicResist, 50.0, 60.0);
            SetSkill(SkillName.Swords, 45.0, 55.0);
            SetSkill(SkillName.Parry, 30.0, 40.0);
            SetSkill(SkillName.Camping, 50.0, 60.0);
            SetSkill(SkillName.Tracking, 60.0, 70.0);

            Fame = 500;
            Karma = 1000;
            Team = RlShard.CrewTeam;
            RangeHome = 0;

            AddItem(new Boots(0x59C));
            AddItem(new Cloak(0x59B));

            foreach (var piece in LabGear.BuildSuit("studded"))
            {
                piece.LootType = LootType.Regular;

                if (!EquipItem(piece))
                {
                    piece.Delete();
                }
            }

            var bow = new Bow();
            AddItem(bow);

            PackItem(new Arrow(200));
            PackItem(new Bandage(20));
            PackItem(new GreaterHealPotion());
            PackItem(new GreaterHealPotion());
            PackItem(new GreaterCurePotion());
            PackItem(new Dagger());
        }

        public Ranger(Serial serial)
            : base(serial)
        {
        }

        public override bool ClickTitle { get { return true; } }
        public override bool ShowFameTitle { get { return false; } }
        public override bool CanTeach { get { return false; } }
        public override bool AlwaysMurderer { get { return false; } }
        public override bool CanBeRenamedBy(Mobile from) { return from.AccessLevel >= AccessLevel.GameMaster; }

        /// <summary>The patrol AI unless the policy has the body (RlWorld.Drive sets Driven before the swap).</summary>
        protected override BaseAI ForcedAI
        {
            get { return m_Driven ? null : (m_PatrolAI ?? (m_PatrolAI = new RangerAI(this))); }
        }

        public bool Driven
        {
            get { return m_Driven; }
            set { m_Driven = value; }
        }

        [CommandProperty(AccessLevel.GameMaster)]
        public string Patrol { get { return m_Patrol; } set { m_Patrol = value; } }

        [CommandProperty(AccessLevel.GameMaster)]
        public int Station { get { return m_Station; } set { m_Station = value; } }

        [CommandProperty(AccessLevel.GameMaster)]
        public int Missed { get { return m_Missed; } }

        [CommandProperty(AccessLevel.GameMaster)]
        public int Recovered { get { return m_Recovered; } }

        [CommandProperty(AccessLevel.GameMaster)]
        public int Rounds { get { return m_Rounds; } }

        /// <summary>Where it is on its leg, for the status line.</summary>
        public string Leg
        {
            get
            {
                if (m_Goal == Point3D.Zero)
                {
                    return "no leg";
                }

                return String.Format(CultureInfo.InvariantCulture, "to {0},{1} ({2} tiles, {3:0}s, {4})", m_Goal.X, m_Goal.Y,
                                     (int)GetDistanceToSqrt(m_Goal), (DateTime.UtcNow - m_Since).TotalSeconds,
                                     m_Leg != null ? "road" : m_LegSpent ? "moveto" : "idle");
            }
        }

        /// <summary>
        /// Anything that hunts, and nothing else. A ranger with
        /// FightMode.Closest and the stock rule would draw on players, pets
        /// and deer; this is the whole of its judgement.
        /// </summary>
        public override bool IsEnemy(Mobile m)
        {
            if (m == null || m.Deleted || !m.Alive || m.IsStaff())
            {
                return false;
            }

            var bc = m as BaseCreature;

            if (bc == null)
            {
                // A player, a guard: never.
                return false;
            }

            if (bc.Controlled || bc.Summoned || bc.GetMaster() != null || bc.Blessed || bc.IsInvulnerable)
            {
                return false;
            }

            if (RlShard.IsCrewHand(bc) || bc is Ranger || bc.Team == RlShard.CrewTeam || bc is BaseVendor)
            {
                return false;
            }

            if (RlShard.IsEnrolled(bc))
            {
                return false;
            }

            if (RlAggro.IsPrey(bc))
            {
                return false;
            }

            return RlAggro.IsHunter(bc) || bc.Combatant is Ranger || RlShard.CrewHand(bc.Combatant);
        }

        public override void OnDeath(Container c)
        {
            RlPatrols.NoteDeath(this);
            base.OnDeath(c);
        }

        // -- the round ------------------------------------------------------------

        /// <summary>
        /// One tick of the beat, on the AI's own clock. True when the round
        /// has the body (walking, resting, following); false when there is
        /// no round to walk and the AI should wander as any creature does.
        /// </summary>
        public bool Walk(BaseAI ai)
        {
            var route = RlPatrols.Route(m_Patrol);

            if (route == null || Map == null || Map == Map.Internal || route.Points.Count == 0)
            {
                return false;
            }

            // One driver. A staff enrolment sweep takes anything humanoid.
            if (RlShard.IsEnrolled(this))
            {
                RlShard.ReleaseRoutine(this);
            }

            var leader = RlPatrols.LeaderOf(this);

            if (leader != null && !ReferenceEquals(leader, this))
            {
                Follow(ai, leader);
                return true;
            }

            if (DateTime.UtcNow < m_Rest)
            {
                return true;
            }

            var station = route.Points[((m_Station % route.Points.Count) + route.Points.Count) % route.Points.Count];

            if (Arrived(station))
            {
                DropLeg();
                m_Lost = 0;
                m_Station = (m_Station + 1) % route.Points.Count;

                if (m_Station == 0)
                {
                    ++m_Rounds;
                }

                m_Rest = DateTime.UtcNow + TimeSpan.FromSeconds(Utility.RandomMinMax(route.PauseMin, route.PauseMax));
                m_Goal = Point3D.Zero;
                return true;
            }

            if (m_Goal != station)
            {
                m_Goal = station;
                m_Since = DateTime.UtcNow;
                DropLeg();
            }

            if (m_Leg == null && !m_LegSpent)
            {
                try
                {
                    m_Leg = new RoadWalker(this, station);
                    m_Leg.Gait.Mode = GaitMode.Walk;
                    m_Leg.Start();
                }
                catch (Exception ex)
                {
                    // No planner (no Cache/Pathing on this shard): the leg
                    // is walked greedily, which is enough on open ground.
                    Console.WriteLine("Ranger: no road walker ({0}); walking greedily.", ex.Message);
                    m_Leg = null;
                    m_LegSpent = true;
                }
            }

            if (m_Leg != null)
            {
                if (!m_Leg.Step())
                {
                    m_LegSpent = true;
                    m_Leg.Stop();
                    m_Leg = null;
                }
            }
            else
            {
                Step(ai, m_Goal);
            }

            if (DateTime.UtcNow - m_Since > Patience)
            {
                ++m_Missed;

                if (++m_Lost >= LostLimit && Recover(station))
                {
                    return true;
                }

                // Skip it: the rest of the round keeps walking.
                DropLeg();
                m_Station = (m_Station + 1) % route.Points.Count;
                m_Goal = Point3D.Zero;
            }

            return true;
        }

        /// <summary>
        /// The band: keep to the leader's heels. Close by, a greedy step
        /// does; farther, a road leg to where the leader is, planned again
        /// when it has moved on -- the greedy step alone left two of three
        /// forty tiles behind at the first hedge. A follower lost for two
        /// minutes with nobody watching is put beside the leader.
        /// </summary>
        private void Follow(BaseAI ai, Ranger leader)
        {
            if (leader.Map != Map)
            {
                return;
            }

            int gap = (int)GetDistanceToSqrt(leader);

            if (gap <= 2)
            {
                DropLeg();
                m_Goal = Point3D.Zero;
                return;
            }

            if (gap <= 8)
            {
                if (m_Leg != null)
                {
                    DropLeg();
                }

                m_Goal = leader.Location;
                Step(ai, leader.Location);
                return;
            }

            // Far: a road leg to the leader, replanned once it has moved on.
            if (m_Leg == null || m_Goal == Point3D.Zero || leader.GetDistanceToSqrt(m_Goal) > 6)
            {
                DropLeg();
                m_Goal = leader.Location;
                m_Since = DateTime.UtcNow;

                try
                {
                    m_Leg = new RoadWalker(this, m_Goal);
                    m_Leg.Gait.Mode = GaitMode.Walk;
                    m_Leg.Start();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Ranger: no road walker ({0}); walking greedily.", ex.Message);
                    m_Leg = null;
                }
            }

            if (m_Leg != null && !m_Leg.Step())
            {
                m_Leg.Stop();
                m_Leg = null;
            }

            if (m_Leg == null)
            {
                Step(ai, leader.Location);
            }

            if (DateTime.UtcNow - m_Since > Patience && gap > 30 && Recover(leader.Location))
            {
                ++m_Missed;
            }
        }

        private bool Arrived(Point3D station)
        {
            if (Math.Abs(Z - station.Z) > 12)
            {
                return false;
            }

            if (InRange(station, 1))
            {
                return true;
            }

            return DateTime.UtcNow - m_Since > CloseEnough && InRange(station, 3);
        }

        /// <summary>One greedy step toward a point, on our own cadence, the movement clock cleared for it (PatrolGuard.Step).</summary>
        private void Step(BaseAI ai, Point3D to)
        {
            long tick = Core.TickCount;

            if (tick - m_NextStep < 0)
            {
                return;
            }

            m_NextStep = tick + StepMs;

            if (ai.NextMove - tick > 0)
            {
                ai.NextMove = tick;
            }

            m_Short.Step(this, ai, to, true);
        }

        private void DropLeg()
        {
            if (m_Leg != null)
            {
                m_Leg.Stop();
                m_Leg = null;
            }

            m_LegSpent = false;
        }

        /// <summary>Lost twice over: put back on the route, but only when nobody is close enough to see it.</summary>
        private bool Recover(Point3D station)
        {
            if (Map == null || Map == Map.Internal)
            {
                return false;
            }

            var eable = Map.GetMobilesInRange(Location, 40);
            bool watched = eable.OfType<Mobile>().Any(m => m != null && m.NetState != null);
            eable.Free();

            if (watched)
            {
                return false;
            }

            Console.WriteLine("Ranger: {0} put back at {1},{2} (lost for four minutes; nobody within 40).", Name, station.X, station.Y);
            MoveToWorld(station, Map);
            ++m_Recovered;
            m_Lost = 0;
            m_Goal = Point3D.Zero;
            m_Since = DateTime.UtcNow;
            DropLeg();
            return true;
        }

        /// <summary>Called when the fight is over and the patrol AI is back: nothing stale on the leg.</summary>
        public void Resume()
        {
            DropLeg();
            m_Goal = Point3D.Zero;
            m_Since = DateTime.UtcNow;
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);

            writer.Write(0); // version
            writer.Write(m_Patrol);
            writer.Write(m_Station);
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);

            reader.ReadInt();
            m_Patrol = reader.ReadString();
            m_Station = reader.ReadInt();
        }
    }

    /// <summary>The stock archer, with the round in place of the wander (Castles/PatrolAI).</summary>
    public class RangerAI : ArcherAI
    {
        public RangerAI(BaseCreature m)
            : base(m)
        {
        }

        /// <summary>The walking pace on the beat; a fight is paced as any creature's is.</summary>
        public override double TransformMoveDelay(double delay)
        {
            return Action == ActionType.Wander ? 0.4 : RlPace.Stride(m_Mobile, base.TransformMoveDelay(delay), false);
        }

        public override bool DoActionWander()
        {
            if (AcquireFocusMob(m_Mobile.RangePerception, m_Mobile.FightMode, false, false, true))
            {
                m_Mobile.Combatant = m_Mobile.FocusMob;
                Action = ActionType.Combat;
                return true;
            }

            var ranger = m_Mobile as Ranger;

            if (ranger != null && ranger.Walk(this))
            {
                return true;
            }

            return base.DoActionWander();
        }
    }

    /// <summary>A round: a name, how many walk it, the stations in order, the pause at each.</summary>
    public sealed class PatrolRoute
    {
        private readonly string m_MapName;
        private Map m_Map;
        private bool m_Resolved;

        public string Name { get; private set; }
        public int Count { get; set; }
        public readonly List<Point3D> Points = new List<Point3D>();
        public int PauseMin = 6;
        public int PauseMax = 14;

        public PatrolRoute(string name, int count, string mapName)
        {
            Name = name;
            Count = count;
            m_MapName = mapName;
        }

        /// <summary>The facet, looked up when first asked: Configure runs before the maps exist.</summary>
        public Map Map
        {
            get { return m_Map ?? (m_Map = Map.Parse(m_MapName) ?? Map.Felucca); }
        }

        /// <summary>Stations given without a height take the ground level, once the map is up.</summary>
        public void Resolve()
        {
            if (m_Resolved || Map == null)
            {
                return;
            }

            m_Resolved = true;

            for (int i = 0; i < Points.Count; ++i)
            {
                var p = Points[i];

                if (p.Z == Int32.MinValue)
                {
                    p = new Point3D(p.X, p.Y, Map.GetAverageZ(p.X, p.Y));
                }

                // A station under a roof, or on nothing a body can stand on,
                // is the nearest open ground instead: three of the built-in
                // packs' stations sat on farmhouses and one in the castle
                // moat, and a pack goes in after its station, or is mustered
                // into the water on one tile.
                if (RlPacks.Indoors(Map, p.X, p.Y, p.Z) || !Map.CanSpawnMobile(p.X, p.Y, p.Z))
                {
                    var moved = RlPacks.OpenGround(Map, p, NudgeRange);

                    if (moved != p)
                    {
                        Console.WriteLine("RlPacks: route '{0}': station {1},{2} is indoors or not open ground; moved to {3},{4}.", Name, p.X, p.Y, moved.X, moved.Y);
                        p = moved;
                    }
                    else
                    {
                        Console.WriteLine("RlPacks: route '{0}': station {1},{2} is not open ground and nothing open within {3} tiles.", Name, p.X, p.Y, NudgeRange);
                    }
                }

                Points[i] = p;
            }
        }

        private const int NudgeRange = 12;

        public override string ToString()
        {
            return String.Format("{0} ({1}): {2}", Name, Count,
                                 String.Join(" > ", Points.Select(p => p.X + "," + p.Y).ToArray()));
        }
    }

    /// <summary>
    /// The patrols: routes from Config/RlWorld.cfg (Patrol1..Patrol16 =
    /// name:count:x,y;x,y;...), the rangers on them found again after a
    /// restart (they are saved with the world), the fallen replaced.
    /// </summary>
    public static class RlPatrols
    {
        public static double RespawnSeconds { get; set; }

        private static readonly List<PatrolRoute> m_Routes = new List<PatrolRoute>();
        private static readonly Dictionary<string, List<Ranger>> m_Members = new Dictionary<string, List<Ranger>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, long> m_LastDeath = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static bool m_Adopted;
        private static bool m_Deployed;
        private static long m_LastTick;

        public static int Fallen { get; private set; }
        public static int Raised { get; private set; }

        public static IEnumerable<PatrolRoute> Routes { get { return m_Routes; } }
        public static bool Deployed { get { return m_Deployed; } }

        private static readonly string[] m_Defaults =
        {
            // The country north and west of Britain: out of the north gate,
            // up to the hills the miners work, west along the treeline to
            // the farms, and home by the west road. Stations are refined
            // by walking them; a station a ranger cannot reach is skipped
            // after two minutes and logged as missed.
            "Britain hills:3:1436,1550;1400,1520;1344,1520;1298,1551;1260,1620;1220,1680;1300,1720;1380,1700;1436,1640",
        };

        public static void Configure()
        {
            RespawnSeconds = Math.Max(10.0, Config.Get("RlWorld.PatrolRespawnSeconds", 120.0));

            var lines = new List<string>();

            for (int i = 1; i <= 16; ++i)
            {
                var line = Config.Get("RlWorld.Patrol" + i, "");

                if (!String.IsNullOrWhiteSpace(line))
                {
                    lines.Add(line);
                }
            }

            Load(lines.Count > 0 ? lines.ToArray() : m_Defaults);
        }

        private static void Load(string[] lines)
        {
            m_Routes.Clear();

            foreach (var line in lines)
            {
                var route = Parse(line);

                if (route != null)
                {
                    m_Routes.Add(route);
                }
            }
        }

        public static PatrolRoute Parse(string line)
        {
            var part = line.Split(new[] { ':' }, 3);
            int count;

            if (part.Length != 3 || !Int32.TryParse(part[1].Trim(), out count))
            {
                Console.WriteLine("RlPatrols: bad patrol '{0}' (name:count:x,y;x,y;...)", line);
                return null;
            }

            var route = new PatrolRoute(part[0].Trim(), Math.Max(1, count), "Felucca");

            foreach (var pt in part[2].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var xy = pt.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                int x, y;

                if (xy.Length >= 2 && Int32.TryParse(xy[0], out x) && Int32.TryParse(xy[1], out y))
                {
                    int z;

                    if (xy.Length < 3 || !Int32.TryParse(xy[2], out z))
                    {
                        z = Int32.MinValue; // the ground level, when the map is up (Resolve)
                    }

                    route.Points.Add(new Point3D(x, y, z));
                }
            }

            if (route.Points.Count < 2)
            {
                Console.WriteLine("RlPatrols: patrol '{0}' needs two stations at least.", route.Name);
                return null;
            }

            return route;
        }

        public static PatrolRoute Route(string name)
        {
            if (String.IsNullOrEmpty(name))
            {
                return null;
            }

            for (int i = 0; i < m_Routes.Count; ++i)
            {
                if (m_Routes[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    m_Routes[i].Resolve();
                    return m_Routes[i];
                }
            }

            return null;
        }

        private static List<Ranger> MembersOf(string name)
        {
            List<Ranger> list;

            if (!m_Members.TryGetValue(name ?? "", out list))
            {
                list = new List<Ranger>();
                m_Members[name ?? ""] = list;
            }

            list.RemoveAll(r => r == null || r.Deleted || !r.Alive);
            return list;
        }

        /// <summary>The first living member of a ranger's patrol walks the route; the rest follow it.</summary>
        public static Ranger LeaderOf(Ranger r)
        {
            var list = MembersOf(r.Patrol);

            if (!list.Contains(r))
            {
                list.Add(r);
            }

            return list.Count > 0 ? list[0] : r;
        }

        public static IEnumerable<Ranger> Members(string route)
        {
            return MembersOf(route).ToList();
        }

        /// <summary>Rangers already in the world (a restart), claimed for their routes once.</summary>
        private static void Adopt()
        {
            if (m_Adopted)
            {
                return;
            }

            m_Adopted = true;

            foreach (var m in World.Mobiles.Values.ToList())
            {
                var r = m as Ranger;

                if (r != null && !r.Deleted && r.Alive && !String.IsNullOrEmpty(r.Patrol))
                {
                    var list = MembersOf(r.Patrol);

                    if (!list.Contains(r))
                    {
                        list.Add(r);
                    }
                }
            }
        }

        /// <summary>Every route up to strength; the ones already walking kept.</summary>
        public static string Deploy()
        {
            Adopt();
            m_Deployed = true;

            int made = 0;

            foreach (var route in m_Routes)
            {
                route.Resolve();
                made += Muster(route);
            }

            return String.Format("{0} patrol(s), {1} ranger(s) raised, {2} walking", m_Routes.Count, made,
                                 m_Routes.Sum(r => MembersOf(r.Name).Count));
        }

        private static int Muster(PatrolRoute route)
        {
            var list = MembersOf(route.Name);
            int made = 0;

            while (list.Count < route.Count)
            {
                var at = list.Count > 0 ? list[0].Location : route.Points[0];
                var spot = Spot(route.Map, at, 3);
                var r = new Ranger(route.Name);

                r.Station = list.Count > 0 ? list[0].Station : 0;
                r.MoveToWorld(spot, route.Map);

                if (r.AIObject != null)
                {
                    r.AIObject.Activate();
                }

                list.Add(r);
                ++made;
                ++Raised;
            }

            return made;
        }

        public static int Recall()
        {
            Adopt();
            m_Deployed = false;

            int gone = 0;

            foreach (var m in World.Mobiles.Values.ToList())
            {
                var r = m as Ranger;

                if (r != null && !r.Deleted)
                {
                    r.Delete();
                    ++gone;
                }
            }

            m_Members.Clear();
            return gone;
        }

        public static void NoteDeath(Ranger r)
        {
            ++Fallen;
            m_LastDeath[r.Patrol ?? ""] = Core.TickCount;

            List<Ranger> list;

            if (m_Members.TryGetValue(r.Patrol ?? "", out list))
            {
                list.Remove(r);
            }
        }

        /// <summary>Every ten seconds: the fallen replaced after a while, quivers topped up.</summary>
        public static void Tick(long now)
        {
            if (!m_Deployed || now - m_LastTick < 10000)
            {
                return;
            }

            m_LastTick = now;

            foreach (var route in m_Routes)
            {
                var list = MembersOf(route.Name);

                foreach (var r in list)
                {
                    RlPacks.Unbless(r);
                    RlPacks.Rearm(r);

                    var pack = r.Backpack;

                    if (pack != null && pack.GetAmount(typeof(Arrow)) < 40)
                    {
                        pack.DropItem(new Arrow(120));
                    }
                }

                long last;

                if (list.Count < route.Count && (!m_LastDeath.TryGetValue(route.Name, out last) || now - last > RespawnSeconds * 1000.0))
                {
                    Muster(route);
                }
            }
        }

        private static Point3D Spot(Map map, Point3D home, int range)
        {
            for (int i = 0; i < 30; ++i)
            {
                int x = home.X + Utility.RandomMinMax(-range, range);
                int y = home.Y + Utility.RandomMinMax(-range, range);
                int z = map.GetAverageZ(x, y);

                if (map.CanSpawnMobile(x, y, z))
                {
                    return new Point3D(x, y, z);
                }
            }

            return new Point3D(home.X, home.Y, map.GetAverageZ(home.X, home.Y));
        }

        public static IEnumerable<string> Status()
        {
            Adopt();

            yield return String.Format("patrols {0}: {1} route(s); {2} raised, {3} fallen; respawn {4:0}s",
                                       m_Deployed ? "deployed" : "not deployed", m_Routes.Count, Raised, Fallen, RespawnSeconds);

            foreach (var route in m_Routes)
            {
                var list = MembersOf(route.Name);

                yield return "  " + route;

                foreach (var r in list)
                {
                    yield return String.Format("    {0,-14} at {1},{2},{3} station {4} {5}{6}; missed {7}, recovered {8}, rounds {9}; {10}",
                                               r.Name, r.X, r.Y, r.Z, r.Station, r.Leg, ReferenceEquals(list[0], r) ? " (leader)" : "",
                                               r.Missed, r.Recovered, r.Rounds,
                                               r.Combatant != null ? "fighting " + r.Combatant.Name : r.Driven ? "under the policy" : "walking");
                }
            }
        }
    }
}
