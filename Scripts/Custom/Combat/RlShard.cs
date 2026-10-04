using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Server.Mobiles;

namespace Server.Custom.Combat
{
    /// <summary>
    /// The seams between the combat module and the rest of a shard.
    ///
    /// Everything in Rl*.cs that asks another module a question asks it
    /// here, through a delegate with a stock answer: is this creature on an
    /// errand, is it one of the economy's hands, how drunk is it, may it
    /// bandage, when may its bow loose. On a stock ServUO these defaults
    /// are the game's own rules and the module compiles and runs with no
    /// other custom code present. A shard that has those modules binds the
    /// delegates to them in a companion class, RlShardBindings, found by
    /// name when this class is first touched; the public fork simply has no
    /// such class.
    ///
    /// Why a lookup by name rather than a Configure() of its own: the
    /// script compiler calls every Configure() in an order nothing promises,
    /// and RlTactic.Configure reads FieldConfigure before most of them have
    /// run. The static constructor runs on the first read of any field, so
    /// the binding is in place before the first question, whatever the order.
    /// </summary>
    public static class RlShard
    {
        // -- the routine layer: townsfolk with an errand of their own --------

        /// <summary>Whether a routine owns this creature's day (it is "townsfolk").</summary>
        public static Func<BaseCreature, bool> IsEnrolled = bc => false;

        /// <summary>Take the creature off its routine for good (a pack or patrol enlists it).</summary>
        public static Action<BaseCreature> ReleaseRoutine = bc => { };

        /// <summary>Drop the errand in hand (a fight starts); the routine keeps the creature.</summary>
        public static Action<BaseCreature> ClearRoutine = bc => { };

        // -- the economy's field hands ---------------------------------------

        /// <summary>
        /// The team the crews, the rangers and the adventurers share, so a
        /// monster that hunts a miner is hunting the rangers too. The number
        /// is the economy module's; it is a constant here so the two cannot
        /// drift apart on a shard that has both.
        /// </summary>
        public const int CrewTeam = 42;

        /// <summary>Whether this creature is one of the economy's hands.</summary>
        public static Func<BaseCreature, bool> IsCrewHand = bc => false;

        /// <summary>Every hand the economy has standing, for the kit sweep.</summary>
        public static Func<IEnumerable<BaseCreature>> CrewHands = () => Enumerable.Empty<BaseCreature>();

        /// <summary>IsCrewHand over anything a Combatant pointer can hold.</summary>
        public static bool CrewHand(IDamageable d)
        {
            var bc = d as BaseCreature;

            return bc != null && IsCrewHand(bc);
        }

        // -- the field: the crews' encounters, a shard-only layer -------------

        public static Func<bool> FieldEnabled = () => false;
        public static Action FieldConfigure = () => { };
        public static Action FieldTick = () => { };

        // -- rules the observation and the action masks read ------------------

        /// <summary>
        /// Skill points a body is down for drink, 0..30. Stock has no such
        /// penalty, and no body in the world has drunk anything, so the two
        /// observation fields read zero exactly as they do live.
        /// </summary>
        public static Func<Mobile, double> DrunkPenalty = m => 0.0;

        /// <summary>
        /// Whether a bandage may not be begun now. The default is the rule
        /// the policy was trained under: nothing is bandaged with a live
        /// combatant, or within eight seconds of a blow given or taken. Stock
        /// would allow it, and a net that never saw a mid-fight bandage legal
        /// would spend them for nothing.
        /// </summary>
        public static Func<Mobile, bool> BandagingLocked = m =>
        {
            if (m == null || m.Deleted)
            {
                return false;
            }

            var c = m.Combatant;

            if (c != null && !c.Deleted && c.Alive && c.Map == m.Map)
            {
                return true;
            }

            var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(8.0);

            return Recent(m.Aggressors, cutoff) || Recent(m.Aggressed, cutoff);
        };

        /// <summary>
        /// The tick at which this body's bow may loose: stock BaseRanged.OnSwing's
        /// stand-still rule, a player's next movement time plus the era's wait,
        /// a creature's last step plus its own step delay.
        /// </summary>
        public static Func<Mobile, long> NextShoot = m =>
        {
            var pm = m as PlayerMobile;

            if (pm != null)
            {
                return pm.NextMovementTime + (Core.SE ? 250 : Core.AOS ? 500 : 1000);
            }

            return m.LastMoveTime + m.ComputeMovementSpeed();
        };

        /// <summary>
        /// The step delay, in ms, under which a creature's step is drawn as a
        /// run: stock couples it to the player walk time.
        /// </summary>
        public static Func<int> RunAnimationThreshold = () => Mobile.WalkFoot;

        static RlShard()
        {
            var bindings = typeof(RlShard).Assembly.GetType("Server.Custom.Combat.RlShardBindings");
            var bind = bindings == null ? null : bindings.GetMethod("Bind", BindingFlags.Public | BindingFlags.Static);

            if (bind != null)
            {
                bind.Invoke(null, null);
            }
        }

        private static bool Recent(List<AggressorInfo> list, DateTime cutoff)
        {
            for (int i = 0; list != null && i < list.Count; ++i)
            {
                if (list[i].LastCombatTime > cutoff)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
