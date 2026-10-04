using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using CalcMoves = Server.Movement.Movement;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// The whole map as a walked lattice, built once, saved, and after that only ever
    /// read.
    ///
    /// This is the off-road half of the planner, and the reason planning can leave the
    /// game loop. Everything that decides whether a step is possible -- CheckMovement,
    /// CanFit, the statics and the items in a sector -- belongs to the main thread and
    /// is not safe to touch from anywhere else. So the expensive question is asked once,
    /// for every cell of the map, while the grid is built, and the answers are stored as
    /// bytes. A search over bytes can run on any thread, and does.
    ///
    /// What it does not know: anything placed after it was built. Player houses, doors
    /// that are locked, a crate on the road. The walker still checks every step it takes
    /// with the live movement rule and detours round what it meets.
    ///
    /// ## One node per component, not one per cell
    ///
    /// Version 1 kept one node per PitchxPitch cell, standing on the tile nearest the
    /// centre, with a bit per neighbour that a greedy walk could reach. Both halves of
    /// that were wrong, and they were wrong in the same way: a cell is not a place.
    ///
    /// A wall corner clipping a cell splits it in two. With one node per cell only one
    /// half is represented, so:
    ///
    ///   * the other half's tiles have no node at all, and
    ///   * `NodeAt` -- which scored candidates by distance and z, with no reachability
    ///     test whatever -- happily handed a caller the node on the FAR side of the
    ///     wall it was standing against.
    ///
    /// That is not a mis-weighted edge, it is a mis-located mobile, and it is why
    /// `Connected(here, there)` could answer a confident question about the wrong
    /// `here`.
    ///
    /// So a node is now one connected component of standable tiles WITHIN a cell. Each
    /// node carries the mask of tiles it owns, every tile belongs to exactly one node,
    /// and every tile in a node is reachable from every other without leaving the cell.
    ///
    /// ## Which makes the edge test exact, and cheaper
    ///
    /// Once that invariant holds, two nodes in adjacent cells are joined if and only if
    /// SOME SINGLE STEP across their shared border is legal. No greedy walk, no A*
    /// fallback, nothing to tune -- one `CheckMovement` per candidate tile pair.
    ///
    /// Version 1 asked `RoadNetwork.Greedy` instead, which steps toward the target and
    /// on a block tries the two neighbouring directions -- but only accepts a swerve
    /// that strictly reduces Manhattan distance. Going *round* something requires
    /// temporarily increasing that distance, so the test could not round a corner or
    /// enter an offset doorway by construction. On Felucca it rejected 278,350 of
    /// 2,608,112 candidate edges and left 326,014 nodes in 849 pieces, the largest
    /// holding 254,100 -- so a fifth of the walkable world, essentially every building
    /// interior, was stranded off the mainland and no planner could route out of it.
    ///
    /// This is HPA* with the clusters built properly: a cluster carries one node per
    /// internal component precisely because a single node per cluster cannot express a
    /// corner.
    ///
    /// ## What it still does not do
    ///
    /// Cost through a node is rep-to-rep, so a search over the lattice returns a route
    /// a few percent longer than the true one. That is deliberate -- the tile
    /// pathfinder owns the final approach -- but it is an abstraction, not a navmesh.
    ///
    /// Multi-level geometry is unsolved. `StandZ` picks one height per tile, the one
    /// nearest the ground, so a tile under a bridge and the deck above it cannot both
    /// exist. Component nodes do not fix that; nodes keyed on components found in three
    /// dimensions would.
    ///
    /// ## Direction (FileVersion 4)
    ///
    /// The step rule is directed -- a drop is legal, the climb back is not -- and the
    /// grid now is too. A cell's pieces are the strongly connected sets of its tiles
    /// under that rule (Tarjan), so the top of a ledge and the foot of it are two
    /// pieces; a legal step between two pieces of one cell is an edge in direction
    /// SameCell, one-way by construction; border edges were always one step in one
    /// direction; and the whole-grid pieces are strongly connected sets of nodes.
    /// Before this a flood joined two tiles when a step was legal EITHER way, so a
    /// route could climb a bank nothing climbs, and a body that could drop to its post
    /// counted as able to walk home. What it costs: a few more nodes where the ground
    /// steps, and `walk penned` naming a one-way trip a pen, which it is.
    /// </summary>
    public sealed class WalkGrid
    {
        public const int FileVersion = 4;

        /// <summary>
        /// Cell size in tiles. Settable, because with component nodes it is no longer a
        /// safety parameter but a genuine trade: open wilderness collapses to one node
        /// per PitchxPitch tiles, while built-up cells simply carry several nodes, which
        /// is correct rather than lossy. A grid on disk records the pitch it was built
        /// with and is rejected if it does not match.
        ///
        /// Capped at MaxPitch so a node still fits inside the tile pathfinder's box.
        /// </summary>
        public static int Pitch = 4;

        /// <summary>
        /// The largest cell worth having. Not a storage limit any more -- ownership is a
        /// nibble per map tile, which costs the same at every pitch -- but a routing one:
        /// a node is crossed by running the tile pathfinder between its edges, and that
        /// is only sound while a node fits comfortably inside FastAStar's 38-tile box. A
        /// 16x16 cell has a 22-tile diagonal and leaves the margin intact.
        /// </summary>
        public const int MaxPitch = 16;

        /// <summary>Ordinals are packed into a nibble beside a direction.</summary>
        public const int MaxPerCell = 15;

        /// <summary>Cost of a step off road, relative to 100 for a step on it.</summary>
        public static int OffRoadPercent = 140;

        /// <summary>
        /// Heuristic inflation for long searches. 1.0 is exact; a little over trades a
        /// route a few percent longer for a search that does not flood every meadow
        /// between here and the goal.
        /// </summary>
        public static double HeuristicWeight = 1.2;

        // Eight neighbouring cells, and a ninth "direction" for an edge that stays
        // in the cell: a one-way step between two of its own pieces (SameCell).
        private static readonly int[] DX = { 0, 1, 1, 1, 0, -1, -1, -1, 0 };
        private static readonly int[] DY = { -1, -1, 0, 1, 1, 1, 0, -1, 0 };

        /// <summary>
        /// The edge direction that means "the same cell". A cell's pieces are
        /// strongly connected, so a legal step from one to another is one-way --
        /// a drop off a ledge, a gate that opens one way -- and it is an edge
        /// like any other, with this as its direction.
        /// </summary>
        public const int SameCell = 8;

        /// <summary>The direction index for a one-cell offset, or -1 for no move.</summary>
        private static int DirOf(int dx, int dy)
        {
            for (var d = 0; d < 8; d++)
            {
                if (DX[d] == dx && DY[d] == dy)
                {
                    return d;
                }
            }

            return -1;
        }

        public readonly Map Map;
        public readonly int Cols, Rows;
        public readonly int BuiltPitch;

        /// <summary>Width of the covered area in tiles; the stride of the ownership map.</summary>
        public int TileCols { get { return Cols * BuiltPitch; } }

        // Cells -> nodes, as CSR. m_CellStart has one extra entry so a cell's nodes are
        // always [m_CellStart[c], m_CellStart[c + 1]).
        private int[] m_CellStart;

        // Per node.
        private int[] m_NodeCell;
        private byte[] m_Offset;
        private sbyte[] m_Z;
        private byte[] m_Road;
        // Which node of its cell owns each map tile: one NIBBLE per tile, holding the
        // ordinal plus one, so 0 means nobody. Indexed by y * TileCols + x.
        //
        // This was a ulong bitmask per node, which is smaller at pitch 4 but caps the
        // pitch at 8 and makes NodeOwning a scan of the cell's nodes. Per tile it is
        // W * H / 2 bytes -- 10.5 MB on Felucca -- at EVERY pitch, because the map has
        // the same number of tiles however they are grouped, and the lookup is O(1).
        private byte[] m_Owner;

        // Out-edges, as CSR over nodes. One byte each: the direction of the target's
        // CELL in the high nibble, the target's ordinal within that cell in the low
        // nibble. Constant-time to resolve, and a fifth the size of an int.
        //
        // The cell direction, not the step direction, and the difference is not
        // cosmetic: a DIAGONAL step out of a border tile that is not a corner lands in a
        // CARDINALLY adjacent cell. Stepping north-west from the tile at local (2,0)
        // arrives at local (1,-1), which belongs to the cell due north, not the one to
        // the north-west. Packing the step direction and resolving the cell from it put
        // edges in the wrong cell for every non-corner diagonal.
        private int[] m_OutStart;
        private byte[] m_Out;

        // In-edges, derived at load rather than stored: the same packing, read as "the
        // source lies in the cell that way, at this ordinal". Needed because a backward
        // flood asks how to get TO a node.
        private int[] m_InStart;
        private byte[] m_In;

        private int[] m_Component;
        private int[] m_ComponentSize;
        private int[] m_ComponentRank;

        public int Nodes { get; private set; }
        public int Hops { get; private set; }
        public int CellCount { get { return Cols * Rows; } }
        public int Components { get { return m_ComponentSize == null ? 0 : m_ComponentSize.Length; } }

        private WalkGrid(Map map, int cols, int rows, int pitch)
        {
            Map = map;
            Cols = cols;
            Rows = rows;
            BuiltPitch = pitch;
        }

        // -- geometry ---------------------------------------------------------------

        /// <summary>Cell index from cell coordinates, or -1 off the grid.</summary>
        public int Index(int cx, int cy)
        {
            return cx < 0 || cy < 0 || cx >= Cols || cy >= Rows ? -1 : (cy * Cols) + cx;
        }

        /// <summary>Cell index from tile coordinates, or -1 off the grid.</summary>
        public int CellAt(int x, int y)
        {
            return Index(x / BuiltPitch, y / BuiltPitch);
        }

        public int NodesIn(int cell)
        {
            return cell < 0 ? 0 : m_CellStart[cell + 1] - m_CellStart[cell];
        }

        public int NodeIn(int cell, int ordinal)
        {
            if (cell < 0 || ordinal < 0 || ordinal >= NodesIn(cell))
            {
                return -1;
            }

            return m_CellStart[cell] + ordinal;
        }

        /// <summary>Does this cell stand for any ground at all?</summary>
        public bool HasCell(int cell)
        {
            return NodesIn(cell) > 0;
        }

        public bool Has(int node)
        {
            return node >= 0 && node < Nodes;
        }

        public int NodeCell(int node)
        {
            return m_NodeCell[node];
        }

        public int Ordinal(int node)
        {
            return node - m_CellStart[m_NodeCell[node]];
        }

        /// <summary>The tile a node stands on: road if its component had any, else nearest the cell's centre.</summary>
        public Point3D Rep(int node)
        {
            var cell = m_NodeCell[node];
            var o = m_Offset[node];

            return new Point3D(((cell % Cols) * BuiltPitch) + (o & 0xF),
                               ((cell / Cols) * BuiltPitch) + (o >> 4),
                               m_Z[node]);
        }

        public bool IsRoad(int node)
        {
            return m_Road[node] != 0;
        }

        /// <summary>The ordinal owning a tile, plus one; 0 where nothing stands there.</summary>
        private int OwnerAt(int x, int y)
        {
            if (x < 0 || y < 0 || x >= TileCols || y >= Rows * BuiltPitch)
            {
                return 0;
            }

            var i = ((long)y * TileCols) + x;

            return (i & 1) == 0 ? m_Owner[i >> 1] & 0xF : m_Owner[i >> 1] >> 4;
        }

        /// <summary>Does this node own that tile?</summary>
        public bool Owns(int node, int x, int y)
        {
            var owner = OwnerAt(x, y);

            return owner != 0 && CellAt(x, y) == m_NodeCell[node] && owner - 1 == Ordinal(node);
        }

        /// <summary>
        /// The node that owns a tile, or -1 where nothing stands there. Exact: no
        /// scoring, no nearest-rep guess.
        /// </summary>
        public int NodeOwning(int x, int y)
        {
            var owner = OwnerAt(x, y);

            return owner == 0 ? -1 : NodeIn(CellAt(x, y), owner - 1);
        }

        // -- edges ------------------------------------------------------------------

        public int Degree(int node)
        {
            return m_OutStart[node + 1] - m_OutStart[node];
        }

        /// <summary>The direction of the target's cell: what the edge cost is reckoned on.</summary>
        public int EdgeDir(int node, int i)
        {
            return m_Out[m_OutStart[node] + i] >> 4;
        }

        /// <summary>The i'th node this one can step to, or -1 if the grid is inconsistent.</summary>
        public int EdgeTarget(int node, int i)
        {
            var packed = m_Out[m_OutStart[node] + i];
            var cell = m_NodeCell[node];
            var d = packed >> 4;

            return NodeIn(Index((cell % Cols) + DX[d], (cell / Cols) + DY[d]), packed & 0xF);
        }

        public int InDegree(int node)
        {
            return m_InStart[node + 1] - m_InStart[node];
        }

        public int InDir(int node, int i)
        {
            return m_In[m_InStart[node] + i] >> 4;
        }

        /// <summary>The i'th node that can step to this one.</summary>
        public int InSource(int node, int i)
        {
            var packed = m_In[m_InStart[node] + i];
            var cell = m_NodeCell[node];
            var d = packed >> 4;

            return NodeIn(Index((cell % Cols) + DX[d], (cell / Cols) + DY[d]), packed & 0xF);
        }

        public bool HasEdge(int from, int to)
        {
            for (int i = 0, n = Degree(from); i < n; i++)
            {
                if (EdgeTarget(from, i) == to)
                {
                    return true;
                }
            }

            return false;
        }

        // -- components -------------------------------------------------------------

        public int Component(int node)
        {
            return node < 0 || node >= Nodes ? -1 : m_Component[node];
        }

        /// <summary>0 for the largest connected piece of ground, 1 for the next, and so on.</summary>
        public int ComponentRank(int component)
        {
            return component < 0 ? Int32.MaxValue : m_ComponentRank[component];
        }

        /// <summary>
        /// False when no walk joins the two nodes in either direction -- an island, a
        /// walled garden. Cheap enough to ask before every plan, which is what turns a
        /// search that floods a continent looking for Moonglow into an immediate no.
        /// </summary>
        public bool Connected(int a, int b)
        {
            return Has(a) && Has(b) && m_Component[a] >= 0 && m_Component[a] == m_Component[b];
        }

        /// <summary>
        /// The node standing at a point. Its own tile's if anything stands there, else
        /// the nearest owned tile in the cells around it -- because a mobile can be on a
        /// tile the grid found unstandable (a doorway, a deck edge) and still need a
        /// node to plan from.
        /// </summary>
        public int NodeAt(Point3D p)
        {
            var own = NodeOwning(p.X, p.Y);

            if (own >= 0 && Math.Abs(m_Z[own] - p.Z) <= 20)
            {
                return own;
            }

            var best = -1;
            var bestScore = Int32.MaxValue;

            for (var r = 0; r <= 2 && best < 0; r++)
            {
                for (var dy = -r; dy <= r; dy++)
                {
                    for (var dx = -r; dx <= r; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r)
                        {
                            continue;
                        }

                        var cell = Index((p.X / BuiltPitch) + dx, (p.Y / BuiltPitch) + dy);

                        if (cell < 0)
                        {
                            continue;
                        }

                        for (int n = m_CellStart[cell], e = m_CellStart[cell + 1]; n < e; n++)
                        {
                            var dz = Math.Abs(m_Z[n] - p.Z);

                            if (dz > 20)
                            {
                                continue;
                            }

                            var rep = Rep(n);
                            var score =
                                (Math.Max(Math.Abs(rep.X - p.X), Math.Abs(rep.Y - p.Y)) * 4) + dz;

                            if (score < bestScore)
                            {
                                bestScore = score;
                                best = n;
                            }
                        }
                    }
                }
            }

            return best;
        }

        public string Describe()
        {
            var largest = 0;
            var big = 0;

            if (m_ComponentSize != null)
            {
                foreach (var s in m_ComponentSize)
                {
                    largest = Math.Max(largest, s);

                    if (s >= 8)
                    {
                        big++;
                    }
                }
            }

            return String.Format(
                "{0} walk grid: {1} x {2} cells at pitch {3}, {4} nodes, {5} edges, " +
                "{6} connected pieces ({7} of 8+ nodes); largest {8} nodes = {9:F1}% of the world",
                Map, Cols, Rows, BuiltPitch, Nodes, Hops, Components, big, largest,
                Nodes == 0 ? 0.0 : 100.0 * largest / Nodes);
        }

        // -- search ----------------------------------------------------------------

        private sealed class Scratch
        {
            public int[] G, Parent, Stamp;
            public int Gen;
            public readonly RoadNetwork.LongHeap Heap = new RoadNetwork.LongHeap();
        }

        /// <summary>
        /// One set of search buffers per thread. Cleared by generation stamp rather than
        /// by zeroing, so a search that touches a hundred nodes costs a hundred nodes and
        /// not every node in the grid.
        /// </summary>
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

        private int StepCost(int into, int d)
        {
            var c = d % 2 == 0 ? 10 : 14;

            return IsRoad(into) ? c : c * OffRoadPercent / 100;
        }

        private int Heuristic(int a, int b)
        {
            int ca = m_NodeCell[a], cb = m_NodeCell[b];

            var dx = Math.Abs((ca % Cols) - (cb % Cols));
            var dy = Math.Abs((ca / Cols) - (cb / Cols));

            return (int)(((10 * Math.Max(dx, dy)) + (4 * Math.Min(dx, dy))) * HeuristicWeight);
        }

        /// <summary>
        /// Is this node closed to the search? <paramref name="skip"/> holds CELL indices
        /// -- its only producer computes one from a tile it could not reach -- so every
        /// node of a closed cell is closed with it.
        /// </summary>
        private bool Skipped(HashSet<int> skip, int node)
        {
            return skip != null && skip.Count > 0 && skip.Contains(m_NodeCell[node]);
        }

        private static List<int> Unwind(Scratch s, int from, int to)
        {
            var path = new List<int>();

            for (var n = to; ; n = s.Parent[n])
            {
                path.Add(n);

                if (n == from)
                {
                    break;
                }
            }

            path.Reverse();

            return path;
        }

        /// <summary>Nodes from <paramref name="from"/> to <paramref name="to"/>, inclusive; null if none within the cap.</summary>
        public List<int> Path(int from, int to, int maxExpansions, HashSet<int> skip, out int expansions)
        {
            expansions = 0;

            if (!Connected(from, to))
            {
                return null;
            }

            var s = Acquire();
            var open = s.Gen * 2;
            var closed = open + 1;

            s.Stamp[from] = open;
            s.G[from] = 0;
            s.Parent[from] = from;
            s.Heap.Push(((long)Heuristic(from, to) << 32) | (uint)from);

            while (s.Heap.Count > 0)
            {
                var n = (int)(s.Heap.Pop() & 0xFFFFFFFF);

                if (s.Stamp[n] == closed)
                {
                    continue;
                }

                s.Stamp[n] = closed;

                if (n == to)
                {
                    return Unwind(s, from, to);
                }

                if (++expansions >= maxExpansions)
                {
                    break;
                }

                var g = s.G[n];

                for (int i = 0, k = Degree(n); i < k; i++)
                {
                    var m = EdgeTarget(n, i);

                    if (m < 0 || s.Stamp[m] == closed || (m != to && Skipped(skip, m)))
                    {
                        continue;
                    }

                    var cost = g + StepCost(m, EdgeDir(n, i));

                    if (s.Stamp[m] != open || cost < s.G[m])
                    {
                        s.Stamp[m] = open;
                        s.G[m] = cost;
                        s.Parent[m] = n;
                        s.Heap.Push(((long)(cost + Heuristic(m, to)) << 32) | (uint)m);
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Cheapest walk outward from a node until <paramref name="stop"/> says yes.
        /// Forward follows edges as walked; backward follows them in reverse, which is
        /// the search for how to get *to* a node rather than away from it. Returns the
        /// nodes from <paramref name="from"/> to the one that stopped it.
        /// </summary>
        public List<int> Flood(int from, bool forward, Func<int, bool> stop, int maxExpansions, HashSet<int> skip,
            out int expansions)
        {
            expansions = 0;

            if (!Has(from))
            {
                return null;
            }

            var s = Acquire();
            var open = s.Gen * 2;
            var closed = open + 1;

            s.Stamp[from] = open;
            s.G[from] = 0;
            s.Parent[from] = from;
            s.Heap.Push((uint)from);

            while (s.Heap.Count > 0)
            {
                var n = (int)(s.Heap.Pop() & 0xFFFFFFFF);

                if (s.Stamp[n] == closed)
                {
                    continue;
                }

                s.Stamp[n] = closed;

                if (stop(n))
                {
                    return Unwind(s, from, n);
                }

                if (++expansions >= maxExpansions)
                {
                    break;
                }

                var g = s.G[n];
                var k = forward ? Degree(n) : InDegree(n);

                for (var i = 0; i < k; i++)
                {
                    var m = forward ? EdgeTarget(n, i) : InSource(n, i);

                    if (m < 0 || s.Stamp[m] == closed || Skipped(skip, m))
                    {
                        continue;
                    }

                    var d = forward ? EdgeDir(n, i) : InDir(n, i);
                    var cost = g + StepCost(forward ? m : n, d);

                    if (s.Stamp[m] != open || cost < s.G[m])
                    {
                        s.Stamp[m] = open;
                        s.G[m] = cost;
                        s.Parent[m] = n;
                        s.Heap.Push(((long)cost << 32) | (uint)m);
                    }
                }
            }

            return null;
        }

        // -- registry and persistence ----------------------------------------------

        private static readonly Dictionary<Map, WalkGrid> m_Grids = new Dictionary<Map, WalkGrid>();

        public static void Initialize()
        {
            // Load before any worker can ask, so no search thread ever does file I/O.
            EventSink.ServerStarted += () => Get(Map.Felucca);
        }

        public static string FileFor(Map map)
        {
            // Cache, not Saves: a world save deletes whatever in Saves is not world data.
            return System.IO.Path.Combine(Core.BaseDirectory, "Cache", "Pathing", "grid-" + map.Name + ".bin");
        }

        /// <summary>The grid for a map, loaded from disk on first use; null if never built. Any thread.</summary>
        public static WalkGrid Get(Map map)
        {
            if (map == null || map == Map.Internal)
            {
                return null;
            }

            lock (m_Grids)
            {
                WalkGrid grid;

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

        private static void Publish(WalkGrid grid)
        {
            lock (m_Grids)
            {
                m_Grids[grid.Map] = grid;
            }
        }

        private void Save()
        {
            var path = FileFor(Map);

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));

            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(FileVersion);
                w.Write(Map.Name);
                w.Write(RoadGraph.RuleSignature());
                w.Write(Cols);
                w.Write(Rows);
                w.Write(BuiltPitch);
                w.Write(Nodes);
                w.Write(Hops);

                // Per cell, how many nodes it holds. One byte, capped at MaxPerCell, so
                // the CSR rebuilds on load without storing a million offsets.
                var cells = CellCount;

                for (var c = 0; c < cells; c++)
                {
                    w.Write((byte)(m_CellStart[c + 1] - m_CellStart[c]));
                }

                for (var n = 0; n < Nodes; n++)
                {
                    w.Write(m_Offset[n]);
                    w.Write(m_Z[n]);
                    w.Write(m_Road[n]);
                    w.Write((byte)(m_OutStart[n + 1] - m_OutStart[n]));
                }

                w.Write(m_Out, 0, Hops);
                w.Write(m_Owner, 0, m_Owner.Length);
            }
        }

        private static WalkGrid Load(Map map)
        {
            var path = FileFor(map);

            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                using (var r = new BinaryReader(File.OpenRead(path)))
                {
                    if (r.ReadInt32() != FileVersion || r.ReadString() != map.Name ||
                        r.ReadString() != RoadGraph.RuleSignature())
                    {
                        Console.WriteLine("WalkGrid: {0} is stale -- rebuild it", path);
                        return null;
                    }

                    var cols = r.ReadInt32();
                    var rows = r.ReadInt32();
                    var pitch = r.ReadInt32();

                    if (pitch != Pitch)
                    {
                        Console.WriteLine("WalkGrid: {0} was built at pitch {1}, wanted {2} -- rebuild it",
                            path, pitch, Pitch);
                        return null;
                    }

                    var grid = new WalkGrid(map, cols, rows, pitch);

                    grid.Nodes = r.ReadInt32();
                    grid.Hops = r.ReadInt32();

                    var cells = cols * rows;

                    grid.m_CellStart = new int[cells + 1];

                    for (var c = 0; c < cells; c++)
                    {
                        grid.m_CellStart[c + 1] = grid.m_CellStart[c] + r.ReadByte();
                    }

                    grid.m_NodeCell = new int[grid.Nodes];
                    grid.m_Offset = new byte[grid.Nodes];
                    grid.m_Z = new sbyte[grid.Nodes];
                    grid.m_Road = new byte[grid.Nodes];
                    grid.m_OutStart = new int[grid.Nodes + 1];

                    for (var n = 0; n < grid.Nodes; n++)
                    {
                        grid.m_Offset[n] = r.ReadByte();
                        grid.m_Z[n] = r.ReadSByte();
                        grid.m_Road[n] = r.ReadByte();
                        grid.m_OutStart[n + 1] = grid.m_OutStart[n] + r.ReadByte();
                    }

                    grid.m_Out = r.ReadBytes(grid.Hops);
                    grid.m_Owner = r.ReadBytes((int)((((long)cols * rows * pitch * pitch) + 1) / 2));

                    grid.FillNodeCells();
                    grid.BuildInEdges();
                    grid.Analyse();

                    return grid;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("WalkGrid: could not read {0}: {1}", path, ex.Message);
                return null;
            }
        }

        private void FillNodeCells()
        {
            for (var c = 0; c < CellCount; c++)
            {
                for (int n = m_CellStart[c], e = m_CellStart[c + 1]; n < e; n++)
                {
                    m_NodeCell[n] = c;
                }
            }
        }

        /// <summary>
        /// The reverse adjacency, derived rather than stored. Packed the same way as an
        /// out-edge and read the other way round: the source lies in the cell that way,
        /// at this ordinal.
        /// </summary>
        private void BuildInEdges()
        {
            var count = new int[Nodes + 1];

            for (var n = 0; n < Nodes; n++)
            {
                for (int i = 0, k = Degree(n); i < k; i++)
                {
                    var m = EdgeTarget(n, i);

                    if (m >= 0)
                    {
                        count[m + 1]++;
                    }
                }
            }

            m_InStart = new int[Nodes + 1];

            for (var n = 0; n < Nodes; n++)
            {
                m_InStart[n + 1] = m_InStart[n] + count[n + 1];
            }

            m_In = new byte[m_InStart[Nodes]];

            var fill = new int[Nodes];

            for (var n = 0; n < Nodes; n++)
            {
                for (int i = 0, k = Degree(n); i < k; i++)
                {
                    var m = EdgeTarget(n, i);

                    if (m < 0)
                    {
                        continue;
                    }

                    var d = EdgeDir(n, i);
                    var back = d == SameCell ? SameCell : (d + 4) & 7;

                    m_In[m_InStart[m] + fill[m]++] = (byte)((back << 4) | Ordinal(n));
                }
            }
        }

        /// <summary>
        /// The pieces: strongly connected sets of nodes (Tarjan, iterative -- the
        /// grid is a third of a million nodes). A piece is a set each node of which
        /// can reach every other, so a roof a body can drop off is one piece and the
        /// ground below another, which is what a route and a pen both mean. Before
        /// this it was a union over edges in either direction.
        /// </summary>
        private void Analyse()
        {
            var index = new int[Nodes];
            var low = new int[Nodes];
            var onStack = new bool[Nodes];
            var stack = new int[Nodes];
            var callNode = new int[Nodes];
            var callEdge = new int[Nodes];
            var sizes = new List<int>();
            var top = 0;
            var counter = 0;

            m_Component = new int[Nodes];

            for (var n = 0; n < Nodes; n++)
            {
                index[n] = -1;
            }

            for (var s = 0; s < Nodes; s++)
            {
                if (index[s] >= 0)
                {
                    continue;
                }

                index[s] = low[s] = counter++;
                stack[top++] = s;
                onStack[s] = true;
                callNode[0] = s;
                callEdge[0] = 0;

                var depth = 1;

                while (depth > 0)
                {
                    var v = callNode[depth - 1];
                    var i = callEdge[depth - 1];

                    if (i < Degree(v))
                    {
                        callEdge[depth - 1] = i + 1;

                        var w = EdgeTarget(v, i);

                        if (w < 0)
                        {
                            continue;
                        }

                        if (index[w] < 0)
                        {
                            index[w] = low[w] = counter++;
                            stack[top++] = w;
                            onStack[w] = true;
                            callNode[depth] = w;
                            callEdge[depth] = 0;
                            depth++;
                        }
                        else if (onStack[w])
                        {
                            low[v] = Math.Min(low[v], index[w]);
                        }

                        continue;
                    }

                    if (low[v] == index[v])
                    {
                        var id = sizes.Count;
                        sizes.Add(0);

                        int w;

                        do
                        {
                            w = stack[--top];
                            onStack[w] = false;
                            m_Component[w] = id;
                            sizes[id]++;
                        }
                        while (w != v);
                    }

                    depth--;

                    if (depth > 0)
                    {
                        var u = callNode[depth - 1];
                        low[u] = Math.Min(low[u], low[v]);
                    }
                }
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

        private static int Find(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        // -- building ------------------------------------------------------------------

        /// <summary>
        /// Builds a grid a slice at a time on the main thread -- it has to be the main
        /// thread, because it asks the movement rule -- so the server keeps ticking while
        /// it works. Each slice runs for at most SliceMs.
        /// </summary>
        public sealed class Builder
        {
            public static int SliceMs = 20;

            public static Builder Current { get; private set; }

            private readonly WalkGrid m_Grid;
            private readonly Map m_Map;
            private readonly int m_Pitch;
            private readonly int[] m_Order;
            private readonly Action<string> m_Log;
            private readonly Action<WalkGrid> m_Done;
            private readonly Stopwatch m_Wall = Stopwatch.StartNew();

            private int m_Phase, m_Next, m_LastTenth = -1, m_Slices;
            private long m_BusyTicks, m_MaxSliceTicks;
            private int m_Crowded, m_Probes;

            // Doors, read off the world once at the start of the build.
            //
            // The movement rule is asked without a mobile, which is what lets the whole
            // table be built off the walkers backs -- and that rule lets everything
            // through every door. A live NPC opens an unlocked one and stops dead at a
            // locked one, so a door is a fact about the world and not about the map, and
            // has to be collected from World.Items rather than read off the tiles.
            //
            // HpaGrid has kept both of these since the long-distance work; this grid was
            // built the same way and was left with the same hole. Castle British is what
            // it cost: the doorway tiles of the keep and of the buildings on the north
            // apron each took a node on the ROOF, so the hall was a sealed pocket and
            // Remington the weaver could not plan the seven tiles from her door to her
            // loom. See Components for what each set does.
            private readonly HashSet<int> m_Locked = new HashSet<int>();
            private readonly HashSet<int> m_Doors = new HashSet<int>();

            // Phase 0 output, appended in cell order so it is already a CSR.
            private readonly List<byte> m_Offsets = new List<byte>();
            private readonly List<sbyte> m_Zs = new List<sbyte>();
            private readonly List<byte> m_Roads = new List<byte>();
            private int[] m_CellStart;

            // Phase 1 output.
            private readonly List<byte> m_Edges = new List<byte>();
            private int[] m_OutStart;

            // Reused per cell, so the build allocates nothing per cell.
            private readonly int[] m_TileZ;
            private readonly bool[] m_TileOk;
            private readonly bool[] m_TileSeed;
            private readonly bool[] m_TileRoad;
            private readonly int[] m_TileComp;
            private readonly int[] m_Queue;
            private readonly int[] m_Seen = new int[9];

            // Tarjan over one cell's tiles (Pieces).
            private readonly int[] m_Index;
            private readonly int[] m_Low;
            private readonly int[] m_Stack;
            private readonly bool[] m_OnStack;
            private int m_Counter, m_StackTop;

            // Per tile of the whole map, for the length of the build only: which node
            // of its cell owns it (ordinal + 1, so 0 means nobody) and the height it is
            // walked at. Phase 1 needs both for the source AND the target of every
            // border step, and recomputing a neighbouring cell's flood eight times over
            // would cost more than the 2 bytes a tile these take. Dropped at Seal.
            private byte[] m_AllOwner;
            private sbyte[] m_AllZ;

            private Builder(Map map, int width, int pitch, Action<string> log, Action<WalkGrid> done)
            {
                m_Map = map;
                m_Pitch = pitch;
                m_Log = log;
                m_Done = done;
                m_Grid = new WalkGrid(map, Math.Min(map.Width, width) / pitch, map.Height / pitch, pitch);

                var tiles = pitch * pitch;

                m_Order = BuildOrder(pitch);
                m_TileZ = new int[tiles];
                m_TileOk = new bool[tiles];
                m_TileSeed = new bool[tiles];
                m_TileRoad = new bool[tiles];
                m_TileComp = new int[tiles];
                m_Queue = new int[tiles];
                m_Index = new int[tiles];
                m_Low = new int[tiles];
                m_Stack = new int[tiles];
                m_OnStack = new bool[tiles];

                m_CellStart = new int[m_Grid.CellCount + 1];
                m_AllOwner = new byte[m_Grid.CellCount * tiles];
                m_AllZ = new sbyte[m_Grid.CellCount * tiles];

                int w = m_Grid.Cols * pitch, h = m_Grid.Rows * pitch;

                foreach (var item in World.Items.Values)
                {
                    var door = item as Server.Items.BaseDoor;

                    if (door == null || door.Deleted || door.Map != map)
                    {
                        continue;
                    }

                    // An open door has stepped off its own tile by its own offset,
                    // so the tile the DOORWAY occupies is where it stands when shut.
                    int dx = door.X, dy = door.Y;

                    if (door.Open)
                    {
                        dx -= door.Offset.X;
                        dy -= door.Offset.Y;
                    }

                    if (dx < 0 || dy < 0 || dx >= w || dy >= h)
                    {
                        continue;
                    }

                    (door.Locked ? m_Locked : m_Doors).Add((dy * map.Width) + dx);
                }
            }

            public int LockedDoors { get { return m_Locked.Count; } }
            public int Doors { get { return m_Doors.Count; } }

            public static string Start(Map map, int width, Action<string> log, Action<WalkGrid> done)
            {
                if (Current != null)
                {
                    return "already building: " + Current.Progress;
                }

                var pitch = Pitch;

                if (pitch < 1 || pitch > MaxPitch)
                {
                    return String.Format("pitch {0} is out of range; 1..{1}", pitch, MaxPitch);
                }

                Current = new Builder(map, width, pitch, log, done);
                Core.Slice += Current.OnSlice;
                Core.Set();

                return String.Format(
                    "building the {0} walk grid, {1} x {2} cells at pitch {3}, {4}ms at a time on the game loop; "
                    + "{5} door(s) adopted from the floor, {6} locked one(s) kept shut",
                    map, Current.m_Grid.Cols, Current.m_Grid.Rows, pitch, SliceMs,
                    Current.Doors, Current.LockedDoors);
            }

            public string Progress
            {
                get
                {
                    return String.Format("{0} {1:F0}%",
                        m_Phase == 0 ? "standing places" : m_Phase == 1 ? "borders" : "saving",
                        100.0 * m_Next / Math.Max(1, m_Phase == 1 ? m_Offsets.Count : m_Grid.CellCount));
                }
            }

            private void OnSlice()
            {
                var began = Stopwatch.GetTimestamp();
                var budget = SliceMs * Stopwatch.Frequency / 1000;
                var finished = false;

                while (!finished && Stopwatch.GetTimestamp() - began < budget)
                {
                    for (var i = 0; i < 16 && !finished; i++)
                    {
                        finished = !StepOne();
                    }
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
                Current = null;

                m_Log(String.Format(
                    "{0}; built in {1:F0}s wall, {2:F0}s of it working, in {3} slices of at most {4:F0}ms, " +
                    "{5} movement probes, {6} cell(s) over the {7}-node cap",
                    m_Grid.Describe(), m_Wall.Elapsed.TotalSeconds, m_BusyTicks / (double)Stopwatch.Frequency,
                    m_Slices, m_MaxSliceTicks * 1000.0 / Stopwatch.Frequency, m_Probes, m_Crowded, MaxPerCell));

                m_Done(m_Grid);
            }

            private bool StepOne()
            {
                if (m_Phase == 0)
                {
                    if (m_Next >= m_Grid.CellCount)
                    {
                        Handover();
                        return true;
                    }

                    Tick(m_Grid.CellCount);
                    Components(m_Next++);
                    return true;
                }

                if (m_Phase == 1)
                {
                    if (m_Next >= m_Grid.Nodes)
                    {
                        Seal();
                        return true;
                    }

                    Tick(m_Grid.Nodes);
                    Borders(m_Next++);
                    return true;
                }

                m_Grid.BuildInEdges();
                m_Grid.Analyse();
                m_Grid.Save();
                Publish(m_Grid);

                return false;
            }

            private void Tick(int total)
            {
                var tenth = (int)(10L * m_Next / Math.Max(1, total));

                if (tenth != m_LastTenth)
                {
                    m_LastTenth = tenth;
                    m_Log(Progress);
                }
            }

            /// <summary>Phase 0 done: freeze the node arrays so phase 1 can index them.</summary>
            private void Handover()
            {
                m_Grid.Nodes = m_Offsets.Count;
                m_Grid.m_CellStart = m_CellStart;
                m_Grid.m_Offset = m_Offsets.ToArray();
                m_Grid.m_Z = m_Zs.ToArray();
                m_Grid.m_Road = m_Roads.ToArray();
                m_Grid.m_NodeCell = new int[m_Grid.Nodes];
                m_Grid.FillNodeCells();

                m_OutStart = new int[m_Grid.Nodes + 1];

                m_Phase = 1;
                m_Next = 0;
                m_LastTenth = -1;
            }

            /// <summary>Phase 1 done: freeze the edge arrays.</summary>
            private void Seal()
            {
                m_Grid.Hops = m_Edges.Count;
                m_Grid.m_OutStart = m_OutStart;
                m_Grid.m_Out = m_Edges.ToArray();

                m_Phase = 2;
                m_Next = 0;
                m_LastTenth = -1;

                // Pack ownership into the nibble map the grid keeps, walking it in tile
                // order rather than cell order so the index is a plain y * W + x.
                var w = m_Grid.TileCols;
                var h = m_Grid.Rows * m_Pitch;
                var tiles = m_Pitch * m_Pitch;

                m_Grid.m_Owner = new byte[(((long)w * h) + 1) / 2];

                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        var cell = m_Grid.Index(x / m_Pitch, y / m_Pitch);
                        var owner = m_AllOwner[(cell * tiles) + (((y % m_Pitch) * m_Pitch) + (x % m_Pitch))];

                        if (owner == 0)
                        {
                            continue;
                        }

                        var i = ((long)y * w) + x;

                        if ((i & 1) == 0)
                        {
                            m_Grid.m_Owner[i >> 1] |= owner;
                        }
                        else
                        {
                            m_Grid.m_Owner[i >> 1] |= (byte)(owner << 4);
                        }
                    }
                }

                // Forty megabytes of build scaffolding; nothing reads it again.
                m_AllOwner = null;
                m_AllZ = null;
            }

            /// <summary>Tile offsets within a cell, nearest the centre first.</summary>
            private static int[] BuildOrder(int pitch)
            {
                var order = new List<int>();

                for (var i = 0; i < pitch * pitch; i++)
                {
                    order.Add(i);
                }

                var mid = (pitch - 1) / 2.0;

                order.Sort((a, b) =>
                {
                    double ax = (a % pitch) - mid, ay = (a / pitch) - mid;
                    double bx = (b % pitch) - mid, by = (b / pitch) - mid;

                    return ((ax * ax) + (ay * ay)).CompareTo((bx * bx) + (by * by));
                });

                return order.ToArray();
            }

            /// <summary>
            /// One node per connected component of WALKABLE tiles inside a cell.
            ///
            /// Walkable, not "standable", and that distinction is the whole reason the
            /// first cut of this was a regression. `StandZ` asks for a surface with
            /// `CanFit(..., 16, ...)` clear above it; `CheckMovement` -- the rule the
            /// game actually moves a mobile by -- is looser, and plenty of real floor
            /// fails the first while passing the second. Maribel stands on (1448,1703)
            /// every day and `StandZ` says there is nothing there.
            ///
            /// Version 1 never noticed, because its edges were multi-step greedy PATHS
            /// that walked straight over such tiles on the way to the next cell's rep.
            /// Single-step border edges cannot: a tile no node owns can carry no edge,
            /// so every route through one vanished. Measured: edges fell from 2,329,762
            /// to 2,307,590, pieces rose from 849 to 3,368, and enrolled NPCs on the
            /// mainland fell from 122 to 43.
            ///
            /// So a tile is owned if a mobile can step onto it. `StandZ` still seeds the
            /// flood -- something has to be standable before anything can walk off it,
            /// and seeding from the movement rule alone would adopt thin air over a
            /// cliff -- but any tile the rule can reach from a neighbour is adopted at
            /// the height it is reached, including neighbours in the next cell along.
            /// That last part matters: a doorway in a wall running down a cell border
            /// has no walkable neighbour inside its own cell, and would otherwise be the
            /// one tile in the map nobody owns.
            ///
            /// The flood joins two tiles when a step between them is legal in EITHER
            /// direction, which matches how the whole-grid component analysis has always
            /// treated a one-way drop: a ledge you can hop down but not climb should not
            /// cut a room in half.
            /// </summary>
            private void Components(int cell)
            {
                var cx = cell % m_Grid.Cols;
                var cy = cell / m_Grid.Cols;
                var tiles = m_Pitch * m_Pitch;
                var basis = cell * tiles;

                var any = false;

                for (var o = 0; o < tiles; o++)
                {
                    var x = (cx * m_Pitch) + (o % m_Pitch);
                    var y = (cy * m_Pitch) + (o / m_Pitch);

                    int z;

                    var stands = StandZ(m_Map, x, y, out z);
                    var index = (y * m_Map.Width) + x;
                    var shut = m_Locked.Contains(index);
                    var door = !shut && m_Doors.Contains(index);

                    // A door tile is never seeded, and a locked one is never owned.
                    //
                    // A shut door fails the fit test at floor height, so StandZ answers
                    // with the next surface up -- the roof, where there is one -- and the
                    // doorway becomes a stranded scrap of node up there while the floor it
                    // belongs to is cut in two. An unlocked door is adopted from a floor
                    // neighbour below instead, whose step through it lands on the floor.
                    m_TileOk[o] = stands && !shut && !door;
                    m_TileZ[o] = z;
                    m_TileSeed[o] = m_TileOk[o];
                    m_TileComp[o] = -1;

                    // A gateway in a road is still road underfoot, and was flagged so
                    // while it was being (wrongly) seeded. Keep that, so the change costs
                    // a doorway no road standing it already had.
                    m_TileRoad[o] = (m_TileOk[o] || door) &&
                        RoadGraph.IsRoadTile(m_Map.Tiles.GetLandTile(x, y).ID & TileData.MaxLandValue);

                    any |= m_TileOk[o];
                }

                // Adopt the walkable-but-not-standable tiles, from any neighbour in any
                // cell. Only tried where StandZ said no, so open ground costs nothing.
                for (var o = 0; o < tiles; o++)
                {
                    if (m_TileOk[o])
                    {
                        continue;
                    }

                    int ox = o % m_Pitch, oy = o / m_Pitch;
                    int x = (cx * m_Pitch) + ox, y = (cy * m_Pitch) + oy;

                    var index = (y * m_Map.Width) + x;

                    // A locked door is a wall. Nothing adopts it and nothing crosses it,
                    // which is the true answer: a trip through it is refused in a
                    // millisecond as shut in rather than walked into and stood at.
                    if (m_Locked.Contains(index))
                    {
                        continue;
                    }

                    // At a doorway the FIRST neighbour to land is the wrong one. The wall
                    // the door is set in carries a roof, and the roof tile beside the
                    // doorway lands on the roof, while the floor neighbours either side of
                    // it would have landed on the floor. So a door tile weighs all eight
                    // and takes the landing nearest the ground; everywhere else the first
                    // that lands still wins, which is what open country wants and cheaper.
                    var door = m_Doors.Contains(index);
                    var ground = door ? m_Map.GetAverageZ(x, y) : 0;
                    var bestZ = 0;
                    var bestGap = Int32.MaxValue;

                    for (var d = 0; d < 8 && (door || !m_TileOk[o]); d++)
                    {
                        int nx = x + DX[d], ny = y + DY[d];

                        if (nx < 0 || ny < 0 || nx >= m_Map.Width || ny >= m_Map.Height)
                        {
                            continue;
                        }

                        int nz;
                        var inside = nx / m_Pitch == cx && ny / m_Pitch == cy;

                        if (inside)
                        {
                            var t = ((ny - (cy * m_Pitch)) * m_Pitch) + (nx - (cx * m_Pitch));

                            if (!m_TileSeed[t])
                            {
                                continue;
                            }

                            nz = m_TileZ[t];
                        }
                        else if (!StandZ(m_Map, nx, ny, out nz))
                        {
                            continue;
                        }

                        var from = new Point3D(nx, ny, nz);

                        int landed;

                        m_Probes++;

                        // Stepping from the neighbour back towards us is the reverse of d.
                        if (!CalcMoves.CheckMovement(from, m_Map, from, (Direction)((d + 4) & 7), out landed))
                        {
                            continue;
                        }

                        if (!door)
                        {
                            m_TileOk[o] = true;
                            m_TileZ[o] = landed;
                            continue;
                        }

                        var gap = Math.Abs(landed - ground);

                        if (gap < bestGap)
                        {
                            bestGap = gap;
                            bestZ = landed;
                        }
                    }

                    if (door && bestGap < Int32.MaxValue)
                    {
                        m_TileOk[o] = true;
                        m_TileZ[o] = bestZ;
                    }

                    any |= m_TileOk[o];
                }

                m_CellStart[cell + 1] = m_CellStart[cell];

                for (var o = 0; o < tiles; o++)
                {
                    m_AllOwner[basis + o] = 0;
                    m_AllZ[basis + o] = (sbyte)m_TileZ[o];
                }

                if (!any)
                {
                    return;
                }

                // The cell's pieces: the strongly connected sets of its walkable
                // tiles under the step rule in ITS direction (Tarjan). A flood
                // that joined two tiles when a step was legal either way made a
                // drop off a ledge a two-way link and a route up a bank nothing
                // climbs; now the top and the foot of a drop are two pieces, and
                // the drop is a one-way edge between them (Borders, SameCell).
                // Every walkable tile gets a piece -- an adopted tile that no
                // standable one reaches is a piece of its own, as the orphan
                // pass used to make it -- in centre-first order, so the most
                // central piece is ordinal zero.
                for (var o = 0; o < tiles; o++)
                {
                    m_Index[o] = -1;
                    m_Low[o] = 0;
                    m_OnStack[o] = false;
                }

                m_Counter = 0;
                m_StackTop = 0;

                var made = 0;

                foreach (var seed in m_Order)
                {
                    if (!m_TileOk[seed] || m_Index[seed] >= 0)
                    {
                        continue;
                    }

                    made = Pieces(cell, cx, cy, seed, made);
                }
            }

            /// <summary>
            /// Tarjan's search from one tile: every piece rooted below it is emitted
            /// as a node (Emit) as it completes. Recursive; a cell is at most 256 tiles.
            /// </summary>
            private int Pieces(int cell, int cx, int cy, int v, int made)
            {
                m_Index[v] = m_Low[v] = m_Counter++;
                m_Stack[m_StackTop++] = v;
                m_OnStack[v] = true;

                int vx = v % m_Pitch, vy = v / m_Pitch;

                for (var d = 0; d < 8; d++)
                {
                    int nx = vx + DX[d], ny = vy + DY[d];

                    if (nx < 0 || ny < 0 || nx >= m_Pitch || ny >= m_Pitch)
                    {
                        continue;
                    }

                    var w = (ny * m_Pitch) + nx;

                    if (!m_TileOk[w])
                    {
                        continue;
                    }

                    if (m_Index[w] < 0)
                    {
                        if (!Step(cx, cy, vx, vy, m_TileZ[v], d, m_TileZ[w]))
                        {
                            continue;
                        }

                        made = Pieces(cell, cx, cy, w, made);
                        m_Low[v] = Math.Min(m_Low[v], m_Low[w]);
                    }
                    else if (m_OnStack[w] && Step(cx, cy, vx, vy, m_TileZ[v], d, m_TileZ[w]))
                    {
                        m_Low[v] = Math.Min(m_Low[v], m_Index[w]);
                    }
                }

                if (m_Low[v] == m_Index[v])
                {
                    made = Emit(cell, v, made);
                }

                return made;
            }

            /// <summary>
            /// One piece off the stack, and its node: the rep a road tile if it has
            /// one, else its most central tile (m_Order is centre-first). Past
            /// MaxPerCell the piece is left unrepresented and counted (m_Crowded),
            /// as the flood left its remainder -- vanishingly rare, and it must not
            /// corrupt the ordinals.
            /// </summary>
            private int Emit(int cell, int root, int made)
            {
                var tiles = m_Pitch * m_Pitch;
                var basis = cell * tiles;
                var crowded = made >= MaxPerCell;
                var comp = crowded ? -1 : made;
                int w;

                do
                {
                    w = m_Stack[--m_StackTop];
                    m_OnStack[w] = false;
                    m_TileComp[w] = comp;

                    if (!crowded)
                    {
                        m_AllOwner[basis + w] = (byte)(comp + 1);
                        m_AllZ[basis + w] = (sbyte)m_TileZ[w];
                    }
                }
                while (w != root);

                if (crowded)
                {
                    m_Crowded++;
                    return made;
                }

                var rep = -1;
                var repRoad = false;

                foreach (var o in m_Order)
                {
                    if (m_TileComp[o] != comp)
                    {
                        continue;
                    }

                    if (rep < 0)
                    {
                        rep = o;
                    }

                    if (m_TileRoad[o])
                    {
                        rep = o;
                        repRoad = true;
                        break;
                    }
                }

                m_Offsets.Add((byte)((rep % m_Pitch) | ((rep / m_Pitch) << 4)));
                m_Zs.Add((sbyte)m_TileZ[rep]);
                m_Roads.Add((byte)(repRoad ? 1 : 0));

                m_CellStart[cell + 1]++;

                return made + 1;
            }

            /// <summary>
            /// Every node this one can step to, found by testing the single steps across
            /// its cell's border. Exact, and the whole point of the component invariant:
            /// inside a node no test is needed, and outside it one step is enough.
            /// </summary>
            private void Borders(int node)
            {
                var cell = m_Grid.NodeCell(node);
                var cx = cell % m_Grid.Cols;
                var cy = cell / m_Grid.Cols;
                var ord = m_Grid.Ordinal(node);
                var tiles = m_Pitch * m_Pitch;
                var basis = cell * tiles;

                m_OutStart[node + 1] = m_OutStart[node];

                // A node reached from two different border tiles must be recorded once.
                // Keyed on (cell direction, ordinal), which is 8 x 16 and so will not fit
                // a single word.
                for (var i = 0; i < 9; i++)
                {
                    m_Seen[i] = 0;
                }

                // Only the rim: an interior tile has all eight neighbours in its own
                // cell, so it can carry no border edge. At pitch 4 that is 12 tiles of
                // 16; at pitch 16 it is 60 of 256, which is what makes a big cell cheap.
                for (var o = 0; o < tiles; o++)
                {
                    int ox = o % m_Pitch, oy = o / m_Pitch;

                    if (ox != 0 && oy != 0 && ox != m_Pitch - 1 && oy != m_Pitch - 1)
                    {
                        continue;
                    }

                    if (m_AllOwner[basis + o] != ord + 1)
                    {
                        continue;
                    }

                    int sx = (cx * m_Pitch) + ox, sy = (cy * m_Pitch) + oy;

                    var from = new Point3D(sx, sy, m_AllZ[basis + o]);

                    for (var d = 0; d < 8; d++)
                    {
                        int nx = ox + DX[d], ny = oy + DY[d];

                        // Inside the cell is the node's own business.
                        if (nx >= 0 && ny >= 0 && nx < m_Pitch && ny < m_Pitch)
                        {
                            continue;
                        }

                        int tx = sx + DX[d], ty = sy + DY[d];

                        if (tx < 0 || ty < 0 || tx >= m_Map.Width || ty >= m_Map.Height)
                        {
                            continue;
                        }

                        // The cell the step actually lands in, which for a diagonal out
                        // of a non-corner tile is not the cell that way.
                        var tc = m_Grid.Index(tx / m_Pitch, ty / m_Pitch);

                        if (tc < 0)
                        {
                            continue;
                        }

                        var owner = m_AllOwner[(tc * tiles) +
                            (((ty % m_Pitch) * m_Pitch) + (tx % m_Pitch))];

                        if (owner == 0)
                        {
                            continue;
                        }

                        var hit = owner - 1;
                        var cd = DirOf((tx / m_Pitch) - cx, (ty / m_Pitch) - cy);

                        if (cd < 0 || (m_Seen[cd] & (1 << hit)) != 0)
                        {
                            continue;
                        }

                        int landed;

                        m_Probes++;

                        if (!CalcMoves.CheckMovement(from, m_Map, from, (Direction)d, out landed))
                        {
                            continue;
                        }

                        // Against the target TILE's height, not the target node's rep: a
                        // node spanning a slope or a stair has its rep several z away.
                        // Arriving at the right x,y at a very different height is walking
                        // under a bridge, not onto it.
                        if (Math.Abs(landed - m_AllZ[(tc * tiles) +
                                (((ty % m_Pitch) * m_Pitch) + (tx % m_Pitch))]) > 8)
                        {
                            continue;
                        }

                        m_Seen[cd] |= 1 << hit;

                        m_Edges.Add((byte)((cd << 4) | hit));
                        m_OutStart[node + 1]++;
                    }
                }

                // The cell's own one-way edges: a legal step from a tile of this
                // node to a tile of another node of the same cell. The pieces are
                // strongly connected, so such a step is one-way by construction
                // (a two-way link would have made them one piece): a drop off a
                // ledge, a gate that opens one way. Every tile, not only the rim.
                for (var o = 0; o < tiles; o++)
                {
                    if (m_AllOwner[basis + o] != ord + 1)
                    {
                        continue;
                    }

                    int ox = o % m_Pitch, oy = o / m_Pitch;
                    var from = new Point3D((cx * m_Pitch) + ox, (cy * m_Pitch) + oy, m_AllZ[basis + o]);

                    for (var d = 0; d < 8; d++)
                    {
                        int nx = ox + DX[d], ny = oy + DY[d];

                        if (nx < 0 || ny < 0 || nx >= m_Pitch || ny >= m_Pitch)
                        {
                            continue;
                        }

                        var t = (ny * m_Pitch) + nx;
                        var owner = m_AllOwner[basis + t];

                        if (owner == 0 || owner - 1 == ord)
                        {
                            continue;
                        }

                        var hit = owner - 1;

                        if ((m_Seen[SameCell] & (1 << hit)) != 0)
                        {
                            continue;
                        }

                        int landed;

                        m_Probes++;

                        if (!CalcMoves.CheckMovement(from, m_Map, from, (Direction)d, out landed)
                            || Math.Abs(landed - m_AllZ[basis + t]) > 8)
                        {
                            continue;
                        }

                        m_Seen[SameCell] |= 1 << hit;

                        m_Edges.Add((byte)((SameCell << 4) | hit));
                        m_OutStart[node + 1]++;
                    }
                }
            }

            /// <summary>One legal step between two tiles of the same cell.</summary>
            private bool Step(int cx, int cy, int ox, int oy, int z, int d, int toZ)
            {
                var from = new Point3D((cx * m_Pitch) + ox, (cy * m_Pitch) + oy, z);

                int landed;

                m_Probes++;

                if (!CalcMoves.CheckMovement(from, m_Map, from, (Direction)d, out landed))
                {
                    return false;
                }

                return Math.Abs(landed - toZ) <= 8;
            }

            /// <summary>
            /// A standable height on this tile nearest the ground: the land itself, or a
            /// surface laid over it -- a bridge deck, a floor. Roofs lose to ground.
            /// </summary>
            internal static bool StandZ(Map map, int x, int y, out int z)
            {
                z = 0;

                var land = map.Tiles.GetLandTile(x, y);
                var avg = map.GetAverageZ(x, y);
                var best = Int32.MaxValue;

                if (!land.Ignored && (TileData.LandTable[land.ID & TileData.MaxLandValue].Flags & TileFlag.Impassable) == 0 &&
                    map.CanFit(x, y, avg, 16, false, false, true))
                {
                    z = avg;
                    best = 0;
                }

                foreach (var s in map.Tiles.GetStaticTiles(x, y))
                {
                    var data = TileData.ItemTable[s.ID & TileData.MaxItemValue];

                    if ((data.Flags & TileFlag.Surface) == 0 || (data.Flags & TileFlag.Impassable) != 0)
                    {
                        continue;
                    }

                    var top = s.Z + data.CalcHeight;
                    var dz = Math.Abs(top - avg);

                    if (dz < best && map.CanFit(x, y, top, 16, false, false, true))
                    {
                        z = top;
                        best = dz;
                    }
                }

                return best != Int32.MaxValue;
            }
        }
    }
}
