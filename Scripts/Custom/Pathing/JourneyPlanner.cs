using System;
using System.Collections.Generic;
using System.Diagnostics;

using Server.PathAlgorithms.FastAStar;

using CalcMoves = Server.Movement.Movement;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// Something the walker found it could not use, handed back to the planner so the
    /// next plan avoids it. Opaque to the walker: a planner encodes its own kind of
    /// thing -- a road, a walk-grid cell, an HPA* portal -- in the high word, and only
    /// that planner reads the low word.
    /// </summary>
    public static class Closure
    {
        public const int RoadKind = 1;
        public const int CellKind = 2;
        public const int NodeKind = 3;
        public const int TileKind = 4;

        public static long Make(int kind, int value)
        {
            return ((long)kind << 32) | (uint)value;
        }

        public static int Kind(long key)
        {
            return (int)(key >> 32);
        }

        public static int Value(long key)
        {
            return (int)(key & 0xFFFFFFFF);
        }

        public static long Road(int edge)
        {
            return Make(RoadKind, edge);
        }

        public static long Cell(int cell)
        {
            return Make(CellKind, cell);
        }

        public static long Node(int node)
        {
            return Make(NodeKind, node);
        }

        public static long Tile(int tile)
        {
            return Make(TileKind, tile);
        }
    }

    /// <summary>
    /// A planner the walker can be handed. Plans arrive on the main thread as a
    /// <see cref="Journey"/>; how they are computed, and on what data, is the planner's
    /// business. RoadWalker follows any of them the same way.
    /// </summary>
    public interface IJourneyPlanner
    {
        /// <summary>"road" or "hpa"; the name used in config and on the control channel.</summary>
        string Name { get; }

        /// <summary>Has this planner got the data it needs for that map?</summary>
        bool Available(Map map);

        /// <summary>
        /// Plan off the game loop and call <paramref name="done"/> on it. The closures
        /// are things earlier plans routed through and the walker could not use.
        /// </summary>
        void PlanAsync(Map map, Point3D start, Point3D goal, HashSet<long> closures, Action<Journey> done);

        /// <summary>
        /// What to close after the walker gave up at track index <paramref name="index"/>
        /// of <paramref name="journey"/>; 0 for nothing.
        /// </summary>
        long ClosureFor(Journey journey, int index, Map map);

        string DescribeClosure(long key);
    }

    /// <summary>
    /// The planners there are, and which one the routine NPCs get.
    ///
    /// Two live side by side on purpose. The road planner is the walk grid plus the
    /// road network, measured over several continental treks; the HPA* planner is the
    /// newer design with portals and cached intra-cluster costs. Pathing.Planner in
    /// Config/Pathing.cfg picks the default, `walk planner <name>` switches it live,
    /// and either can be asked for by name in the lab.
    /// </summary>
    public static class JourneyPlanners
    {
        public static readonly IJourneyPlanner Road = new RoadPlanner();
        public static readonly IJourneyPlanner Hpa = new HpaPlanner();

        /// <summary>The tile pathfinder as a journey; the road walker's fallback, never the default.</summary>
        public static readonly IJourneyPlanner Local = new LocalPlanner();

        private static IJourneyPlanner m_Default = Road;

        public static IJourneyPlanner Default { get { return m_Default; } }

        public static IJourneyPlanner Named(string name)
        {
            switch ((name ?? "").Trim().ToLowerInvariant())
            {
                case "road":
                case "grid":
                    return Road;

                case "hpa":
                case "hpa*":
                    return Hpa;

                case "local":
                case "tile":
                    return Local;
            }

            return null;
        }

        /// <summary>Make a planner the default; returns what happened.</summary>
        public static string Select(string name)
        {
            var p = Named(name);

            if (p == null)
            {
                return String.Format("no planner called '{0}'; road or hpa. Default stays {1}", name, m_Default.Name);
            }

            m_Default = p;

            return String.Format("default planner is now {0}{1}", p.Name,
                p.Available(Map.Felucca) ? "" : " (no data built for Felucca yet -- it will refuse every plan)");
        }
    }

    /// <summary>
    /// The stock tile pathfinder as a journey: FastAStar inside its 38-tile box, run on
    /// the game loop (well under a millisecond for a leg), with every level of the map
    /// known to it. The road walker falls back to this when the long planner refuses a
    /// goal that is near -- a rampart over the gatehouse, an upper floor, a start the
    /// grid holds at another height -- so a castle guard's leg or a shopkeeper's last
    /// stretch is still walked on the gait, one exact tile at a time, and never by
    /// BaseAI.MoveTo with its greedy first step. Asked without a mobile, so it plans
    /// through shut doors (the gait opens them) and past whoever is standing about (the
    /// gait detours).
    /// </summary>
    public sealed class LocalPlanner : IJourneyPlanner
    {
        /// <summary>Furthest goal, in tiles, the walker will hand to this. FastAStar's box is 38.</summary>
        public static int Reach = 30;

        public string Name { get { return "local"; } }

        public bool Available(Map map)
        {
            return map != null && map != Map.Internal;
        }

        public static bool Within(Point3D a, Point3D b)
        {
            return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)) <= Reach;
        }

        public void PlanAsync(Map map, Point3D start, Point3D goal, HashSet<long> closures, Action<Journey> done)
        {
            var sw = Stopwatch.StartNew();
            var j = new Journey { Mode = "local" };
            var alg = FastAStarAlgorithm.Instance;

            if (!Within(start, goal) || !alg.CheckCondition(start, map, start, goal))
            {
                j.Failure = "beyond the tile pathfinder's box";
            }
            else
            {
                var dirs = alg.Find(start, map, start, goal);

                if (dirs == null)
                {
                    j.Failure = "the tile pathfinder found no path";
                }
                else
                {
                    var p = start;

                    j.Tiles.Add(p);
                    j.EdgeOf.Add(-1);

                    foreach (var dir in dirs)
                    {
                        var d = dir & Direction.Mask;
                        int x = p.X, y = p.Y, z;

                        CalcMoves.Offset(d, ref x, ref y);

                        if (!CalcMoves.CheckMovement(p, map, p, d, out z))
                        {
                            z = p.Z;
                        }

                        p = new Point3D(x, y, z);

                        j.Tiles.Add(p);
                        j.EdgeOf.Add(-1);
                    }

                    j.Success = true;
                }
            }

            j.PlanMs = sw.Elapsed.TotalMilliseconds;

            done(j);
        }

        /// <summary>Nothing to close: a fresh plan from where the walker stands is the re-route.</summary>
        public long ClosureFor(Journey j, int index, Map map)
        {
            return 0;
        }

        public string DescribeClosure(long key)
        {
            return "nothing";
        }
    }

    /// <summary>
    /// The walk grid and road network, behind the planner interface. Closures are road
    /// edges and walk-grid cells, which is what RoadWalker always closed.
    /// </summary>
    public sealed class RoadPlanner : IJourneyPlanner
    {
        public string Name { get { return "road"; } }

        public bool Available(Map map)
        {
            return WalkGrid.Get(map) != null;
        }

        public void PlanAsync(Map map, Point3D start, Point3D goal, HashSet<long> closures, Action<Journey> done)
        {
            HashSet<int> roads = null;
            HashSet<int> cells = null;

            if (closures != null)
            {
                foreach (var key in closures)
                {
                    switch (Closure.Kind(key))
                    {
                        case Closure.RoadKind:
                            (roads ?? (roads = new HashSet<int>())).Add(Closure.Value(key));
                            break;

                        case Closure.CellKind:
                            (cells ?? (cells = new HashSet<int>())).Add(Closure.Value(key));
                            break;
                    }
                }
            }

            RoadRouter.PlanAsync(map, start, goal, roads, cells, done);
        }

        public long ClosureFor(Journey j, int index, Map map)
        {
            if (j == null || j.Tiles.Count == 0)
            {
                return 0;
            }

            var next = Math.Min(index + 1, j.Tiles.Count - 1);

            // Close the road we could not get along -- the "road closed" a navigation app
            // re-routes around. Re-planning without it hands back the same road, and the
            // walker spends its budget being sent into the same obstacle.
            var edge = next < j.EdgeOf.Count ? j.EdgeOf[next] : -1;

            if (edge >= 0)
            {
                return Closure.Road(edge);
            }

            // Off road the same logic applies to the walk grid: close the cell we could
            // not reach. Without it the grid planner, knowing nothing new, returns the
            // identical path -- which on the Britain graveyard wall sent the walker
            // between the same two tiles for thirteen re-routes.
            var grid = WalkGrid.Get(map);

            if (grid == null)
            {
                return 0;
            }

            var target = j.Tiles[next];
            var cell = grid.CellAt(target.X, target.Y);

            return cell >= 0 ? Closure.Cell(cell) : 0;
        }

        public string DescribeClosure(long key)
        {
            switch (Closure.Kind(key))
            {
                case Closure.RoadKind:
                    return "road " + Closure.Value(key);

                case Closure.CellKind:
                    return "grid cell " + Closure.Value(key);
            }

            return "closure " + key;
        }
    }
}
