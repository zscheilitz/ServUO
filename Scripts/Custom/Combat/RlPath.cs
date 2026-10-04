using System;
using System.Collections.Generic;
using System.Diagnostics;

using Server.Mobiles;

using CalcMoves = Server.Movement.Movement;
using MoveImpl = Server.Movement.MovementImpl;

namespace Server.Custom.Combat
{
    /// <summary>
    /// A wider tile search for a fight.
    ///
    /// The core pathfinder (FastAStarAlgorithm) searches a 38-tile box
    /// centred between the two bodies, which is right for a duel on open
    /// ground and wrong under a ledge: a foe eight tiles away on the rise
    /// above, with the way up twenty tiles along, is a foe with no path,
    /// and the tactic's fallback -- a straight step -- walks into the
    /// bank. The ophidians at the Terathan keep died that way to a mage
    /// they could have reached (2026-09-29). The walk grid's planner
    /// (Custom/Pathing) is no answer there: it stops at x = 5120 and the
    /// Lost Lands have none, and it joins a drop in both directions.
    ///
    /// This is the same A* over the same movement rule
    /// (CalcMoves.CheckMovement), so a step up a slope or a stair is legal
    /// exactly where the game says it is and a drop is one-way; with a box
    /// around both bodies rather than between them, a budget of nodes
    /// rather than a fixed grid, and the goal read as "adjacent, on the
    /// same level", which is what a swing needs. Called only when the core
    /// one has failed, and not often (RlAgent.PathTo): a failed search
    /// floods its box, and the budget is what bounds that.
    /// </summary>
    public static class RlPath
    {
        /// <summary>Tiles beyond the two bodies the box extends each way.</summary>
        public static int Margin = 48;

        /// <summary>Expansions before a search gives up.</summary>
        public static int MaxNodes = 4000;

        /// <summary>Adjacent, and no further apart in height than this, is arrived.</summary>
        public static int LevelTolerance = 12;

        public static long Searches, Found, Expansions;
        public static double LastMs;
        public static int LastExpansions;

        private struct Node
        {
            public int X, Y, Z;
            public int Cost;
            public int Parent;
            public byte Dir;
        }

        private static readonly List<Node> m_Nodes = new List<Node>(4096);
        private static readonly Dictionary<long, int> m_Seen = new Dictionary<long, int>(4096);
        private static readonly List<int> m_Heap = new List<int>(4096);
        private static readonly List<int> m_Key = new List<int>(4096);

        /// <summary>Same tile, same level: heights are bucketed by sixteen so a bridge and the ground under it stay apart.</summary>
        private static long KeyOf(int x, int y, int z)
        {
            return (((long)x * 8192 + y) << 5) | (uint)((z + 128) >> 4);
        }

        private static int Heuristic(int x, int y, Point3D goal)
        {
            return Math.Max(Math.Abs(x - goal.X), Math.Abs(y - goal.Y));
        }

