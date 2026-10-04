using System;
using System.Collections.Generic;
using System.Text;
using CalcMoves = Server.Movement.Movement;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// The road network, read straight off the map's land tiles.
    ///
    /// CoarsePath cannot do continental distances. It discovers its lattice by walking
    /// real steps, so cost grows with the *area* of the trip's bounding box: Britain to
    /// the far side of town is 673 nodes and 22ms, but the woods south of Trinsic to
    /// Minoc is a 1210 x 2960 box -- about 220,000 lattice nodes and a million
    /// CheckMovement calls. That is not a tuning problem, it is the wrong algorithm at
    /// that scale.
    ///
    /// Roads solve it because Britannia already has a hand-authored, mostly-connected,
    /// known-walkable graph baked into the terrain, and it costs nothing to read. A
    /// cross-country trip becomes: short CoarsePath hop onto the road, a long cheap run
    /// along it, short CoarsePath hop off. The expensive planner only ever sees the two
    /// short legs.
    ///
    /// It also happens to be what you want for its own sake. An NPC that cuts the
    /// straight line from Trinsic to Minoc wades through swamp and climbs a mountain;
    /// one that takes the road behaves like someone who lives here.
    /// </summary>
    public static class RoadGraph
    {
        /// <summary>
        /// Lattice pitch in tiles. A cell is road if any tile in it is a road tile.
        ///
        /// 4 matches CoarsePath so the two layers hand off cleanly, and UO's roads are
        /// mostly 3-5 tiles wide, so a coarser pitch would start dropping them.
        /// </summary>
        public const int CellSize = 4;

        /// <summary>
        /// How far apart consecutive road cells may be and still be joined, in cells.
        ///
        /// Roads are not continuous terrain. Every bridge is static tiles laid over
        /// water, town gates are statics, and some junctions pave with brick or stone.
        /// Those read as breaks even though a mobile walks across them without noticing.
        ///
        /// 48 cells is 192 tiles, which is far past anything the tile pathfinder could
        /// bridge on its own. That is deliberate: RoutePlan hands any spine gap longer
        /// than a leg to CoarsePath, which is good for a few hundred tiles and is only
        /// hopeless at continental scale. Sized at 32 tiles instead -- to stay inside
        /// the tile pathfinder's horizon -- the network simply does not reach Minoc:
        /// the search stopped at (1971, 962), 549 tiles short, against a real break of
        /// about 90 tiles in the approach.
        /// </summary>
        public static int JumpCells = 48;

        /// <summary>
        /// Cost multiplier on a gap hop. Gaps are unverified -- nothing here checks that
        /// the bridge exists -- so they have to be a last resort rather than a shortcut
        /// the search takes across a river bend to save four tiles.
        /// </summary>
        public static int JumpPenalty = 4;

        /// <summary>
        /// How far from start or goal to look for a road to get on.
        ///
        /// Generous, because "nearest" and "reachable" part company badly out in the
        /// country. From the woods south east of Trinsic the sixteen nearest road cells
        /// are all between 97 and 178 tiles off and every one of them is across water;
        /// the road you can actually walk to is the Trinsic road, 250 tiles away, which
        /// CoarsePath reaches in 54ms. A radius that stops short of it does not find a
        /// shorter way onto the road, it finds no way onto the road.
        /// </summary>
        public static int EntryRadius = 400;

        /// <summary>Ceiling on cells expanded per route.</summary>
        public static int MaxExpansions = 200000;

        // -- tile classification ---------------------------------------------

        private static bool[] m_RoadTile;

        /// <summary>
        /// Land tile names that count as road, matched case-insensitively against
        /// TileData. Names rather than IDs because the ranges are scattered -- "dirt"
        /// alone is 312 tiles in 32 separate runs -- and because a name survives a
        /// client data update that renumbers things.
        ///
        /// "dirt" is the one that matters and it was not the obvious guess. Britannia's
        /// highways are dirt; cobblestone is what towns pave their squares with, and
        /// routing on cobblestone alone found 378 cells in the whole Trinsic-to-Minoc
        /// corridor -- the two town centres and nothing between them.
        ///
        /// Dirt does also occur naturally, so the concern is whether this drags in
        /// half the wilderness. Measured over the 400 x 900 Britain-to-Trinsic corridor
        /// it does not: dirt is 1.3% of the ground there, and its mean 9x9 self-density
        /// is 0.38, which is the signature of a strip three or four tiles wide rather
        /// than of open country. Forest in the same box scores 0.95.
        /// </summary>
        public static string[] RoadNames = { "dirt", "cobblestones", "stone_paver" };

        /// <summary>
        /// Substrings, for the named paths -- "snow dirt path", "grass path" and so on.
        /// Matched separately from RoadNames so that the exact names stay exact:
        /// "dirt" as a substring would also take "decimated_dirt", which is a
        /// level-of-detail variant and not ground anybody walks on.
        /// </summary>
        public static string[] RoadSubstrings = { " path" };

        /// <summary>
        /// Land ids that are road but carry no name in TileData, as inclusive ranges.
        /// 0x3FF8-0x3FFB is the brown road tile the later map paints whole stretches
        /// with: the road north-east of Britain from the crossroads to the swamp, every
        /// road in Yew, roads at Trinsic, Vesper and Skara Brae -- 60,609 tiles on the
        /// Felucca mainland against 170,714 of dirt, and laid the same way: 48% of its
        /// tiles have all four orthogonal neighbours the same, where dirt scores 44%
        /// and forest 91%. Found 2026-09-25 when the carters' track log put 5-7% of
        /// their steps on it and the HPA* planner, seeing no road there, cut the bends
        /// of it through the woods.
        /// </summary>
        public static int[] RoadLandRanges = { 0x3FF8, 0x3FFB };

        /// <summary>The whole road rule, for a cached file to record and be refused by.</summary>
        public static string RuleSignature()
        {
            return String.Join(",", RoadNames) + "|" + String.Join(",", RoadSubstrings) + "|" + String.Join(",", RoadLandRanges);
        }

        public static bool IsRoadTile(int id)
        {
            if (m_RoadTile == null)
            {
                BuildTileMask();
            }

            return id >= 0 && id < m_RoadTile.Length && m_RoadTile[id];
        }

        public static int RoadTileCount
        {
            get
            {
                if (m_RoadTile == null)
                {
                    BuildTileMask();
                }

                var n = 0;

                for (var i = 0; i < m_RoadTile.Length; i++)
                {
                    if (m_RoadTile[i])
                    {
                        n++;
                    }
                }

                return n;
            }
        }

        public static void BuildTileMask()
        {
            var mask = new bool[0x4000];

            for (var i = 0; i < mask.Length; i++)
            {
                var name = TileData.LandTable[i].Name;

                if (String.IsNullOrEmpty(name))
                {
                    continue;
                }

                name = name.ToLowerInvariant();

                for (var j = 0; j < RoadNames.Length; j++)
                {
                    if (name == RoadNames[j])
                    {
                        mask[i] = true;
                        break;
                    }
                }

                for (var j = 0; !mask[i] && j < RoadSubstrings.Length; j++)
                {
                    if (name.IndexOf(RoadSubstrings[j], StringComparison.Ordinal) >= 0)
                    {
                        mask[i] = true;
                    }
                }
            }

            for (var j = 0; j + 1 < RoadLandRanges.Length; j += 2)
            {
                for (var i = RoadLandRanges[j]; i <= RoadLandRanges[j + 1] && i < mask.Length; i++)
                {
                    mask[i] = true;
                }
            }

            m_RoadTile = mask;
        }

        // -- the per-map network ---------------------------------------------

        public struct Cell
        {
            public int X, Y, Z;
        }

        public class Net
        {
            public Map Map;
            public int CellCols, CellRows;
            public int BlockWidth, BlockHeight;

            /// <summary>Which 8x8 map blocks have been read, so a rescan is free.</summary>
            public bool[] ScannedBlock;

            public Dictionary<int, Cell> Cells = new Dictionary<int, Cell>();

            /// <summary>Cell key to the size of the connected fragment it belongs to.</summary>
            public Dictionary<int, int> FragmentSize = new Dictionary<int, int>();

            /// <summary>
            /// Which of a cell's eight neighbours a mobile can actually walk to, one bit
            /// per direction, computed on first use and kept for the life of the
            /// process. Verifying an edge costs up to a dozen CheckMovement calls and
            /// there are eight per cell, so without this the first plan across a
            /// corridor would be a game-loop hitch measured in seconds.
            /// </summary>
            public Dictionary<int, int> EdgeMask = new Dictionary<int, int>();

            public bool FragmentsStale = true;
            public int FragmentCount;

            public int BlocksScanned;
            public long ScanMs;

            public int Key(int cx, int cy)
            {
                return (cy * CellCols) + cx;
            }
        }

        private static readonly Dictionary<Map, Net> m_Nets = new Dictionary<Map, Net>();

        public static Net GetNet(Map map)
        {
            Net net;

            if (m_Nets.TryGetValue(map, out net))
            {
                return net;
            }

            net = new Net
            {
                Map = map,
                CellCols = (map.Width / CellSize) + 1,
                CellRows = (map.Height / CellSize) + 1,
                BlockWidth = map.Width >> 3,
                BlockHeight = map.Height >> 3
            };

            net.ScannedBlock = new bool[net.BlockWidth * net.BlockHeight];

            m_Nets[map] = net;

            return net;
        }

        public static void Forget(Map map)
        {
            m_Nets.Remove(map);
        }

        /// <summary>
        /// Read every land tile in the rectangle that has not been read before, and
        /// record which cells hold road.
        ///
        /// Scanning is incremental and by rectangle rather than whole-facet on purpose.
        /// TileMatrix caches every block it is asked for and never releases it, so
        /// walking all of Felucca would pin something like 128MB of land blocks for the
        /// life of the process. A Trinsic-to-Minoc corridor is about 56,000 blocks --
        /// a few MB -- and the second trip down the same corridor costs nothing.
        /// </summary>
        public static Net Scan(Map map, int x1, int y1, int x2, int y2)
        {
            var net = GetNet(map);

            if (map == null || map == Map.Internal)
            {
                return net;
            }

            var bx1 = Math.Max(0, Math.Min(x1, x2) >> 3);
            var by1 = Math.Max(0, Math.Min(y1, y2) >> 3);
            var bx2 = Math.Min(net.BlockWidth - 1, Math.Max(x1, x2) >> 3);
            var by2 = Math.Min(net.BlockHeight - 1, Math.Max(y1, y2) >> 3);

            var started = DateTime.UtcNow;
            var scanned = 0;

            var tiles = map.Tiles;

            for (var bx = bx1; bx <= bx2; bx++)
            {
                for (var by = by1; by <= by2; by++)
                {
                    var bi = (bx * net.BlockHeight) + by;

                    if (net.ScannedBlock[bi])
                    {
                        continue;
                    }

                    net.ScannedBlock[bi] = true;
                    scanned++;

                    var block = tiles.GetLandBlock(bx, by);

                    if (block == null)
                    {
                        continue;
                    }

                    for (var i = 0; i < block.Length; i++)
                    {
                        if (!IsRoadTile(block[i].ID))
                        {
                            continue;
                        }

                        var tx = (bx << 3) + (i & 0x7);
                        var ty = (by << 3) + (i >> 3);

                        Record(net, map, tx, ty);
                    }
                }
            }

            net.BlocksScanned += scanned;
            net.ScanMs += (long)(DateTime.UtcNow - started).TotalMilliseconds;

            if (scanned > 0)
            {
                net.FragmentsStale = true;

                // A newly scanned block can add a cell next to one already probed, and
                // that cell's cached "no neighbour that way" would now be wrong.
                net.EdgeMask.Clear();
            }

            return net;
        }

        /// <summary>
        /// Keep one representative tile per cell, preferring the one nearest the cell
        /// centre. A waypoint on the crown of the road is worth a little bookkeeping:
        /// take the first tile seen instead and every waypoint sits on the cell's north
        /// west corner, which on a road running east is in the verge.
        /// </summary>
        private static void Record(Net net, Map map, int x, int y)
        {
            var cx = x / CellSize;
            var cy = y / CellSize;
            var key = net.Key(cx, cy);

            var midX = (cx * CellSize) + (CellSize / 2);
            var midY = (cy * CellSize) + (CellSize / 2);

            Cell existing;

            if (net.Cells.TryGetValue(key, out existing))
            {
                var had = Math.Abs(existing.X - midX) + Math.Abs(existing.Y - midY);
                var got = Math.Abs(x - midX) + Math.Abs(y - midY);

                if (got >= had)
                {
                    return;
                }
            }

            // GetAverageZ, not the land tile's own Z.
            //
            // A land tile stores the height of one corner; what a mobile stands on is
            // the average. The difference is usually small and never harmless here: a
            // waypoint's z is what FastAStar hashes its destination node from, so a z
            // that is off by a few units means the goal node is in the wrong plane, the
            // search never matches it, and the path comes back null. Every candidate
            // entry onto the road south of Trinsic was being rejected for that reason --
            // sixteen of sixteen, on ground CoarsePath crosses in 54ms.
            net.Cells[key] = new Cell { X = x, Y = y, Z = map.GetAverageZ(x, y) };
        }

        // -- search ------------------------------------------------------------

        private class Node
        {
            public int Key;
            public int Cx, Cy;
            public int Cost, Total;
            public Node Parent;
            public bool Closed;
        }

        public class RoadRoute
        {
            public bool Success;
            public string Failure;
            public List<Point3D> Cells = new List<Point3D>();
            public Point3D Entry, Exit;
            public int Expansions;
            public int Jumps;
            public double PlanMs;

            /// <summary>Where the gap hops are and how long, for diagnosis.</summary>
            public List<string> JumpList = new List<string>();

            /// <summary>On failure, the explored cell that got closest to the goal.</summary>
            public Point3D Nearest;
            public int NearestDistance = -1;
        }

        /// <summary>
        /// Route between the road cell nearest <paramref name="start"/> and the one
        /// nearest <paramref name="goal"/>. Getting to and from those two cells is the
        /// caller's problem -- see RoutePlan, which hands both ends to CoarsePath.
        /// </summary>
        public static RoadRoute Route(Mobile m, Point3D start, Point3D goal)
        {
            return Route(m, start, goal, null);
        }

        /// <summary>
        /// As above, refusing to route through any cell in <paramref name="banned"/>.
        /// LongWalk fills that set with the ground it has already proved it cannot
        /// cross, which is the only way a re-route can come back with a different
        /// answer than the one that just failed.
        /// </summary>
        /// <summary>Graph search between two cells the caller has already chosen.</summary>
        public static RoadRoute Route(Mobile m, int fromKey, int toKey, HashSet<int> banned)
        {
            return Route(m, Point3D.Zero, Point3D.Zero, banned, fromKey, toKey);
        }

        public static RoadRoute Route(Mobile m, Point3D start, Point3D goal, HashSet<int> banned)
        {
            return Route(m, start, goal, banned, -1, -1);
        }

        private static RoadRoute Route(
            Mobile m, Point3D start, Point3D goal, HashSet<int> banned, int fromKeyIn, int toKeyIn)
        {
            var route = new RoadRoute();
            var began = DateTime.UtcNow;

            var map = m == null ? null : m.Map;

            if (map == null || map == Map.Internal)
            {
                route.Failure = "no map";
                return route;
            }

            var net = GetNet(map);

            int fromKey = fromKeyIn, toKey = toKeyIn;

            if (fromKey < 0 && !NearestCell(net, start, EntryRadius, banned, out fromKey))
            {
                route.Failure = "no road within " + EntryRadius + " of start";
                return route;
            }

            if (toKey < 0 && !NearestCell(net, goal, EntryRadius, banned, out toKey))
            {
                route.Failure = "no road within " + EntryRadius + " of goal";
                return route;
            }

            goal = PointOf(net, toKey);

            var goalCell = net.Cells[toKey];
            var goalCx = goalCell.X / CellSize;
            var goalCy = goalCell.Y / CellSize;

            var startCell = net.Cells[fromKey];

            var open = new Heap();
            var seen = new Dictionary<int, Node>();

            var from = new Node
            {
                Key = fromKey,
                Cx = startCell.X / CellSize,
                Cy = startCell.Y / CellSize
            };

            from.Total = Estimate(from.Cx, from.Cy, goalCx, goalCy);

            seen[fromKey] = from;
            open.Push(from);

            Node reached = null;
            var neighbours = new List<Node>(32);

            while (open.Count > 0 && route.Expansions < MaxExpansions)
            {
                var current = open.Pop();

                if (current.Closed)
                {
                    continue;
                }

                current.Closed = true;
                route.Expansions++;

                if (current.Key == toKey)
                {
                    reached = current;
                    break;
                }

                // Widen only where the search cannot go on: every adjacent road cell is
                // already closed behind us. That is what the near end of a bridge looks
                // like, and the near end of a town where the paving changes.
                //
                // Getting this predicate right took two goes, and both wrong versions
                // failed loudly. Keying off "nothing improved" fires on any advancing
                // frontier, because neighbours already queued more cheaply are not
                // improvements -- Trinsic to Britain came back with 48 gap hops in a
                // 284-cell route, a beeline using road cells as stepping stones. Keying
                // off "no adjacent cell exists" never fires at all, because the cell
                // behind always exists: 985 components and a route that died after four
                // expansions.
                neighbours.Clear();

                var open1 = Expand(m, net, seen, current, goalCx, goalCy, 1, neighbours, open, banned);

                if (open1 == 0)
                {
                    Expand(m, net, seen, current, goalCx, goalCy, JumpCells, neighbours, open, banned);
                }
            }

            route.PlanMs = (DateTime.UtcNow - began).TotalMilliseconds;

            if (reached == null)
            {
                route.Failure = route.Expansions >= MaxExpansions
                    ? "road expansion cap"
                    : "road network is not connected between those points";

                foreach (var node in seen.Values)
                {
                    if (!node.Closed)
                    {
                        continue;
                    }

                    var cell = net.Cells[node.Key];
                    var d = Math.Max(Math.Abs(cell.X - goal.X), Math.Abs(cell.Y - goal.Y));

                    if (route.NearestDistance < 0 || d < route.NearestDistance)
                    {
                        route.NearestDistance = d;
                        route.Nearest = new Point3D(cell.X, cell.Y, cell.Z);
                    }
                }

                return route;
            }

            for (var n = reached; n != null; n = n.Parent)
            {
                var c = net.Cells[n.Key];
                route.Cells.Insert(0, new Point3D(c.X, c.Y, c.Z));
            }

            // Gaps are counted in cell space, not tile space. Two 8-adjacent cells can
            // have representatives up to seven tiles apart -- each one is the road tile
            // nearest its own cell centre, and a road crossing a cell's corner puts it
            // in the corner -- so a tile-distance test reported fifty gap hops on a
            // route that in fact had almost none.
            for (var i = 1; i < route.Cells.Count; i++)
            {
                var span = Math.Max(
                    Math.Abs((route.Cells[i - 1].X / CellSize) - (route.Cells[i].X / CellSize)),
                    Math.Abs((route.Cells[i - 1].Y / CellSize) - (route.Cells[i].Y / CellSize)));

                if (span <= 1)
                {
                    continue;
                }

                span = Chebyshev(route.Cells[i - 1], route.Cells[i]);

                route.Jumps++;

                if (route.JumpList.Count < 40)
                {
                    route.JumpList.Add(String.Format("({0},{1})->({2},{3}) {4}t",
                        route.Cells[i - 1].X, route.Cells[i - 1].Y,
                        route.Cells[i].X, route.Cells[i].Y, span));
                }
            }

            route.Entry = route.Cells[0];
            route.Exit = route.Cells[route.Cells.Count - 1];
            route.Success = true;

            return route;
        }

        /// <summary>
        /// Queues improved neighbours. Returns how many road cells in range are still
        /// open -- the caller widens its radius when that reaches zero.
        /// </summary>
        private static int Expand(
            Mobile m, Net net, Dictionary<int, Node> seen, Node current,
            int goalCx, int goalCy, int radius, List<Node> found, Heap open, HashSet<int> banned)
        {
            var present = 0;
            var mask = radius == 1 ? EdgesOf(m, net, current.Key, current.Cx, current.Cy) : -1;

            for (var dx = -radius; dx <= radius; dx++)
            {
                for (var dy = -radius; dy <= radius; dy++)
                {
                    if (dx == 0 && dy == 0)
                    {
                        continue;
                    }

                    var nx = current.Cx + dx;
                    var ny = current.Cy + dy;

                    if (nx < 0 || ny < 0 || nx >= net.CellCols || ny >= net.CellRows)
                    {
                        continue;
                    }

                    var key = net.Key(nx, ny);

                    if (!net.Cells.ContainsKey(key))
                    {
                        continue;
                    }

                    if (banned != null && banned.Contains(key))
                    {
                        continue;
                    }

                    // Unit edges are walked before they are believed. A road cell just
                    // inside Trinsic's south wall and one just outside it are adjacent
                    // on the lattice and not connected in the world, and an unverified
                    // graph routed straight through the masonry: the walker arrived at
                    // (1888, 3011) with only south and west open to it and spent its
                    // whole reroute budget being told to go north east.
                    //
                    // Long hops stay unverified on purpose -- they exist to cross
                    // bridges, which no straight line of CheckMovement can confirm --
                    // and RoutePlan hands each one to CoarsePath, which does verify.
                    if (mask >= 0 && (mask & (1 << BitOf(dx, dy))) == 0)
                    {
                        continue;
                    }

                    // Gap cost is quadratic in the gap's length, not linear.
                    //
                    // Linear got the topology right and the route wrong: a flat 4x
                    // multiplier still let the search buy a 166-tile hop over the
                    // mountains south of Minoc for less than the real road round by
                    // Vesper, and the hop landed on ground with no walkable line across
                    // it at all. Squaring makes a short hop -- a bridge, a change of
                    // paving at a town gate -- nearly free relative to a detour, while
                    // a long one has to be the only way through before it is taken.
                    var span = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    var step = span == 1 ? CellSize : span * span * CellSize * JumpPenalty;
                    var cost = current.Cost + step;

                    Node node;

                    if (!seen.TryGetValue(key, out node))
                    {
                        node = new Node { Key = key, Cx = nx, Cy = ny };
                        seen[key] = node;
                        present++;
                    }
                    else if (node.Closed)
                    {
                        continue;
                    }
                    else if (node.Cost <= cost)
                    {
                        present++;
                        continue;
                    }
                    else
                    {
                        present++;
                    }

                    node.Cost = cost;
                    node.Total = cost + Estimate(nx, ny, goalCx, goalCy);
                    node.Parent = current;

                    found.Add(node);
                    open.Push(node);
                }
            }

            return present;
        }

        /// <summary>
        /// Connected components of the scanned network, largest first. Diagnostic: when
        /// a route comes back "not connected" this is what says whether the road really
        /// stops or whether the two ends are simply in different fragments.
        /// </summary>
        public static List<string> Components(Map map, int top)
        {
            var net = GetNet(map);
            var seen = new HashSet<int>();
            var report = new List<int[]>();

            var stack = new Stack<int>();

            foreach (var key in net.Cells.Keys)
            {
                if (seen.Contains(key))
                {
                    continue;
                }

                var count = 0;
                var minX = Int32.MaxValue;
                var minY = Int32.MaxValue;
                var maxX = Int32.MinValue;
                var maxY = Int32.MinValue;

                stack.Push(key);
                seen.Add(key);

                while (stack.Count > 0)
                {
                    var k = stack.Pop();
                    var cell = net.Cells[k];

                    count++;
                    minX = Math.Min(minX, cell.X);
                    minY = Math.Min(minY, cell.Y);
                    maxX = Math.Max(maxX, cell.X);
                    maxY = Math.Max(maxY, cell.Y);

                    var cx = k % net.CellCols;
                    var cy = k / net.CellCols;

                    for (var dx = -1; dx <= 1; dx++)
                    {
                        for (var dy = -1; dy <= 1; dy++)
                        {
                            var nx = cx + dx;
                            var ny = cy + dy;

                            if (nx < 0 || ny < 0 || nx >= net.CellCols || ny >= net.CellRows)
                            {
                                continue;
                            }

                            var nk = net.Key(nx, ny);

                            if (!seen.Contains(nk) && net.Cells.ContainsKey(nk))
                            {
                                seen.Add(nk);
                                stack.Push(nk);
                            }
                        }
                    }
                }

                report.Add(new[] { count, minX, minY, maxX, maxY });
            }

            report.Sort((a, b) => b[0].CompareTo(a[0]));

            var lines = new List<string>();

            lines.Add(String.Format("{0} cells in {1} components", net.Cells.Count, report.Count));

            for (var i = 0; i < report.Count && i < top; i++)
            {
                var r = report[i];

                lines.Add(String.Format("  {0,6} cells, ({1},{2})-({3},{4})",
                    r[0], r[1], r[2], r[3], r[4]));
            }

            return lines;
        }

        /// <summary>
        /// Bit index for one of the eight neighbour offsets. dx and dy are each -1..1
        /// and (0,0) never reaches here, so 3*(dx+1) + (dy+1) is a dense 0..8 with the
        /// centre hole left unused.
        /// </summary>
        private static int BitOf(int dx, int dy)
        {
            return (3 * (dx + 1)) + (dy + 1);
        }

        /// <summary>
        /// Which neighbours of a cell a mobile can actually reach, cached per cell.
        /// </summary>
        private static int EdgesOf(Mobile m, Net net, int key, int cx, int cy)
        {
            int mask;

            if (net.EdgeMask.TryGetValue(key, out mask))
            {
                return mask;
            }

            var from = net.Cells[key];
            var here = new Point3D(from.X, from.Y, from.Z);

            mask = 0;

            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    if (dx == 0 && dy == 0)
                    {
                        continue;
                    }

                    var nx = cx + dx;
                    var ny = cy + dy;

                    if (nx < 0 || ny < 0 || nx >= net.CellCols || ny >= net.CellRows)
                    {
                        continue;
                    }

                    Cell to;

                    if (!net.Cells.TryGetValue(net.Key(nx, ny), out to))
                    {
                        continue;
                    }

                    if (Reachable(m, net.Map, here, new Point3D(to.X, to.Y, to.Z)))
                    {
                        mask |= 1 << BitOf(dx, dy);
                    }
                }
            }

            net.EdgeMask[key] = mask;

            return mask;
        }

        /// <summary>
        /// Walk from one cell's representative tile to the next one's, using the
        /// engine's own movement rule. Neighbouring representatives are at most seven
        /// tiles apart -- each is the road tile nearest its own cell centre -- so twelve
        /// steps is generous even when the line has to jog around a rock.
        /// </summary>
        private static bool Reachable(Mobile m, Map map, Point3D from, Point3D to)
        {
            var loc = from;

            for (var i = 0; i < 12; i++)
            {
                if (loc.X == to.X && loc.Y == to.Y)
                {
                    return true;
                }

                var d = Utility.GetDirection(loc, to);

                int z;

                if (!CalcMoves.CheckMovement(m, map, loc, d, out z))
                {
                    return false;
                }

                loc = new Point3D(loc.X + Dx(d), loc.Y + Dy(d), z);
            }

            return loc.X == to.X && loc.Y == to.Y;
        }

        private static int Dx(Direction d)
        {
            switch (d & Direction.Mask)
            {
                case Direction.Right:
                case Direction.East:
                case Direction.Down: return 1;
                case Direction.Left:
                case Direction.West:
                case Direction.Up: return -1;
            }

            return 0;
        }

        private static int Dy(Direction d)
        {
            switch (d & Direction.Mask)
            {
                case Direction.Down:
                case Direction.South:
                case Direction.Left: return 1;
                case Direction.Up:
                case Direction.North:
                case Direction.Right: return -1;
            }

            return 0;
        }

        /// <summary>Cell keys within <paramref name="rings"/> cells of a tile.</summary>
        public static void CellsAround(Net net, Point3D p, int rings, HashSet<int> into)
        {
            var cx = p.X / CellSize;
            var cy = p.Y / CellSize;

            for (var dx = -rings; dx <= rings; dx++)
            {
                for (var dy = -rings; dy <= rings; dy++)
                {
                    var nx = cx + dx;
                    var ny = cy + dy;

                    if (nx >= 0 && ny >= 0 && nx < net.CellCols && ny < net.CellRows)
                    {
                        into.Add(net.Key(nx, ny));
                    }
                }
            }
        }

        private static int Estimate(int ax, int ay, int bx, int by)
        {
            return Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by)) * CellSize;
        }

        private static int Chebyshev(Point3D a, Point3D b)
        {
            return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        /// <summary>
        /// Smallest fragment worth starting a journey from, in cells.
        ///
        /// Dirt occurs in scraps as well as highways -- a stable yard, a patch inside a
        /// city wall where the paving has worn. Trinsic's centre sits on one of those,
        /// and taking the nearest cell without qualification put the entry point on a
        /// four-cell island: the search reached all four, found nothing adjacent, and
        /// reported the road network disconnected. 24 cells is about 96 tiles of road.
        /// </summary>
        public static int MinEntryFragment = 24;

        /// <summary>Minimum separation between candidate entry cells, in cells.</summary>
        public static int SpreadCells = 8;

        /// <summary>
        /// Label every cell with the size of the connected fragment it belongs to, so
        /// entry selection can ignore scraps. Unit adjacency only -- deliberately, since
        /// this is the question "is this a real road" and not "can the search get out".
        /// </summary>
        public static void EnsureFragments(Net net)
        {
            if (!net.FragmentsStale)
            {
                return;
            }

            net.FragmentSize.Clear();
            net.FragmentCount = 0;

            var stack = new Stack<int>();
            var group = new List<int>();

            foreach (var seed in net.Cells.Keys)
            {
                if (net.FragmentSize.ContainsKey(seed))
                {
                    continue;
                }

                group.Clear();
                stack.Push(seed);
                net.FragmentSize[seed] = 0;

                while (stack.Count > 0)
                {
                    var k = stack.Pop();
                    group.Add(k);

                    var cx = k % net.CellCols;
                    var cy = k / net.CellCols;

                    for (var dx = -1; dx <= 1; dx++)
                    {
                        for (var dy = -1; dy <= 1; dy++)
                        {
                            var nx = cx + dx;
                            var ny = cy + dy;

                            if (nx < 0 || ny < 0 || nx >= net.CellCols || ny >= net.CellRows)
                            {
                                continue;
                            }

                            var nk = net.Key(nx, ny);

                            if (!net.FragmentSize.ContainsKey(nk) && net.Cells.ContainsKey(nk))
                            {
                                net.FragmentSize[nk] = 0;
                                stack.Push(nk);
                            }
                        }
                    }
                }

                for (var i = 0; i < group.Count; i++)
                {
                    net.FragmentSize[group[i]] = group.Count;
                }

                net.FragmentCount++;
            }

            net.FragmentsStale = false;
        }

        /// <summary>
        /// The road cell nearest a point, searched in expanding rings so the first hit
        /// is the nearest one. Scraps smaller than MinEntryFragment are passed over on
        /// the first sweep and only accepted if nothing better turns up.
        /// </summary>
        public static bool NearestCell(Net net, Point3D p, int radiusTiles, out int key)
        {
            return NearestCell(net, p, radiusTiles, null, out key);
        }

        /// <summary>
        /// Candidate road cells near a point, nearest first.
        ///
        /// Nearest is not the same as reachable, and the difference is not small. From
        /// (1888, 3011) outside Trinsic the nearest road cell is eighteen tiles away and
        /// nineteen z above -- it is the paving on top of the city wall. A planner that
        /// takes the first hit routes the walker at a rampart and leaves it shuffling
        /// in the ditch. The caller tries these in order and keeps the first one it can
        /// verify a path to.
        /// </summary>
        public static List<int> NearestCells(
            Net net, Point3D p, int radiusTiles, HashSet<int> banned, int want)
        {
            EnsureFragments(net);

            var found = new List<int>();

            var cx = p.X / CellSize;
            var cy = p.Y / CellSize;
            var rings = Math.Max(1, radiusTiles / CellSize);

            for (var r = 0; r <= rings && found.Count < want; r++)
            {
                for (var dx = -r; dx <= r; dx++)
                {
                    for (var dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r)
                        {
                            continue;
                        }

                        var nx = cx + dx;
                        var ny = cy + dy;

                        if (nx < 0 || ny < 0 || nx >= net.CellCols || ny >= net.CellRows)
                        {
                            continue;
                        }

                        var k = net.Key(nx, ny);

                        if (!net.Cells.ContainsKey(k) || (banned != null && banned.Contains(k)))
                        {
                            continue;
                        }

                        if (net.FragmentSize[k] < MinEntryFragment)
                        {
                            continue;
                        }

                        // Spread the candidates out. Ring order alone returns ten cells
                        // from the same few metres of road, and if the reason the first
                        // is unreachable is that it is on top of a wall, so are the other
                        // nine. Requiring daylight between them turns ten tries into ten
                        // genuinely different places to join the road.
                        var clear = true;

                        for (var j = 0; j < found.Count; j++)
                        {
                            var ox = found[j] % net.CellCols;
                            var oy = found[j] / net.CellCols;

                            if (Math.Max(Math.Abs(ox - nx), Math.Abs(oy - ny)) < SpreadCells)
                            {
                                clear = false;
                                break;
                            }
                        }

                        if (clear)
                        {
                            found.Add(k);
                        }
                    }
                }
            }

            return found;
        }

        public static Point3D PointOf(Net net, int key)
        {
            var c = net.Cells[key];

            return new Point3D(c.X, c.Y, c.Z);
        }

        public static bool NearestCell(
            Net net, Point3D p, int radiusTiles, HashSet<int> banned, out int key)
        {
            EnsureFragments(net);

            key = 0;

            var cx = p.X / CellSize;
            var cy = p.Y / CellSize;
            var rings = Math.Max(1, radiusTiles / CellSize);

            var fallback = 0;
            var haveFallback = false;

            for (var r = 0; r <= rings; r++)
            {
                for (var dx = -r; dx <= r; dx++)
                {
                    for (var dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r)
                        {
                            continue; // ring surface only; the interior was tried already
                        }

                        var nx = cx + dx;
                        var ny = cy + dy;

                        if (nx < 0 || ny < 0 || nx >= net.CellCols || ny >= net.CellRows)
                        {
                            continue;
                        }

                        var k = net.Key(nx, ny);

                        if (!net.Cells.ContainsKey(k) || (banned != null && banned.Contains(k)))
                        {
                            continue;
                        }

                        if (net.FragmentSize[k] >= MinEntryFragment)
                        {
                            key = k;
                            return true;
                        }

                        if (!haveFallback)
                        {
                            fallback = k;
                            haveFallback = true;
                        }
                    }
                }
            }

            key = fallback;

            return haveFallback;
        }

        // -- waypoint thinning ---------------------------------------------------

        /// <summary>
        /// Turn the cell-by-cell road path into waypoints for LongWalk.
        ///
        /// One waypoint per cell would be four tiles apart and pointless -- the tile
        /// pathfinder handles 38. But a waypoint every N tiles regardless of shape cuts
        /// corners, and cutting the corner of a road means leaving it, which is the
        /// whole thing we are trying to avoid. So: emit on distance, and also emit
        /// wherever the road changes direction.
        /// </summary>
        public static List<Point3D> Thin(List<Point3D> cells, int spacing)
        {
            var outp = new List<Point3D>();

            if (cells == null || cells.Count == 0)
            {
                return outp;
            }

            outp.Add(cells[0]);

            var lastDir = Int32.MinValue;

            for (var i = 1; i < cells.Count - 1; i++)
            {
                var dir = Bearing(cells[i - 1], cells[i]);
                var far = Chebyshev(outp[outp.Count - 1], cells[i]) >= spacing;

                if (far || (lastDir != Int32.MinValue && dir != lastDir))
                {
                    outp.Add(cells[i]);
                }

                lastDir = dir;
            }

            outp.Add(cells[cells.Count - 1]);

            return outp;
        }

        private static int Bearing(Point3D a, Point3D b)
        {
            var dx = Math.Sign(b.X - a.X);
            var dy = Math.Sign(b.Y - a.Y);

            return ((dx + 1) * 3) + (dy + 1);
        }

        // -- a binary heap, because the road graph is far too big for a linear scan --

        private class Heap
        {
            private Node[] m_Items = new Node[256];
            private int m_Count;

            public int Count { get { return m_Count; } }

            public void Push(Node node)
            {
                if (m_Count == m_Items.Length)
                {
                    var grown = new Node[m_Count * 2];
                    Array.Copy(m_Items, grown, m_Count);
                    m_Items = grown;
                }

                var i = m_Count++;
                m_Items[i] = node;

                while (i > 0)
                {
                    var parent = (i - 1) / 2;

                    if (m_Items[parent].Total <= m_Items[i].Total)
                    {
                        break;
                    }

                    Swap(parent, i);
                    i = parent;
                }
            }

            public Node Pop()
            {
                var top = m_Items[0];

                m_Items[0] = m_Items[--m_Count];
                m_Items[m_Count] = null;

                var i = 0;

                while (true)
                {
                    var left = (i * 2) + 1;
                    var right = left + 1;
                    var least = i;

                    if (left < m_Count && m_Items[left].Total < m_Items[least].Total)
                    {
                        least = left;
                    }

                    if (right < m_Count && m_Items[right].Total < m_Items[least].Total)
                    {
                        least = right;
                    }

                    if (least == i)
                    {
                        break;
                    }

                    Swap(least, i);
                    i = least;
                }

                return top;
            }

            private void Swap(int a, int b)
            {
                var t = m_Items[a];
                m_Items[a] = m_Items[b];
                m_Items[b] = t;
            }
        }

        // -- diagnostics ---------------------------------------------------------

        public static string Describe(Map map)
        {
            var net = GetNet(map);

            var sb = new StringBuilder();

            sb.AppendFormat(
                "{0}: {1} road tile ids, {2} blocks scanned in {3}ms, {4} road cells",
                map, RoadTileCount, net.BlocksScanned, net.ScanMs, net.Cells.Count);

            return sb.ToString();
        }
    }
}
