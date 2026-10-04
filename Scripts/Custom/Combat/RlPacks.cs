using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Server.Custom.Pathing;
using Server.Items;
using Server.Mobiles;

namespace Server.Custom.Combat
{
    /// <summary>
    /// The straight step, else the next step of a short path (the core A*,
    /// as the tactic's approach walks), re-planned once a second: a hedge or
    /// a moat corner walked round instead of leaned on.
    /// </summary>
    public sealed class ShortPath
    {
        private Direction[] m_Steps;
        private int m_Index;
        private Point3D m_Goal;
        private long m_Tick;
        private long m_WideTick;

        // The core planner (FastAStar) reaches thirty-eight tiles. Beyond
        // that, or when it finds nothing, the global planner (HPA*, the
        // routines' journey planner) is asked for the whole route and the
        // tile twenty to thirty-six along it is the waypoint the core path
        // is planned to -- instead of the greedy step that leaned on walls.
        // The journey is kept ten seconds; the planner is pure and quick.
        private Journey m_Journey;
        private Point3D m_JourneyGoal;
        private long m_JourneyTick;
        private bool m_Blocked;
        private string m_LastMove = "-";

        /// <summary>Whether the last step found no path at all (the charge's give-up reads it).</summary>
        public bool Blocked { get { return m_Blocked; } }

        /// <summary>What the last step said, for the roster: ok, blocked, badstate (the clock, a gait, frozen), path n/m, greedy.</summary>
        public string LastMove { get { return m_LastMove; } }
        private const int CoreReach = 36;
        private const int WaypointNear = 20;

        private Point3D Waypoint(BaseCreature m, Point3D to, long tick)
        {
            var planner = JourneyPlanners.Default;

            if (m.Map == null || planner == null || planner.Name != "hpa" || !planner.Available(m.Map))
            {
                return Point3D.Zero;
            }

            if (m_Journey == null || m_JourneyGoal != to || tick - m_JourneyTick > 10000)
            {
                m_Journey = HpaRouter.Plan(m.Map, m.Location, to, RlDoors.Closures(m.Map));
                m_JourneyGoal = to;
                m_JourneyTick = tick;
            }

            if (m_Journey == null || !m_Journey.Success || m_Journey.Tiles.Count == 0)
            {
                return Point3D.Zero;
            }

            var tiles = m_Journey.Tiles;
            Point3D pick = Point3D.Zero;

            for (int i = 0; i < tiles.Count; ++i)
            {
                int d = Math.Max(Math.Abs(tiles[i].X - m.X), Math.Abs(tiles[i].Y - m.Y));

                if (d >= WaypointNear && d <= CoreReach)
                {
                    pick = tiles[i];
                }
                else if (d > CoreReach)
                {
                    break;
                }
            }

            if (pick == Point3D.Zero)
            {
                var last = tiles[tiles.Count - 1];
                int d = Math.Max(Math.Abs(last.X - m.X), Math.Abs(last.Y - m.Y));
                pick = d <= CoreReach ? last : Point3D.Zero;
            }

            return pick;
        }

        public bool Step(BaseCreature m, BaseAI ai, Point3D to, bool clearClock)
        {
            long tick = Core.TickCount;

            if (Utility.InRange(m.Location, to, 1))
            {
                m_Steps = null;
                m_Blocked = false;
                m_LastMove = "there";
                return true;
            }

            // The plan: the core pathfinder's, RlPath's wide one when that
            // finds nothing, the core path to the global route's next
            // waypoint when the goal is beyond both. Never a straight
            // step: on open ground it succeeded every tick and pulled the
            // body off the plan, which is how a pack leaned on a wall with
            // the door twenty tiles along.
            if (m_Steps == null || tick - m_Tick > 1000 || !Utility.InRange(m_Goal, to, 1) || m_Index >= m_Steps.Length)
            {
                var core = new MovementPath(m, to);

                m_Steps = core.Success ? core.Directions : null;
                m_Index = 0;
                m_Goal = to;
                m_Tick = tick;

                if (m_Steps == null && tick - m_WideTick >= 2000)
                {
                    m_WideTick = tick;
                    m_Steps = RlPath.Find(m, m.Map, m.Location, to);
                }

                if (m_Steps == null)
                {
                    var wp = Waypoint(m, to, tick);

                    if (wp != Point3D.Zero && !Utility.InRange(m.Location, wp, 1))
                    {
                        var leg = new MovementPath(m, wp);
                        m_Steps = leg.Success ? leg.Directions : null;
                    }
                }
            }

            m_Blocked = m_Steps == null;

            if (m_Steps == null || m_Index >= m_Steps.Length)
            {
                m_LastMove = "no path";
                return false;
            }

            if (clearClock && ai.NextMove - tick > 0)
            {
                ai.NextMove = tick;
            }

            if (ai.DoMove(m_Steps[m_Index]))
            {
                ++m_Index;
                m_LastMove = "path " + m_Index + "/" + m_Steps.Length;
                return true;
            }

            // A refused step: the plan was made against ground that has
            // since changed. Dropped; the next call re-plans.
            m_LastMove = "path refused";
            m_Steps = null;
            m_Tick = 0;
            return false;
        }

        public void Clear()
        {
            m_Steps = null;
        }
    }

    /// <summary>
    /// A band's walk along a route, for any creature: the leader walks the
    /// legs (road legs when the planner is up, greedy steps otherwise), the
    /// rest keep to its heels. The ranger's walk (RlRanger.cs) generalised
    /// so an orc warband, a party of adventurers and a camp of ogres can
    /// hold a road; the ranger keeps its own copy for now.
    /// </summary>
    public sealed class PackWalker
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(240.0);
        private static readonly TimeSpan CloseEnough = TimeSpan.FromSeconds(20.0);
        private static readonly TimeSpan Stall = TimeSpan.FromSeconds(15.0);
        private const int UnwatchedRange = 40;
        private const int LostLimit = 2;
        private const int StepMs = 400;

        public int Station;
        public int Missed;
        public int Recovered;
        public int Rounds;

        private Point3D m_Goal;
        private RoadWalker m_Leg;
        private bool m_LegSpent;
        private DateTime m_Since = DateTime.UtcNow;
        private DateTime m_Rest;
        private int m_Lost;
        private long m_NextStep;
        private readonly ShortPath m_Short = new ShortPath();
        private double m_BestDist = double.MaxValue;
        private DateTime m_Progress = DateTime.UtcNow;

        // The way out (Unstick): a door to go through or a waypoint to reach
        // when the leg has made no progress -- a pack in a farmhouse with the
        // station two hundred tiles off had no path (the core A* reaches 38
        // tiles) and leaned on the wall with the door open beside it.
        private Point3D m_Escape;
        private DateTime m_EscapeUntil;
        private BaseDoor m_EscapeDoor;
        private Point3D m_Doorway;

        /// <summary>On its charge (RlPacks.Beat): the pace runs for it (RlPace).</summary>
        public bool Charging;

        // A follower more than CatchUpRange behind its leader: it hurries
        // (the run stride, the leg at the run, the step at twice the
        // cadence) until it is close again. At the leader's own pace a
        // follower kept whatever gap it started with, and the pack strung
        // out behind him and bunched at the follow range.
        public bool CatchingUp;
        private const int CatchUpRange = 4;

        // Per walker: a follower takes the door its leader just took.
        private readonly Dictionary<BaseDoor, DateTime> m_DoorUsed = new Dictionary<BaseDoor, DateTime>();
        private static readonly TimeSpan EscapeFor = TimeSpan.FromSeconds(30.0);
        private static readonly TimeSpan DoorAgain = TimeSpan.FromSeconds(90.0);
        private const int DoorRange = 20;
        private const int WaypointRange = 30;
        private const int TruceRange = 12;
        private const int AwayRange = 20;

        /// <summary>The charge's progress (RlPacks.Beat): the nearest it has been to its target, and since when.</summary>
        public double ChaseBest = double.MaxValue;
        public long ChaseSince;

        /// <summary>Whether the charge's last step found no path at all.</summary>
        public bool ChargeBlocked { get { return m_Short.Blocked; } }

        /// <summary>Where it is on its leg, for the status line.</summary>
        public string Leg(BaseCreature m)
        {
            if (m_Goal == Point3D.Zero)
            {
                return DateTime.UtcNow < m_Rest ? "resting" : "no leg";
            }

            string escape = m_Escape == Point3D.Zero ? ""
                : m_EscapeDoor != null ? String.Format(CultureInfo.InvariantCulture, "; door {0},{1} via {2},{3} {4:0}s", m_Doorway.X, m_Doorway.Y, m_Escape.X, m_Escape.Y, (m_EscapeUntil - DateTime.UtcNow).TotalSeconds)
                : String.Format(CultureInfo.InvariantCulture, "; escape to {0},{1} {2:0}s", m_Escape.X, m_Escape.Y, (m_EscapeUntil - DateTime.UtcNow).TotalSeconds);

            return String.Format(CultureInfo.InvariantCulture, "to {0},{1} ({2} tiles, {3:0}s, {4}{5}; step {6})", m_Goal.X, m_Goal.Y,
                                 (int)m.GetDistanceToSqrt(m_Goal), (DateTime.UtcNow - m_Since).TotalSeconds,
                                 m_Leg != null ? "road" : m_LegSpent ? "moveto" : "idle", escape, m_Short.LastMove);
        }

