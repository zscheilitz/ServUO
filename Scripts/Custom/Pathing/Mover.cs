using System;
using System.Collections.Generic;

using Server.Custom.Combat;
using Server.Mobiles;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// One mover for every creature in the world.
    ///
    /// `BaseAI.MoveTo` and `BaseAI.WalkMobileRange` are where every AI on the shard
    /// funnels its walking, and both have the same three faults:
    ///
    ///   **A greedy step before the path, every call.** Only a step that is *blocked*
    ///   builds a `PathFollower`, so a creature beside an obstacle takes one step into
    ///   it, consults a path, takes one step out, and on the next tick tries the
    ///   obstacle again. That back-and-forth is what moving the castle watch off
    ///   `MoveTo` cured (README, "The tile pathfinder as the fallback").
    ///
    ///   **A 38-tile horizon that answers nothing rather than something.**
    ///   `FastAStarAlgorithm.CheckCondition` refuses a goal outside its box, and
    ///   `MovementPath` then has no directions at all, so the greedy step is the whole
    ///   plan.
    ///
    ///   **A box drawn between the two bodies.** A foe eight tiles away on the rise
    ///   above, with the way up twenty tiles along, has no path -- which is the case
    ///   `RlPath` was written for, on the same movement rule, with the box drawn round
    ///   both bodies and the goal read as "adjacent, on this level".
    ///
    /// So: the path first, `RlPath` when the core search refuses, and the greedy step
    /// only when neither answers. Nothing is removed -- a decline here falls through to
    /// exactly the stock code -- and the whole thing is one config switch.
    ///
    /// What is deliberately NOT here is the long planner. `JourneyPlanners` and
    /// `RoadWalker` plan across the continent, and a walker per wandering monster is a
    /// cost nobody has measured; nothing outside the routine layer, the castle watch
    /// and the economy has a goal across town anyway. A follower whose master really is
    /// across town is the one case that does, and it is handled where it belongs, in
    /// `Custom/Hirelings/HirelingFollow`.
    /// </summary>
    public static class Mover
    {
        /// <summary>Off, and every creature walks exactly as stock walks.</summary>
        public static bool Enabled = true;

        /// <summary>Consult the path before trying a step at the goal.</summary>
        public static bool PathFirst = true;

        /// <summary>When the core search refuses, try RlPath's wider z-aware box.</summary>
        public static bool WideFallback = true;

        /// <summary>Tiles the goal may move before the track is thrown away.</summary>
        public static int GoalSlack = 2;

        /// <summary>Milliseconds a track is trusted, however little the goal moved.</summary>
        public static int TrackMs = 3000;

        /// <summary>Tiles beyond which the wide search is not attempted at all.</summary>
        public static int WideReach = 64;

        /// <summary>Virtual ms before a creature whose search found nothing pays for another.</summary>
        public static int RetryMs = 2000;

        public static long Steps, Plans, WidePlans, WideFound, Greedy, Declines;

        public static void Configure()
        {
            Enabled = Config.Get("Pathing.MoverEnabled", true);
            PathFirst = Config.Get("Pathing.MoverPathFirst", true);
            WideFallback = Config.Get("Pathing.MoverWideFallback", true);
            GoalSlack = Math.Max(0, Math.Min(8, Config.Get("Pathing.MoverGoalSlack", 2)));
            TrackMs = Math.Max(250, Config.Get("Pathing.MoverTrackMs", 3000));
            WideReach = Math.Max(0, Math.Min(200, Config.Get("Pathing.MoverWideReach", 64)));
            RetryMs = Math.Max(0, Config.Get("Pathing.MoverRetryMs", 2000));
        }

        /// <summary>How a caller actually moves the body: the AI's own mover, or a gait's.</summary>
        public delegate MoveResult Step(Direction d);

        private sealed class Track
        {
            public Direction[] Steps;
            public int Index;
            public Point3D Expect;      // where the body should be standing for Steps[Index]
            public Point3D GoalAt;      // the goal when the track was made
            public long Made;
            public long Failed;
        }

        private static readonly Dictionary<Mobile, Track> m_Tracks = new Dictionary<Mobile, Track>();

        /// <summary>Throw away whatever this body was following.</summary>
        public static void Forget(Mobile m)
        {
            if (m != null)
            {
                m_Tracks.Remove(m);
            }
        }

        private static Timer m_Keeper;

        public static void Initialize()
        {
            if (m_Keeper == null)
            {
                // Tracks are dropped when a walk ends, and a creature that simply stops
                // asking leaves one behind. Nothing reads a minute-old track, so nothing
                // is lost by forgetting them all.
                m_Keeper = Timer.DelayCall(TimeSpan.FromSeconds(60.0), TimeSpan.FromSeconds(60.0), Prune);
                m_Keeper.Priority = TimerPriority.OneMinute;
            }
        }

        public static void Prune()
        {
            var dead = new List<Mobile>();

            foreach (var kv in m_Tracks)
            {
                if (kv.Key == null || kv.Key.Deleted || Core.TickCount - kv.Value.Made > 60000)
                {
                    dead.Add(kv.Key);
                }
            }

            foreach (var m in dead)
            {
                if (m != null)
                {
                    m_Tracks.Remove(m);
                }
            }
        }

        // -- the BaseAI seam -----------------------------------------------------------

        /// <summary>
        /// The hook `MoveTo` and `WalkMobileRange` call before anything else.
        ///
        /// null declines -- stock runs as it always did. true means arrived, false
        /// means a step was taken (or refused) and the goal is not reached yet, which
        /// is exactly what both callers mean by their own return values.
        /// </summary>
        public static bool? Try(BaseCreature m, IPoint3D goal, bool run, int range, Step move)
        {
            if (!Enabled || !PathFirst || m == null || m.Deleted || move == null || goal == null)
            {
                return null;
            }

            if (m.Map == null || m.Map == Map.Internal || m.DisallowAllMoves)
            {
                return null;
            }

            // A gait owns this body's legs; nothing here may move it.
            if (Gait.IsDriving(m))
            {
                return null;
            }

            var target = Point(goal);

            if (Utility.InRange(m.Location, target, Math.Max(0, range)))
            {
                Forget(m);
                return true;
            }

            if (!Walk(m, target, run, move))
            {
                ++Declines;
                return null;
            }

            return Utility.InRange(m.Location, Point(goal), Math.Max(0, range));
        }

        /// <summary>
        /// One step toward a goal along a planned track, for a caller that owns the
        /// cadence itself -- a gait. Answers false when it has no plan to offer, and
        /// the caller may then do as it likes.
        /// </summary>
        public static bool Walk(BaseCreature m, Point3D goal, bool run, Step move)
        {
            if (m == null || m.Deleted || move == null)
            {
                return false;
            }

            var track = Ensure(m, goal);

            if (track == null)
            {
                return false;
            }

            var d = track.Steps[track.Index];

            if (run)
            {
                d |= Direction.Running;
            }

            var res = move(d);

            if (res == MoveResult.Success || res == MoveResult.SuccessAutoTurn)
            {
                ++Steps;
                ++track.Index;
                track.Expect = m.Location;

                if (track.Index >= track.Steps.Length)
                {
                    Forget(m);
                }

                return true;
            }

            if (res == MoveResult.BadState)
            {
                // Frozen, casting, mounted on nothing: not a pathing answer, and not
                // ours to argue with.
                return true;
            }

            // Blocked. The track is stale, or something is standing in it. One replan,
            // and then the step is somebody else's problem.
            m_Tracks.Remove(m);

            var again = Ensure(m, goal);

            if (again == null || again.Steps.Length == 0)
            {
                return false;
            }

            var d2 = again.Steps[again.Index];

            if (run)
            {
                d2 |= Direction.Running;
            }

            var res2 = move(d2);

            if (res2 == MoveResult.Success || res2 == MoveResult.SuccessAutoTurn)
            {
                ++Steps;
                ++again.Index;
                again.Expect = m.Location;
                return true;
            }

            ++Greedy;
            return false;
        }

        // -- planning ------------------------------------------------------------------

        private static Track Ensure(BaseCreature m, Point3D goal)
        {
            Track track;

            if (m_Tracks.TryGetValue(m, out track))
            {
                var stale = track.Steps == null || track.Index >= track.Steps.Length ||
                            Core.TickCount - track.Made > TrackMs ||
                            !Utility.InRange(track.GoalAt, goal, GoalSlack) ||
                            m.Location != track.Expect;

                if (!stale)
                {
                    return track;
                }

                // The failure stamp is carried into Plan below, so removing the entry
                // here does not forget it.
                m_Tracks.Remove(m);
            }

            var steps = Plan(m, goal, track);

            if (steps == null || steps.Length == 0)
            {
                return null;
            }

            var made = new Track
            {
                Steps = steps,
                Index = 0,
                Expect = m.Location,
                GoalAt = goal,
                Made = Core.TickCount,
                Failed = track != null ? track.Failed : 0
            };

            m_Tracks[m] = made;

            return made;
        }

        private static Direction[] Plan(BaseCreature m, Point3D goal, Track was)
        {
            // A search that found nothing is not retried on the next tick.
            //
            // A failing A* floods its whole budget before it answers, and a creature
            // whose goal is simply unreachable would otherwise pay for that every time
            // its AI thinks. Stock has the same protection in PathFollower, where it is
            // a flat two seconds; this is the same two seconds against the same clock.
            // While the stamp is live, nothing is offered and the stock greedy step
            // runs, which is exactly what stock would have been doing anyway.
            if (was != null && was.Failed != 0 && RetryMs > 0 && Core.TickCount - was.Failed < RetryMs)
            {
                return null;
            }

            ++Plans;

            var path = new MovementPath(m, goal);

            if (path.Success)
            {
                return path.Directions;
            }

            if (WideFallback && (WideReach <= 0 || Utility.InRange(m.Location, goal, WideReach)))
            {
                ++WidePlans;

                var wide = RlPath.Find(m, m.Map, m.Location, goal);

                if (wide != null && wide.Length > 0)
                {
                    ++WideFound;
                    return wide;
                }
            }

            // Remember the refusal against this body. A track with no steps is not kept
            // by Ensure, so the stamp rides on a placeholder.
            m_Tracks[m] = new Track
            {
                Steps = null,
                GoalAt = goal,
                Made = Core.TickCount,
                Failed = Core.TickCount
            };

            return null;
        }

        private static Point3D Point(IPoint3D p)
        {
            var item = p as Item;

            return item != null ? item.GetWorldLocation() : new Point3D(p);
        }

        public static string Status()
        {
            return String.Format(
                "Mover {0} | path-first {1}, wide {2} | tracks {3} | steps {4}, plans {5}, wide {6} of {7} found, blocked {8}, declined {9}",
                Enabled ? "ON" : "OFF", PathFirst, WideFallback, m_Tracks.Count,
                Steps, Plans, WideFound, WidePlans, Greedy, Declines);
        }
    }
}
