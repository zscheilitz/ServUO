using System;
using System.Collections.Generic;
using Server.Mobiles;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// Drives a creature along a planned route, handing each short leg to ServUO's
    /// existing tile pathfinder via BaseAI.MoveTo. Nothing here duplicates the tile
    /// pathing; it only keeps the goal it is given inside the 38-tile horizon that
    /// pathfinder will actually accept.
    ///
    /// Where the waypoints come from is RoutePlan's problem -- CoarsePath across town,
    /// RoadGraph across the continent. This class is the same either way.
    /// </summary>
    public class LongWalk
    {
        /// <summary>How close counts as having reached an intermediate waypoint.</summary>
        private const int WaypointTolerance = 2;

        /// <summary>
        /// Virtual milliseconds without movement before a leg is treated as blocked.
        ///
        /// This must be a duration, not a tick count. Counting ticks conflated "cannot
        /// move" with "is not due to move yet": a creature steps roughly every 700ms,
        /// so at a 100ms drive rate six out of seven calls legitimately move nothing.
        /// A 12-tick threshold fired constantly during healthy walking and burned the
        /// reroute budget in seconds.
        ///
        /// It is measured on Core.TickCount, not the wall clock, so that it compresses
        /// along with everything else under FastClock. On DateTime.UtcNow a shard
        /// running at 40x would grant a stuck creature forty seconds of game time to
        /// stand still in, and a cross-continent test would never detect a stall.
        /// </summary>
        private const int StuckAfterMs = 4000;

        /// <summary>
        /// Virtual milliseconds of movement without getting closer to the current
        /// waypoint before the leg is treated as blocked.
        ///
        /// Separate from StuckAfterMs, and not redundant with it. That one asks "did we
        /// move"; this one asks "did moving help". A walker oscillating between three
        /// tiles answers yes to the first question forever -- one run logged 112,864
        /// steps inside a three-tile square without ever tripping a stall -- so the
        /// useful test is distance to the target, not displacement.
        /// </summary>
        private const int NoProgressMs = 12000;

        /// <summary>Waypoints skipped before falling back to a full re-route.</summary>
        private const int MaxSkips = 3;

        /// <summary>
        /// A skip may not push the target past this. The tile pathfinder refuses any
        /// goal further than 38 tiles -- it does not return a worse path, it returns
        /// none, and MoveTo then walks the straight line into whatever is in the way.
        /// Skipping blind turned one unreachable waypoint into four, each further off
        /// than the last, and the walker stood at (1888, 3011) being told to go to a
        /// point 46 tiles away on the other side of Trinsic's wall.
        /// </summary>
        private const int MaxSkipReach = 12;

        /// <summary>
        /// How far back down our own trail to retreat when wedged, and how many times.
        ///
        /// BaseAI.MoveTo tries one straight step toward the goal before it will pay for
        /// a path, so a creature following waypoints walks greedily into any pocket
        /// whose mouth points the right way -- and once inside, the tile pathfinder
        /// cannot get it out, because its 38-tile search box is centred between the
        /// creature and the goal and the way out leads away from both.
        ///
        /// Retreating solves it the way a person would: go back the way you came until
        /// you are somewhere with choices, then work out a different approach. The
        /// pocket is added to the plan's banned set at the same time, so "a different
        /// approach" is not the same one again.
        /// </summary>
        private const int RetreatTiles = 20;

        /// <summary>
        /// The trail to retreat down: the last TrailLength positions at least
        /// TrailSpacing tiles apart.
        ///
        /// Spacing is the point. Recording every distinct tile sounds thorough and is
        /// useless -- a walker that spends a minute shuffling in a dead end fills the
        /// whole trail with that dead end, and the retreat finds nowhere further than
        /// three tiles back to go. Sparse breadcrumbs cover four hundred tiles of road
        /// in the same memory.
        /// </summary>
        private const int TrailLength = 96;

        private const int TrailSpacing = 6;

        /// <summary>
        /// Consecutive re-routes that neither moved the mobile nor changed the plan
        /// before the leg is called off.
        ///
        /// Re-routing from a tile you are wedged on returns the route you are already
        /// failing at, so the budget drains at a fixed rate while nothing happens. The
        /// old run spent all 71 of its re-routes that way and reported "too many
        /// re-routes", which reads like a hard journey and was in fact one tile.
        /// </summary>
        private const int MaxFruitlessReroutes = 4;

        /// <summary>How close two successive re-routes have to be to count as the same.</summary>
        private const int FruitlessRadius = 6;

        /// <summary>
        /// Radius, in road cells, of the ground banned when we give up on a spot. Four
        /// cells is sixteen tiles: wide enough that the next plan has to find a
        /// genuinely different approach rather than the same one shifted by a tile.
        /// </summary>
        private const int BanRings = 4;

        /// <summary>
        /// Reroute budget. A fixed 12 was sized for a 300-tile trip across Britain; on
        /// a 2500-tile road journey that is one allowed obstruction per 200 tiles, and
        /// the walk dies somewhere in the swamp having done nothing wrong. Scale it.
        /// </summary>
        private static int RerouteBudget(int span)
        {
            return Math.Max(12, span / 40);
        }

        /// <summary>
        /// Retreat budget, scaled the same way and for the same reason. A flat ten was
        /// spent 1,100 tiles into a Britain-to-Minoc run with 848 still to go, which is
        /// not a walker that has run out of ideas -- it is a walker that used its whole
        /// allowance on the awkward parts of a journey long enough to have several.
        /// </summary>
        private static int RetreatBudget(int span)
        {
            return Math.Max(10, span / 120);
        }

        private readonly BaseCreature m_Mobile;
        private List<Point3D> m_Waypoints;
        private int m_Index;
        private int m_SkipsSinceRoute;
        private int m_Fruitless;
        private readonly List<Point3D> m_Trail = new List<Point3D>();
        private readonly HashSet<int> m_Banned = new HashSet<int>();
        private PathFollower m_Follower;
        private Point3D m_FollowerGoal;
        private Point3D m_Retreat;
        private bool m_Retreating;
        private long m_RetreatStarted;
        private Point3D m_LastRerouteLoc;
        private long m_LastMoved;
        private long m_LastProgress;
        private int m_Best = Int32.MaxValue;
        private Point3D m_LastLoc;
        private readonly int m_MaxReroutes;
        private readonly int m_MaxRetreats;

        public Point3D Goal { get; private set; }
        public bool Done { get; private set; }
        public bool Failed { get; private set; }
        public string Failure { get; private set; }
        public int Reroutes { get; private set; }
        public int Skips { get; private set; }
        public int Retreats { get; private set; }

        /// <summary>The last plan built, for logging. Replaced on every reroute.</summary>
        public RoutePlan.Plan LastPlan { get; private set; }

        /// <summary>
        /// Called when a leg gives up, before the skip or reroute. The harness uses it
        /// to record what the world looked like from the tile we could not leave --
        /// which is the only thing that distinguishes a bad route from a penned mobile,
        /// and guessing between those two cost a whole test run.
        /// </summary>
        public static Action<BaseCreature, LongWalk, string> OnStuck;

        public int WaypointCount { get { return m_Waypoints == null ? 0 : m_Waypoints.Count; } }
        public int WaypointIndex { get { return m_Index; } }

        public Point3D CurrentWaypoint
        {
            get
            {
                return m_Waypoints != null && m_Index < m_Waypoints.Count
                    ? m_Waypoints[m_Index]
                    : Goal;
            }
        }

        public LongWalk(BaseCreature mobile, Point3D goal)
        {
            m_Mobile = mobile;
            Goal = goal;
            m_LastLoc = mobile.Location;
            m_LastMoved = Core.TickCount;

            var span = (int)Utility.GetDistanceToSqrt(mobile.Location, goal);

            m_MaxReroutes = RerouteBudget(span);
            m_MaxRetreats = RetreatBudget(span);

            Route();
        }

        private void Route()
        {
            var plan = RoutePlan.Build(m_Mobile, m_Mobile.Location, Goal, m_Banned);

            LastPlan = plan;

            if (!plan.Success)
            {
                Failed = true;
                Failure = plan.Failure;
                return;
            }

            m_Waypoints = plan.Waypoints;
            m_Index = 0;
            m_SkipsSinceRoute = 0;
            m_LastMoved = Core.TickCount;

            ResetProgress();
        }

        /// <summary>One movement attempt. Returns false when finished or given up.</summary>
        public bool Step(bool run)
        {
            if (Done || Failed || m_Mobile == null || m_Mobile.Deleted)
            {
                return false;
            }

            // Reachedness is tested with Mobile.InRange throughout this class, because
            // that is the metric BaseAI.MoveTo uses to decide it has arrived, and it is
            // a SQUARE test. Mixing it with Euclidean distance deadlocks: MoveTo treats
            // a waypoint at diagonal offset (2,2) as reached and moves nothing, while a
            // Euclidean test sees 2.83 and never advances the index. The walker then
            // stands still forever on one waypoint while the reroute budget drains --
            // observed as a 300-tile trip dying at wp 1/47 with 7 reroutes.
            if (m_Mobile.InRange(Goal, WaypointTolerance))
            {
                Done = true;
                return false;
            }

            if (m_Retreating)
            {
                return Retreat(run);
            }

            AdvancePastReached();

            var before = m_Mobile.Location;

            Drive(CurrentWaypoint, run, WaypointTolerance);

            if (m_Mobile.Location != before)
            {
                m_LastMoved = Core.TickCount;
                m_LastLoc = m_Mobile.Location;
                Breadcrumb();

                var gap = (int)Utility.GetDistanceToSqrt(m_Mobile.Location, CurrentWaypoint);

                if (gap < m_Best)
                {
                    m_Best = gap;
                    m_LastProgress = Core.TickCount;
                    return true;
                }

                if (Core.TickCount - m_LastProgress < NoProgressMs)
                {
                    return true;
                }

                if (OnStuck != null)
                {
                    OnStuck(m_Mobile, this, "circling -- " + Probe(m_Mobile));
                }

                m_LastMoved = Core.TickCount;

                return Unstick();
            }

            // Deliberately NOT treating "MoveTo returned true but we did not move" as
            // having reached the waypoint. In UO the first step in a new direction only
            // turns the mobile to face it: DoMove succeeds and Location is unchanged.
            // Consuming a waypoint on that consumed one per tick while merely turning,
            // and the index raced to the end of the route within a dozen steps
            // (observed as wp 59/60 with 250 tiles still to walk). Genuine arrival is
            // picked up by AdvancePastReached on the next tick instead.
            if (Core.TickCount - m_LastMoved < StuckAfterMs)
            {
                return true;
            }

            m_LastMoved = Core.TickCount;

            if (OnStuck != null)
            {
                OnStuck(m_Mobile, this, Probe(m_Mobile));
            }

            return Unstick();
        }

        /// <summary>
        /// Which of the eight steps out of here the engine would actually allow, asked
        /// the same way the engine asks it. "None" means penned; "several" means the
        /// route is wrong rather than the tile.
        /// </summary>
        private static string Probe(BaseCreature m)
        {
            var open = "";

            for (var i = 0; i < 8; i++)
            {
                int z;

                if (Server.Movement.Movement.CheckMovement(m, m.Map, m.Location, (Direction)i, out z))
                {
                    open += ((Direction)i).ToString().Substring(0, 2) + " ";
                }
            }

            return open.Length == 0 ? "penned" : "open: " + open.Trim();
        }

        /// <summary>
        /// Take one step toward a target, along a real path.
        ///
        /// Deliberately not BaseAI.MoveTo. MoveTo tries a single straight step at the
        /// target before it will pay for a path, and only falls back to pathing once
        /// that step is blocked -- so a creature following waypoints walks greedily into
        /// the mouth of any pocket that happens to point the right way, and the tile
        /// pathfinder cannot then get it out, because its search box is centred between
        /// the creature and the goal and the way out leads away from both. That is
        /// exactly how the walker kept ending up at (1888, 3011) with only south and
        /// west open to it.
        ///
        /// PathFollower computes the path first and walks it. It still falls back to a
        /// straight step when no path exists at all, which is the right behaviour -- by
        /// then there is nothing better to try.
        /// </summary>
        private void Drive(Point3D target, bool run, int range)
        {
            if (m_Follower == null || m_FollowerGoal != target)
            {
                m_Follower = new PathFollower(m_Mobile, target)
                {
                    Mover = m_Mobile.AIObject.DoMoveImpl
                };

                m_FollowerGoal = target;
            }

            m_Follower.Follow(run, range);
        }

        private void Breadcrumb()
        {
            if (m_Trail.Count > 0 && m_Mobile.InRange(m_Trail[m_Trail.Count - 1], TrailSpacing))
            {
                return;
            }

            m_Trail.Add(m_Mobile.Location);

            if (m_Trail.Count > TrailLength)
            {
                m_Trail.RemoveAt(0);
            }
        }

        /// <summary>
        /// Drive back to the retreat point. Gives up on the retreat itself after the
        /// same stall timeout, because a retreat that is also blocked means the pocket
        /// closed behind us and there is nothing further this class can do.
        /// </summary>
        private bool Retreat(bool run)
        {
            if (m_Mobile.InRange(m_Retreat, 1) || Core.TickCount - m_RetreatStarted > StuckAfterMs * 4)
            {
                m_Retreating = false;
                m_LastMoved = Core.TickCount;

                Route();

                return !Failed;
            }

            var before = m_Mobile.Location;

            Drive(m_Retreat, run, 1);

            if (m_Mobile.Location != before)
            {
                m_LastMoved = Core.TickCount;
            }

            return true;
        }

        /// <summary>
        /// Ban the ground we are stuck on and pick somewhere behind us to go back to.
        /// Returns false if there is no trail left to retreat down.
        /// </summary>
        private bool BeginRetreat()
        {
            if (Retreats >= m_MaxRetreats)
            {
                return false;
            }

            var net = RoadGraph.GetNet(m_Mobile.Map);

            RoadGraph.CellsAround(net, m_Mobile.Location, BanRings, m_Banned);

            for (var i = m_Trail.Count - 1; i >= 0; i--)
            {
                if (!m_Mobile.InRange(m_Trail[i], RetreatTiles))
                {
                    m_Retreat = m_Trail[i];
                    m_Trail.RemoveRange(i, m_Trail.Count - i);

                    m_Retreating = true;
                    m_RetreatStarted = Core.TickCount;
                    Retreats++;

                    ResetProgress();

                    return true;
                }
            }

            return false;
        }

        private void ResetProgress()
        {
            m_Best = Int32.MaxValue;
            m_LastProgress = Core.TickCount;
        }

        private void AdvancePastReached()
        {
            while (m_Index < m_Waypoints.Count - 1 && m_Mobile.InRange(m_Waypoints[m_Index], WaypointTolerance))
            {
                m_Index++;
                m_LastMoved = Core.TickCount;

                ResetProgress();
            }
        }

        /// <summary>
        /// Skip the offending waypoint first, and only re-route once skipping keeps
        /// failing. A full re-route computed from a tile we are already wedged on tends
        /// to hand back the very same first edge, which is how the walker used to spend
        /// its whole reroute budget without moving.
        /// </summary>
        /// <summary>
        /// Snap the index back to whichever nearby waypoint we are actually closest to.
        ///
        /// The index drifts. Every skip advances it by one whether or not the creature
        /// went anywhere, and with waypoints four tiles apart a handful of skips leaves
        /// the walker being steered at a point twenty-five tiles away through a mountain
        /// -- which the tile pathfinder will not plan for, so it circles, which looks
        /// like difficult terrain and is really just bookkeeping. Re-anchoring is
        /// allowed to move the index backwards; the window is small so it cannot jump
        /// to a different part of a route that doubles back on itself.
        /// </summary>
        private void Reanchor()
        {
            var lo = Math.Max(0, m_Index - 8);
            var hi = Math.Min(m_Waypoints.Count - 1, m_Index + 16);

            var best = m_Index;
            var bestGap = Int32.MaxValue;

            for (var i = lo; i <= hi; i++)
            {
                var gap = (int)Utility.GetDistanceToSqrt(m_Mobile.Location, m_Waypoints[i]);

                if (gap < bestGap)
                {
                    bestGap = gap;
                    best = i;
                }
            }

            if (best != m_Index)
            {
                m_Index = best;
                ResetProgress();
            }
        }

        private bool Unstick()
        {
            Reanchor();

            if (m_SkipsSinceRoute < MaxSkips && m_Index < m_Waypoints.Count - 1 &&
                m_Mobile.InRange(m_Waypoints[m_Index + 1], MaxSkipReach))
            {
                m_SkipsSinceRoute++;
                Skips++;
                m_Index++;

                ResetProgress();

                return true;
            }

            Reroutes++;

            if (Reroutes > m_MaxReroutes)
            {
                Failed = true;
                Failure = "too many reroutes";
                return false;
            }

            // "Same place" has to mean a neighbourhood, not a tile. A wedged creature
            // does not stand perfectly still -- it shuffles over three or four squares
            // as successive plans point it in slightly different directions -- so an
            // equality test resets the counter every time and the retreat never fires.
            // One run spent all 71 of its re-routes inside a five-tile circle and took
            // exactly one retreat.
            m_Fruitless = m_Mobile.InRange(m_LastRerouteLoc, FruitlessRadius) ? m_Fruitless + 1 : 0;
            m_LastRerouteLoc = m_Mobile.Location;

            if (m_Fruitless >= MaxFruitlessReroutes)
            {
                m_Fruitless = 0;

                if (BeginRetreat())
                {
                    return true;
                }

                Failed = true;
                Failure = String.Format("wedged at {0} with no way back after {1} retreat(s)",
                    m_Mobile.Location, Retreats);
                return false;
            }

            Route();

            return !Failed;
        }
    }
}