        /// <summary>
        /// One tick of the beat, on the AI's own clock. True when the walk
        /// has the body; false when there is no route to walk.
        /// </summary>
        public bool Walk(BaseCreature m, BaseAI ai, PatrolRoute route, BaseCreature leader)
        {
            if (route == null || m.Map == null || m.Map == Map.Internal || route.Points.Count == 0)
            {
                return false;
            }

            // One driver: a staff enrolment sweep takes anything humanoid.
            if (m.Body.IsHuman && RlShard.IsEnrolled(m))
            {
                RlShard.ReleaseRoutine(m);
            }

            if (leader != null && !ReferenceEquals(leader, m))
            {
                Follow(m, ai, leader);
                return true;
            }

            CatchingUp = false;

            if (DateTime.UtcNow < m_Rest)
            {
                return true;
            }

            // After a stand-off: the first stretch of the truce is spent
            // walking away from the other side, not mingling with it.
            Point3D from;

            if (m_Escape == Point3D.Zero && RlWorld.TruceAway(m, out from) && m.InRange(from, TruceRange))
            {
                double away = Math.Max(1.0, m.GetDistanceToSqrt(from));
                int x = m.X + (int)Math.Round((m.X - from.X) * AwayRange / away);
                int y = m.Y + (int)Math.Round((m.Y - from.Y) * AwayRange / away);
                m_Escape = new Point3D(x, y, m.Map.GetAverageZ(x, y));
                m_EscapeDoor = null;
                m_EscapeUntil = DateTime.UtcNow + EscapeFor;
                m_Short.Clear();
                DropLeg();
            }

            var station = route.Points[((Station % route.Points.Count) + route.Points.Count) % route.Points.Count];

            if (Arrived(m, station))
            {
                DropLeg();
                m_Lost = 0;

                if (route.Points.Count > 1)
                {
                    Station = (Station + 1) % route.Points.Count;

                    if (Station == 0)
                    {
                        ++Rounds;
                    }

                    m_Rest = DateTime.UtcNow + TimeSpan.FromSeconds(Utility.RandomMinMax(route.PauseMin, route.PauseMax));
                }
                else
                {
                    // A camp: one station, held. A look round it now and then.
                    m_Rest = DateTime.UtcNow + TimeSpan.FromSeconds(Utility.RandomMinMax(20, 40));
                }

                m_Goal = Point3D.Zero;
                return true;
            }

            if (m_Goal != station)
            {
                m_Goal = station;
                m_Since = DateTime.UtcNow;
                m_BestDist = double.MaxValue;
                m_Progress = DateTime.UtcNow;
                DropLeg();
            }

            // No nearer for a while (a moat, a hedge leaned on): the leg is
            // dropped and planned again, the road walker tried once more.
            double dist = m.GetDistanceToSqrt(m_Goal);

            if (dist < m_BestDist - 0.5)
            {
                m_BestDist = dist;
                m_Progress = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - m_Progress > Stall)
            {
                DropLeg();
                m_Short.Clear();
                m_Progress = DateTime.UtcNow;

                if (RlPacks.Unstrand(m))
                {
                    return true;
                }

                Unstick(m, m_Goal);
            }

            // Lost for the patience: put back, or the station skipped. Before
            // the escape, which held the walk for as long as it kept being
            // renewed (a pack sat on one leg for fifty minutes).
            if (DateTime.UtcNow - m_Since > Patience)
            {
                ++Missed;

                if (!(++m_Lost >= LostLimit && Recover(m, station)))
                {
                    // Skip it: the rest of the round keeps walking.
                    DropLeg();
                    Station = (Station + 1) % route.Points.Count;
                    m_Goal = Point3D.Zero;
                }

                m_Escape = Point3D.Zero;
                m_EscapeDoor = null;
                return true;
            }

            if (Escaping(m, ai))
            {
                return true;
            }

            if (m_Leg == null && !m_LegSpent)
            {
                try
                {
                    m_Leg = new RoadWalker(m, station);
                    m_Leg.Gait.Mode = GaitMode.Walk;
                    RlDoors.Close(m_Leg);
                    m_Leg.Start();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("RlPacks: no road walker for {0} ({1}); walking greedily.", m.Name, ex.Message);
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
                Step(m, ai, m_Goal);
            }

            return true;
        }

        private void Follow(BaseCreature m, BaseAI ai, BaseCreature leader)
        {
            if (leader.Map != m.Map)
            {
                return;
            }

            int gap = (int)m.GetDistanceToSqrt(leader);

            CatchingUp = gap > CatchUpRange;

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
                Step(m, ai, leader.Location);
                return;
            }

            // No nearer to the leader for a while: the same way out.
            if (gap < m_BestDist - 0.5)
            {
                m_BestDist = gap;
                m_Progress = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - m_Progress > Stall)
            {
                m_Progress = DateTime.UtcNow;
                m_BestDist = gap;

                if (RlPacks.Unstrand(m))
                {
                    return;
                }

                Unstick(m, leader.Location);
            }

            if (Escaping(m, ai))
            {
                return;
            }

            if (m_Leg == null || m_Goal == Point3D.Zero || leader.GetDistanceToSqrt(m_Goal) > 6)
            {
                DropLeg();
                m_Goal = leader.Location;
                m_Since = DateTime.UtcNow;

                try
                {
                    m_Leg = new RoadWalker(m, m_Goal);
                    m_Leg.Gait.Mode = GaitMode.Walk;
                    RlDoors.Close(m_Leg);
                    m_Leg.Start();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("RlPacks: no road walker for {0} ({1}); walking greedily.", m.Name, ex.Message);
                    m_Leg = null;
                }
            }

            if (m_Leg != null)
            {
                m_Leg.Gait.Mode = CatchingUp ? GaitMode.Run : GaitMode.Walk;
            }

            if (m_Leg != null && !m_Leg.Step())
            {
                m_Leg.Stop();
                m_Leg = null;
            }

            if (m_Leg == null)
            {
                Step(m, ai, leader.Location);
            }

            if (DateTime.UtcNow - m_Since > Patience && gap > 30 && Recover(m, leader.Location))
            {
                ++Missed;
            }
        }

        private bool Arrived(BaseCreature m, Point3D station)
        {
            if (Math.Abs(m.Z - station.Z) > 12)
            {
                return false;
            }

            if (m.InRange(station, 1))
            {
                return true;
            }

            return DateTime.UtcNow - m_Since > CloseEnough && m.InRange(station, 3);
        }

        /// <summary>One step toward a point, on our own cadence, the movement clock cleared for it; round an obstacle by the short path.</summary>
        private void Step(BaseCreature m, BaseAI ai, Point3D to)
        {
            long tick = Core.TickCount;

            if (tick - m_NextStep < 0)
            {
                return;
            }

            m_NextStep = tick + (CatchingUp ? StepMs / 2 : StepMs);
            m_Short.Step(m, ai, to, true);
        }

