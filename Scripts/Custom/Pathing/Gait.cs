using System;
using System.Collections.Generic;

using Server.Items;
using Server.Mobiles;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// The walker's own legs.
    ///
    /// A creature's core AI paces itself with a clock it charges on every attempt to
    /// move, and for a vendor the charge is BaseVendor.GetMoveDelay: thirty to a
    /// hundred and twenty SECONDS. A walker that waits on that clock walks a shopkeeper
    /// at a tile a minute, and one that clears it and steps on the routine's 100 ms
    /// drive tick lands each step up to 100 ms early or late, which on a 400 ms stride
    /// reads as a stutter -- the client animates a step over a fixed time, and it is
    /// the interval changing that shows, not the mean.
    ///
    /// So the gait never consults the AI's clock and never waits for a drive tick. One
    /// shared timer at ten-millisecond priority serves every gait in the world; each
    /// keeps a due time it advances by one stride per step (drift-free: a late tick
    /// does not push the next one), takes the stride from SpeedInfo, and moves the
    /// mobile directly, opening doors as the core AI would. While a gait is driving a
    /// creature BaseAI.DoMoveImpl refuses to move it, so there is exactly one mover.
    ///
    /// The client keeps a short queue of steps per mobile and plays them at walking
    /// speed. LeadSteps issues that many steps a few milliseconds apart at the start of
    /// a walk so the queue is never empty when a tick lands late; the cost is that the
    /// server's idea of where the creature stands runs that many tiles ahead of the
    /// picture, so it is off by default.
    /// </summary>
    /// <summary>Walk or run, or let the creature's speed class decide.</summary>
    public enum GaitMode
    {
        Auto,
        Walk,
        Run
    }

    public sealed class Gait
    {
        /// <summary>Floor on the stride, whatever SpeedInfo says.</summary>
        public static int MinStepMs = 100;

        /// <summary>
        /// Step at the client's own pace. The client plays a step over a fixed time --
        /// Mobile.WalkFoot (400 ms) on foot, RunFoot (200) running, WalkMount / RunMount
        /// mounted -- and stands still for whatever is left of a longer stride, so a
        /// creature stepping every 800 ms is seen to stop on every tile. Every uncontrolled
        /// creature is a "monster" to SpeedInfo (IsMonster is !Controlled), so townsfolk
        /// get the 800 ms wild cap and that is exactly what they did. On, the stride is
        /// the animation time for the creature's speed class; off, it is SpeedInfo's delay.
        /// </summary>
        public static bool MatchAnimation = true;

        /// <summary>Steps to issue back-to-back at the start of a walk, for the client's queue. 0 = none.</summary>
        public static int LeadSteps = 0;

        /// <summary>Spacing of the lead steps.</summary>
        public static int LeadSpacingMs = 60;

        /// <summary>A gait whose owner has not polled it for this long has been abandoned, and stops.</summary>
        public static int IdleAfterMs = 5000;

        private static readonly Dictionary<Mobile, Gait> m_Driving = new Dictionary<Mobile, Gait>();
        private static Timer m_Clock;

        private static long s_Steps, s_LateMax, s_Doors;
        private static double s_IntSum, s_IntSq;
        private static int s_IntN;

        /// <summary>Is a gait moving this creature right now? BaseAI asks before every move of its own.</summary>
        public static bool IsDriving(Mobile m)
        {
            Gait g;

            return m != null && m_Driving.TryGetValue(m, out g) && g.Active && !g.Paused;
        }

        private readonly BaseCreature m_Mobile;
        private Func<bool> m_Step;
        private long m_Due, m_Touched, m_LastMoveAt;
        private int m_Lead;
        private bool m_Active;

        public int Steps { get; private set; }
        public int Doors { get; private set; }
        public int Ticks { get; private set; }
        public long LateMaxMs { get; private set; }
        public long LateSumMs { get; private set; }
        public bool Paused { get; private set; }
        public string PausedWhy { get; private set; }

        private double m_IntSum, m_IntSq;
        private int m_IntN;

        public bool Active { get { return m_Active; } }

        /// <summary>
        /// Walk, run, or by speed class. A castle guard is a 0.2 s creature, which is the
        /// run class to SpeedInfo, and its beat is meant to be walked; the owner says so.
        /// </summary>
        public GaitMode Mode { get; set; }

        /// <summary>Mean interval between the steps actually taken, in milliseconds; 0 until two.</summary>
        public double MeanIntervalMs { get { return m_IntN > 0 ? m_IntSum / m_IntN : 0.0; } }

        public Gait(BaseCreature mobile)
        {
            if (mobile == null)
            {
                throw new ArgumentNullException("mobile");
            }

            m_Mobile = mobile;
        }

        /// <summary>
        /// Start stepping. The callback makes one attempt -- decides a direction, calls
        /// Move, handles what comes back -- and returns false when the walk is over.
        /// </summary>
        public void Start(Func<bool> step)
        {
            if (step == null)
            {
                throw new ArgumentNullException("step");
            }

            m_Step = step;
            m_Lead = LeadSteps;
            m_Due = Core.TickCount;
            m_Touched = Core.TickCount;
            m_LastMoveAt = 0;
            m_Active = true;
            Paused = false;

            m_Driving[m_Mobile] = this;

            if (m_Clock == null)
            {
                m_Clock = Timer.DelayCall(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), Tick);
                m_Clock.Priority = TimerPriority.TenMS;
            }
        }

        public void Stop()
        {
            if (!m_Active)
            {
                return;
            }

            m_Active = false;

            Gait g;

            if (m_Driving.TryGetValue(m_Mobile, out g) && g == this)
            {
                m_Driving.Remove(m_Mobile);
            }

            if (m_Driving.Count == 0 && m_Clock != null)
            {
                m_Clock.Stop();
                m_Clock = null;
            }
        }

        /// <summary>The owner is still there. A gait nobody polls stands still.</summary>
        public void Touch()
        {
            m_Touched = Core.TickCount;
        }

        /// <summary>One stride, in milliseconds.</summary>
        public int Stride()
        {
            bool running;

            return Stride(out running);
        }

        /// <summary>
        /// One stride, and whether the creature shows its run animation for it. The
        /// speed class comes from SpeedInfo's delay against the same thresholds
        /// BaseAI.DoMoveImpl uses; the stride is then the client's step time for that
        /// class when MatchAnimation is on.
        /// </summary>
        public int Stride(out bool running)
        {
            var delay = Math.Max(MinStepMs, (int)(SpeedInfo.TransformMoveDelay(m_Mobile, m_Mobile.CurrentSpeed) * 1000));
            var mounted = m_Mobile.Mounted || m_Mobile.Flying;

            running = mounted ? delay < Mobile.WalkMount : delay < Mobile.WalkFoot;

            if (Mode == GaitMode.Walk)
            {
                running = false;
            }
            else if (Mode == GaitMode.Run)
            {
                running = true;
            }

            if (!MatchAnimation)
            {
                return delay;
            }

            var step = mounted ? (running ? Mobile.RunMount : Mobile.WalkMount) : (running ? Mobile.RunFoot : Mobile.WalkFoot);

            return Math.Max(MinStepMs, step);
        }

        private static void Tick()
        {
            if (m_Driving.Count == 0)
            {
                return;
            }

            var now = Core.TickCount;
            List<Gait> due = null;

            foreach (var g in m_Driving.Values)
            {
                if (g.m_Active && now - g.m_Due >= 0)
                {
                    (due ?? (due = new List<Gait>())).Add(g);
                }
            }

            if (due == null)
            {
                return;
            }

            foreach (var g in due)
            {
                g.OnDue(now);
            }
        }

        private void OnDue(long now)
        {
            Ticks++;

            if (m_Mobile.Deleted || m_Mobile.Map == null || m_Mobile.Map == Map.Internal)
            {
                Stop();
                return;
            }

            // An intent that was replaced without telling us -- a parent intent dropped
            // its walk on a timeout, say -- stops polling. Stop rather than pause, or the
            // registry keeps every abandoned walk for the life of the shard.
            if (now - m_Touched > IdleAfterMs)
            {
                Stop();
                return;
            }

            if (m_Mobile.Combatant != null)
            {
                Pause(now, "fighting");
                return;
            }

            if (Paused)
            {
                Paused = false;
                PausedWhy = null;
                m_Due = now;
            }

            var late = now - m_Due;

            if (late > LateMaxMs)
            {
                LateMaxMs = late;
            }

            if (late > s_LateMax)
            {
                s_LateMax = late;
            }

            LateSumMs += late;

            var before = m_Mobile.Location;
            bool more;

            try
            {
                more = m_Step();
            }
            catch
            {
                Stop();
                throw;
            }

            if (!more)
            {
                Stop();
                return;
            }

            var moved = m_Mobile.Location != before;

            if (moved)
            {
                Steps++;
                s_Steps++;

                if (m_LastMoveAt != 0)
                {
                    var interval = (double)(now - m_LastMoveAt);

                    m_IntSum += interval;
                    m_IntSq += interval * interval;
                    m_IntN++;
                    s_IntSum += interval;
                    s_IntSq += interval * interval;
                    s_IntN++;
                }

                m_LastMoveAt = now;
            }

            if (moved && m_Lead > 0)
            {
                m_Lead--;
                m_Due = now + LeadSpacingMs;
                return;
            }

            var stride = Stride();

            // Advance from the due time, not from now, so lateness does not accumulate;
            // but after a pause, or a tick that came more than a stride late, restart
            // the schedule from here rather than fire a burst to catch up.
            m_Due += stride;

            if (now - m_Due > 0)
            {
                m_Due = now + stride;
            }
        }

        private void Pause(long now, string why)
        {
            Paused = true;
            PausedWhy = why;
            m_Due = now + 250;
        }

        /// <summary>
        /// Move one step. The direction is set first so Mobile.Move moves rather than
        /// turns; a door in the way is opened, as BaseAI.DoMoveImpl would open it, and
        /// the step retried at once. Never touches the AI's move clock.
        /// </summary>
        public MoveResult Move(Direction d)
        {
            if (m_Mobile.Deleted || m_Mobile.Frozen || m_Mobile.Paralyzed || !m_Mobile.CanMove || m_Mobile.DisallowAllMoves ||
                (m_Mobile.Spell != null && m_Mobile.Spell.IsCasting && m_Mobile.FreezeOnCast))
            {
                return MoveResult.BadState;
            }

            bool running;

            Stride(out running);

            d &= Direction.Mask;

            if (running)
            {
                d |= Direction.Running;
            }

            m_Mobile.Direction = d;
            m_Mobile.Pushing = false;

            if (m_Mobile.Move(d))
            {
                return MoveResult.Success;
            }

            if (OpenDoor(d))
            {
                Doors++;
                s_Doors++;

                if (m_Mobile.Move(d))
                {
                    return MoveResult.Success;
                }
            }

            return MoveResult.Blocked;
        }

        private bool OpenDoor(Direction d)
        {
            if (!m_Mobile.CanOpenDoors || m_Mobile.Map == null)
            {
                return false;
            }

            int x = m_Mobile.X, y = m_Mobile.Y;

            Server.Movement.Movement.Offset(d, ref x, ref y);

            BaseDoor door = null;
            var eable = m_Mobile.Map.GetItemsInRange(new Point3D(x, y, m_Mobile.Z), 1);

            foreach (Item item in eable)
            {
                var candidate = item as BaseDoor;

                if (candidate == null || item.X != x || item.Y != y ||
                    item.Z + item.ItemData.Height <= m_Mobile.Z || m_Mobile.Z + 16 <= item.Z)
                {
                    continue;
                }

                if (candidate.Locked && candidate.UseLocks())
                {
                    continue;
                }

                door = candidate;
                break;
            }

            eable.Free();

            if (door == null || door.Open)
            {
                return false;
            }

            door.Use(m_Mobile);

            return door.Open;
        }

        private static string Cadence(double sum, double sq, int n)
        {
            if (n < 2)
            {
                return "no cadence yet";
            }

            var mean = sum / n;
            var var_ = Math.Max(0.0, sq / n - mean * mean);

            return String.Format("{0:F0}ms mean, cv {1:F2}", mean, Math.Sqrt(var_) / mean);
        }

        /// <summary>For the routine's one-line walk note.</summary>
        public string Brief()
        {
            return String.Format("{0}{1} late max {2}ms",
                Cadence(m_IntSum, m_IntSq, m_IntN),
                Paused ? " (paused: " + PausedWhy + ")" : "",
                LateMaxMs);
        }

        public string Describe()
        {
            bool running;
            var stride = Stride(out running);

            return String.Format("gait: {0} step(s) at {1}, late max {2}ms mean {3:F1}ms, {4} door(s), stride {5}ms {6}, lead {7}{8}",
                Steps, Cadence(m_IntSum, m_IntSq, m_IntN), LateMaxMs,
                Ticks == 0 ? 0.0 : LateSumMs / (double)Ticks, Doors, stride, running ? "running" : "walking", LeadSteps,
                Paused ? ", paused: " + PausedWhy : "");
        }

        /// <summary>Every gait since boot, for `walk status`.</summary>
        public static string DescribeAll()
        {
            var walking = 0;
            var paused = 0;

            foreach (var g in m_Driving.Values)
            {
                if (g.m_Active)
                {
                    walking++;

                    if (g.Paused)
                    {
                        paused++;
                    }
                }
            }

            return String.Format("gait: {0} walking ({1} paused); {2} step(s) since boot at {3}, late max {4}ms, {5} door(s) opened; stride {6}, lead {7}, floor {8}ms",
                walking, paused, s_Steps, Cadence(s_IntSum, s_IntSq, s_IntN), s_LateMax, s_Doors,
                MatchAnimation ? String.Format("the client's step time (walk {0}/run {1} on foot)", Mobile.WalkFoot, Mobile.RunFoot) : "SpeedInfo's delay",
                LeadSteps, MinStepMs);
        }
    }
}
