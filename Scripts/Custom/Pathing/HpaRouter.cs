using System;
using System.Collections.Generic;
using System.Diagnostics;

using Server.Custom.Threading;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// Plans journeys over the HPA* grid: insert both ends, search the abstract graph,
    /// refine every edge into tiles. Pure -- it reads the grid and nothing else -- so it
    /// runs on a worker, and the track it returns is one tile per step from end to end,
    /// which RoadWalker follows exactly, as it follows a road.
    /// </summary>
    public static class HpaRouter
    {
        private static int m_Prewarmed, m_PrewarmFailed;
        private static double m_PrewarmMs;
        private static readonly Dictionary<string, int> m_PrewarmWhy = new Dictionary<string, int>();
        private static readonly Dictionary<string, Point3D> m_PrewarmWhere = new Dictionary<string, Point3D>();

        /// <summary>
        /// Plan a trip on a worker for the route memory's sake and keep nothing else.
        /// What the routine NPCs' commutes are made of, run at boot so the first day is
        /// as cheap as the second.
        /// </summary>
        public static void Prewarm(Map map, Point3D start, Point3D goal)
        {
            Offload.Run(() => Plan(map, start, goal, null), (j, error) =>
            {
                if (j != null && j.Success)
                {
                    m_Prewarmed++;
                    m_PrewarmMs += j.PlanMs;
                    return;
                }

                m_PrewarmFailed++;

                // Why, by kind, with one example each: a commute that cannot be planned
                // at boot cannot be walked later either, and that is worth a line.
                var why = j == null ? "planner threw" : j.Failure ?? "no reason";
                var head = why.Length > 60 ? why.Substring(0, 60) : why;

                m_PrewarmWhy[head] = m_PrewarmWhy.ContainsKey(head) ? m_PrewarmWhy[head] + 1 : 1;

                if (!m_PrewarmWhere.ContainsKey(head))
                {
                    m_PrewarmWhere[head] = why.Contains("start") ? start : goal;
                }
            });
        }

        public static string DescribePrewarm()
        {
            var text = String.Format("prewarmed {0} commute route(s) in {1:F0}ms of worker time, {2} could not be planned",
                m_Prewarmed, m_PrewarmMs, m_PrewarmFailed);

            foreach (var kv in m_PrewarmWhy)
            {
                text += String.Format("; {0}x {1} (e.g. {2})", kv.Value, kv.Key, m_PrewarmWhere[kv.Key]);
            }

            return text;
        }

        public static void PlanAsync(Map map, Point3D start, Point3D goal, HashSet<long> closures, Action<Journey> done)
        {
            var closed = closures == null ? null : new HashSet<long>(closures);
            var submitted = Stopwatch.GetTimestamp();

            Offload.Run(() => Plan(map, start, goal, closed), (j, error) =>
            {
                if (j == null)
                {
                    j = new Journey
                    {
                        Mode = "hpa",
                        Failure = "planner threw " + (error == null ? "nothing?" : error.GetType().Name + ": " + error.Message)
                    };
                }

                j.WaitMs = (Stopwatch.GetTimestamp() - submitted) * 1000.0 / Stopwatch.Frequency;

                done(j);
            });
        }

        /// <summary>Pure. Safe on any thread.</summary>
        public static Journey Plan(Map map, Point3D start, Point3D goal, HashSet<long> closures)
        {
            var sw = Stopwatch.StartNew();
            var j = new Journey { Mode = "hpa" };

            PlanInto(map, start, goal, closures, j);

            // A closed portal is a preference, not a wall: when the ones the walker shut
            // were the only way, plan with everything open rather than abandon the trip.
            if (!j.Success && closures != null && closures.Count > 0)
            {
                var why = j.Failure;

                j = new Journey { Mode = "hpa", ReopenedClosures = true };
                j.Tried.Add("closed portals left no way (" + why + "); reopened them");

                PlanInto(map, start, goal, null, j);
            }

            j.PlanMs = sw.Elapsed.TotalMilliseconds;

            for (var i = 1; i < j.Tiles.Count; i++)
            {
                if (Math.Max(Math.Abs(j.Tiles[i - 1].X - j.Tiles[i].X), Math.Abs(j.Tiles[i - 1].Y - j.Tiles[i].Y)) > 1)
                {
                    j.Hops++;
                }
            }

            // The ground under the track, so a route can be read for how much of it is
            // road and how much forest floor: the measure the road policy is tuned by.
            var grid = HpaGrid.Get(map);

            if (grid != null)
            {
                foreach (var p in j.Tiles)
                {
                    if (!grid.InArea(p.X, p.Y))
                    {
                        continue;
                    }

                    var t = grid.TileIndex(p.X, p.Y);

                    if (grid.IsRoad(t))
                    {
                        j.RoadTiles++;
                    }
                    else if (grid.IsRough(t))
                    {
                        j.RoughTiles++;
                    }
                    else if (BesideRoad(grid, p.X, p.Y))
                    {
                        // The verge: a step beside the road, on a transition tile or round
                        // a cart in the way, is still a step along the road.
                        j.VergeTiles++;
                    }
                    else
                    {
                        j.OpenTiles++;
                    }
                }
            }

            return j;
        }

        private static bool BesideRoad(HpaGrid grid, int x, int y)
        {
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    if ((dx != 0 || dy != 0) && grid.InArea(x + dx, y + dy) && grid.IsRoad(grid.TileIndex(x + dx, y + dy)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void PlanInto(Map map, Point3D start, Point3D goal, HashSet<long> closures, Journey j)
        {
            var grid = HpaGrid.Get(map);

            if (grid == null)
            {
                j.Failure = "no HPA* grid built for " + map + " (walk hpa build)";
                return;
            }

            var s = grid.TileAt(start);
            var t = grid.TileAt(goal);

            if (s < 0 || t < 0)
            {
                j.Failure = "no walkable ground at the " + (s < 0 ? "start" : "goal");
                return;
            }

            // One height per tile: an NPC on an upper floor stands over a tile the grid
            // knows at ground level, and a plan from there cannot take its first step.
            // Evelyn the mage, twelve tiles from her post on the floor above it, made nine
            // plans and a hundred and sixty-two detours without moving. Refuse at once, so
            // the routine falls back to the tile pathfinder, which does know levels.
            var levelGap = Math.Abs(grid.TilePoint(s).Z - start.Z);

            if (levelGap > 10)
            {
                j.Failure = "the start is on a level the grid does not know (" + start.Z + " against " + grid.TilePoint(s).Z + ")";
                return;
            }

            if (Math.Abs(grid.TilePoint(t).Z - goal.Z) > 10)
            {
                j.Failure = "the goal is on a level the grid does not know (" + goal.Z + " against " + grid.TilePoint(t).Z + ")";
                return;
            }

            List<int> nodes = null;
            List<int> nodeOf = null;
            List<int> tiles = null;

            // The cached costs know nothing of closed tiles, so an abstract edge can be
            // chosen whose only walk crosses one. Refinement then fails at that node;
            // close the node too and search again, a few times, before giving up.
            for (var attempt = 0; attempt < 4 && tiles == null; attempt++)
            {
                int expansions, local, failedAt;
                bool remembered;
                string why;

                var found = grid.Route(s, t, closures, out nodes, out expansions, out local, out remembered, out why);

                j.Expansions += expansions;
                j.FromMemory = remembered;

                if (!found)
                {
                    j.GridExpansions += local;
                    j.Failure = why;
                    return;
                }

                tiles = grid.Refine(s, t, nodes, closures, out nodeOf, out failedAt, ref local);

                j.GridExpansions += local;

                if (tiles == null)
                {
                    var node = nodes[Math.Min(failedAt, nodes.Count - 1)];

                    j.Tried.Add(String.Format("no walk to portal node {0} round the closed tiles; closed it", node));

                    closures = closures == null ? new HashSet<long>() : new HashSet<long>(closures);
                    closures.Add(Closure.Node(node));
                }
            }

            if (tiles == null)
            {
                j.Failure = "closed tiles left no walk under the abstract route after four tries";
                return;
            }

            // The mobile may be standing a tile or two off the nearest owned tile; the
            // walker crosses that gap as it would any short hop.
            if (start.X != grid.TileX(s) || start.Y != grid.TileY(s))
            {
                Append(j, start, -1);
            }

            for (var k = 0; k < tiles.Count; k++)
            {
                Append(j, grid.TilePoint(tiles[k]), nodeOf[k]);
            }

            if (goal.X != grid.TileX(t) || goal.Y != grid.TileY(t))
            {
                Append(j, goal, -1);
            }

            j.Portals = nodes.Count;
            j.Success = true;
        }

        private static void Append(Journey j, Point3D p, int node)
        {
            var n = j.Tiles.Count;

            if (n > 0 && j.Tiles[n - 1].X == p.X && j.Tiles[n - 1].Y == p.Y)
            {
                if (node >= 0)
                {
                    j.EdgeOf[n - 1] = node;
                }

                return;
            }

            j.Tiles.Add(p);
            j.EdgeOf.Add(node);
        }
    }

    /// <summary>The HPA* grid behind the planner interface. Closures are portal nodes.</summary>
    public sealed class HpaPlanner : IJourneyPlanner
    {
        /// <summary>How far along the track to look for a portal to close.</summary>
        public const int CloseReach = 40;

        public string Name { get { return "hpa"; } }

        public bool Available(Map map)
        {
            return HpaGrid.Get(map) != null;
        }

        public void PlanAsync(Map map, Point3D start, Point3D goal, HashSet<long> closures, Action<Journey> done)
        {
            HpaRouter.PlanAsync(map, start, goal, closures, done);
        }

        /// <summary>
        /// Close the very tile the walker could not reach. Every search made at plan
        /// time -- getting to the first portal, refining each edge -- goes round a closed
        /// tile, and a portal standing on one is closed with it. The first cut closed the
        /// next portal along instead, which on a one-tile riverbank in Britain with an
        /// NPC planted in it changed nothing for seven re-routes: the portal was ten
        /// tiles on and every new plan began with the same blocked step.
        /// </summary>
        public long ClosureFor(Journey j, int index, Map map)
        {
            if (j == null || j.Tiles.Count == 0)
            {
                return 0;
            }

            var grid = HpaGrid.Get(map);
            var next = j.Tiles[Math.Min(index + 1, j.Tiles.Count - 1)];

            if (grid == null || !grid.InArea(next.X, next.Y))
            {
                return 0;
            }

            return Closure.Tile(grid.TileIndex(next.X, next.Y));
        }

        public string DescribeClosure(long key)
        {
            var grid = HpaGrid.Get(Map.Felucca);

            switch (Closure.Kind(key))
            {
                case Closure.NodeKind:
                    var node = Closure.Value(key);

                    return String.Format("portal {0}{1}{2}", node >> 1, (node & 1) == 0 ? "a" : "b",
                        grid == null || node >= grid.Nodes ? "" : " at " + grid.TilePoint(grid.NodeTile(node)));

                case Closure.TileKind:
                    var tile = Closure.Value(key);

                    return "tile " + (grid == null ? tile.ToString() : grid.TilePoint(tile).ToString());
            }

            return "closure " + key;
        }
    }
}