        /// <summary>
        /// A way out when the leg has stalled: the nearest door not lately
        /// used, approached by the tile on this side of it and gone through
        /// (DoMove opens it); failing a door, a waypoint thirty tiles toward
        /// the goal, within the core path's reach. Held for thirty seconds
        /// or until reached, then the leg is planned again from there.
        /// </summary>
        private void Unstick(BaseCreature m, Point3D goal)
        {
            if (m.Map == null || goal == Point3D.Zero)
            {
                return;
            }

            // Indoors any door is the way out, a locked one forced (never a
            // house's: a home's lock is its owner's); outdoors only a gate
            // is, since a door there leads into a building, not on.
            bool indoors = RlPacks.Indoors(m);
            BaseDoor best = null;
            double bestDist = double.MaxValue;
            var eable = m.Map.GetItemsInRange(m.Location, DoorRange);

            foreach (Item item in eable)
            {
                var door = item as BaseDoor;
                DateTime used;

                if (door == null || Math.Abs(door.Z - m.Z) > 12)
                {
                    continue;
                }

                bool locked = door.Locked && door.UseLocks();

                if (indoors ? (locked && door is BaseHouseDoor) : (locked || !door.GetType().Name.EndsWith("Gate")))
                {
                    continue;
                }

                if (m_DoorUsed.TryGetValue(door, out used) && DateTime.UtcNow - used < DoorAgain)
                {
                    continue;
                }

                double d = m.GetDistanceToSqrt(door);

                if (d >= bestDist)
                {
                    continue;
                }

                // Its near side has to be reachable: the nearest door of a
                // house with two rooms was the other room's.
                var doorway = door.Open ? new Point3D(door.X - door.Offset.X, door.Y - door.Offset.Y, door.Z - door.Offset.Z) : door.Location;
                var side = SideOf(m, doorway);

                if (!m.InRange(side, 1) && !new MovementPath(m, side).Success)
                {
                    continue;
                }

                bestDist = d;
                best = door;
            }

            eable.Free();

            if (best != null)
            {
                // The doorway (the door's tile when shut; open, it has swung
                // aside by its offset) and the standable tile straight
                // beside it nearest to us: a doorway is not passed at an
                // angle.
                m_Doorway = best.Open ? new Point3D(best.X - best.Offset.X, best.Y - best.Offset.Y, best.Z - best.Offset.Z) : best.Location;
                m_Escape = SideOf(m, m_Doorway);
                m_EscapeDoor = best;
                m_DoorUsed[best] = DateTime.UtcNow;
            }
            else
            {
                double dist = m.GetDistanceToSqrt(goal);

                if (dist <= WaypointRange)
                {
                    return;
                }

                int x = m.X + (int)Math.Round((goal.X - m.X) * WaypointRange / dist);
                int y = m.Y + (int)Math.Round((goal.Y - m.Y) * WaypointRange / dist);
                m_Escape = new Point3D(x, y, m.Map.GetAverageZ(x, y));
                m_EscapeDoor = null;
            }

            m_EscapeUntil = DateTime.UtcNow + EscapeFor;
            m_Short.Clear();
        }

        /// <summary>The standable tile straight beside a doorway nearest to us: our side of it.</summary>
        private static Point3D SideOf(BaseCreature m, Point3D doorway)
        {
            var pick = Point3D.Zero;
            double best = double.MaxValue;

            for (int i = 0; i < 4; ++i)
            {
                int x = doorway.X, y = doorway.Y;
                global::Server.Movement.Movement.Offset((Direction)(i * 2), ref x, ref y);

                if (!m.Map.CanFit(x, y, doorway.Z, 16, false, false))
                {
                    continue;
                }

                var at = new Point3D(x, y, doorway.Z);
                double d = m.GetDistanceToSqrt(at);

                if (d < best)
                {
                    best = d;
                    pick = at;
                }
            }

            if (pick == Point3D.Zero)
            {
                var toward = Utility.GetDirection(doorway, m);
                int x = doorway.X, y = doorway.Y;
                global::Server.Movement.Movement.Offset(toward, ref x, ref y);
                pick = new Point3D(x, y, doorway.Z);
            }

            return pick;
        }

        /// <summary>The escape is over: the leg is planned again from here.</summary>
        private void Done()
        {
            m_Escape = Point3D.Zero;
            m_EscapeDoor = null;
            DropLeg();
            m_Short.Clear();
            m_BestDist = double.MaxValue;
            m_Progress = DateTime.UtcNow;
        }

        /// <summary>The escape in progress: true while the walk is on it.</summary>
        private bool Escaping(BaseCreature m, BaseAI ai)
        {
            if (m_Escape == Point3D.Zero)
            {
                return false;
            }

            if (DateTime.UtcNow > m_EscapeUntil || (m_EscapeDoor == null && m.InRange(m_Escape, 1)))
            {
                m_Escape = Point3D.Zero;
                m_EscapeDoor = null;
                DropLeg();
                m_Short.Clear();
                m_BestDist = double.MaxValue;
                m_Progress = DateTime.UtcNow;
                return false;
            }

            if (m_EscapeDoor != null && !m_EscapeDoor.Deleted && m.InRange(m_Doorway, 1))
            {
                // Beside the doorway: the step into it opens the door
                // (BaseAI.DoMoveImpl), a locked one forced first, since the
                // core skips those; in the doorway, the step straight on
                // through, and the escape is done.
                long tick = Core.TickCount;

                if (tick - m_NextStep >= 0)
                {
                    m_NextStep = tick + StepMs;

                    if (ai.NextMove - tick > 0)
                    {
                        ai.NextMove = tick;
                    }

                    bool inIt = m.X == m_Doorway.X && m.Y == m_Doorway.Y;

                    if (!inIt && m_EscapeDoor.Locked && !m_EscapeDoor.Open && m_EscapeDoor.UseLocks())
                    {
                        Console.WriteLine("RlPacks: {0} forces the locked door at {1},{2}.", m.Name, m_Doorway.X, m_Doorway.Y);
                        m_EscapeDoor.Open = true;
                    }

                    var was = m.Location;
                    ai.DoMove(inIt ? Utility.GetDirection(m_Escape, m_Doorway) : m.GetDirectionTo(m_Doorway));

                    if (inIt && m.Location != was)
                    {
                        Done();
                        return false;
                    }
                }

                return true;
            }

            if (m_EscapeDoor != null && !m_EscapeDoor.Deleted && m.GetDistanceToSqrt(m_Doorway) < m.GetDistanceToSqrt(m_Escape) && !m.InRange(m_Escape, 1))
            {
                // Past the door already (it was behind us): done with it.
                Done();
                return false;
            }

            Step(m, ai, m_Escape);
            return true;
        }

        /// <summary>A step of the charge at the creature's own pace, round an obstacle by the short path.</summary>
        public bool Charge(BaseCreature m, BaseAI ai, Point3D to)
        {
            return m_Short.Step(m, ai, to, false);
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
        private bool Recover(BaseCreature m, Point3D station)
        {
            if (m.Map == null || m.Map == Map.Internal)
            {
                return false;
            }

            var eable = m.Map.GetMobilesInRange(m.Location, UnwatchedRange);
            bool watched = eable.OfType<Mobile>().Any(o => o != null && o.NetState != null);
            eable.Free();

            if (watched)
            {
                return false;
            }

            Console.WriteLine("RlPacks: {0} put back at {1},{2} (lost for four minutes; nobody within {3}).", m.Name, station.X, station.Y, UnwatchedRange);
            m.MoveToWorld(station, m.Map);
            ++Recovered;
            m_Lost = 0;
            m_Goal = Point3D.Zero;
            m_Since = DateTime.UtcNow;
            DropLeg();
            return true;
        }

        /// <summary>The fight is over and the walk has the body again: nothing stale on the leg.</summary>
        public void Resume()
        {
            DropLeg();
            m_Short.Clear();
            m_Goal = Point3D.Zero;
            m_Escape = Point3D.Zero;
            m_EscapeDoor = null;
            m_Since = DateTime.UtcNow;
            m_BestDist = double.MaxValue;
            m_Progress = DateTime.UtcNow;
            ChaseBest = double.MaxValue;
        }
    }

    /// <summary>
    /// The doors of a map as route closures: the packs plan round buildings.
    /// The walk grid has every doorway as a portal, since the routines it
    /// was made for hold keys; a pack does not, and a route through a
    /// farmhouse had it at the locked door for the leg's patience. A
    /// closure is a preference to the planner, not a wall: a goal only
    /// reachable through a door is still reached. Rebuilt from the world's
    /// items every five minutes.
    /// </summary>
    public static class RlDoors
    {
        private static readonly Dictionary<Map, HashSet<long>> m_Closures = new Dictionary<Map, HashSet<long>>();
        private static long m_Built;
        private static bool m_Ever;
        private const int RebuildMs = 300000;

        public static HashSet<long> Closures(Map map)
        {
            if (map == null || map == Map.Internal)
            {
                return null;
            }

            if (!m_Ever || Core.TickCount - m_Built > RebuildMs)
            {
                m_Ever = true;
                Build();
            }

            HashSet<long> set;
            return m_Closures.TryGetValue(map, out set) ? set : null;
        }

        /// <summary>A road walker's route planned round the doors.</summary>
        public static void Close(RoadWalker leg)
        {
            if (leg == null || leg.Mobile == null)
            {
                return;
            }

            var set = Closures(leg.Mobile.Map);

            if (set != null)
            {
                leg.Closures.UnionWith(set);
            }
        }

