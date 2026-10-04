using System;
using System.Collections.Generic;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// Picks a planner for the trip and returns one flat waypoint list.
    ///
    /// Three tiers, cheapest first:
    ///
    ///   under ~30 tiles   the stock tile pathfinder alone; nothing here is involved
    ///   under CoarseMax   CoarsePath, which discovers a lattice by walking real steps
    ///   beyond that       RoadGraph for the spine, CoarsePath for the two short ends
    ///
    /// The tier boundary is about cost, not quality. CoarsePath is area-bound: its work
    /// goes as the bounding box, so 300 tiles is 22ms and 2500 tiles is minutes. The
    /// road graph is length-bound and reads tiles the client already ships.
    /// </summary>
    public static class RoutePlan
    {
        /// <summary>Longest trip still planned entirely by CoarsePath.</summary>
        public static int CoarseMax = 400;

        /// <summary>
        /// How far either end of the road spine may be from start or goal before we
        /// spend a CoarsePath plan getting there. Inside this, hand the leg straight to
        /// the tile pathfinder.
        /// </summary>
        public static int LegDirect = 30;

        /// <summary>
        /// Waypoint spacing along the road spine, in tiles. At CellSize it means every
        /// road cell becomes a waypoint.
        ///
        /// That is the point. The road graph has already walked every one of those
        /// four-tile steps with the engine's own movement rule, so a waypoint per cell
        /// is a chain of hops each individually known to be walkable. Thinning to 8 or
        /// 16 throws that away and asks the tile pathfinder to re-derive the connection
        /// -- which it often cannot, because the real way between two points twelve
        /// tiles apart on a waterfront can be a sixty-tile detour that falls outside its
        /// search box. A thousand waypoints for a cross-continent trip costs nothing;
        /// one unreachable waypoint costs the journey.
        /// </summary>
        public static int RoadSpacing = 4;

        /// <summary>Slack added to the trip's bounding box before scanning for road.</summary>
        public static int ScanMargin = 256;

        public class Plan
        {
            public bool Success;
            public string Failure;

            /// <summary>"coarse" or "road".</summary>
            public string Mode = "none";

            public List<Point3D> Waypoints = new List<Point3D>();

            public double PlanMs;
            public int RoadCells;
            public int RoadJumps;
            public int CoarseNodes;
            public int CoarseExpansions;
            public int BlocksScanned;
            public int GapsBridged;

            /// <summary>Gap hops in the road spine, for diagnosis.</summary>
            public List<string> Jumps = new List<string>();

            /// <summary>Why each candidate way on or off the road was taken or refused.</summary>
            public List<string> Tried = new List<string>();
        }

        public static Plan Build(Mobile m, Point3D start, Point3D goal)
        {
            return Build(m, start, goal, null);
        }

        public static Plan Build(Mobile m, Point3D start, Point3D goal, HashSet<int> banned)
        {
            var plan = new Plan();
            var began = DateTime.UtcNow;

            if (m == null || m.Map == null || m.Map == Map.Internal)
            {
                plan.Failure = "no map";
                return plan;
            }

            var span = (int)Utility.GetDistanceToSqrt(start, goal);

            if (span <= CoarseMax)
            {
                Coarse(m, start, goal, plan);
            }
            else
            {
                Road(m, start, goal, plan, banned);

                // A road plan can fail for reasons that are about the network rather
                // than the terrain -- an island with no road on it, a goal deep in a
                // dungeon. Falling back keeps those cases no worse than they were.
                if (!plan.Success)
                {
                    var why = plan.Failure;

                    Coarse(m, start, goal, plan);

                    if (!plan.Success)
                    {
                        plan.Failure = why + "; coarse fallback: " + plan.Failure;
                    }
                }
            }

            plan.PlanMs = (DateTime.UtcNow - began).TotalMilliseconds;

            return plan;
        }

        private static void Coarse(Mobile m, Point3D start, Point3D goal, Plan plan)
        {
            var result = CoarsePath.Route(m, start, goal);

            plan.CoarseNodes += result.NodesBuilt;
            plan.CoarseExpansions += result.Expansions;

            if (!result.Success)
            {
                plan.Success = false;
                plan.Failure = result.Failure;
                return;
            }

            plan.Mode = "coarse";
            plan.Waypoints = result.Waypoints;
            plan.Success = true;
            plan.Failure = null;
        }

        /// <summary>
        /// How many times to re-search after learning something. Each pass either widens
        /// the scan, because the road left the box, or bans a crossing that turned out
        /// not to exist. Both are things only the attempt can tell you.
        /// </summary>
        public static int RoadAttempts = 8;

        private static void Road(Mobile m, Point3D start, Point3D goal, Plan plan, HashSet<int> banned)
        {
            var map = m.Map;
            var before = RoadGraph.GetNet(map).BlocksScanned;

            // A working copy: what the caller already knows is impassable, plus whatever
            // this planner learns while trying.
            var ban = banned == null ? new HashSet<int>() : new HashSet<int>(banned);

            var margin = ScanMargin;
            var widenings = 0;

            for (var attempt = 0; attempt < RoadAttempts; attempt++)
            {
                // Widen the scan until the route connects, rather than picking one
                // margin and hoping. Roads detour, and the detour can leave the trip's
                // bounding box entirely: Trinsic to Minoc is a straight line up the east
                // of the map, but the road goes by way of Britain at x=1350, well west
                // of Trinsic's own x=1828. At a fixed 256 the search never saw that road
                // and stopped 1510 tiles short, which reads exactly like a broken
                // network and is not one.
                var net = RoadGraph.Scan(
                    map,
                    Math.Min(start.X, goal.X) - margin, Math.Min(start.Y, goal.Y) - margin,
                    Math.Max(start.X, goal.X) + margin, Math.Max(start.Y, goal.Y) + margin);

                // Choose where to join and leave the road by whether we can get there,
                // not by which cell is closest. Nearest-wins put the walker at the foot
                // of Trinsic's wall being told to climb onto the paving along its top.
                var entries = RoadGraph.NearestCells(net, start, RoadGraph.EntryRadius, ban, EntryTries);
                var exits = RoadGraph.NearestCells(net, goal, RoadGraph.EntryRadius, ban, EntryTries);

                var head = new List<Point3D>();
                var tail = new List<Point3D>();

                var entryKey = Pick(m, map, start, entries, net, true, head, plan);
                var exitKey = Pick(m, map, goal, exits, net, false, tail, plan);

                if (entryKey < 0 || exitKey < 0)
                {
                    plan.Failure = "no reachable road within " + RoadGraph.EntryRadius +
                                   " of the " + (entryKey < 0 ? "start" : "goal");

                    if (!Widen(ref margin, ref widenings))
                    {
                        break;
                    }

                    continue;
                }

                var road = RoadGraph.Route(m, entryKey, exitKey, ban);

                if (!road.Success)
                {
                    plan.Failure = road.Failure;

                    if (!Widen(ref margin, ref widenings))
                    {
                        break;
                    }

                    continue;
                }

                plan.RoadCells = road.Cells.Count;
                plan.RoadJumps = road.Jumps;
                plan.Jumps = road.JumpList;

                var spine = RoadGraph.Thin(road.Cells, RoadSpacing);
                var points = new List<Point3D>(head);
                var blocked = -1;

                // Splice a CoarsePath leg across every gap in the spine.
                //
                // The road graph is allowed to hop up to 192 tiles to get past a bridge
                // or a mountain pass, which is far more than the tile pathfinder can work
                // out for itself -- hand it a goal 90 tiles away and it returns nothing
                // and the creature walks into the river. Each layer covers the range the
                // one below it cannot: roads for the continent, CoarsePath for the
                // crossing, tiles for the steps.
                for (var i = 0; i < spine.Count; i++)
                {
                    if (i > 0 && Utility.GetDistanceToSqrt(spine[i - 1], spine[i]) > LegDirect)
                    {
                        plan.GapsBridged++;

                        if (!Leg(m, spine[i - 1], spine[i], points, plan))
                        {
                            blocked = i;
                            break;
                        }
                    }

                    points.Add(spine[i]);
                }

                if (blocked >= 0)
                {
                    // A hop the graph was willing to make and the ground will not allow.
                    // Ban the far side and search again: abandoning the whole road plan
                    // here is what dropped a 2800-tile journey back onto a CoarsePath
                    // fallback that cannot possibly succeed at that range. Do not widen
                    // the scan -- the network is fine, this one crossing is not.
                    plan.Failure = String.Format("cannot cross the gap at {0}->{1}: {2}",
                        spine[blocked - 1], spine[blocked], plan.Failure);

                    RoadGraph.CellsAround(net, spine[blocked], 1, ban);

                    continue;
                }

                points.AddRange(tail);
                points.Add(goal);

                plan.BlocksScanned = RoadGraph.GetNet(map).BlocksScanned - before;
                plan.Mode = "road";
                plan.Waypoints = points;
                plan.Success = true;
                plan.Failure = null;

                return;
            }

            plan.BlocksScanned = RoadGraph.GetNet(map).BlocksScanned - before;
        }

        /// <summary>256, 1024, 4096 and then no further.</summary>
        private static bool Widen(ref int margin, ref int widenings)
        {
            if (widenings >= 2)
            {
                return false;
            }

            widenings++;
            margin *= 4;

            return true;
        }

        /// <summary>How many candidate road cells to try before giving up on an end.</summary>
        public static int EntryTries = 24;

        /// <summary>
        /// First candidate cell with a verified path to or from <paramref name="anchor"/>,
        /// filling <paramref name="into"/> with the waypoints of that connecting leg.
        /// </summary>
        private static int Pick(
            Mobile m, Map map, Point3D anchor, List<int> candidates, RoadGraph.Net net,
            bool onto, List<Point3D> into, Plan plan)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var point = RoadGraph.PointOf(net, candidates[i]);

                into.Clear();

                var from = onto ? anchor : point;
                var to = onto ? point : anchor;

                string why;

                var ok = Approach(m, map, from, to, into, plan, out why);

                if (plan.Tried.Count < 40)
                {
                    plan.Tried.Add(String.Format("{0}{1} {2:F0}t dz{3} {4}",
                        onto ? "in" : "out", i, Utility.GetDistanceToSqrt(anchor, point),
                        point.Z - anchor.Z, ok ? "OK" : why));
                }

                if (ok)
                {
                    return candidates[i];
                }
            }

            into.Clear();

            // Nothing verified. Take the nearest anyway rather than refusing the whole
            // journey: an unverified entry is what this planner used to do for every
            // trip, and LongWalk can retreat and ban ground that turns out not to work.
            // Refusing outright would make a start deep in the woods -- where the only
            // honest answer is "walk that way and find out" -- strictly worse than it
            // was before any of this verification existed.
            if (candidates.Count > 0)
            {
                if (plan.Tried.Count < 40)
                {
                    plan.Tried.Add(onto ? "in: none verified, taking nearest"
                                        : "out: none verified, taking nearest");
                }

                return candidates[0];
            }

            if (plan.Tried.Count < 40)
            {
                plan.Tried.Add(onto ? "in: no candidates at all" : "out: no candidates at all");
            }

            return -1;
        }

        /// <summary>
        /// Is this short leg actually walkable, and by what route?
        ///
        /// Inside the tile pathfinder's horizon the honest test is the tile pathfinder
        /// itself, because that is what will be asked to walk it. CoarsePath cannot
        /// answer here: it stops as soon as it is within thirty tiles of its goal, so on
        /// an eighteen-tile leg it succeeds immediately without testing anything.
        /// </summary>
        private static bool Approach(
            Mobile m, Map map, Point3D from, Point3D to, List<Point3D> into, Plan plan, out string why)
        {
            why = "no";

            if (Utility.InRange(from, to, 1))
            {
                return true;
            }

            if (Utility.InRange(from, to, 38))
            {
                if (new MovementPath(from, to, map).Success)
                {
                    return true;
                }

                why = "notile";
                return false;
            }

            var result = CoarsePath.Route(m, from, to);

            plan.CoarseNodes += result.NodesBuilt;
            plan.CoarseExpansions += result.Expansions;

            if (!result.Success || result.Waypoints.Count < 2)
            {
                why = "nocoarse";
                return false;
            }

            // CoarsePath declares victory once it is within thirty tiles of its goal and
            // leaves the rest to the tile pathfinder, so on its own it has not checked
            // the part that actually matters here -- whether you can get onto the road
            // from the lattice point nearest it. Ask the tile pathfinder now, while
            // there is still time to choose a different entry.
            var last = result.Waypoints[result.Waypoints.Count - 2];

            if (!Utility.InRange(last, to, 1) && !new MovementPath(last, to, map).Success)
            {
                why = "notail";
                return false;
            }

            for (var i = 0; i < result.Waypoints.Count - 1; i++)
            {
                into.Add(result.Waypoints[i]);
            }

            return true;
        }

        /// <summary>
        /// The short hop on or off the road. Short legs are left to the tile pathfinder;
        /// only a genuinely long one buys a CoarsePath plan, and since both ends are
        /// within EntryRadius of a road that box stays small.
        /// </summary>
        private static bool Leg(Mobile m, Point3D from, Point3D to, List<Point3D> into, Plan plan)
        {
            if (Utility.GetDistanceToSqrt(from, to) <= LegDirect)
            {
                return true;
            }

            var result = CoarsePath.Route(m, from, to);

            plan.CoarseNodes += result.NodesBuilt;
            plan.CoarseExpansions += result.Expansions;

            if (!result.Success)
            {
                plan.Failure = result.Failure;
                return false;
            }

            // CoarsePath ends its list with the goal it was given. Here that is the road
            // entry, which the spine repeats as its own first point, so drop it.
            for (var i = 0; i < result.Waypoints.Count - 1; i++)
            {
                into.Add(result.Waypoints[i]);
            }

            return true;
        }
    }
}
