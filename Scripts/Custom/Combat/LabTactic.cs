using System;
using System.Collections.Generic;

using Server.Items;
using Server.Spells;
using Server.Spells.First;
using Server.Spells.Fourth;
using Server.Spells.Second;
using Server.Spells.Seventh;
using Server.Spells.Sixth;

namespace Server.Custom.Combat
{
    /// <summary>
    /// What the bot does with its 100ms. One tactic per playstyle under test.
    ///
    /// Tactics are the experiment, not the subject. Several of them are not
    /// sensible play at all -- <c>passive</c> and <c>flee</c> exist to isolate one
    /// number each -- and several are deliberate exploits, because the only way to
    /// find out what a cheese tactic is worth is to run it against the honest one
    /// and compare.
    /// </summary>
    public abstract class LabTactic
    {
        public abstract string Name { get; }

        /// <summary>One line for the report, explaining what this is measuring.</summary>
        public abstract string Purpose { get; }

        /// <summary>
        /// Does this tactic try to deal damage? False for the diagnostic controls.
        /// Used to decide whether a trial that dealt nothing is suspect or expected.
        /// </summary>
        public virtual bool Attacks { get { return true; } }

        public virtual void Setup(LabSide t)
        { }

        public abstract void Tick(LabSide t);

        // -- shared behaviour ------------------------------------------------

        /// <summary>Locks the bot onto its foe so the core swing timer runs.</summary>
        protected static void Engage(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !foe.Alive)
            {
                return;
            }

            if (!bot.Warmode)
            {
                bot.Warmode = true;
            }

            if (bot.Combatant != foe)
            {
                bot.Combatant = foe;
            }
        }

        /// <summary>
        /// Bandages, potions and cures, in the order a competent player uses them.
        /// Returns true if it did something that should pre-empt attacking.
        /// </summary>
        protected static bool Sustain(LabSide t)
        {
            var bot = t.Bot;

            if (!bot.Alive)
            {
                return false;
            }

            double hp = bot.HitsMax <= 0 ? 1.0 : (double)bot.Hits / bot.HitsMax;

            if (bot.Poisoned && bot.Drink<GreaterCurePotion>())
            {
                return true;
            }

            if (hp < 0.35 && bot.Drink<GreaterHealPotion>())
            {
                return true;
            }

            if (bot.Stam < bot.StamMax / 5 && (bot.Drink<TotalRefreshPotion>() || bot.Drink<RefreshPotion>()))
            {
                return true;
            }

            if (hp < 0.70 && bot.Bandage())
            {
                return true;
            }

            return false;
        }

