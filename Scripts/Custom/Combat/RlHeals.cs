using System;
using System.Runtime.CompilerServices;
using Server;
using Server.Spells;
using Server.Spells.First;
using Server.Spells.Second;
using Server.Spells.Fourth;
using Server.Targeting;

namespace Server.Custom.Combat
{
    /// <summary>
    /// The heal credit (2026-10-01). A heal that lands on an ally pays the
    /// caster the hit points it restored, as a share of the ally's maximum,
    /// on the survive half of the motive -- exactly as damage dealt pays on
    /// the kill half (RlAgent.Accrue). Only what was missing counts: the game
    /// caps a heal at the target's maximum before it is applied, so a heal on
    /// a whole ally restores nothing and pays nothing, and the option stays
    /// open. A self-heal is already in the health differential (hit points
    /// rising read as negative damage taken), so it is not credited here.
    ///
    /// Protocol 20's ledger diminished the win by allies fallen and did not
    /// teach the ally heal in 160M steps: an ally's survival paid only
    /// through that share, at the end, far from the cast. This pays at the
    /// landing.
    ///
    /// Where it is read: the policy's heals are RlHealSpell and
    /// RlGreaterHealSpell (RlAgent.SpellFor), the stock spells with a target
    /// of their own that reads the target's hits before and after the
    /// spell's Target runs -- the one place every landing passes, whichever
    /// body cast it and however the cursor was answered. No core file and
    /// no other module is touched.
    /// </summary>
    public static class RlHeals
    {
        private sealed class Box
        {
            public double Pending;
        }

        private static readonly ConditionalWeakTable<Mobile, Box> m_Pending = new ConditionalWeakTable<Mobile, Box>();

        /// <summary>Heals landed on another body, and how many restored anything.</summary>
        public static int Landed { get; private set; }
        public static int Credited { get; private set; }
        /// <summary>The sum credited, in shares of the targets' maxima.</summary>
        public static double Sum { get; private set; }

        /// <summary>Runs the spell's landing on its target and credits the caster what it restored to another body.</summary>
        public static void Land(Mobile caster, Mobile target, Action<Mobile> land)
        {
            bool watch = target != null && caster != null && !ReferenceEquals(target, caster) && target.HitsMax > 0;
            int before = watch ? target.Hits : 0;

            land(target);

            if (!watch)
            {
                return;
            }

            ++Landed;
            int restored = target.Hits - before;

            if (restored > 0)
            {
                Credit(caster, restored / (double)target.HitsMax);
            }
        }

        public static void Credit(Mobile caster, double share)
        {
            if (caster == null || share <= 0.0)
            {
                return;
            }

            var box = m_Pending.GetValue(caster, m => new Box());
            box.Pending += share;
            ++Credited;
            Sum += share;
        }

        /// <summary>What the caster's heals restored since the last take, in shares of the targets' maxima; cleared.</summary>
        public static double Take(Mobile caster)
        {
            Box box;

            if (caster == null || !m_Pending.TryGetValue(caster, out box) || box.Pending <= 0.0)
            {
                return 0.0;
            }

            double due = box.Pending;
            box.Pending = 0.0;
            return due;
        }

        public static string Describe()
        {
            return String.Format("heal credit: {0} heal(s) landed on another body, {1} restored something, {2:0.00} max-shares credited; cures {3} landed, {4} cured",
                                 Landed, Credited, Sum, CuresLanded, Cured);
        }

        // -- the cure credit (2026-10-02) ------------------------------------
        //
        // A cure restores no hit points, so the heal credit never paid it and
        // the cure verbs stayed at the prior's residue, cast on nothing
        // poisoned. The user: "Cure can be credited a few ticks of the
        // poison's DoT". So a cure that removed a poison pays CureTicks ticks
        // of that poison's damage on that body, as a share of its maximum,
        // on the survive half like a heal; a cure on an unpoisoned body (or
        // one that failed the cure roll) pays nothing. Self cures are
        // credited too: the damage a cure averts is not in the health
        // differential, where a self-heal is.
        //
        // The tick is the era's own (Scripts/Misc/Poison.cs, pre-AOS):
        // 1 + hits x scalar, floored at the level's minimum and capped at 26,
        // every three to five seconds for ten ticks. The table is Lesser,
        // Regular, Greater, Deadly, Lethal.

