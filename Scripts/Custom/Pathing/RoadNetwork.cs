using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

using Server.Mobiles;

using CalcMoves = Server.Movement.Movement;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// The road network as a graph of junctions and roads, built once for the whole
    /// facet and kept on disk -- what every Britannian knows about how to get anywhere.
    ///
    /// This is how real navigation software is put together, and for the same reasons.
    /// OSRM, Valhalla and GraphHopper do not search the map; they extract a graph from
    /// it once -- intersections as nodes, the road between two intersections as one edge
    /// carrying its full geometry -- and every query is a search over that small graph.
    /// Arbitrary start and end points are snapped onto the nearest edge ("phantom
    /// nodes"), the last mile off the network is handled separately, and a vehicle that
    /// leaves its route is re-routed from where it is, with the road it could not use
    /// taken out of consideration.
    ///
    /// RoadGraph, before this, was the opposite design: a 4-tile lattice discovered per
    /// trip, gap hops guessed at query time, and a waypoint list whose connectivity was
    /// only ever assumed. The walker then found out the hard way which assumptions were
    /// wrong, 1,100 tiles into the journey. Here nothing is assumed. Every edge is walked
    /// tile by tile with the engine's own movement rule when the network is built, in
    /// both directions, and what is stored is that walk -- so following a road at run
    /// time is replaying steps already known to work, not path-finding.
    ///
    /// Build pipeline:
    ///
    ///   1. road cells     land tiles named as road, straight from the map file
    ///   2. unit links     each cell to each neighbour, walked with CheckMovement
    ///   3. short bridges  components joined by the tile pathfinder (bridges, gates)
    ///   4. long bridges   components joined by CoarsePath (breaks in the road)
    ///   5. landmarks      a cell every few along the network; Voronoi regions over it
    ///   6. junctions      landmarks whose region-graph degree is not two
    ///   7. edges          the chain of regions between two junctions, walked both ways
    /// </summary>
    public sealed class RoadNetwork
    {
        public const int FileVersion = 1;

        private const int C = RoadGraph.CellSize;

        /// <summary>Landmark pitch along the network, in cells.</summary>
        public static int LandmarkSpacing = 3;

        /// <summary>Longest gap closed with the tile pathfinder.</summary>
        public static int ShortBridgeTiles = 34;

        /// <summary>Longest gap closed with CoarsePath.</summary>
        public static int LongBridgeTiles = 220;

        /// <summary>
        /// Fragments smaller than this are not worth bridging to. Dirt occurs in scraps --
        /// a yard, a worn patch -- and joining every scrap to the highway fills the graph
        /// with spurs that go nowhere.
        ///
        /// The first build used 3 and the map showed what that costs: Britannia's open
        /// grassland is freckled with two-by-two patches of natural dirt, and the tile
        /// pathfinder dutifully joined each one to its neighbours and to the highway, so
        /// the "road network" grew straight diagonal roads across every meadow on the
        /// continent. They are walkable, and they are not roads.
        /// </summary>
        public static int MinShortComponent = 12;

        public static int MinLongComponent = 25;

        /// <summary>
        /// Smallest connected run of road, in cells, kept in the network at all once
        /// bridging is done. Twelve cells is about fifty tiles of road.
        /// </summary>
        public static int MinRoadComponent = 12;

        public static int MaxLongAttempts = 400;

        /// <summary>How far past a dead end to look for the road carrying on, in tiles.</summary>
        public static int GapTiles = 250;

        public static int MaxGapAttempts = 900;

        /// <summary>
        /// Furthest the tile pathfinder is ever asked to reach. It refuses anything much
        /// past 38 tiles outright -- no worse path, no path at all.
        /// </summary>
        public const int AStarReach = 34;

        // -- the graph -------------------------------------------------------------

        public sealed class Node
        {
            public int Id;
            public Point3D Loc;

            /// <summary>The region the junction sits in, when it has a name -- "Britain", "Cove".</summary>
            public string Place;

            public readonly List<int> Edges = new List<int>();
        }

        public sealed class Edge
        {
            public int Id, A, B;

            /// <summary>Tiles[0] is node A, the last is node B, and each is a single step from the one before.</summary>
            public Point3D[] Tiles;

            /// <summary>Tiles that are not on road -- the length of any CoarsePath crossing in this edge.</summary>
            public int OffRoad;

            public int MinX, MinY, MaxX, MaxY;

            public int Length { get { return Tiles.Length - 1; } }

            /// <summary>Search cost. Off-road ground counts double, so a road is preferred to a shortcut through the woods.</summary>
            public int Cost { get { return Length + OffRoad; } }

            public int Other(int node)
            {
                return node == A ? B : A;
            }
        }

        public struct Snap
        {
            public int Edge;
            public int Index;
            public Point3D Tile;
            public int Distance;
        }

        public sealed class BuildReport
        {
            public int Cells, UnitLinks, Components, ComponentsAfterShort, ComponentsAfterLong, Largest;
            public int ShortTried, ShortAdded, LongTried, LongAdded, Landmarks, Chains, ChainsDropped, ReverseFailed, CellsKept;
            public int GapsTried, GapsClosed;
            public long ScanMs, LinkMs, ShortMs, LongMs, GraphMs, GapMs, TotalMs;

            public readonly List<Point3D> Failures = new List<Point3D>();
            public readonly List<string> FailureWhy = new List<string>();

            /// <summary>Tile runs of every bridge added, and whether each was a long one.</summary>
            public readonly List<Point3D[]> Bridges = new List<Point3D[]>();
            public readonly List<bool> BridgeLong = new List<bool>();

            public List<string> Lines()
            {
                return new List<string>
                {
                    String.Format("  road cells {0}, verified unit links {1}  ({2}ms scan, {3}ms links)",
                        Cells, UnitLinks, ScanMs, LinkMs),
                    String.Format("  components {0} -> {1} after {2}/{3} short bridges ({4}ms) -> {5} after {6}/{7} long bridges ({8}ms)",
                        Components, ComponentsAfterShort, ShortAdded, ShortTried, ShortMs,
                        ComponentsAfterLong, LongAdded, LongTried, LongMs),
                    String.Format("  largest component {0} cells; {1} cells kept in runs of {2}+; {3} landmarks, {4} chains, {5} dropped, {6} not walkable in reverse ({7}ms)",
                        Largest, CellsKept, MinRoadComponent, Landmarks, Chains, ChainsDropped, ReverseFailed, GraphMs),
                    String.Format("  road ends joined to where the road carries on: {0} of {1} tried ({2}ms)",
                        GapsClosed, GapsTried, GapMs),
                    String.Format("  total {0}ms", TotalMs)
                };
            }
        }

        public readonly Map Map;
        public readonly List<Node> Nodes = new List<Node>();
        public readonly List<Edge> Edges = new List<Edge>();

        /// <summary>Null for a network loaded from disk.</summary>
        public BuildReport Report { get; private set; }

        private const int BucketTiles = 16;
        private readonly Dictionary<int, List<long>> m_Buckets = new Dictionary<int, List<long>>();

        private RoadNetwork(Map map)
        {
            Map = map;
        }

        public int TotalTiles
        {
            get
            {
                var n = 0;

                foreach (var e in Edges)
                {
                    n += e.Length;
                }

                return n;
            }
        }

        public string Describe()
        {
            var places = new HashSet<string>();

            foreach (var n in Nodes)
            {
                if (n.Place != null)
                {
                    places.Add(n.Place);
                }
            }

            return String.Format("{0} road network: {1} junctions, {2} roads, {3} tiles of track, {4} named places",
                Map, Nodes.Count, Edges.Count, TotalTiles, places.Count);
        }

        // -- registry and persistence ---------------------------------------------

        private static readonly Dictionary<Map, RoadNetwork> m_Networks = new Dictionary<Map, RoadNetwork>();

        /// <summary>
        /// Cache/Pathing, not Saves: a world save rewrites Saves wholesale and deletes
        /// anything in it that is not world data. The first network written there was
        /// gone after another shard in the same tree saved.
        /// </summary>
        public static string FileFor(Map map)
        {
            return Path.Combine(Core.BaseDirectory, "Cache", "Pathing", "roads-" + map.Name + ".bin");
        }

        /// <summary>
        /// The network for a map, read from disk on first use. Null when it has never
        /// been built: building walks every road on the facet and is a deliberate act,
        /// not something to trigger from inside an NPC's decision.
        /// </summary>
        public static RoadNetwork Get(Map map)
        {
            if (map == null || map == Map.Internal)
            {
                return null;
            }

            // Read from worker threads by the planner, so the registry is locked. The
            // networks in it are not: once published, nothing writes to one again.
            lock (m_Networks)
            {
                RoadNetwork net;

                if (m_Networks.TryGetValue(map, out net))
                {
                    return net;
                }

                net = Load(map);

                if (net != null)
                {
                    m_Networks[map] = net;
                }

                return net;
            }
        }

        public static void Initialize()
        {
            // Load before any worker can ask, so no search thread ever does file I/O.
            EventSink.ServerStarted += () => Get(Map.Felucca);
        }

        /// <summary>What the file depends on. Change any of it and the file is stale.</summary>
        private static string Signature()
        {
            return RoadGraph.RuleSignature() + "|" +
                   LandmarkSpacing + "|" + ShortBridgeTiles + "|" + LongBridgeTiles + "|" +
                   MinShortComponent + "|" + MinLongComponent + "|" + MinRoadComponent + "|" + GapTiles;
        }

        private void Save()
        {
            var path = FileFor(Map);

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(FileVersion);
                w.Write(Map.Name);
                w.Write(Signature());

                w.Write(Nodes.Count);

                foreach (var n in Nodes)
                {
                    w.Write((short)n.Loc.X);
                    w.Write((short)n.Loc.Y);
                    w.Write((sbyte)n.Loc.Z);
                    w.Write(n.Place ?? "");
                }

                w.Write(Edges.Count);

                foreach (var e in Edges)
                {
                    w.Write(e.A);
                    w.Write(e.B);
                    w.Write(e.OffRoad);
                    w.Write(e.Tiles.Length);

                    foreach (var t in e.Tiles)
                    {
                        w.Write((short)t.X);
                        w.Write((short)t.Y);
                        w.Write((sbyte)t.Z);
                    }
                }
            }
        }

        private static RoadNetwork Load(Map map)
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
                    if (r.ReadInt32() != FileVersion || r.ReadString() != map.Name || r.ReadString() != Signature())
                    {
                        Console.WriteLine("RoadNetwork: {0} is stale -- rebuild it", path);
                        return null;
                    }

                    var net = new RoadNetwork(map);
                    var nodes = r.ReadInt32();

                    for (var i = 0; i < nodes; i++)
                    {
                        var x = r.ReadInt16();
                        var y = r.ReadInt16();
                        var z = r.ReadSByte();
                        var place = r.ReadString();

                        net.Nodes.Add(new Node
                        {
                            Id = i,
                            Loc = new Point3D(x, y, z),
                            Place = place.Length == 0 ? null : place
                        });
                    }

                    var edges = r.ReadInt32();

                    for (var i = 0; i < edges; i++)
                    {
                        var e = new Edge { Id = i, A = r.ReadInt32(), B = r.ReadInt32(), OffRoad = r.ReadInt32() };
                        var count = r.ReadInt32();

                        e.Tiles = new Point3D[count];

                        for (var k = 0; k < count; k++)
                        {
                            var x = r.ReadInt16();
                            var y = r.ReadInt16();
                            var z = r.ReadSByte();

                            e.Tiles[k] = new Point3D(x, y, z);
                        }

                        net.Edges.Add(e);
                    }

                    net.Index();

                    return net;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("RoadNetwork: could not read {0}: {1}", path, ex.Message);
                return null;
            }
        }

        private void Index()
        {
            foreach (var n in Nodes)
            {
                n.Edges.Clear();
            }

            m_Buckets.Clear();

            foreach (var e in Edges)
            {
                Nodes[e.A].Edges.Add(e.Id);

                if (e.B != e.A)
                {
                    Nodes[e.B].Edges.Add(e.Id);
                }

                e.MinX = e.MinY = Int32.MaxValue;
                e.MaxX = e.MaxY = Int32.MinValue;

                for (var k = 0; k < e.Tiles.Length; k++)
                {
                    var t = e.Tiles[k];

                    e.MinX = Math.Min(e.MinX, t.X);
                    e.MinY = Math.Min(e.MinY, t.Y);
                    e.MaxX = Math.Max(e.MaxX, t.X);
                    e.MaxY = Math.Max(e.MaxY, t.Y);

                    if (k % 2 != 0 && k != e.Tiles.Length - 1)
                    {
                        continue;
                    }

                    var key = BucketKey(t.X / BucketTiles, t.Y / BucketTiles);

                    List<long> list;

                    if (!m_Buckets.TryGetValue(key, out list))
                    {
                        m_Buckets[key] = list = new List<long>();
                    }

                    list.Add(((long)e.Id << 24) | (uint)k);
                }
            }
        }

        private static int BucketKey(int bx, int by)
        {
            return (by << 16) | (bx & 0xFFFF);
        }

        // -- snapping ----------------------------------------------------------------

        /// <summary>
        /// Points on the network near <paramref name="p"/>, nearest first, at least
        /// <paramref name="spread"/> tiles apart from one another.
        ///
        /// Spread matters for the same reason it did in RoadGraph: if the nearest point on
        /// the road is unreachable because it is on the far side of a river, so is every
        /// other point within a few tiles of it, and ten candidates from the same spot are
        /// one candidate tried ten times.
        /// </summary>
        public List<Snap> Nearest(Point3D p, int radius, int want, int spread, HashSet<int> banned)
        {
            var found = new List<Snap>();
            var ring = new List<Snap>();

            var bx = p.X / BucketTiles;
            var by = p.Y / BucketTiles;
            var rings = (radius / BucketTiles) + 1;

            for (var r = 0; r <= rings && found.Count < want; r++)
            {
                ring.Clear();

                for (var dx = -r; dx <= r; dx++)
                {
                    for (var dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || bx + dx < 0 || by + dy < 0)
                        {
                            continue;
                        }

                        List<long> list;

                        if (!m_Buckets.TryGetValue(BucketKey(bx + dx, by + dy), out list))
                        {
                            continue;
                        }

                        foreach (var entry in list)
                        {
                            var e = (int)(entry >> 24);

                            if (banned != null && banned.Contains(e))
                            {
                                continue;
                            }

                            var k = (int)(entry & 0xFFFFFF);
                            var t = Edges[e].Tiles[k];
                            var d = Math.Max(Math.Abs(t.X - p.X), Math.Abs(t.Y - p.Y));

                            if (d <= radius)
                            {
                                ring.Add(new Snap { Edge = e, Index = k, Tile = t, Distance = d });
                            }
                        }
                    }
                }

                ring.Sort((a, b) => a.Distance.CompareTo(b.Distance));

                foreach (var s in ring)
                {
                    if (found.Count >= want)
                    {
                        break;
                    }

                    var clear = true;

                    foreach (var f in found)
                    {
                        if (Math.Max(Math.Abs(f.Tile.X - s.Tile.X), Math.Abs(f.Tile.Y - s.Tile.Y)) < spread)
                        {
                            clear = false;
                            break;
                        }
                    }

                    if (clear)
                    {
                        found.Add(s);
                    }
                }
            }

            return found;
        }

        /// <summary>Junctions whose place name contains <paramref name="name"/>.</summary>
        public List<Node> FindPlace(string name)
        {
            var list = new List<Node>();

            foreach (var n in Nodes)
            {
                if (n.Place != null && n.Place.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    list.Add(n);
                }
            }

            return list;
        }

        // -- walking primitives, shared by the builder and the router -------------------

        private static readonly int[] DX = { 0, 1, 1, 1, 0, -1, -1, -1 };
        private static readonly int[] DY = { -1, -1, 0, 1, 1, 1, 0, -1 };

        public static int DirTo(int ax, int ay, int bx, int by)
        {
            var sx = Math.Sign(bx - ax);
            var sy = Math.Sign(by - ay);

            switch (((sx + 1) * 3) + (sy + 1))
            {
                case 0: return 7; // up
                case 1: return 6; // west
                case 2: return 5; // left
                case 3: return 0; // north
                case 5: return 4; // south
                case 6: return 1; // right
                case 7: return 2; // east
                case 8: return 3; // down
            }

            return -1;
        }

        private static bool Try(Map map, ref Point3D at, int d, List<byte> steps, List<sbyte> zs)
        {
            int z;

            // No mobile: build-time and plan-time walks ignore whoever happens to be
            // standing on the road, and treat doors as passable. Both are things the
            // walker deals with when it gets there, not facts about the road.
            if (!CalcMoves.CheckMovement(at, map, at, (Direction)d, out z))
            {
                return false;
            }

            at = new Point3D(at.X + DX[d], at.Y + DY[d], z);

            if (steps != null)
            {
                steps.Add((byte)d);
                zs.Add((sbyte)z);
            }

            return true;
        }

        private static void Rollback(List<byte> steps, List<sbyte> zs, int mark)
        {
            if (steps != null && steps.Count > mark)
            {
                steps.RemoveRange(mark, steps.Count - mark);
                zs.RemoveRange(mark, zs.Count - mark);
            }
        }

        /// <summary>
        /// Straight at a tile, stepping round single obstructions. Leaves the lists
        /// untouched on failure.
        /// </summary>
        internal static bool Greedy(Map map, ref Point3D loc, int tx, int ty, int maxSteps, List<byte> steps, List<sbyte> zs)
        {
            var at = loc;
            var mark = steps == null ? 0 : steps.Count;

            for (var n = 0; n <= maxSteps; n++)
            {
                if (at.X == tx && at.Y == ty)
                {
                    loc = at;
                    return true;
                }

                var d = DirTo(at.X, at.Y, tx, ty);

                if (Try(map, ref at, d, steps, zs))
                {
                    continue;
                }

                // Either neighbouring direction, if it still gets us nearer. Measured as
                // x+y: on a diagonal neither swerve changes the Chebyshev distance, so a
                // Chebyshev test would forbid swerving exactly where it is needed.
                var man = Math.Abs(tx - at.X) + Math.Abs(ty - at.Y);
                var moved = false;

                foreach (var s in new[] { (d + 7) & 7, (d + 1) & 7 })
                {
                    if (Math.Abs(tx - (at.X + DX[s])) + Math.Abs(ty - (at.Y + DY[s])) < man &&
                        Try(map, ref at, s, steps, zs))
                    {
                        moved = true;
                        break;
                    }
                }

                if (!moved)
                {
                    Rollback(steps, zs, mark);
                    return false;
                }
            }

            Rollback(steps, zs, mark);
            return false;
        }

        /// <summary>The tile pathfinder, replayed through CheckMovement so the z values are real.</summary>
        private static bool AStar(Map map, ref Point3D loc, Point3D target, List<byte> steps, List<sbyte> zs)
        {
            if (Utility.InRange(loc, target, 1))
            {
                return Greedy(map, ref loc, target.X, target.Y, 2, steps, zs);
            }

            var path = new MovementPath(loc, target, map);

            if (!path.Success)
            {
                return false;
            }

            var at = loc;
            var mark = steps == null ? 0 : steps.Count;

            foreach (var dir in path.Directions)
            {
                if (!Try(map, ref at, (int)(dir & Direction.Mask), steps, zs))
                {
                    Rollback(steps, zs, mark);
                    return false;
                }
            }

            if (at.X != target.X || at.Y != target.Y)
            {
                Rollback(steps, zs, mark);
                return false;
            }

            loc = at;
            return true;
        }

        /// <summary>
        /// Turn a list of targets into a walked, step-by-step track.
        ///
        /// Each target is reached exactly. The cheap attempt is a straight walk; when that
        /// fails the tile pathfinder is tried against the target and then against targets
        /// further along, which is how a track gets round a building that sits across a
        /// run of road cells. A target that nothing can reach fails the whole track, and
        /// <paramref name="failedAt"/> says which -- that is the tile to put on a map.
        /// </summary>
        public static bool Realize(Map map, Point3D start, IList<Point3D> targets, List<byte> steps, List<sbyte> zs,
            out Point3D end, out int failedAt)
        {
            var loc = start;
            failedAt = -1;

            for (var t = 0; t < targets.Count; t++)
            {
                var target = targets[t];

                if (loc.X == target.X && loc.Y == target.Y)
                {
                    continue;
                }

                var reach = Math.Max(Math.Abs(target.X - loc.X), Math.Abs(target.Y - loc.Y));

                if (reach <= 16 && Greedy(map, ref loc, target.X, target.Y, (reach * 2) + 4, steps, zs))
                {
                    continue;
                }

                var ok = false;
                var skip = 0;

                for (var k = t; k < targets.Count; k += ++skip)
                {
                    if (!Utility.InRange(loc, targets[k], AStarReach))
                    {
                        break;
                    }

                    if (AStar(map, ref loc, targets[k], steps, zs))
                    {
                        t = k;
                        ok = true;
                        break;
                    }
                }

                if (!ok)
                {
                    failedAt = t;
                    end = loc;
                    return false;
                }
            }

            end = loc;
            return true;
        }

        public static Point3D[] Expand(Point3D start, List<byte> steps, List<sbyte> zs)
        {
            var tiles = new Point3D[steps.Count + 1];
            tiles[0] = start;

            for (var i = 0; i < steps.Count; i++)
            {
                var prev = tiles[i];
                tiles[i + 1] = new Point3D(prev.X + DX[steps[i]], prev.Y + DY[steps[i]], zs[i]);
            }

            return tiles;
        }

        private static string PlaceName(Map map, Point3D p)
        {
            for (var r = Region.Find(p, map); r != null; r = r.Parent)
            {
                if (!r.IsDefault && !String.IsNullOrEmpty(r.Name))
                {
                    return r.Name;
                }
            }

            return null;
        }

        // -- building -------------------------------------------------------------------

        /// <summary>
        /// Build the network over <paramref name="area"/>, keep it, and write it to disk.
        /// Runs on the calling thread and takes a while; see the report for how long.
        /// </summary>
        public static RoadNetwork Build(Map map, Rectangle2D area, Action<string> log)
        {
            var builder = new Builder(map, area, log ?? (s => { }));
            var net = builder.Run();

            // Published only when finished: gap closing splits roads, and a worker must
            // never see a network half way through that.
            lock (m_Networks)
            {
                m_Networks[map] = net;
            }

            net.Save();

            return net;
        }

        private delegate bool BridgeTest(int a, int b, out Point3D[] tiles);

        private struct Cand
        {
            public int I, J, Dist;
        }

        private sealed class Builder
        {
            private readonly Map m_Map;
            private readonly Rectangle2D m_Area;
            private readonly Action<string> m_Log;
            private readonly BuildReport m_Report = new BuildReport();

            private int m_Cols, m_Rows, m_Count;
            private int[] m_Grid, m_X, m_Y, m_Z;
            private byte[] m_Out;
            private int[] m_Parent, m_Size;

            private readonly List<Point3D[]> m_Bridges = new List<Point3D[]>();
            private readonly List<int> m_BridgeA = new List<int>();
            private readonly List<int> m_BridgeB = new List<int>();
            private readonly List<bool> m_BridgeLong = new List<bool>();

            private int[] m_AdjStart, m_AdjTo, m_AdjW, m_AdjBridge;

            private PathWalker m_Probe;

            public Builder(Map map, Rectangle2D area, Action<string> log)
            {
                m_Map = map;
                m_Area = area;
                m_Log = log;
            }

            public RoadNetwork Run()
            {
                var total = Stopwatch.StartNew();

                try
                {
                    Scan();
                    Link();

                    m_Report.Components = Components();
                    m_Log(String.Format("{0} cells, {1} unit links, {2} components", m_Count, m_Report.UnitLinks, m_Report.Components));

                    ShortBridges();
                    m_Report.ComponentsAfterShort = Components();
                    m_Log(String.Format("short bridges {0}/{1}, {2} components", m_Report.ShortAdded, m_Report.ShortTried, m_Report.ComponentsAfterShort));

                    LongBridges();
                    m_Report.ComponentsAfterLong = Components();
                    m_Log(String.Format("long bridges {0}/{1}, {2} components", m_Report.LongAdded, m_Report.LongTried, m_Report.ComponentsAfterLong));

                    var net = Graph();
                    net.Index();

                    CloseGaps(net);
                    m_Log(String.Format("gaps closed {0}/{1}", m_Report.GapsClosed, m_Report.GapsTried));

                    m_Report.TotalMs = total.ElapsedMilliseconds;
                    net.Report = m_Report;
                    net.Index();

                    return net;
                }
                finally
                {
                    if (m_Probe != null)
                    {
                        m_Probe.Delete();
                    }
                }
            }

            private Point3D Rep(int i)
            {
                return new Point3D(m_X[i], m_Y[i], m_Z[i]);
            }

            private int CellAt(int cx, int cy)
            {
                return cx < 0 || cy < 0 || cx >= m_Cols || cy >= m_Rows ? -1 : m_Grid[(cy * m_Cols) + cx];
            }

            private int CellCheb(int i, int j)
            {
                return Math.Max(Math.Abs((m_X[i] / C) - (m_X[j] / C)), Math.Abs((m_Y[i] / C) - (m_Y[j] / C)));
            }

            // 1. road cells ------------------------------------------------------------

            private void Scan()
            {
                var sw = Stopwatch.StartNew();

                m_Cols = m_Map.Width / C;
                m_Rows = m_Map.Height / C;
                m_Grid = new int[m_Cols * m_Rows];

                for (var i = 0; i < m_Grid.Length; i++)
                {
                    m_Grid[i] = -1;
                }

                var xs = new List<int>();
                var ys = new List<int>();
                var ds = new List<int>();

                var ids = new short[64];
                var zs = new sbyte[64];

                var bx1 = Math.Max(0, m_Area.X) >> 3;
                var by1 = Math.Max(0, m_Area.Y) >> 3;
                var bx2 = Math.Min(m_Map.Width, m_Area.X + m_Area.Width) >> 3;
                var by2 = Math.Min(m_Map.Height, m_Area.Y + m_Area.Height) >> 3;

                using (var land = new LandReader(m_Map))
                {
                    for (var bx = bx1; bx < bx2; bx++)
                    {
                        for (var by = by1; by < by2; by++)
                        {
                            if (!land.Read(bx, by, ids, zs))
                            {
                                continue;
                            }

                            for (var i = 0; i < 64; i++)
                            {
                                if (!RoadGraph.IsRoadTile(ids[i] & TileData.MaxLandValue))
                                {
                                    continue;
                                }

                                var tx = (bx << 3) + (i & 0x7);
                                var ty = (by << 3) + (i >> 3);
                                var cx = tx / C;
                                var cy = ty / C;

                                if (cx >= m_Cols || cy >= m_Rows)
                                {
                                    continue;
                                }

                                var key = (cy * m_Cols) + cx;

                                // Keep the tile nearest the cell centre: a cell's
                                // representative on the crown of the road, not its verge.
                                var d = Math.Abs(tx - ((cx * C) + (C / 2))) + Math.Abs(ty - ((cy * C) + (C / 2)));
                                var idx = m_Grid[key];

                                if (idx < 0)
                                {
                                    m_Grid[key] = xs.Count;
                                    xs.Add(tx);
                                    ys.Add(ty);
                                    ds.Add(d);
                                }
                                else if (d < ds[idx])
                                {
                                    xs[idx] = tx;
                                    ys[idx] = ty;
                                    ds[idx] = d;
                                }
                            }
                        }
                    }
                }

                m_Count = xs.Count;
                m_X = xs.ToArray();
                m_Y = ys.ToArray();
                m_Z = new int[m_Count];

                // Standable height, not the land tile's corner -- see RoadGraph.Record.
                for (var i = 0; i < m_Count; i++)
                {
                    m_Z[i] = m_Map.GetAverageZ(m_X[i], m_Y[i]);
                }

                m_Report.Cells = m_Count;
                m_Report.ScanMs = sw.ElapsedMilliseconds;
            }

            // 2. unit links --------------------------------------------------------------

            private void Link()
            {
                var sw = Stopwatch.StartNew();

                m_Out = new byte[m_Count];

                for (var i = 0; i < m_Count; i++)
                {
                    var cx = m_X[i] / C;
                    var cy = m_Y[i] / C;

                    for (var d = 0; d < 8; d++)
                    {
                        var j = CellAt(cx + DX[d], cy + DY[d]);

                        if (j < 0)
                        {
                            continue;
                        }

                        var at = Rep(i);

                        if (Greedy(m_Map, ref at, m_X[j], m_Y[j], 14, null, null))
                        {
                            m_Out[i] |= (byte)(1 << d);
                        }
                    }
                }

                m_Parent = new int[m_Count];
                m_Size = new int[m_Count];

                for (var i = 0; i < m_Count; i++)
                {
                    m_Parent[i] = i;
                    m_Size[i] = 1;
                }

                for (var i = 0; i < m_Count; i++)
                {
                    for (var d = 0; d < 4; d++)
                    {
                        int j;

                        if (Mutual(i, d, out j))
                        {
                            m_Report.UnitLinks++;
                            Union(i, j);
                        }
                    }
                }

                m_Report.LinkMs = sw.ElapsedMilliseconds;
            }

            /// <summary>
            /// A link counts only if it walks both ways. One-way links are ledges and
            /// stairs you can go down and not up, and a road that is one-way on foot is
            /// not a road.
            /// </summary>
            private bool Mutual(int i, int d, out int j)
            {
                j = -1;

                if ((m_Out[i] & (1 << d)) == 0)
                {
                    return false;
                }

                j = CellAt((m_X[i] / C) + DX[d], (m_Y[i] / C) + DY[d]);

                return j >= 0 && (m_Out[j] & (1 << ((d + 4) & 7))) != 0;
            }

            private int Find(int i)
            {
                while (m_Parent[i] != i)
                {
                    m_Parent[i] = m_Parent[m_Parent[i]];
                    i = m_Parent[i];
                }

                return i;
            }

            private void Union(int a, int b)
            {
                a = Find(a);
                b = Find(b);

                if (a == b)
                {
                    return;
                }

                if (m_Size[a] < m_Size[b])
                {
                    var t = a;
                    a = b;
                    b = t;
                }

                m_Parent[b] = a;
                m_Size[a] += m_Size[b];
            }

            private int Components()
            {
                var n = 0;
                var largest = 0;

                for (var i = 0; i < m_Count; i++)
                {
                    if (Find(i) == i)
                    {
                        n++;
                        largest = Math.Max(largest, m_Size[i]);
                    }
                }

                m_Report.Largest = largest;

                return n;
            }

            // 3 & 4. bridges ---------------------------------------------------------------

            /// <summary>
            /// Keep a few candidate crossings per pair of components, nearest first, and
            /// never two that are the same crossing shifted by a cell.
            /// </summary>
            private void Offer(Dictionary<long, List<Cand>> cands, int i, int j, int dist)
            {
                var ri = Find(i);
                var rj = Find(j);

                if (ri > rj)
                {
                    var t = i;
                    i = j;
                    j = t;

                    t = ri;
                    ri = rj;
                    rj = t;
                }

                var key = ((long)ri << 32) | (uint)rj;

                List<Cand> list;

                if (!cands.TryGetValue(key, out list))
                {
                    cands[key] = list = new List<Cand>();
                }

                for (var k = 0; k < list.Count; k++)
                {
                    if (CellCheb(list[k].I, i) <= 2 && CellCheb(list[k].J, j) <= 2)
                    {
                        if (dist < list[k].Dist)
                        {
                            list[k] = new Cand { I = i, J = j, Dist = dist };
                        }

                        return;
                    }
                }

                list.Add(new Cand { I = i, J = j, Dist = dist });

                if (list.Count > 4)
                {
                    list.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                    list.RemoveAt(list.Count - 1);
                }
            }

            private void Process(Dictionary<long, List<Cand>> cands, BridgeTest test, bool isLong, ref int tried, ref int added, int maxTries)
            {
                var pairs = new List<List<Cand>>(cands.Values);

                foreach (var list in pairs)
                {
                    list.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                }

                pairs.Sort((a, b) => a[0].Dist.CompareTo(b[0].Dist));

                foreach (var list in pairs)
                {
                    foreach (var c in list)
                    {
                        if (Find(c.I) == Find(c.J) || tried >= maxTries)
                        {
                            break;
                        }

                        tried++;

                        Point3D[] tiles;

                        if (!test(c.I, c.J, out tiles))
                        {
                            continue;
                        }

                        m_Bridges.Add(tiles);
                        m_BridgeA.Add(c.I);
                        m_BridgeB.Add(c.J);
                        m_BridgeLong.Add(isLong);

                        m_Report.Bridges.Add(tiles);
                        m_Report.BridgeLong.Add(isLong);

                        Union(c.I, c.J);
                        added++;
                        break;
                    }
                }
            }

            private void ShortBridges()
            {
                var sw = Stopwatch.StartNew();
                var cands = new Dictionary<long, List<Cand>>();
                var reach = (ShortBridgeTiles / C) + 1;

                for (var i = 0; i < m_Count; i++)
                {
                    var ri = Find(i);

                    if (m_Size[ri] < MinShortComponent)
                    {
                        continue;
                    }

                    var cx = m_X[i] / C;
                    var cy = m_Y[i] / C;

                    for (var dy = -reach; dy <= reach; dy++)
                    {
                        for (var dx = -reach; dx <= reach; dx++)
                        {
                            var j = CellAt(cx + dx, cy + dy);

                            if (j <= i)
                            {
                                continue;
                            }

                            var rj = Find(j);

                            if (rj == ri || m_Size[rj] < MinShortComponent)
                            {
                                continue;
                            }

                            var dist = Math.Max(Math.Abs(m_X[i] - m_X[j]), Math.Abs(m_Y[i] - m_Y[j]));

                            if (dist <= ShortBridgeTiles)
                            {
                                Offer(cands, i, j, dist);
                            }
                        }
                    }
                }

                Process(cands, TryShort, false, ref m_Report.ShortTried, ref m_Report.ShortAdded, Int32.MaxValue);

                m_Report.ShortMs = sw.ElapsedMilliseconds;
            }

            private bool TryShort(int a, int b, out Point3D[] tiles)
            {
                tiles = null;

                var steps = new List<byte>();
                var zs = new List<sbyte>();

                var at = Rep(a);

                if (!AStar(m_Map, ref at, Rep(b), steps, zs))
                {
                    return false;
                }

                var back = Rep(b);

                if (!AStar(m_Map, ref back, Rep(a), null, null))
                {
                    return false;
                }

                tiles = Expand(Rep(a), steps, zs);

                return true;
            }

            private void LongBridges()
            {
                var sw = Stopwatch.StartNew();

                const int B = 8;

                var bcols = (m_Cols / B) + 1;
                var buckets = new Dictionary<int, List<int>>();

                // A few well-spread samples per component per 32-tile bucket. Every cell
                // against every cell within 220 tiles is over a billion comparisons.
                for (var i = 0; i < m_Count; i++)
                {
                    var r = Find(i);

                    if (m_Size[r] < MinLongComponent)
                    {
                        continue;
                    }

                    var key = ((m_Y[i] / C / B) * bcols) + (m_X[i] / C / B);

                    List<int> list;

                    if (!buckets.TryGetValue(key, out list))
                    {
                        buckets[key] = list = new List<int>();
                    }

                    var same = 0;
                    var close = false;

                    foreach (var j in list)
                    {
                        if (Find(j) != r)
                        {
                            continue;
                        }

                        same++;

                        if (CellCheb(i, j) < 3)
                        {
                            close = true;
                            break;
                        }
                    }

                    if (!close && same < 6)
                    {
                        list.Add(i);
                    }
                }

                var cands = new Dictionary<long, List<Cand>>();
                var reach = (LongBridgeTiles / (B * C)) + 1;

                foreach (var kv in buckets)
                {
                    var bx = kv.Key % bcols;
                    var by = kv.Key / bcols;

                    for (var dby = -reach; dby <= reach; dby++)
                    {
                        for (var dbx = -reach; dbx <= reach; dbx++)
                        {
                            if (bx + dbx < 0 || bx + dbx >= bcols || by + dby < 0)
                            {
                                continue;
                            }

                            var nk = ((by + dby) * bcols) + bx + dbx;

                            if (nk < kv.Key)
                            {
                                continue;
                            }

                            List<int> other;

                            if (!buckets.TryGetValue(nk, out other))
                            {
                                continue;
                            }

                            foreach (var i in kv.Value)
                            {
                                foreach (var j in other)
                                {
                                    if (nk == kv.Key && j <= i)
                                    {
                                        continue;
                                    }

                                    if (Find(i) == Find(j))
                                    {
                                        continue;
                                    }

                                    var dist = Math.Max(Math.Abs(m_X[i] - m_X[j]), Math.Abs(m_Y[i] - m_Y[j]));

                                    if (dist <= LongBridgeTiles)
                                    {
                                        Offer(cands, i, j, dist);
                                    }
                                }
                            }
                        }
                    }
                }

                Process(cands, TryLong, true, ref m_Report.LongTried, ref m_Report.LongAdded, MaxLongAttempts);

                m_Report.LongMs = sw.ElapsedMilliseconds;
            }

            private bool TryLong(int a, int b, out Point3D[] tiles)
            {
                tiles = null;

                var pa = Rep(a);
                var pb = Rep(b);

                if (Utility.InRange(pa, pb, AStarReach))
                {
                    return false; // already tried as a short one
                }

                return WalkBetween(pa, pb, out tiles);
            }

            /// <summary>
            /// A walked crossing between two points, verified in both directions: the tile
            /// pathfinder when it can reach, CoarsePath beyond that.
            /// </summary>
            private bool WalkBetween(Point3D pa, Point3D pb, out Point3D[] tiles)
            {
                tiles = null;

                if (Utility.InRange(pa, pb, AStarReach))
                {
                    return WalkTargets(pa, pb, new List<Point3D> { pb }, out tiles);
                }

                if (m_Probe == null)
                {
                    m_Probe = new PathWalker();
                }

                m_Probe.MoveToWorld(pa, m_Map);

                var result = CoarsePath.Route(m_Probe, pa, pb, 6);

                if (!result.Success)
                {
                    result = CoarsePath.Route(m_Probe, pa, pb, 30);
                }

                if (!result.Success || result.Waypoints == null || result.Waypoints.Count == 0)
                {
                    return false;
                }

                var targets = new List<Point3D>(result.Waypoints);
                var last = targets[targets.Count - 1];

                if (last.X != pb.X || last.Y != pb.Y)
                {
                    targets.Add(pb);
                }

                return WalkTargets(pa, pb, targets, out tiles);
            }

            private bool WalkTargets(Point3D pa, Point3D pb, List<Point3D> targets, out Point3D[] tiles)
            {
                tiles = null;

                var steps = new List<byte>();
                var zs = new List<sbyte>();

                Point3D end;
                int failed;

                if (!Realize(m_Map, pa, targets, steps, zs, out end, out failed) || end.X != pb.X || end.Y != pb.Y)
                {
                    return false;
                }

                var run = Expand(pa, steps, zs);

                var back = new List<Point3D>(run.Length);

                for (var k = run.Length - 2; k >= 0; k--)
                {
                    back.Add(run[k]);
                }

                if (!Realize(m_Map, run[run.Length - 1], back, null, null, out end, out failed))
                {
                    return false;
                }

                tiles = run;

                return true;
            }

            // 5-7. graph -------------------------------------------------------------------

            private void Adjacency()
            {
                var start = new int[m_Count + 1];
                var to = new List<int>();
                var w = new List<int>();
                var bridge = new List<int>();

                var byCell = new Dictionary<int, List<int>>();

                for (var b = 0; b < m_Bridges.Count; b++)
                {
                    foreach (var end in new[] { m_BridgeA[b], m_BridgeB[b] })
                    {
                        List<int> list;

                        if (!byCell.TryGetValue(end, out list))
                        {
                            byCell[end] = list = new List<int>();
                        }

                        list.Add(b);
                    }
                }

                for (var i = 0; i < m_Count; i++)
                {
                    start[i] = to.Count;

                    for (var d = 0; d < 8; d++)
                    {
                        int j;

                        if (Mutual(i, d, out j))
                        {
                            to.Add(j);
                            w.Add(Math.Max(1, Math.Max(Math.Abs(m_X[i] - m_X[j]), Math.Abs(m_Y[i] - m_Y[j]))));
                            bridge.Add(-1);
                        }
                    }

                    List<int> bs;

                    if (byCell.TryGetValue(i, out bs))
                    {
                        foreach (var b in bs)
                        {
                            to.Add(m_BridgeA[b] == i ? m_BridgeB[b] : m_BridgeA[b]);
                            w.Add((m_Bridges[b].Length - 1) * (m_BridgeLong[b] ? 2 : 1));
                            bridge.Add(b);
                        }
                    }
                }

                start[m_Count] = to.Count;

                m_AdjStart = start;
                m_AdjTo = to.ToArray();
                m_AdjW = w.ToArray();
                m_AdjBridge = bridge.ToArray();
            }

            private RoadNetwork Graph()
            {
                var sw = Stopwatch.StartNew();

                Adjacency();

                // Landmarks: breadth-first along the network so they fall along the road
                // rather than in scan order, one every LandmarkSpacing cells.
                var isLandmark = new bool[m_Count];
                var landmarks = new List<int>();
                var seen = new bool[m_Count];
                var queue = new Queue<int>();

                // Scraps are dropped here, after bridging has had its chance to join them
                // to something. Nothing links a scrap to a kept cell -- a link would have
                // put them in the same component -- so skipping them as seeds is enough.
                for (var s = 0; s < m_Count; s++)
                {
                    if (seen[s] || m_Size[Find(s)] < MinRoadComponent)
                    {
                        continue;
                    }

                    m_Report.CellsKept += m_Size[Find(s)];

                    var before = landmarks.Count;

                    seen[s] = true;
                    queue.Enqueue(s);

                    while (queue.Count > 0)
                    {
                        var i = queue.Dequeue();

                        if (!LandmarkNear(isLandmark, i))
                        {
                            isLandmark[i] = true;
                            landmarks.Add(i);
                        }

                        for (var k = m_AdjStart[i]; k < m_AdjStart[i + 1]; k++)
                        {
                            if (!seen[m_AdjTo[k]])
                            {
                                seen[m_AdjTo[k]] = true;
                                queue.Enqueue(m_AdjTo[k]);
                            }
                        }
                    }

                    // A fragment whose every cell sat next to another fragment's landmark
                    // would otherwise have none, and no region, and fall out of the graph.
                    if (landmarks.Count == before)
                    {
                        isLandmark[s] = true;
                        landmarks.Add(s);
                    }
                }

                m_Report.Landmarks = landmarks.Count;

                // Voronoi regions over the network: every cell belongs to its nearest
                // landmark by walking distance.
                var dist = new int[m_Count];
                var owner = new int[m_Count];
                var parent = new int[m_Count];
                var parentBridge = new int[m_Count];

                for (var i = 0; i < m_Count; i++)
                {
                    dist[i] = Int32.MaxValue;
                    owner[i] = -1;
                    parent[i] = -1;
                    parentBridge[i] = -1;
                }

                var heap = new LongHeap();

                for (var li = 0; li < landmarks.Count; li++)
                {
                    dist[landmarks[li]] = 0;
                    owner[landmarks[li]] = li;
                    heap.Push(landmarks[li]);
                }

                while (heap.Count > 0)
                {
                    var v = heap.Pop();
                    var d = (int)(v >> 32);
                    var i = (int)(v & 0xFFFFFFFF);

                    if (d > dist[i])
                    {
                        continue;
                    }

                    for (var k = m_AdjStart[i]; k < m_AdjStart[i + 1]; k++)
                    {
                        var j = m_AdjTo[k];
                        var nd = d + m_AdjW[k];

                        if (nd < dist[j])
                        {
                            dist[j] = nd;
                            owner[j] = owner[i];
                            parent[j] = i;
                            parentBridge[j] = m_AdjBridge[k];
                            heap.Push(((long)nd << 32) | (uint)j);
                        }
                    }
                }

                // Region adjacency: two landmarks are joined when any link crosses between
                // their regions, by the cheapest such crossing.
                var best = new Dictionary<long, int[]>();

                for (var i = 0; i < m_Count; i++)
                {
                    for (var k = m_AdjStart[i]; k < m_AdjStart[i + 1]; k++)
                    {
                        var j = m_AdjTo[k];

                        if (owner[i] < 0 || owner[j] < 0 || owner[i] >= owner[j])
                        {
                            continue;
                        }

                        var cost = dist[i] + m_AdjW[k] + dist[j];
                        var key = ((long)owner[i] << 32) | (uint)owner[j];

                        int[] cur;

                        if (!best.TryGetValue(key, out cur) || cost < cur[5])
                        {
                            best[key] = new[] { owner[i], owner[j], i, j, m_AdjBridge[k], cost };
                        }
                    }
                }

                var ledges = new List<int[]>(best.Values);
                var adj = new List<int>[landmarks.Count];

                for (var li = 0; li < landmarks.Count; li++)
                {
                    adj[li] = new List<int>(2);
                }

                for (var e = 0; e < ledges.Count; e++)
                {
                    adj[ledges[e][0]].Add(e);
                    adj[ledges[e][1]].Add(e);
                }

                // Contract chains of degree-2 landmarks into single roads between junctions.
                var net = new RoadNetwork(m_Map);
                var nodeOf = new int[landmarks.Count];

                for (var li = 0; li < landmarks.Count; li++)
                {
                    nodeOf[li] = -1;
                }

                var used = new bool[ledges.Count];

                for (var li = 0; li < landmarks.Count; li++)
                {
                    if (adj[li].Count == 2 || adj[li].Count == 0)
                    {
                        continue;
                    }

                    foreach (var e in adj[li])
                    {
                        if (!used[e])
                        {
                            Chain(net, nodeOf, landmarks, ledges, adj, used, parent, parentBridge, li, e);
                        }
                    }
                }

                m_Report.GraphMs = sw.ElapsedMilliseconds;

                return net;
            }

            // 8. gap closing ----------------------------------------------------------------

            /// <summary>
            /// Join road ends to the road that plainly carries on beyond them.
            ///
            /// Britannia's highways do not run unbroken. The Britain-to-Cove road stops in
            /// open grass at (1995, 1067) and resumes 145 tiles north at (2015, 922); Cove's
            /// own road stops and the next one starts 165 tiles on. Nothing in the tiles
            /// says the two ends belong together, and the component test in the bridging
            /// passes cannot see it either: both halves are already "connected", by way of
            /// a loop west round the mountains. The first network routed Britain to Minoc
            /// that way -- 4,756 tiles for a 1,952-tile trip.
            ///
            /// So the test here is the one that matters to a traveller: from a dead end, is
            /// there road within reach that the network only gets to by a long detour? If
            /// a crossing can be walked, split the far road there and add the crossing as
            /// an off-road edge. This is also what closes the gaps a component test would
            /// have caught, so it subsumes the long-bridge pass for dead ends.
            /// </summary>
            private void CloseGaps(RoadNetwork net)
            {
                var sw = Stopwatch.StartNew();
                var ends = new List<int>();

                foreach (var n in net.Nodes)
                {
                    if (n.Edges.Count == 1)
                    {
                        ends.Add(n.Id);
                    }
                }

                foreach (var id in ends)
                {
                    if (m_Report.GapsTried >= MaxGapAttempts)
                    {
                        break;
                    }

                    var node = net.Nodes[id];

                    if (node.Edges.Count != 1)
                    {
                        continue;
                    }

                    var dist = Distances(net, id, (GapTiles * 4) + 200);
                    var tries = 0;

                    foreach (var s in net.Nearest(node.Loc, GapTiles, 24, 16, null))
                    {
                        if (tries >= 3)
                        {
                            break;
                        }

                        if (s.Distance < 8)
                        {
                            continue;
                        }

                        var e = net.Edges[s.Edge];
                        var viaA = dist[e.A] == Int32.MaxValue ? Int32.MaxValue : dist[e.A] + s.Index;
                        var viaB = dist[e.B] == Int32.MaxValue ? Int32.MaxValue : dist[e.B] + (e.Length - s.Index);
                        var along = Math.Min(viaA, viaB);

                        if (along != Int32.MaxValue && along <= Math.Max(3 * s.Distance, s.Distance + 150))
                        {
                            continue;
                        }

                        tries++;
                        m_Report.GapsTried++;

                        Point3D[] tiles;

                        if (!WalkBetween(node.Loc, s.Tile, out tiles))
                        {
                            continue;
                        }

                        var mid = SplitEdge(net, s.Edge, s.Index);

                        net.Edges.Add(new Edge
                        {
                            Id = net.Edges.Count,
                            A = id,
                            B = mid,
                            Tiles = tiles,
                            OffRoad = tiles.Length - 1
                        });

                        m_Report.GapsClosed++;
                        m_Report.Bridges.Add(tiles);
                        m_Report.BridgeLong.Add(true);

                        net.Index();
                        break;
                    }
                }

                m_Report.GapMs = sw.ElapsedMilliseconds;
            }

            /// <summary>Walking distance in tiles from one junction to every other, up to a limit.</summary>
            private static int[] Distances(RoadNetwork net, int src, int limit)
            {
                var g = new int[net.Nodes.Count];

                for (var i = 0; i < g.Length; i++)
                {
                    g[i] = Int32.MaxValue;
                }

                g[src] = 0;

                var heap = new LongHeap();
                heap.Push(src);

                while (heap.Count > 0)
                {
                    var v = heap.Pop();
                    var d = (int)(v >> 32);
                    var n = (int)(v & 0xFFFFFFFF);

                    if (d > g[n])
                    {
                        continue;
                    }

                    foreach (var eid in net.Nodes[n].Edges)
                    {
                        var e = net.Edges[eid];
                        var m = e.Other(n);
                        var nd = d + e.Length;

                        if (nd <= limit && nd < g[m])
                        {
                            g[m] = nd;
                            heap.Push(((long)nd << 32) | (uint)m);
                        }
                    }
                }

                return g;
            }

            /// <summary>Put a junction part way along a road, returning its node.</summary>
            private int SplitEdge(RoadNetwork net, int eid, int k)
            {
                var e = net.Edges[eid];

                if (k <= 0)
                {
                    return e.A;
                }

                if (k >= e.Length)
                {
                    return e.B;
                }

                var loc = e.Tiles[k];
                var node = new Node { Id = net.Nodes.Count, Loc = loc, Place = PlaceName(m_Map, loc) };

                net.Nodes.Add(node);

                var first = new Point3D[k + 1];
                var second = new Point3D[e.Tiles.Length - k];

                Array.Copy(e.Tiles, 0, first, 0, k + 1);
                Array.Copy(e.Tiles, k, second, 0, second.Length);

                var offFirst = e.OffRoad * k / e.Length;

                net.Edges.Add(new Edge
                {
                    Id = net.Edges.Count,
                    A = node.Id,
                    B = e.B,
                    Tiles = second,
                    OffRoad = e.OffRoad - offFirst
                });

                e.Tiles = first;
                e.B = node.Id;
                e.OffRoad = offFirst;

                return node.Id;
            }

            private bool LandmarkNear(bool[] isLandmark, int i)
            {
                var cx = m_X[i] / C;
                var cy = m_Y[i] / C;
                var r = LandmarkSpacing - 1;

                for (var dy = -r; dy <= r; dy++)
                {
                    for (var dx = -r; dx <= r; dx++)
                    {
                        var j = CellAt(cx + dx, cy + dy);

                        if (j >= 0 && isLandmark[j])
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            private int NodeFor(RoadNetwork net, int[] nodeOf, List<int> landmarks, int li)
            {
                if (nodeOf[li] >= 0)
                {
                    return nodeOf[li];
                }

                var loc = Rep(landmarks[li]);

                var node = new Node { Id = net.Nodes.Count, Loc = loc, Place = PlaceName(m_Map, loc) };
                net.Nodes.Add(node);

                nodeOf[li] = node.Id;

                return node.Id;
            }

            private void Chain(RoadNetwork net, int[] nodeOf, List<int> landmarks, List<int[]> ledges, List<int>[] adj,
                bool[] used, int[] parent, int[] parentBridge, int startLm, int firstEdge)
            {
                var cells = new List<int> { landmarks[startLm] };
                var links = new List<int> { -1 };

                var cur = startLm;
                var e = firstEdge;
                int end;

                while (true)
                {
                    used[e] = true;

                    var le = ledges[e];

                    int u = le[2], v = le[3];

                    if (le[0] != cur)
                    {
                        u = le[3];
                        v = le[2];
                    }

                    // From this landmark down to u, across the boundary, then v up to the next landmark.
                    var up = new List<int>();

                    for (var c = u; c >= 0; c = parent[c])
                    {
                        up.Add(c);
                    }

                    for (var k = up.Count - 2; k >= 0; k--)
                    {
                        cells.Add(up[k]);
                        links.Add(parentBridge[up[k]]);
                    }

                    cells.Add(v);
                    links.Add(le[4]);

                    for (var c = v; parent[c] >= 0; c = parent[c])
                    {
                        cells.Add(parent[c]);
                        links.Add(parentBridge[c]);
                    }

                    var next = le[0] == cur ? le[1] : le[0];

                    if (adj[next].Count != 2 || next == startLm)
                    {
                        end = next;
                        break;
                    }

                    var e2 = adj[next][0] == e ? adj[next][1] : adj[next][0];

                    if (used[e2])
                    {
                        end = next;
                        break;
                    }

                    cur = next;
                    e = e2;
                }

                m_Report.Chains++;

                if (end == startLm)
                {
                    return; // a loop back to where it started never shortens a journey
                }

                var targets = new List<Point3D>();
                var offRoad = 0;

                for (var k = 1; k < cells.Count; k++)
                {
                    var b = links[k];

                    if (b < 0)
                    {
                        targets.Add(Rep(cells[k]));
                        continue;
                    }

                    var run = m_Bridges[b];

                    if (m_BridgeA[b] == cells[k - 1])
                    {
                        for (var t = 1; t < run.Length; t++)
                        {
                            targets.Add(run[t]);
                        }
                    }
                    else
                    {
                        for (var t = run.Length - 2; t >= 0; t--)
                        {
                            targets.Add(run[t]);
                        }
                    }

                    if (m_BridgeLong[b])
                    {
                        offRoad += run.Length - 1;
                    }
                }

                var start = Rep(landmarks[startLm]);
                var steps = new List<byte>();
                var zs = new List<sbyte>();

                Point3D stop;
                int failed;

                if (!Realize(m_Map, start, targets, steps, zs, out stop, out failed))
                {
                    m_Report.ChainsDropped++;
                    Fail(failed >= 0 && failed < targets.Count ? targets[failed] : stop, "forward walk failed");
                    return;
                }

                var tiles = Expand(start, steps, zs);

                if (tiles.Length < 2)
                {
                    return;
                }

                var back = new List<Point3D>(tiles.Length);

                for (var k = tiles.Length - 2; k >= 0; k--)
                {
                    back.Add(tiles[k]);
                }

                if (!Realize(m_Map, tiles[tiles.Length - 1], back, null, null, out stop, out failed))
                {
                    // Kept: the walker detours round a ledge it cannot climb, and re-routes
                    // with the road closed if it cannot. Counted, because a lot of these
                    // would mean something is wrong with the walks rather than the world.
                    m_Report.ReverseFailed++;
                    Fail(failed >= 0 && failed < back.Count ? back[failed] : stop, "reverse walk failed");
                }

                var a = NodeFor(net, nodeOf, landmarks, startLm);
                var bNode = NodeFor(net, nodeOf, landmarks, end);

                net.Edges.Add(new Edge { Id = net.Edges.Count, A = a, B = bNode, Tiles = tiles, OffRoad = offRoad });
            }

            private void Fail(Point3D p, string why)
            {
                if (m_Report.Failures.Count < 500)
                {
                    m_Report.Failures.Add(p);
                    m_Report.FailureWhy.Add(why);
                }
            }
        }

        /// <summary>Min-heap of longs: priority in the high 32 bits, payload in the low.</summary>
        internal sealed class LongHeap
        {
            private long[] m_Items = new long[1024];
            private int m_Count;

            public int Count { get { return m_Count; } }

            public void Clear()
            {
                m_Count = 0;
            }

            public void Push(long v)
            {
                if (m_Count == m_Items.Length)
                {
                    Array.Resize(ref m_Items, m_Count * 2);
                }

                var i = m_Count++;
                m_Items[i] = v;

                while (i > 0)
                {
                    var p = (i - 1) / 2;

                    if (m_Items[p] <= m_Items[i])
                    {
                        break;
                    }

                    var t = m_Items[p];
                    m_Items[p] = m_Items[i];
                    m_Items[i] = t;
                    i = p;
                }
            }

            public long Pop()
            {
                var top = m_Items[0];
                m_Items[0] = m_Items[--m_Count];

                var i = 0;

                while (true)
                {
                    var l = (i * 2) + 1;
                    var r = l + 1;
                    var m = i;

                    if (l < m_Count && m_Items[l] < m_Items[m])
                    {
                        m = l;
                    }

                    if (r < m_Count && m_Items[r] < m_Items[m])
                    {
                        m = r;
                    }

                    if (m == i)
                    {
                        break;
                    }

                    var t = m_Items[m];
                    m_Items[m] = m_Items[i];
                    m_Items[i] = t;
                    i = m;
                }

                return top;
            }
        }
    }
}