        /// <summary>
        /// The steps from start to a tile adjacent to the goal on its level,
        /// or null. The mover decides the rules (a creature that opens
        /// doors, or climbs over what it can); a bare point is a mobile
        /// that does neither.
        /// </summary>
        public static Direction[] Find(IPoint3D who, Map map, Point3D start, Point3D goal)
        {
            if (map == null || map == Map.Internal)
            {
                return null;
            }

            var sw = Stopwatch.StartNew();
            ++Searches;

            int x1 = Math.Max(0, Math.Min(start.X, goal.X) - Margin);
            int y1 = Math.Max(0, Math.Min(start.Y, goal.Y) - Margin);
            int x2 = Math.Min(map.Width - 1, Math.Max(start.X, goal.X) + Margin);
            int y2 = Math.Min(map.Height - 1, Math.Max(start.Y, goal.Y) + Margin);

            m_Nodes.Clear();
            m_Seen.Clear();
            m_Heap.Clear();
            m_Key.Clear();
            m_Best.Clear();

            m_Nodes.Add(new Node { X = start.X, Y = start.Y, Z = start.Z, Cost = 0, Parent = -1 });
            m_Seen[KeyOf(start.X, start.Y, start.Z)] = 0;
            Push(0, Heuristic(start.X, start.Y, goal));

            var bc = who as BaseCreature;
            bool doors = MoveImpl.AlwaysIgnoreDoors, movables = MoveImpl.IgnoreMovableImpassables;
            var was = MoveImpl.Goal;

            if (bc != null)
            {
                MoveImpl.AlwaysIgnoreDoors = bc.CanOpenDoors;
                MoveImpl.IgnoreMovableImpassables = bc.CanMoveOverObstacles;
            }

            MoveImpl.Goal = goal;

            int arrived = -1;
            int expanded = 0;

            try
            {
                while (m_Heap.Count > 0 && expanded < MaxNodes)
                {
                    int at = Pop();
                    var n = m_Nodes[at];

                    if (Heuristic(n.X, n.Y, goal) <= 1 && Math.Abs(n.Z - goal.Z) <= LevelTolerance)
                    {
                        arrived = at;
                        break;
                    }

                    ++expanded;

                    var from = new Point3D(n.X, n.Y, n.Z);

                    for (int d = 0; d < 8; ++d)
                    {
                        int dx = 0, dy = 0;
                        CalcMoves.Offset((Direction)d, ref dx, ref dy);

                        int nx = n.X + dx, ny = n.Y + dy;

                        if (nx < x1 || ny < y1 || nx > x2 || ny > y2)
                        {
                            continue;
                        }

                        int nz;

                        if (!CalcMoves.CheckMovement(who, map, from, (Direction)d, out nz))
                        {
                            continue;
                        }

                        long key = KeyOf(nx, ny, nz);
                        int cost = n.Cost + 1;
                        int seen;

                        if (m_Seen.TryGetValue(key, out seen))
                        {
                            if (m_Nodes[seen].Cost <= cost)
                            {
                                continue;
                            }

                            var better = m_Nodes[seen];
                            better.Cost = cost;
                            better.Parent = at;
                            better.Dir = (byte)d;
                            better.Z = nz;
                            m_Nodes[seen] = better;
                            Push(seen, cost + Heuristic(nx, ny, goal));
                            continue;
                        }

                        m_Nodes.Add(new Node { X = nx, Y = ny, Z = nz, Cost = cost, Parent = at, Dir = (byte)d });
                        m_Seen[key] = m_Nodes.Count - 1;
                        Push(m_Nodes.Count - 1, cost + Heuristic(nx, ny, goal));
                    }
                }
            }
            finally
            {
                MoveImpl.AlwaysIgnoreDoors = doors;
                MoveImpl.IgnoreMovableImpassables = movables;
                MoveImpl.Goal = was;
            }

            Expansions += expanded;
            LastExpansions = expanded;
            LastMs = sw.Elapsed.TotalMilliseconds;

            if (arrived < 0)
            {
                return null;
            }

            ++Found;

            int length = 0;

            for (int i = arrived; m_Nodes[i].Parent >= 0; i = m_Nodes[i].Parent)
            {
                ++length;
            }

            var path = new Direction[length];

            for (int i = arrived, k = length - 1; m_Nodes[i].Parent >= 0; i = m_Nodes[i].Parent, --k)
            {
                path[k] = (Direction)m_Nodes[i].Dir;
            }

            return path;
        }

        // A binary heap of node indices by key. A node pushed again with a
        // better key leaves its stale entry behind; Pop skips one whose key
        // no longer matches its cost, which is cheaper than a decrease-key.
        private static readonly Dictionary<int, int> m_Best = new Dictionary<int, int>(4096);

        private static void Push(int node, int key)
        {
            m_Best[node] = key;
            m_Heap.Add(node);
            m_Key.Add(key);

            int i = m_Heap.Count - 1;

            while (i > 0)
            {
                int parent = (i - 1) / 2;

                if (m_Key[parent] <= m_Key[i])
                {
                    break;
                }

                Swap(i, parent);
                i = parent;
            }
        }

        private static int Pop()
        {
            while (true)
            {
                int node = m_Heap[0];
                int key = m_Key[0];
                int last = m_Heap.Count - 1;

                m_Heap[0] = m_Heap[last];
                m_Key[0] = m_Key[last];
                m_Heap.RemoveAt(last);
                m_Key.RemoveAt(last);

                int i = 0;

                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, best = i;

                    if (l < m_Heap.Count && m_Key[l] < m_Key[best])
                    {
                        best = l;
                    }

                    if (r < m_Heap.Count && m_Key[r] < m_Key[best])
                    {
                        best = r;
                    }

                    if (best == i)
                    {
                        break;
                    }

                    Swap(i, best);
                    i = best;
                }

                int current;

                if (m_Best.TryGetValue(node, out current) && current == key)
                {
                    m_Best.Remove(node);
                    return node;
                }

                if (m_Heap.Count == 0)
                {
                    return node;
                }
            }
        }

        private static void Swap(int a, int b)
        {
            int n = m_Heap[a]; m_Heap[a] = m_Heap[b]; m_Heap[b] = n;
            int k = m_Key[a]; m_Key[a] = m_Key[b]; m_Key[b] = k;
        }

        /// <summary>The counters, for the console.</summary>
        public static string Describe()
        {
            return String.Format("RlPath: {0} searches, {1} found, {2} expansions, last {3:0.0} ms; margin {4}, budget {5}",
                                 Searches, Found, Expansions, LastMs, Margin, MaxNodes);
        }
    }
}