        private static void Build()
        {
            m_Built = Core.TickCount;
            m_Closures.Clear();
            int doors = 0;

            foreach (var item in World.Items.Values)
            {
                var door = item as BaseDoor;

                if (door == null || door.Deleted || door.Map == null || door.Map == Map.Internal)
                {
                    continue;
                }

                var grid = HpaGrid.Get(door.Map);

                if (grid == null)
                {
                    continue;
                }

                int x = door.Open ? door.X - door.Offset.X : door.X;
                int y = door.Open ? door.Y - door.Offset.Y : door.Y;

                if (!grid.InArea(x, y))
                {
                    continue;
                }

                HashSet<long> set;

                if (!m_Closures.TryGetValue(door.Map, out set))
                {
                    set = new HashSet<long>();
                    m_Closures[door.Map] = set;
                }

                set.Add(Closure.Tile(grid.TileIndex(x, y)));
                ++doors;
            }

            Console.WriteLine("RlDoors: {0} door(s) closed to the packs' routes.", doors);
        }
    }

    /// <summary>A role in a party: a human of the crews' side kitted for it, mid or high.</summary>
    public sealed class PartyRole
    {
        public string Name;
        public string Title;
        public AIType AI;
        public int Str, Dex, Int;
        public string Suit;
        public string Weapon;
        public int Bandages, Heal, Cure, Reagents, Arrows;
        public readonly List<KeyValuePair<SkillName, double>> Skills = new List<KeyValuePair<SkillName, double>>();

        public PartyRole Skill(SkillName skill, double value)
        {
            Skills.Add(new KeyValuePair<SkillName, double>(skill, value));
            return this;
        }

        private static readonly Dictionary<string, PartyRole> m_Roles = new Dictionary<string, PartyRole>(StringComparer.OrdinalIgnoreCase);

        public static IEnumerable<string> Names { get { return m_Roles.Keys; } }

        public static PartyRole Find(string name)
        {
            PartyRole role;
            return name != null && m_Roles.TryGetValue(name, out role) ? role : null;
        }

        private static PartyRole Put(string name, string title, AIType ai, int str, int dex, int intel, string suit, string weapon)
        {
            var role = new PartyRole { Name = name, Title = title, AI = ai, Str = str, Dex = dex, Int = intel, Suit = suit, Weapon = weapon };
            m_Roles[name] = role;
            return role;
        }

        static PartyRole()
        {
            // The shard's swords line: kryss and knives are swords, spears
            // and polearms are fencing (Scripts/Custom/Combat/README.md).
            var r = Put("warrior-mid", "the swordsman", AIType.AI_Melee, 85, 75, 35, "studded", "Longsword");
            r.Skill(SkillName.Swords, 70).Skill(SkillName.Tactics, 70).Skill(SkillName.Anatomy, 60).Skill(SkillName.Healing, 55)
             .Skill(SkillName.Parry, 50).Skill(SkillName.MagicResist, 50);
            r.Bandages = 20; r.Heal = 2; r.Cure = 1;

            r = Put("warrior-high", "the champion", AIType.AI_Melee, 100, 90, 40, "chain", "VikingSword");
            r.Skill(SkillName.Swords, 95).Skill(SkillName.Tactics, 95).Skill(SkillName.Anatomy, 90).Skill(SkillName.Healing, 80)
             .Skill(SkillName.Parry, 80).Skill(SkillName.MagicResist, 75);
            r.Bandages = 30; r.Heal = 3; r.Cure = 2;

            r = Put("archer-mid", "the archer", AIType.AI_Archer, 80, 90, 35, "studded", "Bow");
            r.Skill(SkillName.Archery, 75).Skill(SkillName.Tactics, 70).Skill(SkillName.Anatomy, 60).Skill(SkillName.Healing, 55)
             .Skill(SkillName.MagicResist, 50).Skill(SkillName.Swords, 40);
            r.Bandages = 20; r.Heal = 2; r.Cure = 1; r.Arrows = 200;

            r = Put("archer-high", "the marksman", AIType.AI_Archer, 90, 100, 40, "studded", "Bow");
            r.Skill(SkillName.Archery, 95).Skill(SkillName.Tactics, 90).Skill(SkillName.Anatomy, 85).Skill(SkillName.Healing, 75)
             .Skill(SkillName.MagicResist, 70).Skill(SkillName.Swords, 60);
            r.Bandages = 30; r.Heal = 3; r.Cure = 2; r.Arrows = 300;

            r = Put("mage-mid", "the mage", AIType.AI_Mage, 55, 55, 90, "leather", "none");
            r.Skill(SkillName.Magery, 70).Skill(SkillName.EvalInt, 65).Skill(SkillName.Meditation, 65).Skill(SkillName.MagicResist, 60)
             .Skill(SkillName.Wrestling, 50).Skill(SkillName.Healing, 40);
            r.Bandages = 10; r.Heal = 2; r.Cure = 1; r.Reagents = 50;

            r = Put("mage-high", "the archmage", AIType.AI_Mage, 60, 65, 110, "leather", "none");
            r.Skill(SkillName.Magery, 95).Skill(SkillName.EvalInt, 90).Skill(SkillName.Meditation, 90).Skill(SkillName.MagicResist, 85)
             .Skill(SkillName.Wrestling, 70).Skill(SkillName.Healing, 50);
            r.Bandages = 15; r.Heal = 3; r.Cure = 2; r.Reagents = 100;

            r = Put("healer-mid", "the healer", AIType.AI_Mage, 60, 60, 85, "leather", "Mace");
            r.Skill(SkillName.Healing, 85).Skill(SkillName.Anatomy, 80).Skill(SkillName.Magery, 60).Skill(SkillName.EvalInt, 40)
             .Skill(SkillName.Meditation, 50).Skill(SkillName.MagicResist, 55).Skill(SkillName.Macing, 50);
            r.Bandages = 40; r.Heal = 3; r.Cure = 2; r.Reagents = 40;

            r = Put("healer-high", "the physician", AIType.AI_Mage, 65, 70, 100, "leather", "WarMace");
            r.Skill(SkillName.Healing, 100).Skill(SkillName.Anatomy, 100).Skill(SkillName.Magery, 80).Skill(SkillName.EvalInt, 60)
             .Skill(SkillName.Meditation, 70).Skill(SkillName.MagicResist, 75).Skill(SkillName.Macing, 65);
            r.Bandages = 50; r.Heal = 4; r.Cure = 3; r.Reagents = 60;
        }
    }

    /// <summary>
    /// A member of a party on the crews' side: a human of a role, walking
    /// a route with its band under its role's stock AI between fights and
    /// under the policy in them (RlWorld.Drive sets Driven before the swap,
    /// as for the ranger). Its judgement of an enemy is the ranger's.
    /// </summary>
    public class Adventurer : BaseCreature
    {
        private BaseAI m_PartyAI;
        private bool m_Driven;
        private string m_Pack;
        private string m_Role;

        [Constructable]
        public Adventurer()
            : this(null, "warrior-mid")
        {
        }

        public Adventurer(string pack, string roleName)
            : base(AIType.AI_Melee, FightMode.Closest, 12, 1, 0.25, 0.5)
        {
            m_Pack = pack;
            m_Role = roleName;

            var role = PartyRole.Find(roleName) ?? PartyRole.Find("warrior-mid");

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

            Title = role.Title;
            HairItemID = Race.RandomHair(Female);
            HairHue = Race.RandomHairHue();
            Race.RandomFacialHair(this);

            SetStr(role.Str - 5, role.Str + 5);
            SetDex(role.Dex - 5, role.Dex + 5);
            SetInt(role.Int - 5, role.Int + 5);

            foreach (var kv in role.Skills)
            {
                SetSkill(kv.Key, kv.Value - 5.0, kv.Value + 5.0);
            }

            Fame = 500;
            Karma = 1000;
            Team = RlShard.CrewTeam;
            RangeHome = 0;

            // The base constructor made the AI before the role was known.
            m_PartyAI = null;
            AI = role.AI;

            AddItem(new Boots(0x59C));
            AddItem(new Cloak(Utility.RandomDyedHue()));

            // Ordinary loot, not blessed as the lab's gear is: it stays on the corpse.
            foreach (var piece in LabGear.BuildSuit(role.Suit))
            {
                piece.LootType = LootType.Regular;

                if (!EquipItem(piece))
                {
                    piece.Delete();
                }
            }

            var weapon = LabGear.BuildWeapon(role.Weapon);

            if (weapon != null)
            {
                weapon.LootType = LootType.Regular;
                AddItem(weapon);
            }

            if (role.Arrows > 0)
            {
                PackItem(new Arrow(role.Arrows));
            }

            if (role.Bandages > 0)
            {
                PackItem(new Bandage(role.Bandages));
            }

            for (int i = 0; i < role.Heal; ++i)
            {
                PackItem(new GreaterHealPotion());
            }

            for (int i = 0; i < role.Cure; ++i)
            {
                PackItem(new GreaterCurePotion());
            }

            if (role.Reagents > 0)
            {
                PackItem(new BagOfReagents(role.Reagents));
            }

            PackItem(new Dagger());
        }

        public Adventurer(Serial serial)
            : base(serial)
        {
        }

