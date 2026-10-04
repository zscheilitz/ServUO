using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;

using Server.Custom.Threading;

using CalcMoves = Server.Movement.Movement;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// HPA* over the map: Hierarchical Path-Finding A* as Botea, Müller and Schaeffer
    /// describe it (2004), built once, saved, and after that only ever read.
    ///
    /// This is the alternative to the walk grid + road network pair in WalkGrid.cs and
    /// RoadRouter.cs, behind the same <see cref="IJourneyPlanner"/> seam. That design is
    /// HPA*-shaped -- clusters, an abstract graph, refinement -- but its nodes sit at
    /// cell centres rather than on the borders, and crossing a node is free, so its
    /// abstract path lengths are wrong and every hop has to be re-solved by a tile A*
    /// at walk time. This one has the two things that make HPA* HPA*:
    ///
    ///   * PORTALS. An entrance is a maximal run of legal single steps across a cluster
    ///     border, and it carries a portal in the middle if it is short, or several
    ///     spaced along it if it is wide. A portal is a crossing at a particular place,
    ///     so "traverse this cluster" means "walk from this rim tile to that one" and is
    ///     geometrically defined. Where a road crosses a border, the run also gets a
    ///     portal on the road, so that a route which prefers roads has somewhere on the
    ///     road to aim for.
    ///
    ///   * CACHED INTRA-CLUSTER COSTS. For every pair of portals on a cluster's rim,
    ///     the length of the shortest walk between them inside the cluster is computed
    ///     at build time and stored. The abstract search adds those up, so an abstract
    ///     path costs what the real walk costs, and the heuristic can be admissible.
    ///
    /// Refinement re-runs the same local search per abstract edge and returns a track
    /// one tile per step, exact everywhere, which RoadWalker follows like a road.
    ///
    /// ## What it reads, and on which thread
    ///
    /// Everything that asks the movement rule -- whether a step is legal, at what
    /// height -- happens once, while building, on the game loop, in slices. The answers
    /// are a byte per tile: which of the eight steps out of it are legal. That table is
    /// what makes the planner pure: a tile A* over it runs on a worker, so both the
    /// search and the refinement leave the game loop entirely, which the walk grid's
    /// design could not manage (it crosses each node with FastAStar on the main thread).
    ///
    /// Roads are preferred by cost, not by structure: a step onto open ground that is
    /// not road costs OffRoadPercent of a step onto road, and a step onto rough ground
    /// (forest floor, jungle, marsh: <see cref="Ground"/>) costs RoughPercent. Both
    /// percentages are baked into the cached intra-cluster costs, so changing either,
    /// or the ground rule, means rebuilding.
    ///
    /// What it does not know: anything placed after it was built, and any second
    /// height on a tile. One z per tile, nearest the ground, as in the walk grid; a
    /// bridge deck over a road is still the open problem it was.
    /// </summary>
    public sealed class HpaGrid
    {
        /// <summary>
        /// 2: the rough-ground bitset and percentage; 3: entrances split where the tiles
        /// along a border do not step to each other (both 2026-09-25). An older file is
        /// refused and rebuilt.
        /// </summary>
        public const int FileVersion = 3;

        /// <summary>Cluster size in tiles. Sixteen is what the design discussion settled on.</summary>
        public static int Pitch = 16;

        public const int MinPitch = 4;
        public const int MaxPitch = 64;

        /// <summary>
        /// An entrance no wider than this gets one portal, in the middle. A wider one
        /// gets portals about this far apart along it, including both ends.
        /// </summary>
        public static int PortalSpacing = 6;

        /// <summary>
        /// Cost of a step onto a tile that is not road, relative to 100 for one that is.
        ///
        /// 150 was the first guess and it beelined Britain to Minoc through the forest:
        /// the road there is 1.5x the cross-country walk, so at 150% they tied and the
        /// planner split the difference. At 300% a road up to three times the length of
        /// the way across country is still taken, which is what "on the road when it is
        /// at all convenient" comes to in practice.
        /// </summary>
        public static int OffRoadPercent = 300;

        /// <summary>
        /// Cost of a step onto rough ground -- forest floor, jungle, marsh, as
        /// <see cref="Ground"/> reads them -- relative to 100 for a step onto road. At a
        /// flat 300% for everything off road the carters cut the bends of the Britain
        /// roads through the woods; open grass at OffRoadPercent and the woods at twice
        /// that is what "prefer the meadow to the forest floor" comes to.
        /// </summary>
        public static int RoughPercent = 600;

        /// <summary>
        /// Ceiling on either percentage. A cached edge is a ushort, and the longest walk
        /// inside a 16-tile cluster is about 256 diagonal steps: 256 x 14 x 14 fits.
        /// </summary>
        public const int MaxPercent = 1400;

        public static int ClampPercent(int value)
        {
            return Math.Max(100, Math.Min(MaxPercent, value));
        }

        /// <summary>
        /// 100 is admissible A*; more is weighted A*, faster and a little longer. The
        /// heuristic is octile distance at the ROAD step cost, so off road -- where a
        /// step costs OffRoadPercent of that -- it is weak, and the search spreads.
        /// Measured Britain to Minoc: 100% expanded 134,144 nodes for 2,438 tiles, 150%
        /// expanded 85,241 for 2,464, 200% expanded 53,965 for 2,473. A percent longer
        /// for forty percent less search is the trade taken here.
        /// </summary>
        public static int HeuristicPercent = 150;

        /// <summary>Most abstract nodes an abstract search may close.</summary>
        public static int MaxExpansions = 2000000;

        /// <summary>
        /// Remember abstract routes by their first and last portal node, and offer them
        /// before searching. A commuter leaves the same cluster for the same cluster
        /// every day, so its second trip costs the insertion searches and the
        /// refinement and not the abstract A* -- which is where the milliseconds are.
        /// </summary>
        public static bool RouteMemory = true;

        /// <summary>
        /// Shortest trip, in tiles, the route memory is consulted for. A remembered route
        /// joins a seed portal to an exit portal and is priced with the day's insertion
        /// costs, but nothing checks it against a fresh search, and across a cluster or
        /// two the best remembered pair can be a long way round: 41 tiles remembered
        /// against 19 searched for a leg of the keep. A short search is a few hundred
        /// nodes anyway; the memory earns its keep on the commutes.
        /// </summary>
        public static int MemoryMinTiles = 64;

        /// <summary>Routes remembered before the memory is emptied and starts again.</summary>
        public static int MemoryCap = 50000;

        /// <summary>Build at boot when the planner is HPA* and no grid is on disk.</summary>
        public static bool AutoBuild = false;

        private static readonly int[] DX = { 0, 1, 1, 1, 0, -1, -1, -1 };
        private static readonly int[] DY = { -1, -1, 0, 1, 1, 1, 0, -1 };
        private static readonly string[] Compass = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };

        public readonly Map Map;

        /// <summary>Tiles covered, from (0,0). Both multiples of the pitch.</summary>
        public readonly int Width, Height;

        public readonly int BuiltPitch;
        public readonly int Cols, Rows;

        /// <summary>The OffRoadPercent and RoughPercent the cached costs were built with.</summary>
        public readonly int OffRoad, Rough;

        // -- per tile, y * Width + x ---------------------------------------------------

        // Height a mobile stands at on the tile.
        private sbyte[] m_Z;

        // Bit d set: a single step from this tile in direction d is legal under the
        // movement rule and lands on an owned tile within 8 z of that tile's height.
        private byte[] m_Step;

        // Bitsets: something can stand here; the land here is road; the ground here is
        // rough (forest floor, jungle, marsh).
        private byte[] m_Owned;
        private byte[] m_Road;
        private byte[] m_Rough;

        // -- portals --------------------------------------------------------------------

        // A portal is a pair of tiles either side of a cluster border: A in one cluster,
        // B one step east or south of it. Node 2p stands on A, node 2p + 1 on B.
        private int[] m_PortalTile;
        private byte[] m_PortalInfo;

        private const byte South = 1;
        private const byte AtoB = 2;
        private const byte BtoA = 4;
        private const byte OnRoad = 8;

        // Nodes in each cluster, as CSR.
        private int[] m_ClusterStart;
        private int[] m_ClusterNodes;

        // Intra-cluster edges out of each node: to another node on the same cluster's
        // rim, costing the shortest walk between their tiles inside the cluster.
        private int[] m_EdgeStart;
        private int[] m_EdgeTo;
        private ushort[] m_EdgeCost;

        private int[] m_Component;
        private int[] m_ComponentSize;
        private int[] m_ComponentRank;

        // -- route memory ------------------------------------------------------------------

        private sealed class Remembered
        {
            public int[] Nodes;
            public int Cost;
        }

        // Keyed on (first node, last node); guarded by its own lock because plans run on
        // several workers at once. Dies with the grid, so a rebuild starts it empty.
        private readonly Dictionary<long, Remembered> m_Memory = new Dictionary<long, Remembered>();
        private long m_MemoryHits, m_MemoryMisses;

        public int RememberedRoutes
        {
            get
            {
                lock (m_Memory)
                {
                    return m_Memory.Count;
                }
            }
        }

        public string DescribeMemory()
        {
            return String.Format("route memory: {0:N0} route(s) remembered, {1:N0} hit(s), {2:N0} miss(es){3}",
                RememberedRoutes, System.Threading.Interlocked.Read(ref m_MemoryHits),
                System.Threading.Interlocked.Read(ref m_MemoryMisses), RouteMemory ? "" : " (off)");
        }

        private static long MemoryKey(int first, int last)
        {
            return ((long)first << 32) | (uint)last;
        }

        public int Portals { get; private set; }
        public int Nodes { get { return Portals * 2; } }
        public int Edges { get; private set; }
        public int OwnedTiles { get; private set; }
        public int RoughTiles { get; private set; }
        public int RoadPortals { get; private set; }
        public int Components { get { return m_ComponentSize == null ? 0 : m_ComponentSize.Length; } }
        public int ClusterCount { get { return Cols * Rows; } }

        private HpaGrid(Map map, int width, int height, int pitch, int offRoad, int rough)
        {
            Map = map;
            BuiltPitch = pitch;
            Cols = width / pitch;
            Rows = height / pitch;
            Width = Cols * pitch;
            Height = Rows * pitch;
            OffRoad = offRoad;
            Rough = rough;
        }

        // -- tiles --------------------------------------------------------------------

        public bool InArea(int x, int y)
        {
            return x >= 0 && y >= 0 && x < Width && y < Height;
        }

        public int TileIndex(int x, int y)
        {
            return (y * Width) + x;
        }

        public int TileX(int i)
        {
            return i % Width;
        }

        public int TileY(int i)
        {
            return i / Width;
        }

        public Point3D TilePoint(int i)
        {
            return new Point3D(i % Width, i / Width, m_Z[i]);
        }

        private static bool Bit(byte[] set, int i)
        {
            return (set[i >> 3] & (1 << (i & 7))) != 0;
        }

        private static void SetBit(byte[] set, int i)
        {
            set[i >> 3] |= (byte)(1 << (i & 7));
        }

        public bool Owned(int i)
        {
            return Bit(m_Owned, i);
        }

        public bool IsRoad(int i)
        {
            return Bit(m_Road, i);
        }

        /// <summary>Forest floor, jungle or marsh under the tile (<see cref="Ground"/>).</summary>
        public bool IsRough(int i)
        {
            return Bit(m_Rough, i);
        }

        public int Z(int i)
        {
            return m_Z[i];
        }

        public byte Steps(int i)
        {
            return m_Step[i];
        }

        public bool CanStep(int i, int d)
        {
            return (m_Step[i] & (1 << d)) != 0;
        }

        public string DescribeSteps(int i)
        {
            var parts = new List<string>();

            for (var d = 0; d < 8; d++)
            {
                if (CanStep(i, d))
                {
                    parts.Add(Compass[d]);
                }
            }

            return parts.Count == 0 ? "none" : String.Join(" ", parts);
        }

        /// <summary>
        /// Cost of a step in direction d onto a tile: 10 straight, 14 diagonal on road;
        /// OffRoad percent of that on open ground, Rough percent on forest floor or marsh.
        /// </summary>
        public int StepCost(int d, int into)
        {
            var c = (d & 1) == 0 ? 10 : 14;

            if (IsRoad(into))
            {
                return c;
            }

            return c * (IsRough(into) ? Rough : OffRoad) / 100;
        }

        /// <summary>
        /// The tile to plan from for a point: its own if something stands there at about
        /// that height, else the nearest owned tile within two -- because a mobile can be
        /// on a tile the build found unstandable (a doorway, a deck edge) and still need
        /// to plan.
        /// </summary>
        public int TileAt(Point3D p)
        {
            if (!InArea(p.X, p.Y))
            {
                return -1;
            }

            var own = TileIndex(p.X, p.Y);

            if (Owned(own) && Math.Abs(m_Z[own] - p.Z) <= 20)
            {
                return own;
            }

            var best = -1;
            var bestScore = Int32.MaxValue;

            for (var r = 1; r <= 2 && best < 0; r++)
            {
                for (var dy = -r; dy <= r; dy++)
                {
                    for (var dx = -r; dx <= r; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !InArea(p.X + dx, p.Y + dy))
                        {
                            continue;
                        }

                        var i = TileIndex(p.X + dx, p.Y + dy);

                        if (!Owned(i))
                        {
                            continue;
                        }

                        var dz = Math.Abs(m_Z[i] - p.Z);

                        if (dz > 20)
                        {
                            continue;
                        }

                        var score = (r * 4) + dz;

                        if (score < bestScore)
                        {
                            bestScore = score;
                            best = i;
                        }
                    }
                }
            }

            return best;
        }

        // -- clusters -----------------------------------------------------------------

        public int ClusterAt(int x, int y)
        {
            return ((y / BuiltPitch) * Cols) + (x / BuiltPitch);
        }

        public int ClusterOfTile(int i)
        {
            return ClusterAt(i % Width, i / Width);
        }

        public int NodesIn(int cluster)
        {
            return cluster < 0 ? 0 : m_ClusterStart[cluster + 1] - m_ClusterStart[cluster];
        }

        public int NodeIn(int cluster, int k)
        {
            return m_ClusterNodes[m_ClusterStart[cluster] + k];
        }

        // -- portals and nodes --------------------------------------------------------

        public int PortalTileA(int p)
        {
            return m_PortalTile[p];
        }

        public int PortalTileB(int p)
        {
            return m_PortalTile[p] + ((m_PortalInfo[p] & South) != 0 ? Width : 1);
        }

        public bool IsRoadPortal(int p)
        {
            return (m_PortalInfo[p] & OnRoad) != 0;
        }

        /// <summary>The tile a node stands on: A for an even node, B for an odd one.</summary>
        public int NodeTile(int n)
        {
            return (n & 1) == 0 ? PortalTileA(n >> 1) : PortalTileB(n >> 1);
        }

        public int NodeCluster(int n)
        {
            return ClusterOfTile(NodeTile(n));
        }

        /// <summary>The node on the other side of the same portal.</summary>
        public static int Twin(int n)
        {
            return n ^ 1;
        }

        /// <summary>Is the single step from this node's tile to its twin's legal?</summary>
        public bool CanCross(int n)
        {
            var f = m_PortalInfo[n >> 1];

            return (n & 1) == 0 ? (f & AtoB) != 0 : (f & BtoA) != 0;
        }

        public int CrossCost(int n)
        {
            return StepCost(0, NodeTile(Twin(n)));
        }

        public int Degree(int n)
        {
            return m_EdgeStart[n + 1] - m_EdgeStart[n];
        }

        public int EdgeTarget(int n, int i)
        {
            return m_EdgeTo[m_EdgeStart[n] + i];
        }

        public int EdgeCost(int n, int i)
        {
            return m_EdgeCost[m_EdgeStart[n] + i];
        }

        public int Component(int n)
        {
            return n < 0 || n >= Nodes ? -1 : m_Component[n];
        }

        /// <summary>0 for the largest connected piece of the abstract graph, 1 for the next, and so on.</summary>
        public int ComponentRank(int component)
        {
            return component < 0 ? Int32.MaxValue : m_ComponentRank[component];
        }

        /// <summary>Portal nodes on a piece of the abstract graph; 0 for no piece.</summary>
        public int PieceSize(int component)
        {
            return component < 0 || m_ComponentSize == null || component >= m_ComponentSize.Length ? 0 : m_ComponentSize[component];
        }

        public string Describe()
        {
            var largest = 0;

            if (m_ComponentSize != null)
            {
                foreach (var s in m_ComponentSize)
                {
                    largest = Math.Max(largest, s);
                }
            }

            return String.Format(
                "{0} HPA* grid: {1} x {2} clusters at pitch {3}, {4:N0} walkable tiles ({13:N0} rough), {5:N0} portals ({6:N0} on roads), " +
                "{7:N0} nodes, {8:N0} intra-edges, {9:N0} pieces; largest {10:N0} nodes = {11:F1}%; off-road {12}%, rough {14}%",
                Map, Cols, Rows, BuiltPitch, OwnedTiles, Portals, RoadPortals, Nodes, Edges, Components, largest,
                Nodes == 0 ? 0.0 : 100.0 * largest / Nodes, OffRoad, RoughTiles, Rough);
        }

        // -- local search: one cluster, tile by tile -----------------------------------

        private sealed class Local
        {
            public int[] G, Parent, Stamp;
            public int Gen;
            public readonly RoadNetwork.LongHeap Heap = new RoadNetwork.LongHeap();
        }

        [ThreadStatic]
        private static Local t_Local;

        /// <summary>
        /// The piece of the map a tile stands on: the component of any portal the
        /// cluster-local search reaches from it, or -1 for a tile no portal reaches -- a
        /// pocket in the hills, or a room shut in. One cluster search, on any thread.
        ///
        /// This is the question to ask before sending anyone anywhere. The field hands
        /// picked spots by "does the grid own the tile", and the grid owns every tile of
        /// a ledge you cannot climb to: Route then refused the leg as "another landmass",
        /// the tile pathfinder agreed, and the hand walked at the ledge for a minute.
        /// </summary>
        public int PieceOf(int tile)
        {
            if (tile < 0 || tile >= Width * Height || !Owned(tile))
            {
                return -1;
            }

            var c = ClusterOfTile(tile);
            var local = AcquireLocal();
            var expansions = 0;

            LocalSearch(local, tile, c, false, -1, null, ref expansions);

            for (int k = 0, n = NodesIn(c); k < n; k++)
            {
                var node = NodeIn(c, k);

                if (LocalDist(local, NodeTile(node), c) != Int32.MaxValue)
                {
                    return m_Component[node];
                }
            }

            return -1;
        }

        /// <summary>True when the two tiles stand on one piece of the map, as far as the grid knows.</summary>
        public bool SamePiece(Point3D a, Point3D b)
        {
            var pa = PieceOf(TileAt(a));

            return pa >= 0 && pa == PieceOf(TileAt(b));
        }

        private Local AcquireLocal()
        {
            var s = t_Local;
            var n = BuiltPitch * BuiltPitch;

            if (s == null || s.G.Length != n)
            {
                s = new Local { G = new int[n], Parent = new int[n], Stamp = new int[n] };
                t_Local = s;
            }

            return s;
        }

        /// <summary>
        /// Every search gets its own generation, so the stamps of the last one read as
        /// untouched. Local indices are cluster-relative, so two searches in a row --
        /// even in different clusters -- share every index; the first cut of this
        /// stamped once per batch and every search after the first in a cluster read
        /// the previous search's distances as its own, which put nonsense in the cache.
        /// </summary>
        private static void NextGeneration(Local s)
        {
            if (++s.Gen >= (Int32.MaxValue / 2) - 1)
            {
                Array.Clear(s.Stamp, 0, s.Stamp.Length);
                s.Gen = 1;
            }

            s.Heap.Clear();
        }

        private int LocalIndex(int tile, int cluster)
        {
            var P = BuiltPitch;
            int x0 = (cluster % Cols) * P, y0 = (cluster / Cols) * P;
            int lx = (tile % Width) - x0, ly = (tile / Width) - y0;

            return lx < 0 || ly < 0 || lx >= P || ly >= P ? -1 : (ly * P) + lx;
        }

        private int LocalHeuristic(int a, int b)
        {
            if (b < 0)
            {
                return 0;
            }

            var P = BuiltPitch;
            var dx = Math.Abs((a % P) - (b % P));
            var dy = Math.Abs((a / P) - (b / P));

            // Octile at the cheapest step cost there is, scaled by the weight.
            return ((10 * Math.Max(dx, dy)) + (4 * Math.Min(dx, dy))) * HeuristicPercent / 100;
        }

        /// <summary>
        /// Dijkstra (no target) or A* (with one) over the tiles of one cluster, never
        /// leaving it. Forward finds distances FROM <paramref name="from"/>; reverse finds
        /// distances TO it, following the step table backwards, which is what the goal
        /// end of a plan needs. Returns whether the target was reached.
        /// </summary>
        private bool LocalSearch(Local s, int from, int cluster, bool reverse, int target, HashSet<int> banned,
            ref int expansions)
        {
            var P = BuiltPitch;
            int x0 = (cluster % Cols) * P, y0 = (cluster / Cols) * P;

            NextGeneration(s);

            var open = s.Gen * 2;
            var closed = open + 1;

            var f0 = LocalIndex(from, cluster);
            var t0 = target < 0 ? -1 : LocalIndex(target, cluster);

            if (f0 < 0 || (target >= 0 && t0 < 0))
            {
                return false;
            }

            s.Stamp[f0] = open;
            s.G[f0] = 0;
            s.Parent[f0] = -1;
            s.Heap.Push(((long)LocalHeuristic(f0, t0) << 32) | (uint)f0);

            while (s.Heap.Count > 0)
            {
                var v = (int)(s.Heap.Pop() & 0xFFFFFFFF);

                if (s.Stamp[v] == closed)
                {
                    continue;
                }

                s.Stamp[v] = closed;
                expansions++;

                if (v == t0)
                {
                    return true;
                }

                int lx = v % P, ly = v / P;
                var tile = ((y0 + ly) * Width) + x0 + lx;
                var g = s.G[v];

                for (var d = 0; d < 8; d++)
                {
                    int nx, ny;

                    if (reverse)
                    {
                        nx = lx - DX[d];
                        ny = ly - DY[d];
                    }
                    else
                    {
                        nx = lx + DX[d];
                        ny = ly + DY[d];
                    }

                    if (nx < 0 || ny < 0 || nx >= P || ny >= P)
                    {
                        continue;
                    }

                    var w = (ny * P) + nx;

                    if (s.Stamp[w] == closed)
                    {
                        continue;
                    }

                    var ntile = ((y0 + ny) * Width) + x0 + nx;
                    int cost;

                    // A tile the walker found it could not take. The cached costs cannot
                    // know about it, but every search run at plan time can go round it.
                    if (banned != null && banned.Contains(ntile))
                    {
                        continue;
                    }

                    if (reverse)
                    {
                        // The neighbour is a predecessor if IT can step in direction d, which
                        // lands here; the step is charged on the tile entered, this one.
                        if (!Owned(ntile) || !CanStep(ntile, d))
                        {
                            continue;
                        }

                        cost = g + StepCost(d, tile);
                    }
                    else
                    {
                        if (!CanStep(tile, d))
                        {
                            continue;
                        }

                        cost = g + StepCost(d, ntile);
                    }

                    if (s.Stamp[w] != open || cost < s.G[w])
                    {
                        s.Stamp[w] = open;
                        s.G[w] = cost;
                        s.Parent[w] = v;
                        s.Heap.Push(((long)(cost + LocalHeuristic(w, t0)) << 32) | (uint)w);
                    }
                }
            }

            return target < 0;
        }

        /// <summary>Distance found by the last LocalSearch on this scratch, or MaxValue.</summary>
        private int LocalDist(Local s, int tile, int cluster)
        {
            var i = LocalIndex(tile, cluster);

            if (i < 0)
            {
                return Int32.MaxValue;
            }

            var closed = (s.Gen * 2) + 1;

            return s.Stamp[i] == closed ? s.G[i] : Int32.MaxValue;
        }

        /// <summary>Tiles from one to the other inside a cluster, inclusive, or null.</summary>
        public List<int> LocalPath(int from, int to, int cluster, HashSet<int> banned, ref int expansions)
        {
            if (from == to)
            {
                return new List<int> { from };
            }

            var s = AcquireLocal();

            if (!LocalSearch(s, from, cluster, false, to, banned, ref expansions))
            {
                return null;
            }

            var P = BuiltPitch;
            int x0 = (cluster % Cols) * P, y0 = (cluster / Cols) * P;
            var path = new List<int>();

            for (var v = LocalIndex(to, cluster); v >= 0; v = s.Parent[v])
            {
                path.Add(((y0 + (v / P)) * Width) + x0 + (v % P));
            }

            path.Reverse();

            return path;
        }

        // -- abstract search ------------------------------------------------------------

        private sealed class Scratch
        {
            public int[] G, Parent, Stamp;
            public int Gen;
            public readonly RoadNetwork.LongHeap Heap = new RoadNetwork.LongHeap();
        }

        [ThreadStatic]
        private static Scratch t_Scratch;

        private Scratch Acquire()
        {
            var s = t_Scratch;

            if (s == null || s.G.Length != Nodes)
            {
                s = new Scratch { G = new int[Nodes], Parent = new int[Nodes], Stamp = new int[Nodes] };
                t_Scratch = s;
            }

            if (++s.Gen >= (Int32.MaxValue / 2) - 1)
            {
                Array.Clear(s.Stamp, 0, s.Stamp.Length);
                s.Gen = 1;
            }

            s.Heap.Clear();

            return s;
        }

        private int Heuristic(int tile, int goal)
        {
            var dx = Math.Abs((tile % Width) - (goal % Width));
            var dy = Math.Abs((tile / Width) - (goal / Width));

            return ((10 * Math.Max(dx, dy)) + (4 * Math.Min(dx, dy))) * HeuristicPercent / 100;
        }

        /// <summary>The tiles among a walker's closures, as tile indices; null if none.</summary>
        public static HashSet<int> BannedTiles(HashSet<long> closures)
        {
            HashSet<int> tiles = null;

            if (closures != null)
            {
                foreach (var key in closures)
                {
                    if (Closure.Kind(key) == Closure.TileKind)
                    {
                        (tiles ?? (tiles = new HashSet<int>())).Add(Closure.Value(key));
                    }
                }
            }

            return tiles;
        }

        /// <summary>Closed to the search: named as a closure, or standing on a closed tile.</summary>
        private bool Banned(HashSet<long> closures, HashSet<int> tiles, int node)
        {
            if (closures == null || closures.Count == 0)
            {
                return false;
            }

            return closures.Contains(Closure.Node(node)) || (tiles != null && tiles.Contains(NodeTile(node)));
        }

        /// <summary>
        /// The abstract route between two tiles: the portal nodes to pass through, in
        /// order, or an empty list when the goal is reached inside the start's own
        /// cluster without one. Start and goal are inserted into the graph the HPA* way,
        /// with a local search to every portal of their cluster.
        /// </summary>
        public bool Route(int s, int t, HashSet<long> closures, out List<int> nodes, out int expansions,
            out int localExpansions, out bool remembered, out string failure)
        {
            nodes = null;
            expansions = 0;
            localExpansions = 0;
            remembered = false;
            failure = null;

            var cs = ClusterOfTile(s);
            var ct = ClusterOfTile(t);
            var tiles = BannedTiles(closures);

            var local = AcquireLocal();

            // Out from the start to every portal of its cluster.
            LocalSearch(local, s, cs, false, -1, tiles, ref localExpansions);

            var seeds = new List<KeyValuePair<int, int>>();

            for (int k = 0, n = NodesIn(cs); k < n; k++)
            {
                var node = NodeIn(cs, k);
                var d = LocalDist(local, NodeTile(node), cs);

                if (d != Int32.MaxValue && !Banned(closures, tiles, node))
                {
                    seeds.Add(new KeyValuePair<int, int>(node, d));
                }
            }

            var direct = cs == ct ? LocalDist(local, t, ct) : Int32.MaxValue;

            // Back from the goal to every portal of its cluster.
            LocalSearch(local, t, ct, true, -1, tiles, ref localExpansions);

            var exits = new Dictionary<int, int>();

            for (int k = 0, n = NodesIn(ct); k < n; k++)
            {
                var node = NodeIn(ct, k);
                var d = LocalDist(local, NodeTile(node), ct);

                if (d != Int32.MaxValue && !Banned(closures, tiles, node))
                {
                    exits[node] = d;
                }
            }

            if (direct == Int32.MaxValue)
            {
                if (seeds.Count == 0)
                {
                    failure = "no portal can be reached from the start's cluster";
                    return false;
                }

                if (exits.Count == 0)
                {
                    failure = "no portal reaches the goal in its cluster";
                    return false;
                }

                // A lookup before a search: two pieces of the abstract graph that share
                // no component are not joined by land, and Moonglow is refused at once.
                var joined = false;

                foreach (var seed in seeds)
                {
                    foreach (var exit in exits)
                    {
                        if (m_Component[seed.Key] == m_Component[exit.Key])
                        {
                            joined = true;
                            break;
                        }
                    }

                    if (joined)
                    {
                        break;
                    }
                }

                if (!joined)
                {
                    failure = "the goal cannot be reached on foot from here -- another landmass, or shut in";
                    return false;
                }
            }

            var best = direct;
            var bestNode = -1;

            // A remembered route between any of these seeds and any of these exits is
            // offered first: the route the NPC took last time, priced with today's
            // insertion costs. Never with closures, which the memory knows nothing of.
            var unclosed = closures == null || closures.Count == 0;
            var far = Math.Max(Math.Abs(TileX(s) - TileX(t)), Math.Abs(TileY(s) - TileY(t))) >= MemoryMinTiles;

            if (RouteMemory && unclosed && far && seeds.Count > 0 && exits.Count > 0)
            {
                Remembered pick = null;

                lock (m_Memory)
                {
                    if (m_Memory.Count > 0)
                    {
                        foreach (var seed in seeds)
                        {
                            foreach (var exit in exits)
                            {
                                Remembered r;

                                if (m_Memory.TryGetValue(MemoryKey(seed.Key, exit.Key), out r) &&
                                    seed.Value + r.Cost + exit.Value < best)
                                {
                                    best = seed.Value + r.Cost + exit.Value;
                                    pick = r;
                                }
                            }
                        }
                    }
                }

                if (pick != null)
                {
                    System.Threading.Interlocked.Increment(ref m_MemoryHits);
                    nodes = new List<int>(pick.Nodes);
                    remembered = true;
                    return true;
                }

                System.Threading.Interlocked.Increment(ref m_MemoryMisses);
            }

            var sc = Acquire();
            var open = sc.Gen * 2;
            var closed = open + 1;

            foreach (var seed in seeds)
            {
                sc.Stamp[seed.Key] = open;
                sc.G[seed.Key] = seed.Value;
                sc.Parent[seed.Key] = -1;
                sc.Heap.Push(((long)(seed.Value + Heuristic(NodeTile(seed.Key), t)) << 32) | (uint)seed.Key);
            }

            while (sc.Heap.Count > 0)
            {
                var v = sc.Heap.Pop();
                var f = (int)(v >> 32);
                var n = (int)(v & 0xFFFFFFFF);

                if (sc.Stamp[n] == closed)
                {
                    continue;
                }

                if (f >= best)
                {
                    break;
                }

                sc.Stamp[n] = closed;

                if (++expansions > MaxExpansions)
                {
                    failure = String.Format("abstract search exceeded {0} nodes", MaxExpansions);
                    return false;
                }

                var g = sc.G[n];

                int exit;

                if (exits.TryGetValue(n, out exit) && g + exit < best)
                {
                    best = g + exit;
                    bestNode = n;
                }

                for (int i = 0, k = Degree(n); i < k; i++)
                {
                    var m = EdgeTarget(n, i);

                    if (sc.Stamp[m] == closed || Banned(closures, tiles, m))
                    {
                        continue;
                    }

                    var cost = g + EdgeCost(n, i);

                    if (sc.Stamp[m] != open || cost < sc.G[m])
                    {
                        sc.Stamp[m] = open;
                        sc.G[m] = cost;
                        sc.Parent[m] = n;
                        sc.Heap.Push(((long)(cost + Heuristic(NodeTile(m), t)) << 32) | (uint)m);
                    }
                }

                if (CanCross(n))
                {
                    var m = Twin(n);

                    if (sc.Stamp[m] != closed && !Banned(closures, tiles, m))
                    {
                        var cost = g + CrossCost(n);

                        if (sc.Stamp[m] != open || cost < sc.G[m])
                        {
                            sc.Stamp[m] = open;
                            sc.G[m] = cost;
                            sc.Parent[m] = n;
                            sc.Heap.Push(((long)(cost + Heuristic(NodeTile(m), t)) << 32) | (uint)m);
                        }
                    }
                }
            }

            if (best == Int32.MaxValue)
            {
                failure = String.Format("no route through the abstract graph ({0} nodes searched)", expansions);
                return false;
            }

            nodes = new List<int>();

            for (var n = bestNode; n >= 0; n = sc.Parent[n])
            {
                nodes.Add(n);
            }

            nodes.Reverse();

            if (RouteMemory && unclosed && nodes.Count > 0)
            {
                // The abstract cost alone: what was searched between the first node and
                // the last, without today's walk to the first or from the last.
                var seedCost = Int32.MaxValue;

                foreach (var seed in seeds)
                {
                    if (seed.Key == nodes[0])
                    {
                        seedCost = seed.Value;
                        break;
                    }
                }

                if (seedCost != Int32.MaxValue)
                {
                    var r = new Remembered { Nodes = nodes.ToArray(), Cost = sc.G[bestNode] - seedCost };

                    lock (m_Memory)
                    {
                        if (m_Memory.Count >= MemoryCap)
                        {
                            m_Memory.Clear();
                        }

                        m_Memory[MemoryKey(nodes[0], bestNode)] = r;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// The tile-by-tile track for an abstract route: a local search for each edge
        /// that is not simply the step across a portal. <paramref name="nodeOf"/> says
        /// which portal node each tile is, or -1. On failure -- a cached edge whose only
        /// walk crosses a closed tile -- <paramref name="failedAt"/> is the index in
        /// <paramref name="nodes"/> of the node that could not be reached, or the count
        /// for the final leg to the goal, so the caller can close it and search again.
        /// </summary>
        public List<int> Refine(int s, int t, List<int> nodes, HashSet<long> closures, out List<int> nodeOf,
            out int failedAt, ref int expansions)
        {
            var banned = BannedTiles(closures);
            var tiles = new List<int> { s };

            nodeOf = new List<int> { -1 };
            failedAt = -1;

            var cur = s;
            var prev = -1;

            for (var i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                var target = NodeTile(n);

                if (prev >= 0 && Twin(prev) == n)
                {
                    tiles.Add(target);
                    nodeOf.Add(n);
                }
                else if (target != cur)
                {
                    var seg = LocalPath(cur, target, ClusterOfTile(cur), banned, ref expansions);

                    if (seg == null)
                    {
                        failedAt = i;
                        return null;
                    }

                    for (var k = 1; k < seg.Count; k++)
                    {
                        tiles.Add(seg[k]);
                        nodeOf.Add(k == seg.Count - 1 ? n : -1);
                    }
                }
                else
                {
                    nodeOf[nodeOf.Count - 1] = n;
                }

                cur = target;
                prev = n;
            }

            if (cur != t)
            {
                var seg = LocalPath(cur, t, ClusterOfTile(cur), banned, ref expansions);

                if (seg == null)
                {
                    failedAt = nodes.Count;
                    return null;
                }

                for (var k = 1; k < seg.Count; k++)
                {
                    tiles.Add(seg[k]);
                    nodeOf.Add(-1);
                }
            }

            return tiles;
        }

        // -- assembly: portals and cached costs, pure over the step table -----------------

        /// <summary>Everything after the step table: any thread.</summary>
        private void Assemble(Action<string> log)
        {
            var sw = Stopwatch.StartNew();
            var tiles = new List<int>();
            var infos = new List<byte>();

            var owned = 0;

            for (var i = 0; i < Width * Height; i++)
            {
                if (Owned(i))
                {
                    owned++;
                }
            }

            OwnedTiles = owned;

            var open = new bool[BuiltPitch];
            var road = new bool[BuiltPitch];
            var picks = new List<int>();

            for (var cy = 0; cy < Rows; cy++)
            {
                for (var cx = 0; cx < Cols; cx++)
                {
                    if (cx + 1 < Cols)
                    {
                        Side(cx, cy, false, open, road, picks, tiles, infos);
                    }

                    if (cy + 1 < Rows)
                    {
                        Side(cx, cy, true, open, road, picks, tiles, infos);
                    }
                }
            }

            Portals = tiles.Count;
            m_PortalTile = tiles.ToArray();
            m_PortalInfo = infos.ToArray();

            var roads = 0;

            for (var p = 0; p < Portals; p++)
            {
                if (IsRoadPortal(p))
                {
                    roads++;
                }
            }

            RoadPortals = roads;

            log(String.Format("portals: {0:N0} ({1:N0} on roads) in {2:F1}s", Portals, RoadPortals, sw.Elapsed.TotalSeconds));

            BuildClusters();
            BuildEdges();

            log(String.Format("intra-edges: {0:N0} in {1:F1}s", Edges, sw.Elapsed.TotalSeconds));

            Analyse();

            log(String.Format("pieces: {0:N0} in {1:F1}s", Components, sw.Elapsed.TotalSeconds));
        }

        /// <summary>
        /// Whether crossings k-1 and k of a side belong to one entrance: the two tiles
        /// on each side of the border step to each other along it. A run of legal
        /// crossings along a border is not one entrance when it is a cave floor at z 0
        /// and a ledge at z 60 side by side: a portal in the middle of such a run cannot
        /// be reached from the tiles at the other height, which are left with a legal
        /// crossing and nothing to aim at. Ogden the miner stood on (2575,487,60) at
        /// the Minoc mines for nine shard hours that way, "no portal can be reached from
        /// the start's cluster", 365 stalls (2026-09-25).
        /// </summary>
        private bool Joined(bool south, int x0, int y0, int k)
        {
            var P = BuiltPitch;
            var a0 = south ? TileIndex(x0 + k - 1, y0 + P - 1) : TileIndex(x0 + P - 1, y0 + k - 1);
            var a1 = south ? TileIndex(x0 + k, y0 + P - 1) : TileIndex(x0 + P - 1, y0 + k);
            var b0 = south ? a0 + Width : a0 + 1;
            var b1 = south ? a1 + Width : a1 + 1;

            // Along a south border the run goes east; along an east border, south.
            var fwd = south ? 2 : 4;
            var back = south ? 6 : 0;

            return (CanStep(a0, fwd) || CanStep(a1, back)) && (CanStep(b0, fwd) || CanStep(b1, back));
        }

        /// <summary>
        /// Portals along one side of a cluster: its east border, or its south one. The
        /// other two sides belong to the neighbours, so every border is scanned once.
        /// </summary>
        private void Side(int cx, int cy, bool south, bool[] open, bool[] road, List<int> picks, List<int> tiles,
            List<byte> infos)
        {
            var P = BuiltPitch;
            int x0 = cx * P, y0 = cy * P;
            var dAB = south ? 4 : 2;
            var dBA = south ? 0 : 6;

            for (var k = 0; k < P; k++)
            {
                var a = south ? TileIndex(x0 + k, y0 + P - 1) : TileIndex(x0 + P - 1, y0 + k);
                var b = south ? a + Width : a + 1;

                // Joined if the step is legal in EITHER direction, as the walk grid
                // treats a one-way drop: a ledge you can hop down should still be an
                // entrance. The portal records which ways it can be crossed.
                open[k] = Owned(a) && Owned(b) && (CanStep(a, dAB) || CanStep(b, dBA));
                road[k] = open[k] && (IsRoad(a) || IsRoad(b));
            }

            var at = 0;

            while (at < P)
            {
                if (!open[at])
                {
                    at++;
                    continue;
                }

                var k0 = at;

                while (at < P && open[at] && (at == k0 || Joined(south, x0, y0, at)))
                {
                    at++;
                }

                var k1 = at - 1;
                var length = k1 - k0 + 1;

                picks.Clear();

                if (length <= PortalSpacing)
                {
                    picks.Add((k0 + k1) / 2);
                }
                else
                {
                    // Both ends and a spread between, about PortalSpacing apart. The
                    // paper puts two at the ends of a wide entrance; more along it keeps a
                    // route across open country from bending to a corner every cluster.
                    var count = Math.Max(2, (int)Math.Round((double)length / PortalSpacing) + 1);

                    for (var i = 0; i < count; i++)
                    {
                        picks.Add(k0 + (int)Math.Round((length - 1) * (double)i / (count - 1)));
                    }
                }

                // A portal on every run of road that crosses this border, so a route
                // that wants the road has a crossing ON it to aim at rather than the
                // nearest end of a wide entrance the road happens to be part of.
                var j = k0;

                while (j <= k1)
                {
                    if (!road[j])
                    {
                        j++;
                        continue;
                    }

                    var r0 = j;

                    while (j <= k1 && road[j])
                    {
                        j++;
                    }

                    var mid = (r0 + j - 1) / 2;

                    if (!picks.Contains(mid))
                    {
                        picks.Add(mid);
                    }
                }

                picks.Sort();

                foreach (var k in picks)
                {
                    var a = south ? TileIndex(x0 + k, y0 + P - 1) : TileIndex(x0 + P - 1, y0 + k);
                    var b = south ? a + Width : a + 1;

                    byte info = south ? South : (byte)0;

                    if (CanStep(a, dAB))
                    {
                        info |= AtoB;
                    }

                    if (CanStep(b, dBA))
                    {
                        info |= BtoA;
                    }

                    if (road[k])
                    {
                        info |= OnRoad;
                    }

                    tiles.Add(a);
                    infos.Add(info);
                }
            }
        }

        private void BuildClusters()
        {
            var count = new int[ClusterCount + 1];

            for (var p = 0; p < Portals; p++)
            {
                count[ClusterOfTile(PortalTileA(p)) + 1]++;
                count[ClusterOfTile(PortalTileB(p)) + 1]++;
            }

            m_ClusterStart = new int[ClusterCount + 1];

            for (var c = 0; c < ClusterCount; c++)
            {
                m_ClusterStart[c + 1] = m_ClusterStart[c] + count[c + 1];
            }

            m_ClusterNodes = new int[m_ClusterStart[ClusterCount]];

            var fill = new int[ClusterCount];

            for (var p = 0; p < Portals; p++)
            {
                var ca = ClusterOfTile(PortalTileA(p));
                var cb = ClusterOfTile(PortalTileB(p));

                m_ClusterNodes[m_ClusterStart[ca] + fill[ca]++] = 2 * p;
                m_ClusterNodes[m_ClusterStart[cb] + fill[cb]++] = (2 * p) + 1;
            }
        }

        /// <summary>
        /// The cached costs: one local Dijkstra per node, inside its cluster, read off
        /// at every other node of the cluster. Clusters are independent, so this runs
        /// across all cores; each pool thread has its own scratch.
        /// </summary>
        private void BuildEdges()
        {
            var to = new int[Nodes][];
            var cost = new ushort[Nodes][];

            Parallel.For(0, ClusterCount, c =>
            {
                var n = NodesIn(c);

                if (n == 0)
                {
                    return;
                }

                var s = AcquireLocal();
                var tos = new List<int>();
                var costs = new List<ushort>();
                var exp = 0;

                for (var i = 0; i < n; i++)
                {
                    var a = NodeIn(c, i);

                    LocalSearch(s, NodeTile(a), c, false, -1, null, ref exp);

                    tos.Clear();
                    costs.Clear();

                    for (var j = 0; j < n; j++)
                    {
                        if (j == i)
                        {
                            continue;
                        }

                        var b = NodeIn(c, j);
                        var d = LocalDist(s, NodeTile(b), c);

                        if (d == Int32.MaxValue)
                        {
                            continue;
                        }

                        tos.Add(b);
                        costs.Add((ushort)Math.Min(d, UInt16.MaxValue));
                    }

                    to[a] = tos.ToArray();
                    cost[a] = costs.ToArray();
                }
            });

            m_EdgeStart = new int[Nodes + 1];

            for (var n = 0; n < Nodes; n++)
            {
                m_EdgeStart[n + 1] = m_EdgeStart[n] + (to[n] == null ? 0 : to[n].Length);
            }

            Edges = m_EdgeStart[Nodes];
            m_EdgeTo = new int[Edges];
            m_EdgeCost = new ushort[Edges];

            for (var n = 0; n < Nodes; n++)
            {
                if (to[n] == null)
                {
                    continue;
                }

                Array.Copy(to[n], 0, m_EdgeTo, m_EdgeStart[n], to[n].Length);
                Array.Copy(cost[n], 0, m_EdgeCost, m_EdgeStart[n], cost[n].Length);
            }
        }

        /// <summary>Connected pieces of the abstract graph, over edges in either direction.</summary>
        private void Analyse()
        {
            var parent = new int[Nodes];

            for (var n = 0; n < Nodes; n++)
            {
                parent[n] = n;
            }

            for (var n = 0; n < Nodes; n++)
            {
                for (int i = 0, k = Degree(n); i < k; i++)
                {
                    Union(parent, n, EdgeTarget(n, i));
                }

                if (CanCross(n))
                {
                    Union(parent, n, Twin(n));
                }
            }

            var label = new Dictionary<int, int>();
            var sizes = new List<int>();

            m_Component = new int[Nodes];

            for (var n = 0; n < Nodes; n++)
            {
                var root = Find(parent, n);
                int id;

                if (!label.TryGetValue(root, out id))
                {
                    label[root] = id = sizes.Count;
                    sizes.Add(0);
                }

                m_Component[n] = id;
                sizes[id]++;
            }

            m_ComponentSize = sizes.ToArray();

            var order = new int[m_ComponentSize.Length];

            for (var i = 0; i < order.Length; i++)
            {
                order[i] = i;
            }

            Array.Sort(order, (a, b) => m_ComponentSize[b].CompareTo(m_ComponentSize[a]));

            m_ComponentRank = new int[order.Length];

            for (var i = 0; i < order.Length; i++)
            {
                m_ComponentRank[order[i]] = i;
            }
        }

        private static void Union(int[] parent, int a, int b)
        {
            a = Find(parent, a);
            b = Find(parent, b);

            if (a != b)
            {
                parent[a] = b;
            }
        }

        private static int Find(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        // -- registry and persistence ----------------------------------------------------

        private static readonly Dictionary<Map, HpaGrid> m_Grids = new Dictionary<Map, HpaGrid>();

        public static void Initialize()
        {
            // Load before any worker can ask, when this is the planner in use. Otherwise
            // leave the seventy-odd megabytes on disk until somebody asks for them.
            EventSink.ServerStarted += () =>
            {
                if (JourneyPlanners.Default != JourneyPlanners.Hpa)
                {
                    return;
                }

                if (Get(Map.Felucca) != null || !AutoBuild)
                {
                    return;
                }

                // A fresh deployment with the planner set to hpa and nothing on disk:
                // build now, sliced, rather than refuse every plan until somebody types
                // `walk hpa build`. The routine NPCs fall back to the road planner's own
                // fallbacks until it lands, about a minute and a quarter.
                Console.WriteLine("HpaGrid: no grid on disk and Pathing.HpaAutoBuild is on -- " +
                    Builder.Start(Map.Felucca, PathLab.NetWidth, line => Console.WriteLine("HpaGrid: {0}", line), g => { }));
            };
        }

        public static string FileFor(Map map)
        {
            // Cache, not Saves: a world save deletes whatever in Saves is not world data.
            return System.IO.Path.Combine(Core.BaseDirectory, "Cache", "Pathing", "hpa-" + map.Name + ".bin");
        }

        /// <summary>The grid for a map, loaded from disk on first use; null if never built. Any thread.</summary>
        public static HpaGrid Get(Map map)
        {
            if (map == null || map == Map.Internal)
            {
                return null;
            }

            lock (m_Grids)
            {
                HpaGrid grid;

                if (m_Grids.TryGetValue(map, out grid))
                {
                    return grid;
                }

                grid = Load(map);

                if (grid != null)
                {
                    m_Grids[map] = grid;
                }

                return grid;
            }
        }

        private static void Publish(HpaGrid grid)
        {
            lock (m_Grids)
            {
                m_Grids[grid.Map] = grid;
            }
        }

        private static string Signature()
        {
            return RoadGraph.RuleSignature() + "|" + Ground.Signature();
        }

        private void Save()
        {
            var path = FileFor(Map);

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));

            using (var file = File.Create(path))
            {
                var head = new BinaryWriter(file);

                head.Write(FileVersion);
                head.Write(Map.Name);
                head.Write(Signature());
                head.Write(Width);
                head.Write(Height);
                head.Write(BuiltPitch);
                head.Write(PortalSpacing);
                head.Write(OffRoad);
                head.Write(Rough);
                head.Write(OwnedTiles);
                head.Write(RoughTiles);
                head.Write(Portals);
                head.Write(RoadPortals);
                head.Write(Edges);
                head.Flush();

                // The tile tables are mostly zero -- sea, mountain, forest -- and deflate
                // to a fraction of their size in memory.
                using (var z = new DeflateStream(file, CompressionLevel.Fastest, true))
                {
                    var w = new BinaryWriter(z);

                    w.Write((byte[])(Array)m_Z, 0, m_Z.Length);
                    w.Write(m_Step, 0, m_Step.Length);
                    w.Write(m_Owned, 0, m_Owned.Length);
                    w.Write(m_Road, 0, m_Road.Length);
                    w.Write(m_Rough, 0, m_Rough.Length);

                    for (var p = 0; p < Portals; p++)
                    {
                        w.Write(m_PortalTile[p]);
                        w.Write(m_PortalInfo[p]);
                    }

                    for (var n = 0; n <= Nodes; n++)
                    {
                        w.Write(m_EdgeStart[n]);
                    }

                    for (var e = 0; e < Edges; e++)
                    {
                        w.Write(m_EdgeTo[e]);
                        w.Write(m_EdgeCost[e]);
                    }

                    w.Flush();
                }
            }
        }

        private static void ReadFully(Stream s, byte[] buffer)
        {
            var at = 0;

            while (at < buffer.Length)
            {
                var n = s.Read(buffer, at, buffer.Length - at);

                if (n <= 0)
                {
                    throw new EndOfStreamException();
                }

                at += n;
            }
        }

        private static HpaGrid Load(Map map)
        {
            var path = FileFor(map);

            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var sw = Stopwatch.StartNew();

                using (var file = File.OpenRead(path))
                {
                    var head = new BinaryReader(file);

                    if (head.ReadInt32() != FileVersion || head.ReadString() != map.Name || head.ReadString() != Signature())
                    {
                        Console.WriteLine("HpaGrid: {0} is stale -- rebuild it (walk hpa build)", path);
                        return null;
                    }

                    var width = head.ReadInt32();
                    var height = head.ReadInt32();
                    var pitch = head.ReadInt32();
                    var spacing = head.ReadInt32();
                    var offRoad = head.ReadInt32();
                    var rough = head.ReadInt32();

                    if (pitch != Pitch || spacing != PortalSpacing || offRoad != OffRoadPercent || rough != RoughPercent)
                    {
                        Console.WriteLine(
                            "HpaGrid: {0} was built at pitch {1}, spacing {2}, off-road {3}%, rough {4}%; wanted {5}, {6}, {7}%, {8}% -- rebuild it",
                            path, pitch, spacing, offRoad, rough, Pitch, PortalSpacing, OffRoadPercent, RoughPercent);
                        return null;
                    }

                    var grid = new HpaGrid(map, width, height, pitch, offRoad, rough);

                    grid.OwnedTiles = head.ReadInt32();
                    grid.RoughTiles = head.ReadInt32();
                    grid.Portals = head.ReadInt32();
                    grid.RoadPortals = head.ReadInt32();
                    grid.Edges = head.ReadInt32();

                    var tiles = grid.Width * grid.Height;

                    grid.m_Z = new sbyte[tiles];
                    grid.m_Step = new byte[tiles];
                    grid.m_Owned = new byte[(tiles + 7) / 8];
                    grid.m_Road = new byte[(tiles + 7) / 8];
                    grid.m_Rough = new byte[(tiles + 7) / 8];

                    using (var z = new DeflateStream(file, CompressionMode.Decompress, true))
                    {
                        var r = new BinaryReader(z);

                        ReadFully(z, (byte[])(Array)grid.m_Z);
                        ReadFully(z, grid.m_Step);
                        ReadFully(z, grid.m_Owned);
                        ReadFully(z, grid.m_Road);
                        ReadFully(z, grid.m_Rough);

                        grid.m_PortalTile = new int[grid.Portals];
                        grid.m_PortalInfo = new byte[grid.Portals];

                        for (var p = 0; p < grid.Portals; p++)
                        {
                            grid.m_PortalTile[p] = r.ReadInt32();
                            grid.m_PortalInfo[p] = r.ReadByte();
                        }

                        grid.m_EdgeStart = new int[grid.Nodes + 1];

                        for (var n = 0; n <= grid.Nodes; n++)
                        {
                            grid.m_EdgeStart[n] = r.ReadInt32();
                        }

                        grid.m_EdgeTo = new int[grid.Edges];
                        grid.m_EdgeCost = new ushort[grid.Edges];

                        for (var e = 0; e < grid.Edges; e++)
                        {
                            grid.m_EdgeTo[e] = r.ReadInt32();
                            grid.m_EdgeCost[e] = r.ReadUInt16();
                        }
                    }

                    grid.BuildClusters();
                    grid.Analyse();

                    Console.WriteLine("HpaGrid: loaded {0} in {1:F1}s", path, sw.Elapsed.TotalSeconds);

                    return grid;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("HpaGrid: could not read {0}: {1}", path, ex.Message);
                return null;
            }
        }

        // -- building --------------------------------------------------------------------

        /// <summary>
        /// Builds the step table a slice at a time on the main thread -- it has to be the
        /// main thread, because it asks the movement rule -- then hands the rest to a
        /// worker, because portals and cached costs read only the table.
        ///
        /// Three passes over the tiles, each by cluster so a slice has a natural unit:
        ///
        ///   stand   StandZ for every tile: what the walk grid seeds its floods with.
        ///   adopt   any tile the movement rule can reach from a standable neighbour is
        ///           owned at the height it is reached. Same rule, same reason, as the
        ///           walk grid: plenty of real floor fails StandZ and passes CheckMovement.
        ///   steps   for every owned tile, which of its eight steps the rule allows onto
        ///           another owned tile at that tile's height.
        /// </summary>
        public sealed class Builder
        {
            public static int SliceMs = 20;

            public static Builder Current { get; private set; }

            private readonly HpaGrid m_Grid;
            private readonly Map m_Map;
            private readonly Action<string> m_Log;
            private readonly Action<HpaGrid> m_Done;
            private readonly Stopwatch m_Wall = Stopwatch.StartNew();

            private byte[] m_Seed;

            // Tiles under a locked door. The movement rule is asked without a mobile,
            // which is how the whole table can be built off the walkers' backs, but that
            // rule lets everything through every door; a live NPC opens an unlocked one
            // and stops dead at a locked one. Regina stood at the Britain castle gate at
            // (1399, 1625) for a whole day, under both planners, on a track through it.
            private readonly HashSet<int> m_Locked = new HashSet<int>();

            /// <summary>
            /// Every other door tile. A shut door fails the fit test at floor height, so
            /// StandZ would seed the tile with the next surface up -- the roof, where there
            /// is one. Castle British: the two doors in the south range corridor took the
            /// roof at z 52 with a north-south pair of steps, and the corridor at z 30 was
            /// cut in two, every yard leg of the watch refused as shut in. A door tile is
            /// therefore never seeded; it is adopted from a floor neighbour, whose step
            /// through the door (the rule is asked without a mobile) lands on the floor.
            /// </summary>
            private readonly HashSet<int> m_Doors = new HashSet<int>();

            private int m_Phase, m_Next, m_LastTenth = -1, m_Slices;
            private long m_BusyTicks, m_MaxSliceTicks;
            private long m_Probes;
            private bool m_Handed;

            private Builder(Map map, int width, int pitch, Action<string> log, Action<HpaGrid> done)
            {
                m_Map = map;
                m_Log = log;
                m_Done = done;
                m_Grid = new HpaGrid(map, Math.Min(map.Width, width), map.Height, pitch, OffRoadPercent, RoughPercent);

                var tiles = m_Grid.Width * m_Grid.Height;

                m_Grid.m_Z = new sbyte[tiles];
                m_Grid.m_Step = new byte[tiles];
                m_Grid.m_Owned = new byte[(tiles + 7) / 8];
                m_Grid.m_Road = new byte[(tiles + 7) / 8];
                m_Grid.m_Rough = new byte[(tiles + 7) / 8];
                m_Seed = new byte[(tiles + 7) / 8];

                foreach (var item in World.Items.Values)
                {
                    var door = item as Server.Items.BaseDoor;

                    if (door == null || door.Deleted || door.Map != map || !m_Grid.InArea(door.X, door.Y))
                    {
                        continue;
                    }

                    if (door.Locked)
                    {
                        m_Locked.Add(m_Grid.TileIndex(door.X, door.Y));
                    }
                    else
                    {
                        m_Doors.Add(m_Grid.TileIndex(door.X, door.Y));
                    }
                }
            }

            public int LockedDoors { get { return m_Locked.Count; } }
            public int Doors { get { return m_Doors.Count; } }

            public static string Start(Map map, int width, Action<string> log, Action<HpaGrid> done)
            {
                if (Current != null)
                {
                    return "already building: " + Current.Progress;
                }

                var pitch = Pitch;

                if (pitch < MinPitch || pitch > MaxPitch)
                {
                    return String.Format("pitch {0} is out of range; {1}..{2}", pitch, MinPitch, MaxPitch);
                }

                Current = new Builder(map, width, pitch, log, done);
                Core.Slice += Current.OnSlice;
                Core.Set();

                return String.Format(
                    "building the {0} HPA* grid, {1} x {2} clusters at pitch {3}, {4}ms at a time on the game loop; {5} locked door(s) kept shut",
                    map, Current.m_Grid.Cols, Current.m_Grid.Rows, pitch, SliceMs, Current.LockedDoors);
            }

            public string Progress
            {
                get
                {
                    if (m_Phase >= 3)
                    {
                        return "portals and cached costs, on a worker";
                    }

                    return String.Format("{0} {1:F0}%",
                        m_Phase == 0 ? "standing places" : m_Phase == 1 ? "adopting floor" : "steps",
                        100.0 * m_Next / Math.Max(1, m_Grid.ClusterCount));
                }
            }

            private void OnSlice()
            {
                var began = Stopwatch.GetTimestamp();
                var budget = SliceMs * Stopwatch.Frequency / 1000;
                var finished = false;

                while (!finished && Stopwatch.GetTimestamp() - began < budget)
                {
                    finished = !StepOne();
                }

                var spent = Stopwatch.GetTimestamp() - began;

                m_BusyTicks += spent;
                m_MaxSliceTicks = Math.Max(m_MaxSliceTicks, spent);
                m_Slices++;

                if (!finished)
                {
                    // Keep the loop turning; it would otherwise sleep until the next timer.
                    Core.Set();
                    return;
                }

                Core.Slice -= OnSlice;
            }

            private bool StepOne()
            {
                if (m_Phase < 3)
                {
                    if (m_Next >= m_Grid.ClusterCount)
                    {
                        m_Phase++;
                        m_Next = 0;
                        m_LastTenth = -1;
                        return true;
                    }

                    Tick();

                    switch (m_Phase)
                    {
                        case 0:
                            Stand(m_Next++);
                            break;

                        case 1:
                            Adopt(m_Next++);
                            break;

                        default:
                            Steps(m_Next++);
                            break;
                    }

                    return true;
                }

                if (!m_Handed)
                {
                    m_Handed = true;
                    m_Seed = null;

                    m_Log(String.Format(
                        "step table done: {0:F0}s wall, {1:F0}s of it working, in {2} slices of at most {3:F0}ms, {4:N0} movement probes",
                        m_Wall.Elapsed.TotalSeconds, m_BusyTicks / (double)Stopwatch.Frequency, m_Slices,
                        m_MaxSliceTicks * 1000.0 / Stopwatch.Frequency, m_Probes));

                    var grid = m_Grid;
                    var log = m_Log;

                    Offload.Run(() =>
                    {
                        grid.Assemble(log);
                        grid.Save();
                        return grid;
                    }, (g, error) =>
                    {
                        Current = null;

                        if (error != null)
                        {
                            m_Log("HPA* build failed on the worker: " + error);
                            return;
                        }

                        Publish(g);

                        m_Log(String.Format("{0}; built in {1:F0}s wall", g.Describe(), m_Wall.Elapsed.TotalSeconds));

                        m_Done(g);
                    });
                }

                return false;
            }

            private void Tick()
            {
                var tenth = (int)(10L * m_Next / Math.Max(1, m_Grid.ClusterCount));

                if (tenth != m_LastTenth)
                {
                    m_LastTenth = tenth;
                    m_Log(Progress);
                }
            }

            private void Stand(int cluster)
            {
                var g = m_Grid;
                var P = g.BuiltPitch;
                int x0 = (cluster % g.Cols) * P, y0 = (cluster / g.Cols) * P;

                for (var ly = 0; ly < P; ly++)
                {
                    for (var lx = 0; lx < P; lx++)
                    {
                        int x = x0 + lx, y = y0 + ly;
                        var i = g.TileIndex(x, y);
                        int z;

                        if (m_Locked.Contains(i) || m_Doors.Contains(i) || !WalkGrid.Builder.StandZ(m_Map, x, y, out z))
                        {
                            continue;
                        }

                        g.m_Z[i] = (sbyte)Math.Max(-128, Math.Min(127, z));
                        SetBit(g.m_Owned, i);
                        SetBit(m_Seed, i);
                        Classify(x, y, i);
                    }
                }
            }

            /// <summary>
            /// The ground under a tile just owned: road by RoadGraph's rule, else rough by
            /// Ground's (the land, or a swamp static on it), else open. Road wins where
            /// both hold. On the game loop, like everything else that reads the map here.
            /// </summary>
            private void Classify(int x, int y, int i)
            {
                var g = m_Grid;

                if (RoadGraph.IsRoadTile(m_Map.Tiles.GetLandTile(x, y).ID & TileData.MaxLandValue))
                {
                    SetBit(g.m_Road, i);
                }
                else if (Ground.IsRough(m_Map, x, y))
                {
                    SetBit(g.m_Rough, i);
                    g.RoughTiles++;
                }
            }

            private void Adopt(int cluster)
            {
                var g = m_Grid;
                var P = g.BuiltPitch;
                int x0 = (cluster % g.Cols) * P, y0 = (cluster / g.Cols) * P;

                for (var ly = 0; ly < P; ly++)
                {
                    for (var lx = 0; lx < P; lx++)
                    {
                        int x = x0 + lx, y = y0 + ly;
                        var i = g.TileIndex(x, y);

                        if (Bit(m_Seed, i) || m_Locked.Contains(i))
                        {
                            continue;
                        }

                        // Every standable neighbour may offer a landing; take the one
                        // nearest the ground. The first that landed used to win, and at a
                        // door in a wall under a roof the first neighbour is the wall's own
                        // roof tile to the north, which lands on the roof over the door --
                        // Castle British, (1349,1674), z 52 with one step -- while the floor
                        // neighbours east and west would have landed on the floor.
                        var avg = m_Map.GetAverageZ(x, y);
                        var bestZ = 0;
                        var bestGap = Int32.MaxValue;

                        for (var d = 0; d < 8; d++)
                        {
                            int nx = x + DX[d], ny = y + DY[d];

                            if (!g.InArea(nx, ny))
                            {
                                continue;
                            }

                            var n = g.TileIndex(nx, ny);

                            // Only a genuinely standable neighbour may adopt; a chain of
                            // adoptions could walk out over thin air.
                            if (!Bit(m_Seed, n))
                            {
                                continue;
                            }

                            var from = new Point3D(nx, ny, g.m_Z[n]);
                            int landed;

                            m_Probes++;

                            // Stepping from the neighbour back towards us is the reverse of d.
                            if (!CalcMoves.CheckMovement(from, m_Map, from, (Direction)((d + 4) & 7), out landed))
                            {
                                continue;
                            }

                            var gap = Math.Abs(landed - avg);

                            if (gap < bestGap)
                            {
                                bestGap = gap;
                                bestZ = landed;
                            }
                        }

                        if (bestGap != Int32.MaxValue)
                        {
                            g.m_Z[i] = (sbyte)Math.Max(-128, Math.Min(127, bestZ));
                            SetBit(g.m_Owned, i);
                            Classify(x, y, i);
                        }
                    }
                }
            }

            private void Steps(int cluster)
            {
                var g = m_Grid;
                var P = g.BuiltPitch;
                int x0 = (cluster % g.Cols) * P, y0 = (cluster / g.Cols) * P;

                for (var ly = 0; ly < P; ly++)
                {
                    for (var lx = 0; lx < P; lx++)
                    {
                        int x = x0 + lx, y = y0 + ly;
                        var i = g.TileIndex(x, y);

                        if (!g.Owned(i))
                        {
                            continue;
                        }

                        var from = new Point3D(x, y, g.m_Z[i]);
                        var mask = 0;

                        for (var d = 0; d < 8; d++)
                        {
                            int nx = x + DX[d], ny = y + DY[d];

                            if (!g.InArea(nx, ny))
                            {
                                continue;
                            }

                            var n = g.TileIndex(nx, ny);

                            if (!g.Owned(n))
                            {
                                continue;
                            }

                            int landed;

                            m_Probes++;

                            if (!CalcMoves.CheckMovement(from, m_Map, from, (Direction)d, out landed))
                            {
                                continue;
                            }

                            // Against the target tile's own height: arriving at the right
                            // x,y at a very different height is walking under a bridge,
                            // not onto it.
                            if (Math.Abs(landed - g.m_Z[n]) > 8)
                            {
                                continue;
                            }

                            mask |= 1 << d;
                        }

                        g.m_Step[i] = (byte)mask;
                    }
                }
            }
        }
    }
}