        public static int CureTicks = 3;

        private static readonly int[] m_PoisonMin = { 4, 5, 6, 7, 9 };
        private static readonly double[] m_PoisonScalar = { 0.025, 0.03125, 0.0625, 0.125, 0.25 };
        private const int PoisonMax = 26;

        public static int CuresLanded { get; private set; }
        public static int Cured { get; private set; }

        /// <summary>One tick of this poison on this body, as the game would deal it.</summary>
        public static int PoisonTick(Mobile m, Poison p)
        {
            if (m == null || p == null)
            {
                return 0;
            }

            int level = Math.Max(0, Math.Min(4, p.RealLevel));
            int damage = 1 + (int)(m.Hits * m_PoisonScalar[level]);

            return Math.Max(m_PoisonMin[level], Math.Min(PoisonMax, damage));
        }

        /// <summary>Runs the cure's landing and credits the caster a few ticks of the poison it removed.</summary>
        public static void Cure(Mobile caster, Mobile target, Action<Mobile> land)
        {
            Poison before = target == null ? null : target.Poison;
            int tick = PoisonTick(target, before);

            land(target);

            if (target == null || caster == null)
            {
                return;
            }

            ++CuresLanded;

            if (before != null && target.Poison == null && tick > 0 && target.HitsMax > 0)
            {
                ++Cured;
                Credit(caster, CureTicks * tick / (double)target.HitsMax);
            }
        }

        /// <summary>The cure's cursor, landing through RlHeals.Cure.</summary>
        public sealed class CureTarget : Target
        {
            private readonly Mobile m_Caster;
            private readonly Action<Mobile> m_Land;
            private readonly Action m_Finish;

            public CureTarget(Mobile caster, Action<Mobile> land, Action finish)
                : base(Core.ML ? 10 : 12, false, TargetFlags.Beneficial)
            {
                m_Caster = caster;
                m_Land = land;
                m_Finish = finish;
            }

            protected override void OnTarget(Mobile from, object o)
            {
                var m = o as Mobile;

                if (m != null)
                {
                    Cure(m_Caster, m, m_Land);
                }
            }

            protected override void OnTargetFinish(Mobile from)
            {
                m_Finish();
            }
        }

        /// <summary>The stock spells' cursor (range, no ground, beneficial), landing through RlHeals.Land.</summary>
        public sealed class HealTarget : Target
        {
            private readonly Mobile m_Caster;
            private readonly Action<Mobile> m_Land;
            private readonly Action m_Finish;

            public HealTarget(Mobile caster, Action<Mobile> land, Action finish)
                : base(Core.ML ? 10 : 12, false, TargetFlags.Beneficial)
            {
                m_Caster = caster;
                m_Land = land;
                m_Finish = finish;
            }

            protected override void OnTarget(Mobile from, object o)
            {
                var m = o as Mobile;

                if (m != null)
                {
                    Land(m_Caster, m, m_Land);
                }
            }

            protected override void OnTargetFinish(Mobile from)
            {
                m_Finish();
            }
        }
    }

    /// <summary>The first-circle heal as the policy casts it: the stock spell, the credited landing.</summary>
    public class RlHealSpell : HealSpell
    {
        public RlHealSpell(Mobile caster, Item scroll) : base(caster, scroll)
        {
        }

        public override void OnCast()
        {
            Caster.Target = new RlHeals.HealTarget(Caster, Target, FinishSequence);
        }
    }

    /// <summary>The second-circle cure as the policy casts it: the stock spell, the credited landing.</summary>
    public class RlCureSpell : CureSpell
    {
        public RlCureSpell(Mobile caster, Item scroll) : base(caster, scroll)
        {
        }

        public override void OnCast()
        {
            Caster.Target = new RlHeals.CureTarget(Caster, Target, FinishSequence);
        }
    }

    /// <summary>The fourth-circle heal as the policy casts it: the stock spell, the credited landing.</summary>
    public class RlGreaterHealSpell : GreaterHealSpell
    {
        public RlGreaterHealSpell(Mobile caster, Item scroll) : base(caster, scroll)
        {
        }

        public override void OnCast()
        {
            Caster.Target = new RlHeals.HealTarget(Caster, Target, FinishSequence);
        }
    }
}