        public override bool ClickTitle { get { return true; } }
        public override bool ShowFameTitle { get { return false; } }
        public override bool CanTeach { get { return false; } }
        public override bool AlwaysMurderer { get { return false; } }
        public override bool CanBeRenamedBy(Mobile from) { return from.AccessLevel >= AccessLevel.GameMaster; }

        [CommandProperty(AccessLevel.GameMaster)]
        public string Pack { get { return m_Pack; } set { m_Pack = value; } }

        [CommandProperty(AccessLevel.GameMaster)]
        public string Role { get { return m_Role; } set { m_Role = value; } }

        public bool Driven
        {
            get { return m_Driven; }
            set { m_Driven = value; }
        }

        /// <summary>The role's stock AI with the walk in place of the wander, unless the policy has the body.</summary>
        protected override BaseAI ForcedAI
        {
            get
            {
                if (m_Driven)
                {
                    return null;
                }

                if (m_PartyAI == null)
                {
                    var role = PartyRole.Find(m_Role);
                    var ai = role != null ? role.AI : AIType.AI_Melee;

                    m_PartyAI = ai == AIType.AI_Mage ? (BaseAI)new PackMageAI(this)
                              : ai == AIType.AI_Archer ? (BaseAI)new PackArcherAI(this)
                              : (BaseAI)new PackMeleeAI(this);
                }

                return m_PartyAI;
            }
        }

        /// <summary>Anything that hunts, and nothing else (the ranger's rule).</summary>
        public override bool IsEnemy(Mobile m)
        {
            if (m == null || m.Deleted || !m.Alive || m.IsStaff())
            {
                return false;
            }

            var bc = m as BaseCreature;

            if (bc == null)
            {
                return false;
            }

            if (bc.Controlled || bc.Summoned || bc.GetMaster() != null || bc.Blessed || bc.IsInvulnerable)
            {
                return false;
            }

            if (RlShard.IsCrewHand(bc) || bc is Ranger || bc is Adventurer || bc.Team == RlShard.CrewTeam || bc is BaseVendor)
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

            return RlAggro.IsHunter(bc) || bc.Combatant is Ranger || RlShard.CrewHand(bc.Combatant) || bc.Combatant is Adventurer;
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);

            writer.Write(0); // version
            writer.Write(m_Pack);
            writer.Write(m_Role);
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);

            reader.ReadInt();
            m_Pack = reader.ReadString();
            m_Role = reader.ReadString();

