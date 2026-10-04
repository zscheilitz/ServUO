using System;
using System.Collections.Generic;
using System.Diagnostics;

using Server.Custom.Threading;
using Server.Mobiles;

using CalcMoves = Server.Movement.Movement;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// A planned journey: the points to walk through, in order. Points on a road are
    /// single steps apart; points off road are walk-grid nodes, a hop of a few tiles
    /// apart, which the walker crosses with the live movement rule.
    /// </summary>
    public sealed class Journey
    {
        public bool Success;
        public string Failure;

        /// <summary>"grid" or "road".</summary>
        public string Mode = "none";

        public readonly List<Point3D> Tiles = new List<Point3D>();

        /// <summary>Road edge each point belongs to, or -1 off the network.</summary>
        public readonly List<int> EdgeOf = new List<int>();

        /// <summary>Named places the route passes through, in order -- "Britain", "Cove", "Vesper".</summary>
        public readonly List<string> Via = new List<string>();

        public readonly List<string> Tried = new List<string>();

        /// <summary>Time spent computing, on whatever thread did it.</summary>
        public double PlanMs;

        /// <summary>Submit to result, as seen from the main thread. Filled in by PlanAsync.</summary>
        public double WaitMs;

        public int Expansions;
        public int GridExpansions;
        public int Roads;
        public int Hops;

        /// <summary>HPA* only: portal nodes on the abstract route.</summary>
        public int Portals;

        /// <summary>
        /// HPA* only: the ground under the track -- on road, on the verge (not road, but a
        /// road tile within one), open, or rough (forest floor, jungle, marsh).
        /// </summary>
        public int RoadTiles, VergeTiles, OpenTiles, RoughTiles;

        /// <summary>HPA* only: the abstract route came from the route memory, not a search.</summary>
        public bool FromMemory;

        /// <summary>The roads the walker had closed left no route, so the plan ignores them.</summary>
        public bool ReopenedClosures;

        public Point3D Entry, Exit;

        public string Summary()
        {
            if (Mode == "hpa")
            {
                return String.Format(
                    "{0} {1}{10}: {2} points ({3} hops; road {11}, verge {12}, open {13}, rough {14}), {4} portals, {5} abstract nodes + {6} tiles searched, {7:F1}ms computing{8}{9}",
                    Success ? "ok" : "FAILED", Mode, Tiles.Count, Hops, Portals, Expansions, GridExpansions, PlanMs,
                    WaitMs > 0 ? String.Format(", back on the game loop after {0:F1}ms", WaitMs) : "",
                    Success ? "" : " -- " + Failure, FromMemory ? " (remembered)" : "", RoadTiles, VergeTiles, OpenTiles, RoughTiles);
            }

            return String.Format(
                "{0} {1}: {2} points ({3} off-road hops), {4} roads, {5} junctions + {6} grid nodes searched, {7:F1}ms computing{8}{9}",
                Success ? "ok" : "FAILED", Mode, Tiles.Count, Hops, Roads, Expansions, GridExpansions, PlanMs,
                WaitMs > 0 ? String.Format(", back on the game loop after {0:F1}ms", WaitMs) : "",
                Success ? "" : " -- " + Failure);
        }
    }

    /// <summary>
    /// Plans journeys over the saved road network and walk grid.
    ///
    /// Planning is pure: it reads only those two structures, which are built once and
    /// never written again, and it never asks the movement rule anything. That is what
    /// lets it run on a worker thread. Everything that needs the live world -- whether
    /// this step is possible right now, for this mobile -- is RoadWalker's job, one step
    /// at a time, on the main thread.
    /// </summary>
    public static class RoadRouter
    {
        /// <summary>Shorter trips than this are planned over the walk grid alone, roads or not.</summary>
        public static int GridOnlyMax = 300;

        /// <summary>Most walk-grid nodes searched to get onto or off the road.</summary>
        public static int AccessMaxNodes = 60000;

        /// <summary>Most walk-grid nodes searched for a journey with no road.</summary>
        public static int GridMaxExpansions = 1500000;

        /// <summary>How near a grid node must be to the road to step onto it.</summary>
        public static int SnapRange = 2;

        /// <summary>
        /// Plan on a worker; <paramref name="done"/> runs on the main thread. The inputs
        /// are copied here, on the calling thread, so the worker sees nothing that can
        /// change under it.
        /// </summary>
        public static void PlanAsync(Map map, Point3D start, Point3D goal, HashSet<int> banned, Action<Journey> done)
        {
            PlanAsync(map, start, goal, banned, null, done);
        }

        /// <summary>As above, also avoiding walk-grid cells the walker has found it cannot cross.</summary>
        public static void PlanAsync(Map map, Point3D start, Point3D goal, HashSet<int> banned, HashSet<int> bannedCells,
            Action<Journey> done)
        {
            var closed = banned == null ? null : new HashSet<int>(banned);
            var cells = bannedCells == null ? null : new HashSet<int>(bannedCells);
            var submitted = Stopwatch.GetTimestamp();

            Offload.Run(() => Plan(map, start, goal, closed, cells), (j, error) =>
            {
                if (j == null)
                {
                    j = new Journey
                    {
                        Failure = "planner threw " + (error == null ? "nothing?" : error.GetType().Name + ": " + error.Message)
                    };
                }

                j.WaitMs = (Stopwatch.GetTimestamp() - submitted) * 1000.0 / Stopwatch.Frequency;

                done(j);
            });
        }

        /// <summary>Pure. Safe on any thread. Never call the movement rule from in here.</summary>
        public static Journey Plan(Map map, Point3D start, Point3D goal, HashSet<int> banned, HashSet<int> bannedCells)
        {
            var sw = Stopwatch.StartNew();
            var j = new Journey();

            PlanInto(map, start, goal, banned, bannedCells, j);

            // A closed road is a preference, not a wall. When it was the only way -- the
            // one bridge over a river -- plan with everything open rather than abandon the
            // journey; if the obstacle is still there the re-route budget ends it honestly.
            if (!j.Success && ((banned != null && banned.Count > 0) || (bannedCells != null && bannedCells.Count > 0)))
            {
                var why = j.Failure;

                j = new Journey { ReopenedClosures = true };
                j.Tried.Add("closed roads and ground left no way (" + why + "); reopened them");

                PlanInto(map, start, goal, null, null, j);
            }

            j.PlanMs = sw.Elapsed.TotalMilliseconds;

            for (var i = 1; i < j.Tiles.Count; i++)
            {
                if (Chebyshev(j.Tiles[i - 1], j.Tiles[i]) > 1)
                {
                    j.Hops++;
                }
            }

            return j;
        }

        private static void PlanInto(Map map, Point3D start, Point3D goal, HashSet<int> banned, HashSet<int> bannedCells,
            Journey j)
        {
            var grid = WalkGrid.Get(map);

            if (grid == null)
            {
                j.Failure = "no walk grid built for " + map + " (walk grid build)";
                return;
            }

            var s = grid.NodeAt(start);
            var g = grid.NodeAt(goal);

            if (s < 0 || g < 0)
            {
                j.Failure = "no walkable ground at the " + (s < 0 ? "start" : "goal");
                return;
            }

            if (!grid.Connected(s, g))
            {
                j.Failure = "the goal cannot be reached on foot from here -- another landmass, or shut in";
                return;
            }

            var net = RoadNetwork.Get(map);

            if (net != null && Chebyshev(start, goal) > GridOnlyMax)
            {
                if (Road(grid, net, start, goal, s, g, banned, bannedCells, j))
                {
                    j.Mode = "road";
                    j.Success = true;
                    return;
                }

                j.Tried.Add("road: " + j.Failure + "; walking the grid instead");
                Clear(j);
            }

            int expansions;

            var path = grid.Path(s, g, GridMaxExpansions, bannedCells, out expansions);

            j.GridExpansions += expansions;

            if (path == null)
            {
                j.Failure = String.Format("no walk found within {0} grid nodes", expansions);
                return;
            }

            Append(j, start, -1);

            foreach (var n in path)
            {
                Append(j, grid.Rep(n), -1);
            }

            Append(j, goal, -1);

            j.Mode = "grid";
            j.Success = true;
        }

        private static void Clear(Journey j)
        {
            j.Tiles.Clear();
            j.EdgeOf.Clear();
            j.Via.Clear();
            j.Roads = 0;
        }

        private static int Chebyshev(Point3D a, Point3D b)
        {
            return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        private static void Append(Journey j, Point3D p, int edge)
        {
            var n = j.Tiles.Count;

            if (n > 0 && j.Tiles[n - 1].X == p.X && j.Tiles[n - 1].Y == p.Y)
            {
                return;
            }

            // A track that comes back to a point it has just left has a spike in it: out
            // to a junction's own tile and back, where two roads meet beside the line
            // rather than on it. Cut it out. Left in, it is not merely untidy -- the
            // walker is matched against its position on the track, a point that occurs
            // twice gives two answers, and at the north end of the bridge south of
            // Britain that sent it round the same six-tile loop for thirty seconds.
            // Height is compared so a road passing under a bridge is not mistaken for one
            // crossing it.
            for (var k = n - 2; k >= Math.Max(0, n - 32); k--)
            {
                if (j.Tiles[k].X == p.X && j.Tiles[k].Y == p.Y && Math.Abs(j.Tiles[k].Z - p.Z) <= 8)
                {
                    j.Tiles.RemoveRange(k + 1, n - k - 1);
                    j.EdgeOf.RemoveRange(k + 1, n - k - 1);
                    return;
                }
            }

            j.Tiles.Add(p);
            j.EdgeOf.Add(edge);
        }

        /// <summary>
        /// Onto the road by the cheapest walk, along it, and off again. Getting on and off
        /// are floods over the walk grid that stop at the first node standing next to a
        /// road -- nearest by walking, which out in the country is a different place from
        /// nearest: from Trinsic's moongate every nearby road is across the moat.
        /// </summary>
        private static bool Road(WalkGrid grid, RoadNetwork net, Point3D start, Point3D goal, int s, int g,
            HashSet<int> banned, HashSet<int> bannedCells, Journey j)
        {
            var entry = default(RoadNetwork.Snap);
            var exit = default(RoadNetwork.Snap);

            int expansions;

            var on = grid.Flood(s, true, n => OnRoad(grid, net, n, banned, ref entry), AccessMaxNodes, bannedCells, out expansions);

            j.GridExpansions += expansions;

            if (on == null)
            {
                j.Failure = String.Format("no road within {0} grid nodes of the start", expansions);
                return false;
            }

            j.Tried.Add(String.Format("on: {0} hops ({1} nodes searched) to the road at {2}", on.Count - 1, expansions, entry.Tile));

            var off = grid.Flood(g, false, n => OnRoad(grid, net, n, banned, ref exit), AccessMaxNodes, bannedCells, out expansions);

            j.GridExpansions += expansions;

            if (off == null)
            {
                j.Failure = String.Format("no road within {0} grid nodes of the goal", expansions);
                return false;
            }

            j.Tried.Add(String.Format("off: {0} hops ({1} nodes searched) from the road at {2}", off.Count - 1, expansions, exit.Tile));

            List<int> path;
            int root;
            bool direct;

            if (!Search(net, entry, exit, banned, j, out path, out root, out direct))
            {
                j.Failure = "road network does not connect those points";
                return false;
            }

            Append(j, start, -1);

            foreach (var n in on)
            {
                Append(j, grid.Rep(n), -1);
            }

            if (direct)
            {
                Along(j, net.Edges[entry.Edge], entry.Index, exit.Index);
                j.Roads = 1;
            }
            else
            {
                var es = net.Edges[entry.Edge];
                Along(j, es, entry.Index, root == es.A ? 0 : es.Length);

                var cur = root;
                Via(j, net.Nodes[cur]);

                foreach (var id in path)
                {
                    var e = net.Edges[id];

                    if (cur == e.A)
                    {
                        Along(j, e, 0, e.Length);
                    }
                    else
                    {
                        Along(j, e, e.Length, 0);
                    }

                    cur = e.Other(cur);
                    Via(j, net.Nodes[cur]);
                }

                var et = net.Edges[exit.Edge];
                Along(j, et, cur == et.A ? 0 : et.Length, exit.Index);

                j.Roads = path.Count + 2;
            }

            for (var k = off.Count - 1; k >= 0; k--)
            {
                Append(j, grid.Rep(off[k]), -1);
            }

            Append(j, goal, -1);

            j.Entry = entry.Tile;
            j.Exit = exit.Tile;

            return true;
        }

        private static bool OnRoad(WalkGrid grid, RoadNetwork net, int n, HashSet<int> banned, ref RoadNetwork.Snap found)
        {
            var rep = grid.Rep(n);
            var hits = net.Nearest(rep, SnapRange, 1, 0, banned);

            if (hits.Count == 0 || Math.Abs(hits[0].Tile.Z - rep.Z) > 10)
            {
                return false;
            }

            found = hits[0];
            return true;
        }

        private static void Along(Journey j, RoadNetwork.Edge e, int from, int to)
        {
            var step = from <= to ? 1 : -1;

            for (var k = from; ; k += step)
            {
                Append(j, e.Tiles[k], e.Id);

                if (k == to)
                {
                    break;
                }
            }
        }

        private static void Via(Journey j, RoadNetwork.Node n)
        {
            if (n.Place != null && (j.Via.Count == 0 || j.Via[j.Via.Count - 1] != n.Place))
            {
                j.Via.Add(n.Place);
            }
        }

        /// <summary>
        /// A* over junctions between two points that lie part way along roads. Both ends
        /// of the entry road are seeded with the cost of walking to them, and reaching
        /// either end of the exit road completes a candidate answer.
        /// </summary>
        private static bool Search(RoadNetwork net, RoadNetwork.Snap s, RoadNetwork.Snap t, HashSet<int> banned,
            Journey j, out List<int> path, out int root, out bool direct)
        {
            path = new List<int>();
            root = -1;
            direct = false;

            var n = net.Nodes.Count;
            var g = new int[n];
            var via = new int[n];
            var closed = new bool[n];

            for (var i = 0; i < n; i++)
            {
                g[i] = Int32.MaxValue;
                via[i] = -1;
            }

            var es = net.Edges[s.Edge];
            var et = net.Edges[t.Edge];

            var best = Int32.MaxValue;
            var bestNode = -1;

            if (s.Edge == t.Edge)
            {
                best = Math.Abs(s.Index - t.Index);
                direct = true;
            }

            var heap = new RoadNetwork.LongHeap();

            Action<int, int> seed = (node, cost) =>
            {
                if (cost < g[node])
                {
                    g[node] = cost;
                    via[node] = -2;
                    heap.Push(((long)(cost + Chebyshev(net.Nodes[node].Loc, t.Tile)) << 32) | (uint)node);
                }
            };

            seed(es.A, s.Index);
            seed(es.B, es.Length - s.Index);

            while (heap.Count > 0)
            {
                var v = heap.Pop();
                var f = (int)(v >> 32);
                var node = (int)(v & 0xFFFFFFFF);

                if (closed[node])
                {
                    continue;
                }

                if (f >= best)
                {
                    break;
                }

                closed[node] = true;
                j.Expansions++;

                if (node == et.A && g[node] + t.Index < best)
                {
                    best = g[node] + t.Index;
                    bestNode = node;
                    direct = false;
                }

                if (node == et.B && g[node] + (et.Length - t.Index) < best)
                {
                    best = g[node] + (et.Length - t.Index);
                    bestNode = node;
                    direct = false;
                }

                foreach (var id in net.Nodes[node].Edges)
                {
                    if (banned != null && banned.Contains(id))
                    {
                        continue;
                    }

                    var e = net.Edges[id];

                    if (e.A == e.B)
                    {
                        continue;
                    }

                    var m = e.Other(node);
                    var cost = g[node] + e.Cost;

                    if (cost < g[m])
                    {
                        g[m] = cost;
                        via[m] = id;
                        heap.Push(((long)(cost + Chebyshev(net.Nodes[m].Loc, t.Tile)) << 32) | (uint)m);
                    }
                }
            }

            if (best == Int32.MaxValue)
            {
                return false;
            }

            if (direct)
            {
                return true;
            }

            var cur = bestNode;

            while (via[cur] != -2)
            {
                path.Insert(0, via[cur]);
                cur = net.Edges[via[cur]].Other(cur);
            }

            root = cur;

            return true;
        }
    }

    /// <summary>
    /// Follows a Journey, on the main thread, and asks for plans off it.
    ///
    /// The normal case needs no path-finding at all: step toward the next point, having
    /// first asked the movement rule whether that step is possible for this mobile now.
    /// The rest is the navigation-app model:
    ///
    ///   map matching   where on the track are we?  -- look for our tile a little ahead
    ///   detour         something is in the way     -- tile A* to a point further on
    ///   re-route       the road cannot be used     -- plan again from here, road closed
    ///
    /// A re-route is a request to a worker. The walker stands still until the answer
    /// comes back, which is a few milliseconds of real time.
    /// </summary>
    public sealed class RoadWalker
    {
        /// <summary>Virtual ms of failing to move before a detour is planned.</summary>
        public static int BlockedMs = 1500;

        /// <summary>Virtual ms without advancing along the track before re-routing.</summary>
        public static int NoProgressMs = 30000;

        /// <summary>Real ms to wait for a plan before giving up on it.</summary>
        public static int PlanTimeoutMs = 30000;

        /// <summary>
        /// How far ahead on the track to aim a detour, in track points, nearest first.
        ///
        /// It begins at 1 -- the very next point -- and that is the whole traversal of a
        /// node. A grid track is a list of node representatives, so the hop from one
        /// point to the next is "cross this node and step into the neighbour", and
        /// indoors that is exactly the move a greedy step cannot make and the tile
        /// pathfinder makes easily: round a table, through a doorway, along a counter.
        ///
        /// Starting at 2 meant a blocked step was answered by trying to reach a point
        /// BEYOND the one that blocked us, which indoors is usually through a wall. So
        /// every detour failed, and the walker re-routed instead: Amber, in the Cat's
        /// Lair with a valid 44-point plan to her shop, sat at track point 0 with
        /// 5 steps, 0 detours and 4 re-routes.
        /// </summary>
        private static readonly int[] DetourReach = { 1, 2, 4, 8, 14, 22, 30 };

        private static readonly int[] DX = { 0, 1, 1, 1, 0, -1, -1, -1 };
        private static readonly int[] DY = { -1, -1, 0, 1, 1, 1, 0, -1 };

        private const int MatchAhead = 64;
        private const int MatchBehind = 8;

        /// <summary>Enough to draw a whole cross-continent leg on the map afterwards.</summary>
        private const int TrailLength = 6000;

        private readonly BaseCreature m_Mobile;
        private readonly Gait m_Gait;
        private IJourneyPlanner m_Planner;

        // What earlier plans routed through and this walker could not use: road edges
        // and grid cells for the road planner, portals for HPA*. Opaque here; the
        // planner that made the key is the one that reads it.
        private readonly HashSet<long> m_Closures = new HashSet<long>();
        private readonly int m_MaxReroutes;

        private int m_Index;
        private bool m_OnTrack;
        private List<Direction> m_Detour;
        private int m_DetourIndex, m_DetourTarget;

        /// <summary>The tile the last refused step was into; a detour keeps off it.</summary>
        private Point3D m_BlockedTile;

        /// <summary>Expansions the detour search may spend: about a sixteen-tile radius of open ground.</summary>
        public static int DetourExpansions = 900;
        private long m_LastMoved, m_LastProgress;
        private int m_BestIndex;
        private Point3D m_RefusedAt;

        private bool m_Planning;
        private int m_PlanGen;
        private long m_PlanSubmitted;

        private long m_StepTicks, m_MaxStepTicks, m_DetourTicks;
        private int m_StepCalls;

        public readonly Point3D Goal;
        public Journey Journey { get; private set; }
        public readonly List<Point3D> Trail = new List<Point3D>();

        public bool Done { get; private set; }
        public bool Failed { get; private set; }
        public string Failure { get; private set; }
        public int Steps { get; private set; }
        public int Detours { get; private set; }
        public int Shoves { get; private set; }
        public int Reroutes { get; private set; }
        public int Plans { get; private set; }
        public double PlanWaitMs { get; private set; }
        public double PlanComputeMs { get; private set; }

        public int Index { get { return m_Index; } }
        public BaseCreature Mobile { get { return m_Mobile; } }

        /// <summary>The legs: paces and takes every step, on its own clock.</summary>
        public Gait Gait { get { return m_Gait; } }
        public IJourneyPlanner Planner { get { return m_Planner; } }
        public HashSet<long> Closures { get { return m_Closures; } }
        public bool Planning { get { return m_Planning; } }

        /// <summary>The road edges among the closures, for drawing a closed road on a map.</summary>
        public IEnumerable<int> Banned
        {
            get
            {
                foreach (var key in m_Closures)
                {
                    if (Closure.Kind(key) == Closure.RoadKind)
                    {
                        yield return Closure.Value(key);
                    }
                }
            }
        }

        /// <summary>Told about detours, re-routes and failures, as they happen.</summary>
        public Action<RoadWalker, string> Log;

        /// <summary>Told after every new plan arrives, including the first.</summary>
        public Action<RoadWalker> Planned;

        /// <summary>Walks with whichever planner is the configured default.</summary>
        public RoadWalker(BaseCreature mobile, Point3D goal)
            : this(mobile, goal, JourneyPlanners.Default)
        { }

        public RoadWalker(BaseCreature mobile, Point3D goal, IJourneyPlanner planner)
        {
            m_Gait = new Gait(mobile);
            m_Mobile = mobile;
            m_Planner = planner ?? JourneyPlanners.Default;
            Goal = goal;

            m_MaxReroutes = Math.Max(8, (int)mobile.GetDistanceToSqrt(goal) / 150);
        }

        public void Start()
        {
            RequestPlan();
            m_Gait.Start(Drive);
        }

        /// <summary>Abandon the walk: no more steps, and a plan still out is ignored when it lands.</summary>
        public void Stop()
        {
            m_PlanGen++;
            m_Gait.Stop();
        }

        private void RequestPlan()
        {
            Plans++;

            m_Planning = true;
            m_PlanSubmitted = Stopwatch.GetTimestamp();

            var gen = ++m_PlanGen;

            m_Planner.PlanAsync(m_Mobile.Map, m_Mobile.Location, Goal, m_Closures, j =>
            {
                // A stale answer: the walker was stopped, or asked again, while this was out.
                if (gen != m_PlanGen || m_Mobile.Deleted || Done || Failed)
                {
                    return;
                }

                OnPlanned(j);
            });
        }

        private void OnPlanned(Journey j)
        {
            m_Planning = false;

            PlanWaitMs += j.WaitMs;
            PlanComputeMs += j.PlanMs;

            if (j.ReopenedClosures)
            {
                Say(String.Format("no way round {0} closure(s); reopened them", m_Closures.Count));
                m_Closures.Clear();
            }

            Journey = j;

            if (Planned != null)
            {
                Planned(this);
            }

            if (!j.Success)
            {
                // The long planner refused -- a level it does not know, a start with no
                // portal in reach -- and the goal is near: the tile pathfinder, which knows
                // every level inside its box, gets the leg before the walker gives up.
                if (m_Planner != JourneyPlanners.Local && LocalPlanner.Within(m_Mobile.Location, Goal) &&
                    JourneyPlanners.Local.Available(m_Mobile.Map))
                {
                    Say(String.Format("{0} refused ({1}); trying the tile pathfinder", m_Planner.Name, j.Failure));
                    m_Planner = JourneyPlanners.Local;
                    RequestPlan();
                    return;
                }

                Failed = true;
                Failure = "plan failed: " + j.Failure;
                return;
            }

            m_Index = 0;
            m_BestIndex = 0;
            m_Detour = null;
            m_LastMoved = m_LastProgress = Core.TickCount;
        }

        public Point3D TrackTile
        {
            get
            {
                return Journey == null || Journey.Tiles.Count == 0
                    ? Goal
                    : Journey.Tiles[Math.Min(m_Index, Journey.Tiles.Count - 1)];
            }
        }

        public int CurrentEdge
        {
            get
            {
                if (Journey == null || Journey.EdgeOf.Count == 0)
                {
                    return -1;
                }

                return Journey.EdgeOf[Math.Min(m_Index + 1, Journey.EdgeOf.Count - 1)];
            }
        }

        private static bool Same(Point3D a, Point3D b)
        {
            return a.X == b.X && a.Y == b.Y;
        }

        private static int Chebyshev(Point3D a, Point3D b)
        {
            return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        private static readonly string[] m_Compass = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };

        /// <summary>Direction.Up and Direction.Mask share a value, so ToString prints "Mask" for north-west.</summary>
        private static string Compass(Direction d)
        {
            return m_Compass[(int)(d & Direction.Mask)];
        }

        /// <summary>One tick. Returns false once arrived or given up.</summary>
        /// <summary>
        /// Still walking? The owner polls this on its own tick; the steps themselves are
        /// taken by the gait on its clock. A walker nobody polls stands still.
        /// </summary>
        public bool Step()
        {
            m_Gait.Touch();

            if (!Done && !Failed && !m_Gait.Active && !m_Mobile.Deleted)
            {
                Failed = true;
                Failure = "the gait stopped";
            }

            return !Done && !Failed && !m_Mobile.Deleted;
        }

        private bool Drive()
        {
            var began = Stopwatch.GetTimestamp();

            try
            {
                return StepCore();
            }
            finally
            {
                var spent = Stopwatch.GetTimestamp() - began;

                m_StepTicks += spent;
                m_MaxStepTicks = Math.Max(m_MaxStepTicks, spent);
                m_StepCalls++;
            }
        }

        private bool StepCore()
        {
            if (Done || Failed || m_Mobile.Deleted)
            {
                return false;
            }

            if (m_Planning)
            {
                if ((Stopwatch.GetTimestamp() - m_PlanSubmitted) * 1000 / Stopwatch.Frequency > PlanTimeoutMs)
                {
                    m_PlanGen++;
                    Failed = true;
                    Failure = "the planner did not answer";
                    return false;
                }

                return true;
            }

            var tiles = Journey.Tiles;
            var last = tiles.Count - 1;
            var loc = m_Mobile.Location;

            if (Same(loc, tiles[last]) || Utility.InRange(loc, Goal, 1))
            {
                Done = true;
                return false;
            }

            // No AI clock here. Pacing is the gait's, on its own timer: this runs once
            // per stride, and BaseAI.DoMoveImpl refuses to move the creature meanwhile.
            var now = Core.TickCount;

            Match();

            if (m_Index > m_BestIndex)
            {
                m_BestIndex = m_Index;
                m_LastProgress = now;
            }

            if (now - m_LastProgress > NoProgressMs)
            {
                return Reroute(String.Format("no progress along the track for {0}s", NoProgressMs / 1000));
            }

            if (m_Detour != null && m_DetourIndex >= m_Detour.Count)
            {
                m_Detour = null;
            }

            Direction dir;
            int z;

            if (m_Detour != null)
            {
                dir = m_Detour[m_DetourIndex];

                if (!CalcMoves.CheckMovement(m_Mobile, m_Mobile.Map, loc, dir, out z))
                {
                    m_Detour = null;
                    return Blocked(now, loc, dir, "detour step refused");
                }
            }
            else if (m_OnTrack)
            {
                var next = tiles[m_Index + 1];

                // A closed door refuses the step but is not in the way: the walk grid and the
                // road network were both walked without a mobile, which the movement rule
                // lets through doors. Hand the step to BaseAI, which opens doors for
                // creatures that can, exactly as stock AI would.
                if (!Toward(loc, next, out dir) && !DoorAhead(loc, dir))
                {
                    return Blocked(now, loc, dir, Chebyshev(loc, next) <= 1 ? "refused" : "hop blocked");
                }
            }
            else
            {
                return BeginDetour("off the track") || Reroute("off the track with no way back to it");
            }

            // Somebody standing on the next tile is a block whatever the movement rule
            // says. CheckMovement exempts the tile that is the pathfinder's current goal
            // -- a static, set by whoever last planned anything -- and Mobile.Move then
            // refuses the step through CheckShove unless the walker's stamina is full,
            // which after one shove it is not for a minute. Measured as every field hand
            // standing thirty seconds behind the mentor at the town gate, and behind
            // grazing deer in the park, before a re-route. Look first, and go round.
            var ahead = Ahead(loc, dir);

            if (Occupant(ahead) != null)
            {
                m_Detour = null;
                return Blocked(now, loc, dir, "blocked");
            }

            // Checked above, and the gait moves exactly where it is told: no forty-five
            // degree auto-turn, no AI clock charged, doors opened and the step retried.
            var res = m_Gait.Move(dir);

            if (!Same(m_Mobile.Location, loc))
            {
                m_LastMoved = now;
                m_BlockedTile = Point3D.Zero;
                Steps++;

                if (m_Detour != null)
                {
                    m_DetourIndex++;
                }

                Trail.Add(m_Mobile.Location);

                if (Trail.Count > TrailLength)
                {
                    Trail.RemoveRange(0, Trail.Count - TrailLength);
                }

                return true;
            }

            if (res == MoveResult.BadState)
            {
                return true;
            }

            m_Detour = null;

            return Blocked(now, loc, dir, "blocked");
        }

        /// <summary>
        /// The step toward the next point, if the movement rule allows it for this mobile.
        /// Across an off-road hop, either neighbouring direction will do if it still gets
        /// nearer; on a road the track is exact, so no swerving.
        /// </summary>
        private bool Toward(Point3D loc, Point3D target, out Direction dir)
        {
            var d0 = RoadNetwork.DirTo(loc.X, loc.Y, target.X, target.Y);
            int z;

            dir = (Direction)d0;

            if (CalcMoves.CheckMovement(m_Mobile, m_Mobile.Map, loc, dir, out z))
            {
                return true;
            }

            if (Chebyshev(loc, target) <= 1)
            {
                return false;
            }

            var man = Math.Abs(target.X - loc.X) + Math.Abs(target.Y - loc.Y);

            foreach (var s in new[] { (d0 + 7) & 7, (d0 + 1) & 7 })
            {
                if (Math.Abs(target.X - (loc.X + DX[s])) + Math.Abs(target.Y - (loc.Y + DY[s])) < man &&
                    CalcMoves.CheckMovement(m_Mobile, m_Mobile.Map, loc, (Direction)s, out z))
                {
                    dir = (Direction)s;
                    return true;
                }
            }

            return false;
        }

        private bool DoorAhead(Point3D loc, Direction dir)
        {
            if (!m_Mobile.CanOpenDoors || m_Mobile.Map == null)
            {
                return false;
            }

            int x = loc.X, y = loc.Y;

            CalcMoves.Offset(dir, ref x, ref y);

            var found = false;
            var eable = m_Mobile.Map.GetItemsInRange(new Point3D(x, y, loc.Z), 0);

            foreach (Item item in eable)
            {
                if (item is Server.Items.BaseDoor && item.X == x && item.Y == y &&
                    item.Z + item.ItemData.Height > loc.Z && loc.Z + 16 > item.Z)
                {
                    found = true;
                    break;
                }
            }

            eable.Free();

            return found;
        }

        private bool Blocked(long now, Point3D loc, Direction dir, string why)
        {
            var tiles = Journey.Tiles;
            var next = Math.Min(m_Index + 1, tiles.Count - 1);

            m_BlockedTile = Ahead(loc, dir);

            if (m_RefusedAt != loc)
            {
                m_RefusedAt = loc;

                var who = why.StartsWith("blocked") ? Occupant(m_BlockedTile) : null;

                Say(String.Format("{0} going {1} from {2}{3} (next point {4}: {5})", why, Compass(dir), loc,
                                  who == null ? "" : " by " + who, next, tiles[next]));
            }

            if (now - m_LastMoved < BlockedMs)
            {
                return true;
            }

            m_LastMoved = now;

            return BeginDetour(why + " going " + Compass(dir)) || Shove(loc, dir) || Reroute(why + ", and no detour round it");
        }

        /// <summary>
        /// Move whoever is on the next tile one tile aside, when there is no way round:
        /// a rat on the one-tile bridge into the park held Alfred for nine re-routes and
        /// the re-route budget, ten times in eight hours.
        ///
        /// Not a push. Mobile.Move lets a creature push through another at full
        /// stamina, but BaseCreature.OnMoveOver refuses every uncontrolled creature
        /// outright -- monsters do not walk through monsters -- and the movement rule
        /// refuses the occupied tile before that. So the blocker steps aside instead:
        /// a free tile next to it by its own movement rule, set with a one-tile
        /// teleport, which viewers see as a twitch. Never a player, never staff. The
        /// walker's own step follows on its next stride, through the ordinary rule.
        /// </summary>
        private bool Shove(Point3D loc, Direction dir)
        {
            var who = OccupantMobile(Ahead(loc, dir));
            var map = m_Mobile.Map;

            if (who == null || who.Player || who.IsStaff() || who.Map != map || map == null)
            {
                return false;
            }

            for (var d = 0; d < 8; d++)
            {
                int z;
                int x = who.X + DX[d], y = who.Y + DY[d];

                if ((x == loc.X && y == loc.Y) || !CalcMoves.CheckMovement(who, map, who.Location, (Direction)d, out z))
                {
                    continue;
                }

                var side = new Point3D(x, y, z);

                if (OccupantMobile(side) != null)
                {
                    continue;
                }

                who.Direction = (Direction)d;
                who.SetLocation(side, true);

                Say(String.Format("moved {0} ({1}) aside to {2}", String.IsNullOrEmpty(who.Name) ? "?" : who.Name, who.GetType().Name, side));

                m_BlockedTile = Point3D.Zero;
                Shoves++;

                return true;
            }

            return false;
        }

        private void Match()
        {
            var tiles = Journey.Tiles;
            var loc = m_Mobile.Location;

            if (m_Index < tiles.Count && Same(tiles[m_Index], loc))
            {
                m_OnTrack = m_Index < tiles.Count - 1;
                return;
            }

            for (var k = m_Index + 1; k <= Math.Min(tiles.Count - 1, m_Index + MatchAhead); k++)
            {
                if (Same(tiles[k], loc))
                {
                    m_Index = k;
                    m_OnTrack = k < tiles.Count - 1;

                    if (m_Detour != null && k >= m_DetourTarget)
                    {
                        m_Detour = null;
                    }

                    return;
                }
            }

            // Never behind the furthest point already reached.
            //
            // A track that doubles back on itself puts the same tile at two indices, and
            // the walker then flip-flops between them: measured as an NPC stepping 1195,
            // 1196, 1197, 1198, 1197, 1196, 1195 for the life of the intent. Grid tracks
            // loop like that near the start, which is why RoadWalker was kept off short
            // hops entirely.
            //
            // Rewinding is never progress. m_BestIndex was already tracked as a progress
            // watchdog, so flooring the scan with it costs nothing: a mobile genuinely
            // shoved backwards simply falls off the track and the detour machinery, which
            // is the designed answer to "I am not where I should be", picks it up.
            for (var k = m_Index - 1; k >= Math.Max(m_BestIndex, m_Index - MatchBehind); k--)
            {
                if (Same(tiles[k], loc))
                {
                    m_Index = k;
                    m_OnTrack = true;
                    return;
                }
            }

            // Part way across an off-road hop is still on the track, as long as the next
            // point is no further than the hop itself was.
            if (m_Index < tiles.Count - 1)
            {
                var hop = Chebyshev(tiles[m_Index], tiles[m_Index + 1]);

                if (hop > 1 && Chebyshev(loc, tiles[m_Index + 1]) <= hop + 2)
                {
                    m_OnTrack = true;
                    return;
                }
            }

            m_OnTrack = false;
        }

        private bool BeginDetour(string why)
        {
            var tiles = Journey.Tiles;
            var loc = m_Mobile.Location;
            var began = Stopwatch.GetTimestamp();

            try
            {
                foreach (var reach in DetourReach)
                {
                    var k = Math.Min(tiles.Count - 1, m_Index + reach);

                    if (Same(tiles[k], loc) || !Utility.InRange(loc, tiles[k], RoadNetwork.AStarReach))
                    {
                        continue;
                    }

                    // A search of our own rather than MovementPath: the tile pathfinder asks
                    // the movement rule, and the movement rule ignores whoever is standing on
                    // its goal tile, so its detour round a standing mobile went straight
                    // through it. This one keeps off every occupied tile and off the tile
                    // just refused, and is bounded by DetourExpansions: the one search still
                    // on the main thread, and small by construction.
                    List<Direction> steps;

                    if (!FindDetour(loc, tiles[k], out steps))
                    {
                        continue;
                    }

                    m_Detour = steps;
                    m_DetourIndex = 0;
                    m_DetourTarget = k;
                    Detours++;

                    Say(String.Format("detour ({0}) to track point {1}/{2}, {3} steps", why, k, tiles.Count, m_Detour.Count));

                    return true;
                }

                return false;
            }
            finally
            {
                m_DetourTicks += Stopwatch.GetTimestamp() - began;
            }
        }

        private static Point3D Ahead(Point3D loc, Direction dir)
        {
            int x = loc.X, y = loc.Y;

            CalcMoves.Offset(dir & Direction.Mask, ref x, ref y);

            return new Point3D(x, y, loc.Z);
        }

        /// <summary>
        /// Whoever is standing on that tile -- alive, not a dead pet, not hidden staff --
        /// named for the log, or null for nobody.
        /// </summary>
        private string Occupant(Point3D tile)
        {
            var who = OccupantMobile(tile);

            return who == null ? null : String.Format("{0} ({1})", String.IsNullOrEmpty(who.Name) ? "?" : who.Name, who.GetType().Name);
        }

        private Mobile OccupantMobile(Point3D tile)
        {
            var map = m_Mobile.Map;

            if (map == null || map == Map.Internal)
            {
                return null;
            }

            Mobile who = null;
            var eable = map.GetMobilesInRange(tile, 0);

            foreach (Mobile m in eable)
            {
                if (m == m_Mobile || m.X != tile.X || m.Y != tile.Y || !m.Alive || m.IsDeadBondedPet ||
                    (m.Hidden && m.IsStaff()) || m.Z + 15 <= tile.Z || tile.Z + 15 <= m.Z)
                {
                    continue;
                }

                who = m;
                break;
            }

            eable.Free();

            return who;
        }

        /// <summary>
        /// Breadth-first over the movement rule from here to that tile, keeping off every
        /// tile somebody is standing on and off the tile just refused. Bounded by
        /// DetourExpansions and a twenty-tile box, so a way round a crowd is found and a
        /// way round a wall is not -- that is the re-route's job.
        /// </summary>
        private bool FindDetour(Point3D from, Point3D to, out List<Direction> dirs)
        {
            dirs = null;

            var map = m_Mobile.Map;

            if (map == null || map == Map.Internal)
            {
                return false;
            }

            const int box = 20;

            var taken = new HashSet<int>();
            var eable = map.GetMobilesInRange(from, box + 1);

            foreach (Mobile m in eable)
            {
                if (m != m_Mobile && m.Alive && !m.IsDeadBondedPet && !(m.Hidden && m.IsStaff()))
                {
                    taken.Add((m.X << 16) | m.Y);
                }
            }

            eable.Free();

            if (m_BlockedTile != Point3D.Zero)
            {
                taken.Add((m_BlockedTile.X << 16) | m_BlockedTile.Y);
            }

            var parent = new Dictionary<int, int>();
            var by = new Dictionary<int, Direction>();
            var zAt = new Dictionary<int, int>();
            var queue = new Queue<int>();
            var start = (from.X << 16) | from.Y;
            var goal = (to.X << 16) | to.Y;

            parent[start] = start;
            zAt[start] = from.Z;
            queue.Enqueue(start);

            var spent = 0;

            while (queue.Count > 0 && spent++ < DetourExpansions)
            {
                var key = queue.Dequeue();

                if (key == goal)
                {
                    dirs = new List<Direction>();

                    for (var k = key; k != start; k = parent[k])
                    {
                        dirs.Add(by[k]);
                    }

                    dirs.Reverse();
                    return true;
                }

                var p = new Point3D(key >> 16, key & 0xFFFF, zAt[key]);

                for (var d = 0; d < 8; d++)
                {
                    int x = p.X + DX[d], y = p.Y + DY[d];

                    if (Math.Abs(x - from.X) > box || Math.Abs(y - from.Y) > box)
                    {
                        continue;
                    }

                    var k = (x << 16) | y;

                    if (parent.ContainsKey(k) || taken.Contains(k))
                    {
                        continue;
                    }

                    int z;

                    if (!CalcMoves.CheckMovement(m_Mobile, map, p, (Direction)d, out z))
                    {
                        continue;
                    }

                    parent[k] = key;
                    by[k] = (Direction)d;
                    zAt[k] = z;
                    queue.Enqueue(k);
                }
            }

            return false;
        }

        private bool Reroute(string why)
        {
            Reroutes++;

            // Close whatever the planner says stands for the way we could not get along
            // -- the "road closed" a navigation app re-routes around. Re-planning without
            // it hands back the same route, and the walker spends its budget being sent
            // into the same obstacle.
            var key = m_Planner.ClosureFor(Journey, m_Index, m_Mobile.Map);
            var closing = "";

            if (key != 0 && m_Closures.Add(key))
            {
                closing = ", closing " + m_Planner.DescribeClosure(key);
            }

            Say(String.Format("re-route #{0} ({1}){2}", Reroutes, why, closing));
            Say(DescribeTrack());

            if (Reroutes > m_MaxReroutes)
            {
                Failed = true;
                Failure = why + " -- re-route budget spent";
                return false;
            }

            RequestPlan();

            return true;
        }

        /// <summary>What this walker has cost the game loop.</summary>
        public string CostSummary()
        {
            return CostSummaryWithoutGait() + "; " + m_Gait.Describe();
        }

        private string CostSummaryWithoutGait()
        {
            var f = (double)Stopwatch.Frequency;

            return String.Format(
                "game loop: {0} ticks, {1:F1}ms in all, {2:F2}ms at most, {3:F1}ms of it detour pathfinding; " +
                "{4} plan(s), {5:F1}ms computing on a worker, {6:F1}ms waiting for them",
                m_StepCalls, m_StepTicks * 1000 / f, m_MaxStepTicks * 1000 / f, m_DetourTicks * 1000 / f,
                Plans, PlanComputeMs, PlanWaitMs);
        }

        /// <summary>
        /// The track either side of where we are, and where we have actually been. A
        /// stall that is not a block -- moves succeeding, index not advancing -- is
        /// invisible on a map at any scale; it is only visible as tiles and heights.
        /// </summary>
        public string DescribeTrack()
        {
            var sb = new System.Text.StringBuilder();

            sb.AppendFormat("at {0}; track:", m_Mobile.Location);

            if (Journey != null)
            {
                var tiles = Journey.Tiles;

                for (var k = Math.Max(0, m_Index - 4); k <= Math.Min(tiles.Count - 1, m_Index + 8); k++)
                {
                    sb.AppendFormat(" {0}{1}:{2},{3},{4}/r{5}", k == m_Index ? "*" : "", k,
                        tiles[k].X, tiles[k].Y, tiles[k].Z, Journey.EdgeOf[k]);
                }
            }

            sb.Append(" | trail:");

            for (var k = Math.Max(0, Trail.Count - 16); k < Trail.Count; k++)
            {
                sb.AppendFormat(" {0},{1},{2}", Trail[k].X, Trail[k].Y, Trail[k].Z);
            }

            return sb.ToString();
        }

        private void Say(string text)
        {
            if (Log != null)
            {
                Log(this, text);
            }
        }
    }
}