        /// <summary>Holds a distance band from the foe. Returns true if it moved.</summary>
        protected static bool HoldRange(LabSide t, int min, int max)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null)
            {
                return false;
            }

            int d = bot.DistanceTo(foe);

            if (d < min)
            {
                // Do not back into a corner the trial cannot recover from: if the
                // arena edge is close, circle instead of retreating further.
                if (t.Arena.EdgeSlack(bot) <= 2)
                {
                    return Circle(t);
                }

                return bot.StepAwayFrom(foe, true);
            }

            if (d > max)
            {
                return bot.StepToward(foe, true);
            }

            return false;
        }

        /// <summary>
        /// Stops the bot swinging.
        ///
        /// Dropping Warmode is not enough. Being attacked sets the defender
        /// Combatant through the aggression path, and the core swing timer runs off
        /// Combatant alone -- so a bot told to do nothing will still fight back with
        /// whatever it is holding unless the link is cut on every tick.
        /// </summary>
        protected static void StandDown(LabSide t)
        {
            var bot = t.Bot;

            bot.Warmode = false;

            if (bot.Combatant != null)
            {
                bot.Combatant = null;
            }
        }

        /// <summary>Strafes around the foe rather than away from it.</summary>
        protected static bool Circle(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null)
            {
                return false;
            }

            int toFoe = (int)(Utility.GetDirection(bot, foe) & Direction.Mask);
            int perp = (toFoe + (t.Serial % 2 == 0 ? 2 : 6)) & 0x7;

            return bot.Step((Direction)perp, true);
        }

        // -- registry --------------------------------------------------------

        private static readonly Dictionary<string, Func<LabTactic>> m_Registry =
            new Dictionary<string, Func<LabTactic>>(StringComparer.OrdinalIgnoreCase);

        public static Dictionary<string, Func<LabTactic>> Registry { get { return m_Registry; } }

        public static LabTactic Create(string name)
        {
            Func<LabTactic> ctor;
            return m_Registry.TryGetValue(name ?? "", out ctor) ? ctor() : null;
        }

        static LabTactic()
        {
            m_Registry["standfight"] = () => new StandFightTactic();
            m_Registry["kite"] = () => new KiteTactic();
            m_Registry["hitandrun"] = () => new HitAndRunTactic();
            m_Registry["nuke"] = () => new NukeTactic();
            m_Registry["tank"] = () => new TankTactic();
            m_Registry["flee"] = () => new FleeTactic();
            m_Registry["passive"] = () => new PassiveTactic();
        }
    }

    /// <summary>Walk up, stand there, swing, heal when hurt. The honest baseline.</summary>
    public class StandFightTactic : LabTactic
    {
        public override string Name { get { return "standfight"; } }

        public override string Purpose
        {
            get { return "Toe-to-toe melee with normal healing. The number every other tactic is compared against."; }
        }

        public override void Tick(LabSide t)
        {
            Engage(t);
            Sustain(t);

            var reach = t.Bot.Weapon == null ? 1 : t.Bot.Weapon.MaxRange;

            if (t.Bot.DistanceTo(t.Foe) > reach)
            {
                t.Bot.StepToward(t.Foe, true);
            }
        }
    }

    /// <summary>
    /// Stay outside the reach of a melee foe and shoot it. Every monster in the
    /// game is capped at 400ms per step and a running player takes 200, so this
    /// costs nothing to sustain against anything that has to close to swing.
    /// </summary>
    public class KiteTactic : LabTactic
    {
        public override string Name { get { return "kite"; } }

        public override string Purpose
        {
            get { return "Ranged attacks at a distance a melee foe must close, exploiting the 2:1 player speed advantage."; }
        }

        public virtual int MinRange { get { return 6; } }
        public virtual int MaxRange { get { return 9; } }

        public override void Tick(LabSide t)
        {
            Engage(t);

            if (Sustain(t))
            {
                return;
            }

            HoldRange(t, MinRange, MaxRange);
        }
    }

    /// <summary>
    /// In for our swing, straight back out again.
    ///
    /// The swing timer is per-attacker and only fires while the target is inside
    /// weapon range, so a player who is only ever adjacent during their own swing
    /// window takes a fraction of the return fire. Worth measuring precisely
    /// because it needs no ranged weapon and works on a pure melee build.
    /// </summary>
    public class HitAndRunTactic : LabTactic
    {
        public override string Name { get { return "hitandrun"; } }

        public override string Purpose
        {
            get { return "Melee that is only ever in reach during its own swing window, to dodge the foe swing timer."; }
        }

        /// <summary>Where to wait out our own swing delay.</summary>
        private const int Standoff = 4;

        public override void Tick(LabSide t)
        {
            Engage(t);

            if (Sustain(t))
            {
                return;
            }

            var bot = t.Bot;
            var reach = bot.Weapon == null ? 1 : bot.Weapon.MaxRange;

            bool swingReady = Core.TickCount - bot.NextCombatTime >= 0;

            if (swingReady)
            {
                if (bot.DistanceTo(t.Foe) > reach)
                {
                    bot.StepToward(t.Foe, true);
                }

                return;
            }

            HoldRange(t, Standoff, Standoff + 2);
        }
    }

    /// <summary>Magery damage at range, healing itself, meditating for mana.</summary>
    public class NukeTactic : LabTactic
    {
        public override string Name { get { return "nuke"; } }

        public override string Purpose
        {
            get { return "Magery damage held at range, with self-healing. Tests whether mana is a real constraint."; }
        }

        public virtual int MinRange { get { return 7; } }
        public virtual int MaxRange { get { return 10; } }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !bot.Alive)
            {
                return;
            }

            if (!bot.Warmode)
            {
                bot.Warmode = true;
            }

            if (bot.Spell != null && ((Spell)bot.Spell).IsCasting)
            {
                return;
            }

            double hp = bot.HitsMax <= 0 ? 1.0 : (double)bot.Hits / bot.HitsMax;

            if (bot.Poisoned && bot.Mana >= 10 && bot.Cast(new CureSpell(bot, null), bot))
            {
                ++bot.SpellsCast;
                return;
            }

            if (hp < 0.55 && bot.Mana >= 20 && bot.Cast(new GreaterHealSpell(bot, null), bot))
            {
                ++bot.SpellsCast;
                return;
            }

            if (Sustain(t))
            {
                return;
            }

            if (HoldRange(t, MinRange, MaxRange))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            Spell nuke = null;

            if (bot.Mana >= 45)
            {
                nuke = new FlameStrikeSpell(bot, null);
            }
            else if (bot.Mana >= 25)
            {
                nuke = new EnergyBoltSpell(bot, null);
            }
            else if (bot.Mana >= 12)
            {
                nuke = new Server.Spells.Fourth.LightningSpell(bot, null);
            }
            else if (bot.Mana >= 5)
            {
                nuke = new MagicArrowSpell(bot, null);
            }
            else if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
                return;
            }

            if (nuke != null && bot.Cast(nuke, foe))
            {
                ++bot.SpellsCast;
            }
        }
    }

    /// <summary>
    /// Stands still, never attacks, heals as hard as it can.
    ///
    /// Isolates one number: whether player sustain outruns a given spawn's damage
    /// output. If it does, the fight has no failure state and the only thing left
    /// to tune is how long it takes.
    /// </summary>
    public class TankTactic : LabTactic
    {
        public override string Name { get { return "tank"; } }

        public override bool Attacks { get { return false; } }

        public override string Purpose
        {
            get { return "Never attacks, only heals. Answers whether the foe can out-damage player sustain at all."; }
        }

        public override void Tick(LabSide t)
        {
            StandDown(t);
            Sustain(t);
        }
    }

    /// <summary>
    /// Runs, and nothing else. Measures whether a spawn can land anything at all
    /// on a player who declines the fight.
    /// </summary>
    public class FleeTactic : LabTactic
    {
        public override string Name { get { return "flee"; } }

        public override bool Attacks { get { return false; } }

        public override string Purpose
        {
            get { return "Pure disengagement. Measures whether a spawn can touch a player who simply leaves."; }
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;

            StandDown(t);

            if (t.Arena.EdgeSlack(bot) <= 1)
            {
                Circle(t);
                return;
            }

            bot.StepAwayFrom(t.Foe, true);
        }
    }

    /// <summary>
    /// Does nothing whatsoever. The control: raw incoming damage against a
    /// stationary target with a known resist profile.
    /// </summary>
    public class PassiveTactic : LabTactic
    {
        public override string Name { get { return "passive"; } }

        public override bool Attacks { get { return false; } }

        public override string Purpose
        {
            get { return "Control. No movement, no attacks, no healing -- raw spawn damage per second."; }
        }

        public override void Tick(LabSide t)
        {
            StandDown(t);
        }
    }
}