            var role = PartyRole.Find(m_Role);
            m_PartyAI = null;
            AI = role != null ? role.AI : AIType.AI_Melee;
        }
    }

    /// <summary>The stock melee AI with the band's walk in place of the wander.</summary>
    public class PackMeleeAI : MeleeAI
    {
        public PackMeleeAI(BaseCreature m) : base(m) { }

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

            return RlPacks.Beat(m_Mobile, this) || base.DoActionWander();
        }
    }

    /// <summary>The stock mage AI with the band's walk in place of the wander.</summary>
    public class PackMageAI : MageAI
    {
        public PackMageAI(BaseCreature m) : base(m) { }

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

            return RlPacks.Beat(m_Mobile, this) || base.DoActionWander();
        }
    }

    /// <summary>The stock archer AI with the band's walk in place of the wander.</summary>
    public class PackArcherAI : ArcherAI
    {
        public PackArcherAI(BaseCreature m) : base(m) { }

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

            return RlPacks.Beat(m_Mobile, this) || base.DoActionWander();
        }
    }

    /// <summary>One pack as configured: a name, its members by kind and number, its route, its side.</summary>
    public sealed class PackSpec
    {
        public string Name;
        public readonly List<KeyValuePair<string, int>> Members = new List<KeyValuePair<string, int>>();
        public PatrolRoute Route;

        /// <summary>The side key: a party is the crews'; a pack of one tribe is that tribe's; a mixed pack is its own.</summary>
        public string Side;

        /// <summary>The team a mixed pack's creatures carry (RlPacks.TeamBase + index); zero for the rest.</summary>
        public int Team;

        /// <summary>An encounter's pack (RlEncounters): raised and recalled with it, never written to the book.</summary>
        public bool Transient;

        /// <summary>Members hunt the nearest thing whatever their own fight mode says (a wolf is an Aggressor stock).</summary>
        public bool Hostile;

        /// <summary>Seconds before the fallen are replaced; 0 is the packs' own RespawnSeconds.</summary>
        public double Respawn;

        public int Count { get { return Members.Sum(kv => kv.Value); } }

        public bool IsParty { get { return Members.All(kv => PartyRole.Find(kv.Key) != null); } }

        public override string ToString()
        {
            return String.Format("{0} ({1}, {2}): {3}", Name, String.Join("+", Members.Select(kv => kv.Value > 1 ? kv.Key + "*" + kv.Value : kv.Key).ToArray()), Side,
                                 String.Join(" > ", Route.Points.Select(p => p.X + "," + p.Y).ToArray()));
        }
    }

    /// <summary>
    /// The packs: from Config/RlWorld.cfg (Pack1..Pack32 = name:members:
    /// x,y;x,y;...), members "Orc*2+OrcishMage+OrcishLord" by stock type or
    /// "warrior-mid*2+mage-mid+healer-mid" by party role, walking routes on
    /// the roads and holding camps, the fallen replaced, found again after a
    /// restart from Logs/RlWorld/packs.txt. Monsters walk on the policy's
    /// AI (AI_Rl) with this as their eyes and legs between fights
    /// (RlCreatureAI.ThinkCore asks Beat); a party's roles keep their stock
    /// AIs with the walk in place of the wander.
    ///
    /// The sides: a party is the crews' (allies of the field hands and the
    /// rangers); a pack of one tribe is that tribe's, so kin aid draws the
    /// wild ones in and the wild ones do not attack it; a mixed pack carries
    /// a team of its own (TeamBase up) and is everyone's enemy.
    /// </summary>
    public static class RlPacks
    {
        public const int TeamBase = 300;

        public static double RespawnSeconds { get; set; }

        private static readonly List<PackSpec> m_Specs = new List<PackSpec>();
        private static readonly Dictionary<string, List<BaseCreature>> m_Members = new Dictionary<string, List<BaseCreature>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<BaseCreature, PackSpec> m_PackOf = new Dictionary<BaseCreature, PackSpec>();
        private static readonly Dictionary<BaseCreature, PackWalker> m_Walkers = new Dictionary<BaseCreature, PackWalker>();
        private static readonly Dictionary<string, long> m_LastLoss = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static bool m_Adopted;
        private static bool m_Deployed;
        private static long m_LastTick;

        public static int Fallen { get; private set; }
        public static int Raised { get; private set; }
        public static bool Deployed { get { return m_Deployed; } }
        public static IEnumerable<PackSpec> Specs { get { return m_Specs; } }

        private static readonly string[] m_Defaults =
        {
            // A party of four with the rangers and the hands as kin took every
            // pack of four in its first minutes, and every pack of seven in the
            // next; the monster packs are eight, the parties three in studded
            // and chain, and the ratmen keep off the hire-fighter's field, who
            // took seven of them alone.
            // The rangers' round the other way: collisions on the hills road,
            // short of the north gate, where an order guard took four orcs in seven blows.
            //
            // The round closes on the WEST, over the moat, and the two points that do
            // that are the whole reason this line is longer than it looks. A route is a
            // loop -- PackWalker steps Station = (Station + 1) % Points.Count -- so the
            // last point joins the first, and the old last and first were (1400,1520) and
            // (1380,1710). That leg runs from north-east of Lord British's castle to
            // south-east of it, straight down the middle: x 1380-1400 is inside the ward
            // for the whole of y 1559-1697. The warband walked through the castle every
            // circuit, could not cross the walls or the moat, and settled on the apron
            // between the two -- eight orcs the watch could see and could not get at,
            // because the castle is sealed at both arches and there is no way out to them
            // (Custom/Castles/README.md, "What the watch can and cannot get at").
            //
            // (1270,1545) and (1262,1706) take the return round the west bank instead, and
            // (1298,1551) moved to (1285,1548) for the same reason -- it sat eight tiles
            // off the ward's north-west corner, which is close enough for a fight to spill
            // inside. Every leg of the new round now clears the ward box (x 1295-1409,
            // y 1559-1697) without touching it. The hills-road collisions are untouched:
            // they happen on the north and west legs, which are the same legs as before.
            "Bloodfang warband:Orc*4+OrcishMage*2+OrcishLord*2:1380,1710;1300,1720;1220,1680;1260,1620;1285,1548;1344,1520;1400,1520;1270,1545;1262,1706",
            // A mid party with the rangers' round, out of step with them, and
            // starting away from the camp it spawned on top of the first time.
            "Grey company:warrior-mid*2+archer-mid+healer-mid:1260,1620;1220,1680;1300,1720;1380,1710;1436,1640;1436,1550;1400,1520;1344,1520;1298,1551",
            // The farms loop.
            "Ratmen raiders:Ratman*4+RatmanMage*2+RatmanArcher*2:1220,1680;1172,1632;1212,1700;1232,1690",
            // A camp on the hills road: the roadblock, five strong, since both
            // parties walk through it and a party of four took three in thirteen seconds.
            "Ettin camp:Ettin*3+Ogre*4+OgreLord:1298,1551",
            // A high party on the north road, there and back.
            "Silver hand:warrior-high*2+archer-high*2+mage-high+healer-high:1436,1550;1400,1520;1344,1520;1298,1551",
            // The west road.
            "Bone company:Skeleton*3+SkeletalMage*2+Zombie*2+BoneKnight:1220,1680;1172,1632;1260,1620",
            // The treeline, against the farms loop. (1285,1548) for the same reason the
            // warband has it: the leg straight from (1344,1520) to (1260,1620) clips the
            // castle ward's north-west corner for nineteen tiles, which is how a lizardman
            // ended up standing inside Lord British's outer wall.
            "Lizard scouts:Lizardman*6:1344,1520;1285,1548;1260,1620;1172,1632",
        };

        public static void Configure()
        {
            RespawnSeconds = Math.Max(10.0, Config.Get("RlWorld.PackRespawnSeconds", 180.0));

            var lines = new List<string>();

            for (int i = 1; i <= 32; ++i)
            {
                var line = Config.Get("RlWorld.Pack" + i, "");

                if (!String.IsNullOrWhiteSpace(line))
                {
                    lines.Add(line);
                }
            }

            Load(lines.Count > 0 ? lines.ToArray() : m_Defaults);
            EventSink.WorldSave += e => Save();
        }

        private static void Load(string[] lines)
        {
            m_Specs.Clear();

            foreach (var line in lines)
            {
                var spec = Parse(line);

                if (spec != null)
                {
                    m_Specs.Add(spec);
                }
            }
        }

        public static PackSpec Parse(string line)
        {
            var part = line.Split(new[] { ':' }, 3);

            if (part.Length != 3)
            {
                Console.WriteLine("RlPacks: bad pack '{0}' (name:members:x,y;x,y;...)", line);
                return null;
            }

            var spec = new PackSpec { Name = part[0].Trim() };

            foreach (var entry in part[1].Split(new[] { '+', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kind = entry.Trim();
                int n = 1;
                int star = kind.IndexOf('*');

                if (star > 0)
                {
                    Int32.TryParse(kind.Substring(star + 1).Trim(), out n);
                    kind = kind.Substring(0, star).Trim();
                }

                if (PartyRole.Find(kind) == null)
                {
                    var type = ScriptCompiler.FindTypeByName(kind, true);

                    if (type == null || !typeof(BaseCreature).IsAssignableFrom(type))
                    {
                        Console.WriteLine("RlPacks: pack '{0}': no such creature or role '{1}'.", spec.Name, kind);
                        continue;
                    }

                    kind = type.Name;
                }

                spec.Members.Add(new KeyValuePair<string, int>(kind, Math.Max(1, n)));
            }

            if (spec.Members.Count == 0)
            {
                Console.WriteLine("RlPacks: pack '{0}' has no members.", spec.Name);
                return null;
            }

            spec.Route = new PatrolRoute(spec.Name, spec.Count, "Felucca");

            foreach (var pt in part[2].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var xy = pt.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                int x, y;

                if (xy.Length >= 2 && Int32.TryParse(xy[0], out x) && Int32.TryParse(xy[1], out y))
                {
                    int z;

                    if (xy.Length < 3 || !Int32.TryParse(xy[2], out z))
                    {
                        z = Int32.MinValue;
                    }

                    spec.Route.Points.Add(new Point3D(x, y, z));
                }
            }

            if (spec.Route.Points.Count == 0)
            {
                Console.WriteLine("RlPacks: pack '{0}' needs a station.", spec.Name);
                return null;
            }

            // The side: a party the crews'; one tribe that tribe's; else its own.
            if (spec.IsParty)
            {
                spec.Side = "crews";
            }
            else
            {
                var tribes = spec.Members.Select(kv => RlAggro.TribeOf(ScriptCompiler.FindTypeByName(kv.Key, true)))
                                         .Select(t => t == null ? null : t.Name).Distinct().ToList();

                if (tribes.Count == 1 && tribes[0] != null)
                {
                    spec.Side = tribes[0];
                }
                else
                {
                    spec.Side = spec.Name.ToLowerInvariant();
                    spec.Team = TeamBase + m_Specs.Count;
                }
            }

            return spec;
        }

        public static int Alive(PackSpec spec)
        {
            return MembersOf(spec).Count;
        }

        /// <summary>
        /// A pack from elsewhere (an encounter) joins the muster: raised now
        /// if the packs are deployed, else when they are. A pack of the same
        /// name already here is recalled first.
        /// </summary>
        public static void Register(PackSpec spec)
        {
            if (m_Specs.Contains(spec))
            {
                return;
            }

            var old = Spec(spec.Name);

            if (old != null)
            {
                Unregister(old);
            }

            m_Specs.Add(spec);

            if (m_Deployed)
            {
                spec.Route.Resolve();
                Muster(spec);
            }
        }

        /// <summary>The pack and its members gone.</summary>
        public static int Unregister(PackSpec spec)
        {
            int gone = 0;

            foreach (var m in MembersOf(spec).ToList())
            {
                m_PackOf.Remove(m);
                m_Walkers.Remove(m);

                if (!m.Deleted)
                {
                    m.Delete();
                    ++gone;
                }
            }

            m_Members.Remove(spec.Name);
            m_LastLoss.Remove(spec.Name);
            m_Specs.Remove(spec);
            return gone;
        }

        public static PackSpec Spec(string name)
        {
            return m_Specs.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public static PackSpec Of(BaseCreature bc)
        {
            PackSpec spec;
            return bc != null && m_PackOf.TryGetValue(bc, out spec) ? spec : null;
        }

        /// <summary>A mixed pack's own side; null for anything else (RlWorld.SideOf goes on to the tribe).</summary>
        public static string SideOf(BaseCreature bc)
        {
            var spec = Of(bc);
            return spec != null && spec.Team != 0 ? spec.Side : null;
        }

        public static List<BaseCreature> MembersOf(PackSpec spec)
        {
            List<BaseCreature> list;

            if (!m_Members.TryGetValue(spec.Name, out list))
            {
                list = new List<BaseCreature>();
                m_Members[spec.Name] = list;
            }

            int before = list.Count;

            list.RemoveAll(m => m == null || m.Deleted || !m.Alive);

            if (list.Count < before)
            {
                Fallen += before - list.Count;
                m_LastLoss[spec.Name] = Core.TickCount;

                foreach (var gone in m_PackOf.Where(kv => ReferenceEquals(kv.Value, spec) && (kv.Key.Deleted || !kv.Key.Alive)).Select(kv => kv.Key).ToList())
                {
                    m_PackOf.Remove(gone);
                    m_Walkers.Remove(gone);
                }
            }

            return list;
        }

        private static BaseCreature LeaderOf(PackSpec spec, BaseCreature m)
        {
            var list = MembersOf(spec);

            if (!list.Contains(m))
            {
                list.Add(m);
            }

            return list.Count > 0 ? list[0] : m;
        }

        private static PackWalker WalkerOf(BaseCreature m)
        {
            PackWalker w;

            if (!m_Walkers.TryGetValue(m, out w))
            {
                w = new PackWalker();
                m_Walkers[m] = w;
            }

            return w;
        }

        /// <summary>
        /// The beat between fights, on the AI's own clock: true when the
        /// pack has the body. A monster (on AI_Rl, which has no eyes of its
        /// own) looks for a target and charges it until the first swing
        /// opens a fight and the policy takes over; a party member's own AI
        /// has looked already. Otherwise the walk.
        /// </summary>
        public static bool Beat(BaseCreature m, BaseAI ai)
        {
            var spec = Of(m);

            if (spec == null || ai == null)
            {
                return false;
            }

            if (m.Deleted || !m.Alive || m.Map == null || m.Map == Map.Internal)
            {
                return true;
            }

            if (!(m is Adventurer))
            {
                var foe = m.Combatant as Mobile;

                if (foe != null && (foe.Deleted || !foe.Alive || foe.Map != m.Map || !m.InRange(foe, m.RangePerception * 2)))
                {
                    m.Combatant = null;
                    foe = null;
                }

                var w = WalkerOf(m);

                // A truce ends where the other side is at arm's length: two
                // packs that walked into each other fight, not mingle.
                if (foe == null && RlWorld.InTruce(m) && RlWorld.EnemyAdjacent(m))
                {
                    RlWorld.BreakTruce(m);
                }

                if (foe == null && ai.AcquireFocusMob(m.RangePerception, m.FightMode, false, false, true))
                {
                    foe = m.FocusMob as Mobile;
                    m.Combatant = foe;
                    m.Warmode = true;
                    w.ChaseBest = double.MaxValue;
                    w.ChaseSince = Core.TickCount;
                }

                if (foe != null)
                {
                    long now = Core.TickCount;
                    double d = m.GetDistanceToSqrt(foe);
                    w.Charging = true;

                    if (d < w.ChaseBest - 0.5)
                    {
                        w.ChaseBest = d;
                        w.ChaseSince = now;
                    }
                    else if (RlWorld.GiveUpSeconds > 0.0 && now - w.ChaseSince > RlWorld.GiveUpSeconds * 1000.0 && (!m.InLOS(foe) || (w.ChargeBlocked && !RlAgent.IsRanged(m))))
                    {
                        // No nearer for a while and out of sight, or with no
                        // path at all and nothing to send through the window
                        // (a farmer behind a wall): let it go, and not that
                        // one again for a while.
                        m.Combatant = null;
                        m.Warmode = false;
                        m.NextReacquireTime = now + (long)(RlWorld.TruceSeconds * 1000.0);
                        w.ChaseBest = double.MaxValue;
                        w.Charging = false;
                        return true;
                    }

                    if (ai.CheckMove())
                    {
                        w.Charge(m, ai, foe.Location);
                    }

                    return true;
                }
            }

            spec.Route.Resolve();

            var walker = WalkerOf(m);
            walker.Charging = false;
            return walker.Walk(m, ai, spec.Route, LeaderOf(spec, m));
        }

        /// <summary>The policy is taking or giving back a party member's body (RlWorld.Drive / Restore).</summary>
        public static void SetDriven(BaseCreature bc, bool driven)
        {
            var adv = bc as Adventurer;

            if (adv != null)
            {
                adv.Driven = driven;
            }
        }

        /// <summary>The fight is over: the walk has the body again with nothing stale on the leg.</summary>
        public static void Resume(BaseCreature bc)
        {
            PackWalker w;

            if (bc != null && m_Walkers.TryGetValue(bc, out w))
            {
                w.Resume();
            }
        }

        // -- mustering ------------------------------------------------------------------

        private static string BookPath
        {
            get { return Path.Combine(Core.BaseDirectory, "Logs", "RlWorld", "packs.txt"); }
        }

        /// <summary>Who walks in which pack, and where on the round, kept across a restart.</summary>
        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(BookPath));
                var lines = new List<string>();

                foreach (var spec in m_Specs)
                {
                    if (spec.Transient)
                    {
                        continue;
                    }

                    foreach (var m in MembersOf(spec))
                    {
                        lines.Add(String.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}", spec.Name, m.Serial.Value, WalkerOf(m).Station));
                    }
                }

                File.WriteAllLines(BookPath, lines.ToArray());
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlPacks: could not write the book: {0}", ex.Message);
            }
        }

        private static void Adopt()
        {
            if (m_Adopted)
            {
                return;
            }

            m_Adopted = true;

            try
            {
                if (!File.Exists(BookPath))
                {
                    return;
                }

                int found = 0;

                foreach (var line in File.ReadAllLines(BookPath))
                {
                    var part = line.Split('|');
                    int serial, station;

                    if (part.Length < 3 || !Int32.TryParse(part[1], out serial) || !Int32.TryParse(part[2], out station))
                    {
                        continue;
                    }

                    var spec = Spec(part[0]);
                    var bc = World.FindMobile(serial) as BaseCreature;

                    if (spec == null || bc == null || bc.Deleted || !bc.Alive)
                    {
                        continue;
                    }

                    Enlist(spec, bc);
                    WalkerOf(bc).Station = station;
                    ++found;
                }

                if (found > 0)
                {
                    Console.WriteLine("RlPacks: {0} pack member(s) found again.", found);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlPacks: could not read the book: {0}", ex.Message);
            }
        }

        private static void Enlist(PackSpec spec, BaseCreature bc)
        {
            var list = MembersOf(spec);

            if (!list.Contains(bc))
            {
                list.Add(bc);
            }

            m_PackOf[bc] = spec;

            if (!(bc is Adventurer))
            {
                if (spec.Team != 0)
                {
                    bc.Team = spec.Team;
                }
                else
                {
                    var tribe = RlAggro.TribeOf(bc);

                    if (tribe != null)
                    {
                        bc.Team = tribe.Team;
                    }
                }

                if (spec.Hostile && bc.FightMode != FightMode.Closest)
                {
                    bc.FightMode = FightMode.Closest;
                }

                if (bc.AI != AIType.AI_Rl)
                {
                    bc.AI = AIType.AI_Rl;
                }
            }

            if (bc.AIObject != null)
            {
                bc.AIObject.Activate();
            }
        }

        /// <summary>Every pack up to strength; the ones already walking kept.</summary>
        public static string Deploy()
        {
            Adopt();
            m_Deployed = true;
            int made = 0;

            foreach (var spec in m_Specs)
            {
                spec.Route.Resolve();
                made += Muster(spec);
            }

            return String.Format("{0} pack(s), {1} raised, {2} walking", m_Specs.Count, made, m_Specs.Sum(s => MembersOf(s).Count));
        }

        private static int Muster(PackSpec spec)
        {
            var list = MembersOf(spec);
            int made = 0;

            foreach (var kv in spec.Members)
            {
                int have = list.Count(m => Matches(m, kv.Key));

                while (have < kv.Value)
                {
                    var at = list.Count > 0 && !Indoors(list[0]) ? list[0].Location : spec.Route.Points[0];
                    var spot = Spot(spec.Route.Map, at, 3);
                    var bc = Make(spec, kv.Key);

                    if (bc == null)
                    {
                        break;
                    }

                    bc.MoveToWorld(spot, spec.Route.Map);
                    Enlist(spec, bc);
                    WalkerOf(bc).Station = list.Count > 1 ? WalkerOf(list[0]).Station : 0;
                    ++have;
                    ++made;
                    ++Raised;
                }
            }

            return made;
        }

        private static bool Matches(BaseCreature m, string kind)
        {
            var adv = m as Adventurer;

            if (adv != null)
            {
                return kind.Equals(adv.Role, StringComparison.OrdinalIgnoreCase);
            }

            return m.GetType().Name.Equals(kind, StringComparison.OrdinalIgnoreCase);
        }

        private static BaseCreature Make(PackSpec spec, string kind)
        {
            if (PartyRole.Find(kind) != null)
            {
                return new Adventurer(spec.Name, kind);
            }

            var type = ScriptCompiler.FindTypeByName(kind, true);

            if (type == null)
            {
                return null;
            }

            try
            {
                var bc = Activator.CreateInstance(type) as BaseCreature;

                if (bc != null)
                {
                    bc.RangeHome = 0;
                }

                return bc;
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlPacks: could not make a {0}: {1}", kind, ex.Message);
                return null;
            }
        }

        public static int Recall()
        {
            Adopt();
            m_Deployed = false;
            int gone = 0;

            foreach (var spec in m_Specs)
            {
                foreach (var m in MembersOf(spec).ToList())
                {
                    m.Delete();
                    ++gone;
                }
            }

            foreach (var m in World.Mobiles.Values.OfType<Adventurer>().ToList())
            {
                if (!m.Deleted)
                {
                    m.Delete();
                    ++gone;
                }
            }

            m_Members.Clear();
            m_PackOf.Clear();
            m_Walkers.Clear();
            Save();
            return gone;
        }

        /// <summary>Every ten seconds: the fallen replaced after a while, quivers topped up.</summary>
        private static long m_BeatTick;
        private const int BeatMs = 250;

        public static void Tick(long now)
        {
            if (!m_Deployed)
            {
                return;
            }

            // The walk for a pack nobody is near: a creature's AI timer stops
            // when its sector has no player (BaseCreature.OnSectorDeactivate,
            // PlayerRangeSensitive), and the beat -- the pack's eyes and legs
            // between fights, which the AI's think asks -- stopped with it,
            // so a pack walked only while somebody watched, and the tour's
            // moving eye was what walked them. Asked from here for every
            // member whose sector sleeps, at the think's cadence.
            if (now - m_BeatTick >= BeatMs)
            {
                m_BeatTick = now;
                BeatSleepers();
            }

            if (now - m_LastTick < 10000)
            {
                return;
            }

            m_LastTick = now;

            foreach (var spec in m_Specs)
            {
                var list = MembersOf(spec);

                foreach (var m in list.OfType<Adventurer>())
                {
                    Unbless(m);
                    Rearm(m);

                    var pack = m.Backpack;

                    if (pack != null && m.FindItemOnLayer(Layer.TwoHanded) is BaseRanged && pack.GetAmount(typeof(Arrow)) < 40)
                    {
                        pack.DropItem(new Arrow(120));
                    }
                }

                long last;

                if (list.Count < spec.Count && (!m_LastLoss.TryGetValue(spec.Name, out last) || now - last > (spec.Respawn > 0 ? spec.Respawn : RespawnSeconds) * 1000.0))
                {
                    Muster(spec);
                }
            }
        }

        private static void BeatSleepers()
        {
            foreach (var spec in m_Specs)
            {
                foreach (var bc in MembersOf(spec).ToList())
                {
                    if (bc == null || bc.Deleted || !bc.Alive || bc.Map == null || bc.Map == Map.Internal)
                    {
                        continue;
                    }

                    var ai = bc.AIObject;

                    if (ai == null || bc.Map.GetSector(bc.Location).Active)
                    {
                        continue;
                    }

                    // In a fight the policy has the body; the beat is for between.
                    var rl = ai as RlCreatureAI;

                    if (rl != null ? rl.Agent != null : RlWorld.FightOf(bc) != null)
                    {
                        continue;
                    }

                    var adv = bc as Adventurer;

                    if (adv != null && adv.Driven)
                    {
                        continue;
                    }

                    try
                    {
                        Beat(bc, ai);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("RlPacks: the beat for {0} failed: {1}", bc.Name, ex.Message);
                    }
                }
            }
        }

        /// <summary>
        /// A human with empty hands and a weapon in its pack takes it up
        /// again: a potion needs a free hand, the body disarms for it and
        /// re-arms after, and a re-arm that failed once (a paralysis, a
        /// cursor) used to leave an archer wrestling. The bow first, then
        /// anything that is not the dagger.
        /// </summary>
        /// <summary>
        /// Ordinary loot on a body that was kitted before the loot fix: the
        /// lab's gear is blessed, a blessed item stays on the dead and goes
        /// with it, and a party member raised the evening before died naked
        /// with a corpse that had nothing in it. Every sweep, every worn and
        /// carried item.
        /// </summary>
        public static int Unbless(Mobile m)
        {
            if (m == null || m.Deleted)
            {
                return 0;
            }

            int n = 0;

            foreach (var item in m.Items.ToList())
            {
                if (item.LootType == LootType.Blessed && !(item is Container))
                {
                    item.LootType = LootType.Regular;
                    ++n;
                }
            }

            var pack = m.Backpack;

            if (pack != null)
            {
                foreach (var item in pack.Items.ToList())
                {
                    if (item.LootType == LootType.Blessed)
                    {
                        item.LootType = LootType.Regular;
                        ++n;
                    }
                }
            }

            return n;
        }

        public static bool Rearm(BaseCreature m)
        {
            if (m == null || m.Deleted || !m.Alive || !m.Body.IsHuman || m.Backpack == null)
            {
                return false;
            }

            if (m.FindItemOnLayer(Layer.OneHanded) is BaseWeapon || m.FindItemOnLayer(Layer.TwoHanded) is BaseWeapon)
            {
                return false;
            }

            if (Core.TickCount - m.NextActionTime < 0)
            {
                return false;
            }

            var weapon = m.Backpack.FindItemsByType<BaseWeapon>()
                          .OrderByDescending(w => w is BaseRanged ? 2 : w is Dagger ? 0 : 1)
                          .FirstOrDefault();

            if (weapon == null)
            {
                return false;
            }

            m.NextActionTime = Core.TickCount + global::Server.Mobile.ActionDelay;
            return m.EquipItem(weapon);
        }

        private static Point3D Spot(Map map, Point3D home, int range)
        {
            for (int i = 0; i < 30; ++i)
            {
                int x = home.X + Utility.RandomMinMax(-range, range);
                int y = home.Y + Utility.RandomMinMax(-range, range);
                int z = map.GetAverageZ(x, y);

                if (map.CanSpawnMobile(x, y, z) && !Indoors(map, x, y, z))
                {
                    return new Point3D(x, y, z);
                }
            }

            return new Point3D(home.X, home.Y, map.GetAverageZ(home.X, home.Y));
        }

        /// <summary>Under a roof: a static tile flagged Roof stands over the spot.</summary>
        public static bool Indoors(Map map, int x, int y, int z)
        {
            if (map == null || map == Map.Internal)
            {
                return false;
            }

            var tiles = map.Tiles.GetStaticTiles(x, y, true);

            for (int i = 0; i < tiles.Length; ++i)
            {
                var data = TileData.ItemTable[tiles[i].ID & TileData.MaxItemValue];

                if ((data.Flags & TileFlag.Roof) != 0 && tiles[i].Z > z)
                {
                    return true;
                }
            }

            return false;
        }

        public static bool Indoors(Mobile m)
        {
            return m != null && Indoors(m.Map, m.X, m.Y, m.Z);
        }

        /// <summary>The nearest tile a mobile could be spawned on with no roof over it, rings outward; the point itself when none.</summary>
        public static Point3D OpenGround(Map map, Point3D at, int range)
        {
            if (map == null || map == Map.Internal)
            {
                return at;
            }

            for (int r = 1; r <= range; ++r)
            {
                for (int dx = -r; dx <= r; ++dx)
                {
                    for (int dy = -r; dy <= r; ++dy)
                    {
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r)
                        {
                            continue;
                        }

                        int x = at.X + dx, y = at.Y + dy;
                        int z = map.GetAverageZ(x, y);

                        if (map.CanSpawnMobile(x, y, z) && !Indoors(map, x, y, z))
                        {
                            return new Point3D(x, y, z);
                        }
                    }
                }
            }

            return at;
        }

        /// <summary>
        /// A body on nothing it can stand on -- mustered into the moat when
        /// a station lay in it, eight on one tile -- cannot step off, so it
        /// is put on the nearest open ground. Asked when a walk stalls.
        /// </summary>
        public static bool Unstrand(BaseCreature m)
        {
            if (m == null || m.Deleted || m.Map == null || m.Map == Map.Internal)
            {
                return false;
            }

            if (m.Map.CanFit(m.X, m.Y, m.Z, 16, false, false))
            {
                return false;
            }

            var ground = OpenGround(m.Map, m.Location, 12);

            if (ground == m.Location)
            {
                return false;
            }

            Console.WriteLine("RlPacks: {0} stranded at {1},{2},{3}; put on open ground at {4},{5}.", m.Name, m.X, m.Y, m.Z, ground.X, ground.Y);
            m.MoveToWorld(ground, m.Map);
            return true;
        }

        /// <summary>Whether a pack body is on its charge: the pace runs for it (RlPace).</summary>
        public static bool Charging(BaseCreature bc)
        {
            PackWalker w;
            return bc != null && m_Walkers.TryGetValue(bc, out w) && w.Charging;
        }

        /// <summary>Moving at the run: a charge, or a follower closing on its leader. The stride reads it (RlPace).</summary>
        public static bool Hurrying(BaseCreature bc)
        {
            PackWalker w;
            return bc != null && m_Walkers.TryGetValue(bc, out w) && (w.Charging || w.CatchingUp);
        }

        public static string Describe()
        {
            Adopt();
            return String.Format("packs {0}: {1} pack(s), {2} walking; {3} raised, {4} fallen; respawn {5:0}s",
                                 m_Deployed ? "deployed" : "not deployed", m_Specs.Count, m_Specs.Sum(s => MembersOf(s).Count), Raised, Fallen, RespawnSeconds);
        }

        public static IEnumerable<string> Status()
        {
            yield return Describe();

            foreach (var spec in m_Specs)
            {
                var list = MembersOf(spec);
                yield return "  " + spec + (spec.Transient ? " [demo]" : "");

                foreach (var m in list)
                {
                    var w = WalkerOf(m);
                    var adv = m as Adventurer;
                    var fight = RlWorld.FightOf(m);

                    yield return String.Format("    {0,-22} at {1},{2},{3} station {4} {5}{6}; missed {7}, recovered {8}, rounds {9}; {10}",
                                               (m.Name ?? m.GetType().Name) + (adv != null ? " (" + adv.Role + ")" : ""), m.X, m.Y, m.Z, w.Station, w.Leg(m),
                                               ReferenceEquals(list[0], m) ? " (leader)" : "", w.Missed, w.Recovered, w.Rounds,
                                               fight != null ? "in fight #" + fight.Id + (m.Combatant != null ? " on " + m.Combatant.Name : "")
                                                             : m.Combatant != null ? "charging " + m.Combatant.Name : "walking");
                }
            }
        }
    }
}
