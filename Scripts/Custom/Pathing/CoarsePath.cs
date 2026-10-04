using System;
using System.Collections.Generic;
using CalcMoves = Server.Movement.Movement;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// A hierarchical layer above ServUO's FastAStar, which refuses outright any goal
    /// further than 38 tiles away (`CheckCondition` / `AreaSize`). That refusal is why
    /// an NPC sent across town beelines until it meets a wall and then stands there
    /// forever -- measured on the stock server as 8 steps and 12 stalls on a 300-tile
    /// trip out of the Britain bank.
    ///
    /// This is HPA*-lite: A* over a lattice whose pitch is well inside the tile
    /// pathfinder's horizon, producing waypoints it will actually accept.
    ///
    /// Reachability comes from Movement.CheckMovement -- the same rule the game itself
    /// uses to move a mobile one tile. An earlier version tested candidate tiles with
    /// GetAverageZ + CanFit instead, and it did not work: GetAverageZ returns *terrain*
    /// height and ignores building floors, so every node inside a shop failed and the
    /// lattice came out disconnected (3,548 nodes built, 7 expansions, no route out of
    /// the bank). Walking real steps also means stairs, doors and z transitions are
    /// handled by tested engine code rather than re-derived here.
    /// </summary>
    public static class CoarsePath
    {
        /// <summary>
        /// Lattice pitch, in tiles. Each coarse edge costs this many CheckMovement
        /// calls, so it trades routing accuracy against build cost. Must stay well
        /// under FastAStar's 38-tile horizon.
        /// </summary>
        public const int Spacing = 4;

        /// <summary>Slack around the trip's bounding box, so routes may bow outward.</summary>
        public const int Margin = 64;

        /// <summary>Ceiling on coarse nodes expanded, to bound the game-loop hitch.</summary>
        private const int MaxExpansions = 6000;

        private const int StepCost = 10;

        private static readonly int[] m_Dx = { 0, 1, 1, 1, 0, -1, -1, -1 };
        private static readonly int[] m_Dy = { -1, -1, 0, 1, 1, 1, 0, -1 };

        private static readonly Direction[] m_Dirs =
        {
            Direction.North, Direction.Right, Direction.East, Direction.Down,
            Direction.South, Direction.Left, Direction.West, Direction.Up
        };

        private class Node
        {
            public int Gx, Gy;
            public Point3D Loc;
            public int Cost;
            public int Total;
            public Node Parent;
            public bool Closed;
        }

        public class Result
        {
            public bool Success { get; set; }
            public List<Point3D> Waypoints { get; set; }
            public int NodesBuilt { get; set; }
            public int Expansions { get; set; }
            public int Probes { get; set; }
            public string Failure { get; set; }

            public Result()
            {
                Waypoints = new List<Point3D>();
            }
        }

        public static Result Route(Mobile m, Point3D start, Point3D goal)
        {
            return Route(m, start, goal, 30);
        }

        /// <summary>
        /// As above, stopping once a lattice point is within <paramref name="arrive"/>
        /// tiles of the goal.
        ///
        /// Thirty suits LongWalk, which hands the rest to the tile pathfinder as it goes.
        /// It does not suit anything that needs the whole leg to be walkable before it
        /// commits: thirty tiles from a road just inside Trinsic's wall is as likely to
        /// be outside the wall as in, and from outside the tile pathfinder cannot find the
        /// gate. The road router asks for 6, and falls back to 30 only if that fails.
        /// </summary>
        public static Result Route(Mobile m, Point3D start, Point3D goal, int arrive)
        {
            var result = new Result();

            if (m == null || m.Map == null || m.Map == Map.Internal)
            {
                result.Failure = "no map";
                return result;
            }

            var map = m.Map;

            var minX = Math.Max(0, Math.Min(start.X, goal.X) - Margin);
            var minY = Math.Max(0, Math.Min(start.Y, goal.Y) - Margin);
            var maxX = Math.Min(map.Width - 1, Math.Max(start.X, goal.X) + Margin);
            var maxY = Math.Min(map.Height - 1, Math.Max(start.Y, goal.Y) + Margin);

            var cols = ((maxX - minX) / Spacing) + 1;
            var rows = ((maxY - minY) / Spacing) + 1;

            if (cols <= 0 || rows <= 0)
            {
                result.Failure = "empty lattice";
                return result;
            }

            // The lattice is discovered, not pre-built: a node exists once we have
            // actually walked to it, so its z is a real standable height.
            var grid = new Node[cols, rows];

            var startGx = Clamp((start.X - minX) / Spacing, 0, cols - 1);
            var startGy = Clamp((start.Y - minY) / Spacing, 0, rows - 1);

            var from = new Node { Gx = startGx, Gy = startGy, Loc = start, Cost = 0 };
            grid[startGx, startGy] = from;

            var goalGx = Clamp((goal.X - minX) / Spacing, 0, cols - 1);
            var goalGy = Clamp((goal.Y - minY) / Spacing, 0, rows - 1);

            from.Total = Estimate(startGx, startGy, goalGx, goalGy);

            var open = new List<Node> { from };
            var built = 1;
            var probes = 0;
            Node reached = null;

            while (open.Count > 0 && result.Expansions < MaxExpansions)
            {
                var bestIndex = 0;

                for (var i = 1; i < open.Count; i++)
                {
                    if (open[i].Total < open[bestIndex].Total)
                    {
                        bestIndex = i;
                    }
                }

                var current = open[bestIndex];
                open.RemoveAt(bestIndex);

                if (current.Closed)
                {
                    continue;
                }

                current.Closed = true;
                result.Expansions++;

                // Close enough that the tile pathfinder can finish the job itself.
                if (Utility.GetDistanceToSqrt(current.Loc, goal) <= arrive)
                {
                    reached = current;
                    break;
                }

                for (var i = 0; i < 8; i++)
                {
                    var nx = current.Gx + m_Dx[i];
                    var ny = current.Gy + m_Dy[i];

                    if (nx < 0 || ny < 0 || nx >= cols || ny >= rows)
                    {
                        continue;
                    }

                    var existing = grid[nx, ny];

                    if (existing != null && existing.Closed)
                    {
                        continue;
                    }

                    var target = new Point2D(
                        current.Loc.X + (m_Dx[i] * Spacing),
                        current.Loc.Y + (m_Dy[i] * Spacing));

                    Point3D landing;
                    probes += Spacing;

                    if (!Walk(m, map, current.Loc, target, out landing))
                    {
                        continue;
                    }

                    var cost = current.Cost + StepCost;

                    if (existing == null)
                    {
                        existing = new Node
                        {
                            Gx = nx,
                            Gy = ny,
                            Loc = landing,
                            Cost = cost,
                            Total = cost + Estimate(nx, ny, goalGx, goalGy),
                            Parent = current
                        };

                        grid[nx, ny] = existing;
                        built++;
                        open.Add(existing);
                    }
                    else if (cost < existing.Cost)
                    {
                        existing.Cost = cost;
                        existing.Total = cost + Estimate(nx, ny, goalGx, goalGy);
                        existing.Parent = current;
                        existing.Loc = landing;
                        open.Add(existing);
                    }
                }
            }

            result.NodesBuilt = built;
            result.Probes = probes;

            if (reached == null)
            {
                result.Failure = result.Expansions >= MaxExpansions ? "expansion cap" : "no coarse route";
                return result;
            }

            for (var node = reached; node != null; node = node.Parent)
            {
                result.Waypoints.Insert(0, node.Loc);
            }

            result.Waypoints.Add(goal);
            result.Success = true;

            return result;
        }

        /// <summary>
        /// Walks from one lattice point to the next using the engine's own movement
        /// rule, allowing the line to jog around small obstacles.
        ///
        /// The first version took four steps in a fixed compass direction and failed the
        /// edge on any blocked step. That is fine on a road and hopeless in woodland: a
        /// single tree standing in the line kills the edge, and enough of them kill the
        /// lattice. Measured south of Trinsic, where the nearest road is ninety-seven
        /// tiles away through jungle, it could not connect at all -- 13,847 expansions
        /// and no route, on ground a creature walks across without difficulty because
        /// the tile pathfinder simply goes round the tree.
        ///
        /// So: head for the target, and when the direct step is blocked try the two
        /// steps either side of it before giving up. That is enough to pass a tree, a
        /// rock or a fence post, and it is still only a handful of CheckMovement calls
        /// -- running the real pathfinder on every lattice edge would be correct and
        /// about a thousand times too slow at this scale.
        /// </summary>
        /// <summary>
        /// Whether a coarse plan can even START from here.
        ///
        /// Every lattice hop is a straight walk of <see cref="Spacing"/> tiles allowing a
        /// single-step swerve, so a creature indoors or in a narrow passage has all eight
        /// neighbours refused and the search dies having built one node. That makes the
        /// planner asymmetric -- a route TO a tavern plans, the exact reverse does not,
        /// because arriving only has to get near the goal while departing needs that
        /// first full hop.
        ///
        /// Exposed so a caller can tell "there is no route" from "I cannot set off from
        /// where I am standing", which are different problems with different answers:
        /// the first means give up, the second means walk out of the door first.
        /// </summary>
        public static bool CanDepart(Mobile m, Point3D from)
        {
            if (m == null || m.Map == null || m.Map == Map.Internal)
            {
                return false;
            }

            for (var i = 0; i < 8; i++)
            {
                var target = new Point2D(from.X + (m_Dx[i] * Spacing), from.Y + (m_Dy[i] * Spacing));

                Point3D landing;

                if (Walk(m, m.Map, from, target, out landing))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool Walk(Mobile m, Map map, Point3D from, Point2D target, out Point3D landing)
        {
            var loc = from;

            // Slack over the straight-line count, to pay for the jogs.
            var budget = (Spacing * 2) + 2;

            for (var i = 0; i < budget; i++)
            {
                if (loc.X == target.X && loc.Y == target.Y)
                {
                    landing = loc;
                    return true;
                }

                var d = Utility.GetDirection(loc, target);
                var moved = false;

                for (var swerve = 0; swerve < 3 && !moved; swerve++)
                {
                    // Straight first, then one step clockwise, then one anticlockwise.
                    var tryDir = swerve == 0
                        ? d
                        : (Direction)((((int)d & 0x7) + (swerve == 1 ? 1 : 7)) & 0x7);

                    int newZ;

                    if (!CalcMoves.CheckMovement(m, map, loc, tryDir, out newZ))
                    {
                        continue;
                    }

                    var offset = Offset(tryDir);
                    var next = new Point3D(loc.X + offset.X, loc.Y + offset.Y, newZ);

                    // A swerve has to make progress, or the walk can shuffle sideways
                    // along an obstacle until the budget runs out.
                    //
                    // Measured as x+y, not as the Chebyshev distance that governs how
                    // many steps remain. On a diagonal target neither 45-degree swerve
                    // changes the Chebyshev distance at all -- go north or east instead
                    // of north east and the longer axis is unchanged -- so a Chebyshev
                    // test forbids every swerve on exactly the diagonals where the
                    // lattice needs them most.
                    if (swerve > 0 && Manhattan(next, target) >= Manhattan(loc, target))
                    {
                        continue;
                    }

                    loc = next;
                    moved = true;
                }

                if (!moved)
                {
                    landing = loc;
                    return false;
                }
            }

            landing = loc;

            return loc.X == target.X && loc.Y == target.Y;
        }

        private static int Manhattan(Point3D a, Point2D b)
        {
            return Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);
        }

        private static Point2D Offset(Direction d)
        {
            switch (d & Direction.Mask)
            {
                case Direction.North: return new Point2D(0, -1);
                case Direction.Right: return new Point2D(1, -1);
                case Direction.East: return new Point2D(1, 0);
                case Direction.Down: return new Point2D(1, 1);
                case Direction.South: return new Point2D(0, 1);
                case Direction.Left: return new Point2D(-1, 1);
                case Direction.West: return new Point2D(-1, 0);
                case Direction.Up: return new Point2D(-1, -1);
            }

            return new Point2D(0, 0);
        }

        private static int Estimate(int ax, int ay, int bx, int by)
        {
            return Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by)) * StepCost;
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : value > max ? max : value;
        }
    }
}
