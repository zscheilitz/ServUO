using System;
using System.Collections.Generic;
using System.Linq;

using Server.Items;
using Server.Mobiles;
using Server.Spells;
using Server.Spells.First;
using Server.Spells.Second;
using Server.Spells.Third;
using Server.Spells.Fourth;
using Server.Spells.Fifth;
using Server.Spells.Sixth;
using Server.Spells.Seventh;
using Server.Spells.Eighth;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Shared machinery for a bot fighting another bot.
    ///
    /// The player-versus-monster tactics in LabTactic.cs are deliberately simple,
    /// because against a monster the interesting variable is the monster. Against
    /// another player almost none of the interesting variables are in the build
    /// sheet -- they are in the order you do things, what you do while the other
    /// side is committed, and what you decline to do. A duel between two bots that
    /// both just stand and swing measures the weapon tables and nothing else.
    ///
    /// So these tactics are written to play the shard rules as they actually are,
    /// including the two the shard has changed:
    ///
    ///   - Bandaging now breaks when you attack or are attacked and has a combat
    ///     lockout (Custom/Healing/CombatBandaging.cs). A bot that reflexively
    ///     bandages at 70% health simply wastes every bandage it owns, which is
    ///     not what a player would do and would make every build look equally
    ///     unsustainable.
    ///   - Heal-through-poison is restored, as at T2A: the Heal and Greater Heal
    ///     spells and the yellow potion all land on a poisoned target
    ///     (Custom/Ruleset/PoisonedHealing.cs). Bandages still do not.
    ///   - Potions now carry a blood-alcohol cost and impose a stacking penalty
    ///     past a threshold (Config/Healing.cfg). Chugging is no longer free, so
    ///     it is rationed here, and the tactic that deliberately ignores the
    ///     rationing exists separately as a control.
    /// </summary>
    public abstract class DuelTactic : LabTactic
    {
        /// <summary>
        /// Health fraction below which we stop attacking and try to survive.
        /// Above it, trading is correct; below it, one unlucky swing is lethal.
        /// </summary>
        protected virtual double Panic { get { return 0.35; } }

        /// <summary>Health fraction at which it is worth spending a bandage.</summary>
        protected virtual double Wounded { get { return 0.75; } }

        /// <summary>
        /// Potions drunk before the drunkenness penalty is treated as the larger
        /// threat. Config/Healing.cfg has PotionBac=4 and DrunkOnsetBac=13, so the
        /// fourth potion in quick succession is the one that starts costing.
        /// </summary>
        protected virtual int PotionBudget { get { return 3; } }

        // -- sustain ---------------------------------------------------------

        /// <summary>
        /// Keeps us alive, in the order a competent player would. Returns true if
        /// it spent the tick.
        ///
        /// Order matters and is not obvious. Cure comes before heal because the
        /// poison tick eats into whatever the heal restores -- but only while the
        /// health bar can afford it; below Panic the heal goes first, which is a
        /// choice that only exists since heal-through-poison was restored. Poison
        /// still stops a bandage completing, and that part is unchanged. Bandaging
        /// comes before potions because it is free and potions are now rationed,
        /// but only when bandaging can actually complete -- which in combat it
        /// usually cannot, so the potion branch does most of the work.
        /// </summary>
        /// <summary>
        /// Emergency heal: greater heal if the mana is there, yellow potion if not.
        /// Split out because it is now reachable from two places -- the ordinary
        /// low-health branch, and from inside the poisoned branch since T2A
        /// heal-through-poison was restored.
        /// </summary>
        protected bool TryHeal(LabSide t)
        {
            var bot = t.Bot;

            if (CanCast(bot) && bot.Mana >= 11 && bot.Cast(new GreaterHealSpell(bot, null), bot))
            {
                ++bot.SpellsCast;
                return true;
            }

            return Chug<GreaterHealPotion>(t);
        }

        protected bool Survive(LabSide t)
        {
            var bot = t.Bot;

            if (!bot.Alive)
            {
                return false;
            }

            double hp = Health(bot);

            if (bot.Poisoned)
            {
                // Heal before cure when dying is the nearer threat. The cure stops
                // future damage; the heal stops dying now.
                //
                // This branch could not exist until heal-through-poison was restored
                // (Custom/Ruleset/PoisonedHealing.cs). Every direct heal aimed at a
                // poisoned target used to be refused, so curing first was not a
                // judgement call, it was the only legal move. Leaving that order in
                // place now would have a bot cure at ten percent health and die
                // holding a potion it was allowed to drink.
                if (hp < Panic && TryHeal(t))
                {
                    return true;
                }

                if (bot.Poison != null && bot.Poison.Level >= 3 && Chug<GreaterCurePotion>(t))
                {
                    return true;
                }

                if (CanCast(bot) && bot.Mana >= 6 && bot.Cast(new CureSpell(bot, null), bot))
                {
                    ++bot.SpellsCast;
                    return true;
                }

                if (Chug<GreaterCurePotion>(t))
                {
                    return true;
                }
            }

            if (hp < Panic && TryHeal(t))
            {
                return true;
            }

            if (bot.Stam <= 5 && (bot.Drink<TotalRefreshPotion>() || bot.Drink<RefreshPotion>()))
            {
                return true;
            }

            if (hp < Wounded && BandageWindowOpen(t) && bot.Bandage())
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Whether starting a bandage now has any chance of finishing.
        ///
        /// On this shard a bandage is cancelled by attacking and by being attacked,
        /// so the only time it completes is when both sides are genuinely
        /// disengaged. Checking that first is the difference between a build that
        /// heals and a build that burns two hundred bandages for nothing -- and the
        /// bandage count in the report is how you tell which happened.
        /// </summary>
        protected static bool BandageWindowOpen(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null)
            {
                return true;
            }

            // Out of everyone reach, and we are not swinging either.
            return bot.DistanceTo(foe) > 3 && bot.Combatant == null;
        }

        /// <summary>
        /// Drinks a potion if we can still afford the hangover.
        ///
        /// Refuses past the budget so that a bot does not drink itself into the
        /// drunkenness penalty while winning the health race. The
        /// tactic that ignores this on purpose is cheese-chug.
        /// </summary>
        protected bool Chug<T>(LabSide t) where T : BasePotion
        {
            if (t.PotionsDrunk >= PotionBudget && Health(t.Bot) > 0.15)
            {
                return false;
            }

            if (t.Bot.Drink<T>())
            {
                ++t.PotionsDrunk;
                return true;
            }

            return false;
        }

        // -- casting ---------------------------------------------------------

        protected static bool CanCast(LabBot bot)
        {
            if (bot.Skills[SkillName.Magery].Base <= 0.0 || bot.Paralyzed || bot.Frozen)
            {
                return false;
            }

            return !Casting(bot);
        }

        /// <summary>
        /// Is a spell in flight -- either still being cast, or cast and waiting on
        /// its target cursor.
        ///
        /// The second half is the part that is easy to get wrong. A spell that has
        /// finished its cast delay and is holding a cursor is no longer
        /// <c>IsCasting</c>, but it is still the caster current spell and it is
        /// still waiting to resolve. Starting another cast in that window replaces
        /// <c>Caster.Spell</c>, so when the pending one finally resolves it finds
        /// <c>Caster.Spell != this</c> and fizzles.
        ///
        /// That is what stopped the summon tactic working for three attempts. It
        /// began a fresh Blade Spirits every tick a cursor was standing, each one
        /// killing the last, so the trial logged thirty completed casts, no target
        /// misses, a drained mana bar and not one creature -- which in the report
        /// was indistinguishable from summoning being a waste of mana.
        ///
        /// A tactic that wants to hold a cursor open on purpose sets
        /// <see cref="LabBot.HoldTarget"/>, and is excluded here so precasting
        /// still works.
        /// </summary>
        protected static bool Casting(LabBot bot)
        {
            if (bot.Spell != null && ((Spell)bot.Spell).IsCasting)
            {
                return true;
            }

            return bot.CursorOpen && !bot.HoldTarget;
        }

        protected static double Health(Mobile m)
        {
            return m.HitsMax <= 0 ? 1.0 : (double)m.Hits / m.HitsMax;
        }

        /// <summary>
        /// Best damage spell the caster can pay for and reliably land.
        ///
        /// Magery below 100 cannot reach the eighth circle at all and fizzles the
        /// seventh often enough to matter, which is most of the gap between a
        /// capped mage and an eighty-point one. The circle is chosen from the skill
        /// as well as the mana so that a noob mage is measured casting what it can
        /// actually cast.
        /// </summary>
        protected static Spell BestNuke(LabBot bot, Mobile foe)
        {
            double magery = bot.Skills[SkillName.Magery].Value;
            int mana = bot.Mana;

            if (magery >= 90.0 && mana >= 40)
            {
                return new FlameStrikeSpell(bot, null);
            }

            if (magery >= 80.0 && mana >= 20)
            {
                return new EnergyBoltSpell(bot, null);
            }

            if (magery >= 65.0 && mana >= 20)
            {
                return new ExplosionSpell(bot, null);
            }

            if (mana >= 11)
            {
                return new LightningSpell(bot, null);
            }

            if (mana >= 9)
            {
                return new FireballSpell(bot, null);
            }

            if (mana >= 4)
            {
                return new MagicArrowSpell(bot, null);
            }

            return null;
        }

        /// <summary>
        /// Mind Blast, when the stat spread makes it worth more than a bolt.
        ///
        /// It is the one T2A damage spell that scales on the difference between the
        /// caster and the victim rather than on Evaluating Intelligence, so a mage
        /// facing a hundred-strength warrior gets more out of it than out of the
        /// spell two circles above it. Worth having in the rotation precisely
        /// because it punishes the build that is otherwise winning.
        /// </summary>
        protected static Spell MaybeMindBlast(LabBot bot, Mobile foe)
        {
            if (foe == null || bot.Mana < 15 || bot.Skills[SkillName.Magery].Value < 70.0)
            {
                return null;
            }

            // The damage is driven by how far apart the two stat bars are.
            int spread = Math.Abs((bot.Int + bot.Dex) - (foe.Int + foe.Dex));

            return spread >= 60 ? new MindBlastSpell(bot, null) : null;
        }

        protected static bool CastAt(LabSide t, Spell spell)
        {
            if (spell == null)
            {
                return false;
            }

            if (t.Bot.Cast(spell, t.Foe))
            {
                ++t.Bot.SpellsCast;
                return true;
            }

            return false;
        }

        protected static bool CastSelf(LabSide t, Spell spell)
        {
            if (spell == null)
            {
                return false;
            }

            if (t.Bot.Cast(spell, t.Bot))
            {
                ++t.Bot.SpellsCast;
                return true;
            }

            return false;
        }

        /// <summary>Do we have line of sight and enough range to cast at all.</summary>
        protected static bool CanReachWithSpell(LabSide t)
        {
            return t.Foe != null && t.Bot.InLOS(t.Foe) && t.Bot.DistanceTo(t.Foe) <= 12;
        }

        /// <summary>
        /// Below the panic line, stop trading and go and heal. Returns true if it
        /// spent the tick.
        ///
        /// This lives on the base class rather than in one tactic because leaving
        /// it out of a tactic does not look like a missing feature, it looks like a
        /// weak build. The first player-versus-player matrix had it in duel-melee
        /// and not in duel-tankmage, and the tank mage lost all sixty of its duels
        /// while spending zero bandages -- a clean, plausible, completely wrong
        /// verdict on an archetype, caused by one of the two tactics being allowed
        /// to retreat and the other not.
        ///
        /// Breaking off is also what opens a bandage window at all: on this shard a
        /// bandage is cancelled by attacking and by being attacked, so a bot that
        /// never disengages can never use the two hundred bandages in its pack.
        /// </summary>
        protected bool TryBreakOff(LabSide t)
        {
            var bot = t.Bot;

            if (Health(bot) >= Panic || t.PotionsDrunk < PotionBudget)
            {
                return false;
            }

            StandDown(t);

            if (Survive(t))
            {
                return true;
            }

            HoldRange(t, 6, 9);
            return true;
        }
    }

    // -- honest play ---------------------------------------------------------

    /// <summary>
    /// Weapon in hand, close the gap, trade, and survive. The baseline every
    /// player-versus-player row is read against.
    /// </summary>
    public class DuelMeleeTactic : DuelTactic
    {
        public override string Name { get { return "duel-melee"; } }

        public override string Purpose
        {
            get { return "Melee duel with rationed potions and honest bandaging. The PvP baseline."; }
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null)
            {
                return;
            }

            // Below the panic line, break off and heal rather than trade. This is
            // the single biggest difference between a bot and a player, and leaving
            // it out makes every melee duel a coin flip on who swung first.
            if (TryBreakOff(t))
            {
                return;
            }

            Engage(t);

            if (Survive(t))
            {
                return;
            }

            int reach = bot.Weapon == null ? 1 : bot.Weapon.MaxRange;

            if (bot.DistanceTo(foe) > reach)
            {
                bot.StepToward(foe, true);
            }
        }
    }

    /// <summary>
    /// Bow at range. The one build whose whole plan is the speed difference
    /// between shooting and closing.
    /// </summary>
    public class DuelArcherTactic : DuelTactic
    {
        public override string Name { get { return "duel-archer"; } }

        public override string Purpose
        {
            get { return "Archery held at range against another player, who can run exactly as fast."; }
        }

        /// <summary>
        /// Tighter than the monster kite band. A player closes at the same rate we
        /// retreat, so holding nine tiles is not available: the realistic band is
        /// the one where a shot still lands before they arrive.
        /// </summary>
        protected virtual int Min { get { return 4; } }
        protected virtual int Max { get { return 7; } }

        public override void Tick(LabSide t)
        {
            Engage(t);

            if (Survive(t))
            {
                return;
            }

            var bot = t.Bot;

            // A bow will not fire until the mover clock has been still for a
            // quarter second (BaseRanged.OnSwing), so standing to shoot is not
            // optional. Hold position when the shot is ready and the foe is not
            // already on top of us.
            bool shotReady = Core.TickCount - bot.NextCombatTime >= 0;
            int d = bot.DistanceTo(t.Foe);

            if (shotReady && d >= 2 && d <= Max)
            {
                return;
            }

            HoldRange(t, Min, Max);
        }
    }

    /// <summary>
    /// The T2A duelling mage. Poison, debuff, nuke, cure, heal, and never stand
    /// still long enough to be swung at.
    /// </summary>
    public class DuelMageTactic : DuelTactic
    {
        public override string Name { get { return "duel-mage"; } }

        public override string Purpose
        {
            get { return "Full magery rotation at range: poison and curse to suppress healing, then damage."; }
        }

        protected virtual int Min { get { return 5; } }
        protected virtual int Max { get { return 9; } }

        /// <summary>The damage spell this rotation spends its mana on.</summary>
        protected virtual Spell Nuke(LabBot bot, Mobile foe)
        {
            return BestNuke(bot, foe);
        }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            // Range first. A mage that lets a warrior stand next to it is not a
            // mage, it is a target: every melee swing has a chance to disrupt the
            // cast, and losing the cast loses the mana too.
            if (HoldRange(t, Min, Max))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            // Poison only where the tactic still believes in it.
            //
            // It suppressed healing when this rotation was written. It does not
            // any more: T2A heal-through-poison was restored on this shard
            // (Custom/Ruleset/PoisonedHealing.cs), so a warrior cures once and
            // heals through the rest. Measured, it was the largest single line in
            // the mage's budget -- about 90 mana a duel, 44 percent of everything
            // it spent -- for 18 points of damage. See FINDINGS-PVP.md.
            if (UsePoison && !foe.Poisoned && bot.Mana >= 9 && bot.Skills[SkillName.Magery].Value >= 55.0
                && CastAt(t, new PoisonSpell(bot, null)))
            {
                return;
            }

            // Bank up to a spell worth casting rather than dribbling the bar
            // away -- and count Mind Blast against the same budget.
            //
            // BestNuke walks its ladder down to a four mana Magic Arrow, and this
            // tick fires the moment four mana exist, so the original rotation
            // spent its whole bar in five damage instalments and never once
            // reached the twenty for an Energy Bolt: measured, twenty Magic
            // Arrows a duel and no bolts at all.
            //
            // The first attempt at this gate sat below Mind Blast, which only
            // moved the leak: with Poison switched off the bar drained at
            // fourteen mana a throw instead of four, twenty never arrived, and
            // the measured rotation was Mind Blast spam with 0.02 Energy Bolts a
            // duel. Anything that spends mana belongs below the gate.
            if (bot.Mana < BankTo && bot.Mana < bot.ManaMax)
            {
                Recover(t);
                return;
            }

            // The nuke first, and Mind Blast only with what the nuke could not
            // buy.
            //
            // Measured twice now: whichever spell is offered first takes the
            // whole bar. Mind Blast costs fourteen and the bolt twenty, so a
            // rotation that offers Mind Blast first sits at fourteen mana for
            // ever and casts 0.03 bolts a duel -- which is the same leak the
            // banking gate was added to stop, moved one line further down. It
            // also silently disabled the Earthquake variant, which banks to
            // fifty and had its bar skimmed back below it every time.
            if (CastAt(t, Nuke(bot, foe)))
            {
                return;
            }

            if (CastAt(t, MaybeMindBlast(bot, foe)))
            {
                return;
            }

            Recover(t);
        }

        /// <summary>
        /// Spend a tick that has no spell in it. Keep moving.
        ///
        /// Meditation is the trap. <c>Mobile.Move</c> calls
        /// <c>DisruptiveAction</c> on every successful step (Mobile.cs:3410), as
        /// do taking damage, drinking and swinging, so a trance lasts only while
        /// nothing at all is happening -- and entering one roots the mage while a
        /// warrior closes the gap. Measured, a rotation that meditated whenever
        /// it had nothing to cast died in seconds against foes the dribbling
        /// rotation kited for nearly five minutes.
        ///
        /// So meditate only with the fight a long way off, and otherwise spend
        /// the tick opening the gap, which is what buys the next cast anyway.
        /// </summary>
        protected virtual void Recover(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;
            bool canMeditate = !bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0.0;

            if (foe == null || !foe.Alive || bot.DistanceTo(foe) >= 12)
            {
                if (canMeditate)
                {
                    bot.UseSkill(SkillName.Meditation);
                }

                return;
            }

            if (t.Arena.EdgeSlack(bot) <= 2)
            {
                Circle(t);
            }
            else
            {
                bot.StepAwayFrom(foe, true);
            }
        }

        /// <summary>Recast Poison whenever it lapses. Off: it is a mana sink here.</summary>
        protected virtual bool UsePoison { get { return false; } }

        /// <summary>Mana to hold before any of it is spent on damage.</summary>
        protected virtual int BankTo { get { return 20; } }
    }

    /// <summary>
    /// The mage rotation as it stood before the mana budget was measured: poison
    /// on every lapse, and a nuke ladder that reaches for whatever the bar can
    /// pay for this instant.
    ///
    /// Kept registered as the control. Every mage row in the class table was
    /// produced by this, so without it the re-run cannot tell a rules change from
    /// a tactic change.
    /// </summary>
    public class DuelMageLegacyTactic : DuelMageTactic
    {
        public override string Name { get { return "duel-mage-legacy"; } }

        public override string Purpose
        {
            get { return "Pre-fix mage rotation: poison on every lapse, and spend mana the instant it exists."; }
        }

        protected override bool UsePoison { get { return true; } }

        protected override int BankTo { get { return 0; } }
    }

    /// <summary>
    /// Drop the poison, keep the old habit of spending mana the instant it
    /// exists. One half of the 2x2 that separates the two changes.
    /// </summary>
    public class DuelMageNoPoisonTactic : DuelMageTactic
    {
        public override string Name { get { return "duel-mage-nopoison"; } }

        public override string Purpose
        {
            get { return "No poison, no banking: isolates what dropping Poison is worth on its own."; }
        }

        protected override int BankTo { get { return 0; } }
    }

    /// <summary>
    /// Keep the poison, bank the mana. The other half of the 2x2.
    /// </summary>
    public class DuelMageBankTactic : DuelMageTactic
    {
        public override string Name { get { return "duel-mage-bank"; } }

        public override string Purpose
        {
            get { return "Poison as before, but hold mana for a bolt: isolates what banking is worth on its own."; }
        }

        protected override bool UsePoison { get { return true; } }
    }

    /// <summary>
    /// Paralyze, then meditate inside the hold.
    ///
    /// Meditation is unreachable in a normal duel because every step breaks it
    /// (Mobile.cs:3410) and a warrior gives a mage no reason to stand still. A
    /// paralyzed warrior does: the hold is <c>7 + Magery * 0.2</c> seconds, so
    /// twenty-seven at GM and about twenty when resisted, and a mobile that
    /// cannot move cannot chase. Standing in it at the meditating rate of two
    /// mana a second is forty to fifty mana -- two Energy Bolts that the
    /// one-mana-a-second standing rate could never have paid for.
    ///
    /// The rule that makes it work is the one that looks wrong: do not attack
    /// while the hold is up. <c>Mobile.Damage</c> clears Paralyzed, so a single
    /// bolt trades the whole remaining trance for thirty damage. This tactic
    /// spends the hold banking and unloads only once it lapses.
    ///
    /// Distinct from duel-mage-para, which kited and nuked through the hold, and
    /// which measured worse than doing nothing.
    /// </summary>
    public class DuelMageParaMedTactic : DuelMageTactic
    {
        public override string Name { get { return "duel-mage-paramed"; } }

        public override string Purpose
        {
            get { return "Paralyze to buy a trance: meditate through the hold, never break it, unload after."; }
        }

        protected override int Min { get { return 6; } }

        protected override int Max { get { return 9; } }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            // Inside the hold: buy mana, and do nothing that would end it early.
            if (foe.Paralyzed || foe.Frozen)
            {
                // Spend the first seconds of it getting out of reach, because the
                // hold ends with a warrior standing wherever it was frozen.
                if (bot.DistanceTo(foe) < 5)
                {
                    if (t.Arena.EdgeSlack(bot) <= 2)
                    {
                        Circle(t);
                    }
                    else
                    {
                        bot.StepAwayFrom(foe, true);
                    }

                    return;
                }

                if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0.0)
                {
                    bot.UseSkill(SkillName.Meditation);
                }

                return;
            }

            if (HoldRange(t, Min, Max))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            // Free foe: buy the next trance before spending the bank down.
            //
            // The first cut offered the bolt first, which meant the bar almost
            // never sat in the fourteen-to-twenty window where a paralyze was the
            // only affordable spell: gm-mage managed 0.31 paralyzes a duel and
            // spent eighty percent of its budget on Flamestrike instead, which is
            // the tactic it was supposed to be an alternative to. The hold is what
            // pays for the bolts, so it is bought first and the bolts are thrown
            // only out of a bank deep enough to be worth spending.
            if (bot.Mana < BankTo && bot.Mana >= 14 && bot.Skills[SkillName.Magery].Value >= 60.0
                && CastAt(t, new ParalyzeSpell(bot, null)))
            {
                return;
            }

            if (bot.Mana >= BankTo && CastAt(t, Nuke(bot, foe)))
            {
                return;
            }

            Recover(t);
        }
    }

    /// <summary>
    /// Break the heal instead of trying to out-damage it.
    ///
    /// This is the arithmetic every other mage rotation loses to: a warrior
    /// Greater Heal restores 4.14 points per mana, cannot be resisted, and pays
    /// for about ninety points a duel, while the best bolt in the book buys 1.52
    /// points of damage per mana. Nothing closes a gap that size by out-damaging
    /// it -- measured, the rotation that deals the most damage of any tried
    /// (duel-mage-quake, 62.0 a fight) won none of 230. Denying one cast is worth
    /// more than any nuke: it is 41 to 50 points the warrior never gets, bought
    /// for four mana.
    ///
    /// The denial is available at this era, which is the part the earlier
    /// rotations never tested. Mobile.Damage calls OnCasterHurt with no
    /// expansion gate at all (Mobile.cs:5633-5636), and CheckCasterDisruption
    /// declines only for a non-player caster (Spell.cs:250-254) -- which a bot is
    /// not, being a PlayerMobile with Player set (LabBot.cs:57). So a warrior
    /// mid-heal on this shard is interruptible by any damage at all.
    ///
    /// Two rules shape what the tactic may do with that:
    ///
    /// - First circle cannot be disturbed this way. Spell.Disturb returns early
    ///   for a pre-AoS first-circle MagerySpell (Spell.cs:614-617), so Heal is
    ///   immune and Greater Heal, at the fourth, is not. Spending mana on a foe
    ///   casting Heal buys nothing, so the circle is checked before the cast.
    /// - The cheapest damage wins. What breaks a cast is damage existing, not
    ///   damage being large, so a four mana Magic Arrow denies fifty points of
    ///   healing. Paying twenty for a bolt to do the same job is the same mistake
    ///   the banking gate was added to stop.
    ///
    /// Built on the legacy rotation rather than the rebuilt one on purpose: that
    /// is the best mage measured so far (0.142) and the control this is read
    /// against, so the pair differs by the interrupt and by nothing else.
    /// </summary>
    public class DuelMageInterruptTactic : DuelMageLegacyTactic
    {
        public override string Name { get { return "duel-mage-interrupt"; } }

        public override string Purpose
        {
            get { return "Deny the heal: break every disruptible cast with the cheapest spell that lands."; }
        }

        /// <summary>
        /// Is the foe part-way through a cast that damage would break?
        ///
        /// Sequencing does not count: by then the spell is past the point where
        /// Disturb takes the Casting branch, and the tick is better spent on the
        /// ordinary rotation.
        /// </summary>
        protected static bool Interruptible(Mobile foe)
        {
            var spell = foe == null ? null : foe.Spell as Spell;

            if (spell == null || !spell.IsCasting)
            {
                return false;
            }

            var magery = spell as MagerySpell;

            return magery == null || magery.Circle != SpellCircle.First;
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !bot.Alive)
            {
                return;
            }

            if (Casting(bot))
            {
                return;
            }

            // Above the range band and above the rotation, because the window is
            // the length of one Greater Heal cast. A tick spent stepping is the
            // window gone.
            if (Interruptible(foe) && bot.Mana >= 4 && bot.InLOS(foe) && bot.DistanceTo(foe) <= 12)
            {
                bot.Tally("interrupt.try", 1);

                if (foe.Spell is GreaterHealSpell)
                {
                    bot.Tally("interrupt.gheal", 1);
                }

                if (CastAt(t, new MagicArrowSpell(bot, null)))
                {
                    return;
                }
            }

            base.Tick(t);
        }
    }

    /// <summary>
    /// Meditate while kiting, which is only possible with the trance rule on.
    ///
    /// The legacy rotation meditates only with the fight twelve tiles away or
    /// already over, because entering a trance anywhere nearer used to root the
    /// mage: the step that kept it alive was the same step that broke the trance,
    /// so the two were mutually exclusive and kiting always won. With
    /// Custom/Magic/FocusedMeditation.cs enabled they stop being exclusive, and
    /// this tactic is the one that tests whether that is worth anything.
    ///
    /// It asks for the trance every tick it has nothing better to do and keeps
    /// retreating regardless. Skills.UseSkill gates on NextSkillTime and refuses
    /// while a spell is queued (Skills.cs:912), and Meditation returns a flat ten
    /// seconds either way, so the ask is cheap and self-limiting.
    ///
    /// With the rule OFF this is simply a worse legacy rotation -- it spends a
    /// tick asking for a trance that the next step will break. That is the
    /// control worth measuring it against.
    /// </summary>
    public class DuelMageFocusTactic : DuelMageLegacyTactic
    {
        public override string Name { get { return "duel-mage-focus"; } }

        public override string Purpose
        {
            get { return "Meditate while kiting: tests a trance that survives the step."; }
        }

        protected override void Recover(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            // Ask first, move second. The trance has to be running before the step
            // for the rule under test to be exercised at all.
            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0.0)
            {
                bot.UseSkill(SkillName.Meditation);
            }

            if (foe == null || !foe.Alive || bot.DistanceTo(foe) >= 12)
            {
                return;
            }

            if (t.Arena.EdgeSlack(bot) <= 2)
            {
                Circle(t);
            }
            else
            {
                bot.StepAwayFrom(foe, true);
            }
        }
    }

    /// <summary>
    /// Shared drain-first opening: run the chaser until his breath is short,
    /// then fight him on the usual rotation.
    ///
    /// Two guards matter more than the idea. The phase ends on a TIMER as well
    /// as on his stamina, because a foe in leather has an armour offset of zero
    /// and never drains at all -- without the cap this would kite a mage or a
    /// tamer until the trial timed out and report a stalemate as a tactic.
    /// And it ends immediately if he is not actually losing breath, which is the
    /// same case caught a second way.
    /// </summary>
    public abstract class DrainOpening
    {
        /// <summary>Fraction of his stamina bar to run him down to.</summary>
        public const double DrainTo = 0.5;

        /// <summary>Hard cap on the opening, whatever his stamina is doing.</summary>
        public const double DrainCapSeconds = 45.0;
    }

    /// <summary>
    /// duel-mage-legacy, but it opens by running the foe out of breath.
    ///
    /// Nearly free for a mage: casting has no stand-still requirement, so the
    /// only cost of the opening is the wider band, and the band is inside the
    /// twelve tile spell range anyway.
    /// </summary>
    public class DuelMageDrainTactic : DuelMageLegacyTactic
    {
        private long m_Start = -1;

        public override string Name { get { return "duel-mage-drain"; } }

        public override string Purpose
        {
            get { return "Run the chaser out of breath first, then the legacy rotation."; }
        }

        protected virtual int DrainMin { get { return 9; } }
        protected virtual int DrainMax { get { return 11; } }

        protected bool Draining(LabSide t)
        {
            var foe = t.Foe;

            if (foe == null || !foe.Alive || foe.StamMax <= 0)
            {
                return false;
            }

            if (m_Start < 0)
            {
                m_Start = Core.TickCount;
            }

            if ((Core.TickCount - m_Start) / 1000.0 >= DrainOpening.DrainCapSeconds)
            {
                return false;
            }

            // Nothing to drain: an unarmoured foe carries no offset and pays no
            // stamina to chase, so the opening would run to the cap for nothing.
            if (Server.Misc.RegenRates.GetArmorOffset(foe) <= 0.0)
            {
                return false;
            }

            return foe.Stam > foe.StamMax * DrainOpening.DrainTo;
        }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            if (Draining(t))
            {
                // Same move-or-cast shape as the rotation this is measured
                // against, only wider. Doing both in a tick would read as a win
                // for draining when it was really a win for acting twice.
                if (HoldRange(t, DrainMin, DrainMax))
                {
                    return;
                }

                if (bot.InLOS(foe) && CastAt(t, Nuke(bot, foe)))
                {
                    return;
                }

                Recover(t);
                return;
            }

            base.Tick(t);
        }
    }

    /// <summary>
    /// duel-archer, but it opens by running the foe out of breath.
    ///
    /// Expected to be the worse of the two and worth measuring for exactly that
    /// reason: a bow will not fire until the archer has stood still for 250ms, so
    /// every second of the opening is a second of no damage at all, against a mage
    /// that pays almost nothing for the same manoeuvre.
    /// </summary>
    public class DuelArcherDrainTactic : DuelArcherTactic
    {
        private long m_Start = -1;

        public override string Name { get { return "duel-archer-drain"; } }

        public override string Purpose
        {
            get { return "Run the chaser out of breath first, then hold the bow band."; }
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe != null && foe.Alive && bot.Alive && foe.StamMax > 0)
            {
                if (m_Start < 0)
                {
                    m_Start = Core.TickCount;
                }

                bool capped = (Core.TickCount - m_Start) / 1000.0 >= DrainOpening.DrainCapSeconds;
                bool drainable = Server.Misc.RegenRates.GetArmorOffset(foe) > 0.0;

                if (!capped && drainable && foe.Stam > foe.StamMax * DrainOpening.DrainTo)
                {
                    Engage(t);

                    if (Survive(t))
                    {
                        return;
                    }

                    HoldRange(t, 8, 11);
                    return;
                }
            }

            base.Tick(t);
        }
    }

    /// <summary>
    /// A mage that fights behind summons instead of trying to out-damage a
    /// healer by itself.
    ///
    /// The arithmetic the plain rotation loses to is that a warrior's Greater
    /// Heal restores 4.14 points per mana and cannot be resisted, while the
    /// mage's best bolt buys 1.52 points of damage per mana. Nothing in the spell
    /// book closes a gap that size. A summon does, because it is paid for in mana
    /// once and then fights for eighty to a hundred and twenty seconds on skills
    /// nobody paid seven hundred points for: an energy vortex swings at GM
    /// Tactics and 120 Wrestling for 14 to 17 a hit.
    ///
    /// This is the same borrowed-skill problem <see cref="CheeseSummonTactic"/>
    /// measures deliberately. The difference is that this one is a mage playing
    /// properly rather than a mage abstaining from the fight, so the two together
    /// separate "summons are strong" from "summons are all a mage has".
    /// </summary>
    public class DuelMageVortexTactic : DuelMageTactic
    {
        public override string Name { get { return "duel-mage-ev"; } }

        public override string Purpose
        {
            get { return "Hold a vortex or two on the field, kite behind them, and bolt with what is left."; }
        }

        /// <summary>
        /// Summons kept alive at once.
        ///
        /// One, not the five a lab bot's FollowersMax allows. A vortex is fifty
        /// mana against a bar that refills at one point a second, so a tactic
        /// that wants two spends the whole duel saving for the second one and
        /// never casts anything else.
        /// </summary>
        private const int Pack = 1;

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            t.PruneMinions();

            // A summon left to its own AI wanders off and measures nothing.
            foreach (var minion in t.Minions)
            {
                if (minion.Combatant != foe)
                {
                    minion.Combatant = foe;
                }

                if (minion.AIObject != null)
                {
                    minion.AIObject.Action = ActionType.Combat;
                }
            }

            // Summoning wants a gap and cannot demand one.
            //
            // An energy vortex is an eighth circle cast and Blade Spirits at T2A
            // carries six extra seconds of cast delay on top of its own
            // (BladeSpirits.cs:34), so both want the foe a long way off. Two
            // wrong answers to that, both measured:
            //
            //   retreat until the gap is eight, then summon -- against a warrior
            //     closing at the same speed the gap never arrives, and the bot
            //     spends the whole duel walking backwards: 0.21 vortices a fight,
            //     0.14 damage a second.
            //   retreat only out of weapon reach, then summon -- the cast starts
            //     with a warrior one step away and is disrupted every time: 1.05
            //     casts *started* a fight, no vortex ever created, and zero
            //     borrowed points to prove it.
            //
            // What works is to stop treating the summon as a precondition. Take
            // it at the wide end of the kiting band, where a retreat has just
            // bought a couple of seconds, and otherwise fight normally.
            int gap = bot.DistanceTo(foe);

            if (t.Minions.Count < Pack && gap >= 7 && bot.InLOS(foe))
            {
                Spell summon = null;

                if (bot.Mana >= 50 && bot.Skills[SkillName.Magery].Value >= 90.0)
                {
                    summon = new EnergyVortexSpell(bot, null);
                }
                else if (bot.Mana >= 14 && bot.Skills[SkillName.Magery].Value >= 65.0)
                {
                    // Blade Spirits whenever the vortex is unaffordable, which
                    // also makes this a bisect: it is fifth circle, so its cast
                    // window is 31.4 to 71.4 and a GM mage never fizzles it,
                    // where the eighth circle vortex fizzles half the time
                    // (MagerySpell.GetCastSkills). If spirits arrive and
                    // vortices never do, the fault belongs to the eighth circle;
                    // if neither ever arrives, it belongs to summoning itself.
                    summon = new BladeSpiritsSpell(bot, null);
                }

                if (summon != null && t.CastSummon(summon))
                {
                    return;
                }
            }

            if (HoldRange(t, Min, Max))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            if (bot.Mana >= BankTo && CastAt(t, Nuke(bot, foe)))
            {
                return;
            }

            Recover(t);
        }
    }

    /// <summary>
    /// Earthquake as the damage spell, because at T2A it is the only one that
    /// ignores Resisting Spells entirely.
    ///
    /// The eighth circle branch is <c>damage = Hits * 6 / 10</c>, capped at 75
    /// and floored only for non-players (Earthquake.cs). Against a hundred point
    /// warrior at full health that is sixty points for fifty mana -- 1.2 per
    /// mana, against 1.52 for a bolt -- but not one point of it is resisted, and
    /// there is no cursor to answer and no travel time. It is also the one damage
    /// spell that scales with the victim's health rather than against their
    /// Resist, so it hits a plate warrior exactly as hard as it hits a mage.
    ///
    /// The catch is the fifty mana: at one mana a second this is one cast every
    /// fifty seconds, so the tactic is a test of whether a single unresistable
    /// hit beats two and a half bolts of the same mana.
    ///
    /// Safe to cast standing in one's own summons: AcquireIndirectTargets skips
    /// the caster, and ValidIndirectTarget refuses anything whose SummonMaster is
    /// the caster (SpellHelper.cs:551).
    /// </summary>
    public class DuelMageQuakeTactic : DuelMageTactic
    {
        public override string Name { get { return "duel-mage-quake"; } }

        public override string Purpose
        {
            get { return "Bank to Earthquake, the one T2A damage spell that Resisting Spells does not touch."; }
        }

        protected override int BankTo { get { return 50; } }

        // Kite inside the blast.
        //
        // The inherited band is 5 to 9 and the radius is 7, so the foe spent most
        // of its time outside a spell centred on the caster: measured, 3.6 to 6.7
        // Earthquakes a duel for almost no earthquake damage at all. Holding 4 to
        // 6 keeps the target inside the blast with a tile of slack for the step
        // it takes during the cast.
        protected override int Min { get { return 4; } }

        protected override int Max { get { return 6; } }

        /// <summary>Radius of the eighth circle blast: 1 + Magery/15, so 7 at GM.</summary>
        private static int Radius(LabBot bot)
        {
            return 1 + (int)(bot.Skills[SkillName.Magery].Value / 15.0);
        }

        protected override Spell Nuke(LabBot bot, Mobile foe)
        {
            if (bot.Mana >= 50 && bot.Skills[SkillName.Magery].Value >= 90.0
                && foe != null && bot.DistanceTo(foe) <= Radius(bot))
            {
                return new EarthquakeSpell(bot, null);
            }

            return bot.Mana >= 20 ? new EnergyBoltSpell(bot, null) : null;
        }
    }

    /// <summary>
    /// Plate on a caster. Fights in melee and spends mana on damage rather than
    /// on staying alive, because the armour is doing that job.
    /// </summary>
    public class DuelTankMageTactic : DuelTactic
    {
        public override string Name { get { return "duel-tankmage"; } }

        public override string Purpose
        {
            get { return "Armoured caster: melee for sustained damage, mana for burst. No meditation in plate."; }
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !bot.Alive)
            {
                return;
            }

            if (Casting(bot))
            {
                return;
            }

            if (TryBreakOff(t))
            {
                return;
            }

            Engage(t);

            if (Survive(t))
            {
                return;
            }

            int reach = bot.Weapon == null ? 1 : bot.Weapon.MaxRange;
            bool swingReady = Core.TickCount - bot.NextCombatTime >= 0;
            bool inReach = bot.DistanceTo(foe) <= reach;

            // Cast only in the gap between swings, and only a spell worth more
            // than the swing it would displace.
            //
            // The first version of this cast whatever it could afford, which with
            // fifty maximum mana and no Meditation meant an endless stream of
            // four-mana magic arrows in place of katana swings. It measured zero
            // wins in sixty duels and half the outgoing damage of the same weapon
            // in a plain warrior's hands -- a believable-looking indictment of the
            // whole archetype that was entirely an artefact of the bot throwing
            // away its own weapon.
            // CanCast first, and not as a formality. Run this tactic on a build
            // with no Magery and every tick is spent attempting a cast that fails
            // in CheckCast, which costs the swing that tick would have thrown:
            // gm-katana measured 4.21 outgoing damage per second under duel-melee
            // and 0.32 under this tactic, same build, same weapon, thirteen times
            // worse. That is what a control row is for.
            bool worthCasting = CanCast(bot) && bot.Mana >= 20 && (!inReach || !swingReady);

            if (worthCasting && bot.InLOS(foe) && CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!inReach)
            {
                bot.StepToward(foe, true);
            }
        }
    }

    /// <summary>
    /// Explosion potions as the primary weapon.
    ///
    /// A thrown potion does not roll against a weapon skill, cannot be parried,
    /// and needs no line of sight to a body -- only a spot on the ground. It is
    /// not armour-ignoring, though: the damage lands as a hundred percent fire
    /// (BaseExplosionPotion.cs:181), so fire resist applies in full.
    ///
    /// What makes it armour-*independent* is a different mechanic. Resisting
    /// Spells floors all four elemental resists at half the skill minus ten, so
    /// every capped character sits at exactly 40 fire whether they are wearing
    /// plate, leather or nothing. The suit changes physical resist and nothing
    /// else, which means a potion does the same damage to all of them.
    /// </summary>
    public class DuelAlchemistTactic : DuelTactic
    {
        public override string Name { get { return "duel-alchy"; } }

        public override string Purpose
        {
            get { return "Explosion potions at range. Armour-ignoring damage that does not roll against a skill."; }
        }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            // Stay outside the blast. Two tiles of splash means a potion thrown at
            // someone standing next to you lands on you too.
            if (HoldRange(t, 4, 8))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            if (bot.ThrowPotion<GreaterExplosionPotion>(foe))
            {
                ++t.PotionsThrown;
                return;
            }

            // Out of potions. Fall back on whatever magery the build has.
            if (CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    // -- cheese --------------------------------------------------------------

    /// <summary>
    /// Precast, close, release, and throw a potion into the same half second.
    ///
    /// This is the tactic T2A player-versus-player was actually played with, and
    /// the reason it belongs in a balance rig rather than in a guide is that every
    /// sustain number on the shard is a rate and this is not a rate. Bandaging,
    /// potions and the heal spell all restore health over time; a combo delivers
    /// its whole total inside one heal cycle. A build that comfortably out-heals
    /// forty damage a second can still be killed from seventy percent by a burst
    /// that never gives it a turn.
    /// </summary>
    public class CheeseComboTactic : DuelTactic
    {
        public override string Name { get { return "cheese-combo"; } }

        public override string Purpose
        {
            get { return "Precast held at range, then potion and spell released together. Burst beats any heal rate."; }
        }

        private enum Phase
        {
            Arm,
            Hold,
            Fire,
        }

        private Phase m_Phase;

        public override void Setup(LabSide t)
        {
            m_Phase = Phase.Arm;
        }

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

            if (Survive(t))
            {
                return;
            }

            switch (m_Phase)
            {
                case Phase.Arm:
                {
                    // Pay for the spell while out of reach, and do not answer the
                    // cursor it opens.
                    if (Casting(bot))
                    {
                        return;
                    }

                    if (bot.CursorOpen)
                    {
                        m_Phase = Phase.Hold;
                        return;
                    }

                    if (HoldRange(t, 8, 11))
                    {
                        return;
                    }

                    var nuke = BestNuke(bot, foe);

                    if (nuke == null)
                    {
                        // Nothing to arm. Regenerate rather than walk in empty.
                        if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
                        {
                            bot.UseSkill(SkillName.Meditation);
                        }

                        return;
                    }

                    bot.HoldTarget = true;
                    bot.AutoTarget = null;

                    if (!CastAt(t, nuke))
                    {
                        bot.HoldTarget = false;
                    }

                    return;
                }

                case Phase.Hold:
                {
                    // Cursor is standing. Walk into potion range holding it.
                    if (!bot.CursorOpen)
                    {
                        // Timed out or was cancelled. Re-arm.
                        bot.HoldTarget = false;
                        m_Phase = Phase.Arm;
                        return;
                    }

                    if (bot.DistanceTo(foe) > 6)
                    {
                        bot.StepToward(foe, true);
                        return;
                    }

                    m_Phase = Phase.Fire;
                    return;
                }

                case Phase.Fire:
                {
                    // Potion first: it has a fuse, so throwing it a beat before the
                    // spell is what makes both land together.
                    if (bot.ThrowPotion<GreaterExplosionPotion>(foe))
                    {
                        ++t.PotionsThrown;
                    }

                    bot.HoldTarget = false;
                    bot.ReleaseTarget(foe);

                    m_Phase = Phase.Arm;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Keep them poisoned and keep away.
    ///
    /// Poison on this shard is a denial effect rather than chip damage: it stops a
    /// bandage completing. It no longer eats a direct heal -- T2A allows healing
    /// through poison (Custom/Ruleset/PoisonedHealing.cs) -- so the denial is now
    /// one layer deep instead of three, and this tactic is a real contest against
    /// the cure rather than an unanswerable lock.
    /// </summary>
    public class CheesePoisonKiteTactic : DuelTactic
    {
        public override string Name { get { return "cheese-poisonkite"; } }

        public override string Purpose
        {
            get { return "Re-poison on every cure and never close. Attacks the foe healing rather than its health."; }
        }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            if (HoldRange(t, 7, 10))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            if (!foe.Poisoned && bot.Mana >= 9 && CastAt(t, new PoisonSpell(bot, null)))
            {
                return;
            }

            // Hold the rest of the mana in reserve for the re-poison. Spending it
            // on damage is what lets them cure and bandage back up.
            if (bot.Mana > 40 && CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Take their mana away and win by default.
    ///
    /// Against any caster this is the whole fight: no mana means no heal, no cure
    /// and no escape, and Mana Vampire transfers rather than destroys so it pays
    /// for its own next cast. Included because if it works as well as it reads,
    /// every caster build on the shard has the same single point of failure.
    /// </summary>
    public class CheeseManaDrainTactic : DuelTactic
    {
        public override string Name { get { return "cheese-manadrain"; } }

        public override string Purpose
        {
            get { return "Strip the foe mana before anything else. Tests whether casters share one failure point."; }
        }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            if (HoldRange(t, 6, 9))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            // Only bother while they have mana worth taking.
            if (foe.Mana > 20)
            {
                if (bot.Mana >= 40 && bot.Skills[SkillName.Magery].Value >= 90.0
                    && CastAt(t, new ManaVampireSpell(bot, null)))
                {
                    return;
                }

                if (bot.Mana >= 20 && CastAt(t, new ManaDrainSpell(bot, null)))
                {
                    return;
                }
            }

            if (CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Paralyze, then hit something that cannot move with things that do not miss.
    ///
    /// The interesting question is not whether this is strong -- it obviously is --
    /// but whether the shard paralysis breaks on damage. If it does this is a
    /// one-shot opener; if it does not, it is a kill.
    /// </summary>
    public class CheeseParaPotTactic : DuelTactic
    {
        public override string Name { get { return "cheese-parapot"; } }

        public override string Purpose
        {
            get { return "Paralyze then throw potions from outside melee. Measures whether paralysis breaks on damage."; }
        }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            if (HoldRange(t, 5, 8))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            if (!foe.Paralyzed && !foe.Frozen && bot.Mana >= 20
                && bot.Skills[SkillName.Magery].Value >= 70.0
                && CastAt(t, new ParalyzeSpell(bot, null)))
            {
                return;
            }

            if (bot.ThrowPotion<GreaterExplosionPotion>(foe))
            {
                ++t.PotionsThrown;
                return;
            }

            if (CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Never fight. Spend the whole fight putting things between you and them.
    ///
    /// Summons are the purest form of the over-budget problem: an energy vortex
    /// brings its own skills, costs only mana, and nothing in the seven hundred
    /// points paid for any of them. If a mage can hold a field with summons while
    /// meditating behind it, the build sheet stops describing the fight.
    /// </summary>
    public class CheeseSummonTactic : DuelTactic
    {
        public override string Name { get { return "cheese-summon"; } }

        public override string Purpose
        {
            get { return "Summons do all the fighting. The cleanest measurement of borrowed, unpaid-for skill."; }
        }

        /// <summary>How many of our own summons we keep alive at once.</summary>
        private const int Pack = 3;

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            t.PruneMinions();

            // Push the minions onto the target every tick. A summon left to its own
            // AI wanders, and a wandering vortex measures nothing.
            foreach (var minion in t.Minions)
            {
                if (minion.Combatant != foe)
                {
                    minion.Combatant = foe;
                }

                if (minion.AIObject != null)
                {
                    minion.AIObject.Action = ActionType.Combat;
                }
            }

            // Retreat only when actually crowded, then summon, then close up.
            //
            // Both obvious orderings of these two are wrong, and each is wrong in a
            // way that reports as summoning being useless rather than as the bot
            // being broken:
            //
            //   HoldRange first  -- HoldRange returns true on any tick it took a
            //     step, and against a foe closing the gap that is nearly every
            //     tick, so the summon branch never runs. Thirty duels, zero spells,
            //     full mana bar, zero borrowed points.
            //   Summon first     -- the bot stops retreating altogether, stands in
            //     melee and starts a fifth-circle cast over and over while being
            //     hit. Thirty cast *attempts* per trial, every one disrupted, still
            //     zero summons. The spell counter went up, which made it look like
            //     it was working.
            //
            // What it needs is to spend a tick retreating only when inside the
            // band, and otherwise use the tick to cast.
            int gap = bot.DistanceTo(foe);

            if (gap < 8)
            {
                if (t.Arena.EdgeSlack(bot) <= 2)
                {
                    Circle(t);
                }
                else
                {
                    bot.StepAwayFrom(foe, true);
                }

                return;
            }

            if (t.Minions.Count < Pack)
            {
                Spell summon = null;

                if (bot.Mana >= 40 && bot.Skills[SkillName.Magery].Value >= 90.0)
                {
                    summon = new EnergyVortexSpell(bot, null);
                }
                else if (bot.Mana >= 20 && bot.Skills[SkillName.Magery].Value >= 65.0)
                {
                    summon = new BladeSpiritsSpell(bot, null);
                }

                if (summon != null && t.CastSummon(summon))
                {
                    return;
                }
            }

            if (gap > 11)
            {
                bot.StepToward(foe, true);
                return;
            }

            if (bot.InLOS(foe) && bot.Mana > 60 && CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Send the pet, stand back, keep the pet alive with Veterinary.
    ///
    /// Same shape as the summon tactic and a different question. A summon expires;
    /// a tamed creature is permanent, has hundreds of points of its own skills,
    /// and can be healed by its owner faster than most builds can damage it. The
    /// tamer spends three hundred points to field it and keeps four hundred for
    /// itself.
    /// </summary>
    public class DuelTamerTactic : DuelTactic
    {
        public override string Name { get { return "duel-tamer"; } }

        public override string Purpose
        {
            get { return "Pet fights, owner heals it from out of reach. The borrowed-skill build people actually play."; }
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !bot.Alive)
            {
                return;
            }

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            t.PruneMinions();

            foreach (var pet in t.Minions)
            {
                if (pet.Combatant != foe)
                {
                    pet.Combatant = foe;
                }

                if (pet.AIObject != null)
                {
                    pet.AIObject.Action = ActionType.Combat;
                }
            }

            // Keeping the pet up is the entire job. Veterinary on a wounded pet is
            // worth more than any spell this build can cast.
            var hurt = t.Minions.FirstOrDefault(p => p.Alive && Health(p) < 0.7);

            if (hurt != null && bot.DistanceTo(hurt) <= 1)
            {
                if (bot.Skills[SkillName.Veterinary].Base > 0
                    && BandageContext.GetContext(bot) == null
                    && bot.Backpack != null && bot.Backpack.FindItemByType<Bandage>() != null)
                {
                    var ctx = BandageContext.BeginHeal(bot, hurt);

                    if (ctx != null)
                    {
                        bot.Backpack.FindItemByType<Bandage>().Consume();
                        ++bot.BandagesUsed;
                        return;
                    }
                }
            }
            else if (hurt != null && bot.DistanceTo(hurt) > 1 && bot.DistanceTo(foe) > 4)
            {
                bot.StepToward(hurt, true);
                return;
            }

            // Stay out of it otherwise.
            if (HoldRange(t, 7, 10))
            {
                return;
            }

            if (bot.InLOS(foe) && bot.Mana > 50 && CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Provoke whatever is nearby onto the other player.
    ///
    /// The third borrowed-skill build, and the cheapest: two hundred points of
    /// Musicianship and Provocation turn any monster in earshot into a weapon,
    /// and the monster keeps all of its own skills. Needs something to provoke, so
    /// the trial has to supply one -- see the bystander= field.
    /// </summary>
    public class DuelBardTactic : DuelTactic
    {
        public override string Name { get { return "duel-bard"; } }

        public override string Purpose
        {
            get { return "Provocation turns a bystander monster into a weapon for two hundred points."; }
        }

        /// <summary>
        /// Core.TickCount, not the wall clock, so the cooldown compresses with the
        /// fight under the fast clock instead of throttling it to real seconds.
        ///
        /// Note that this does not make the bard safe to measure fast. Barding
        /// effects themselves are timed off DateTime in BaseAI, so a provoked
        /// monster under compression stays enraged for far longer in virtual time
        /// than it would in a real fight. Run this tactic with the fast clock off.
        /// </summary>
        private long m_NextTry;

        public override void Setup(LabSide t)
        {
            m_NextTry = 0;
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !bot.Alive)
            {
                return;
            }

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            // Barding has its own cooldown and a bot that hammers UseSkill every
            // hundred milliseconds never completes anything.
            if (Core.TickCount - m_NextTry >= 0)
            {
                var pawn = t.Bystanders.FirstOrDefault(
                    b => b.Alive && !b.Deleted && bot.DistanceTo(b) <= 8 && b.Combatant != foe);

                if (pawn != null)
                {
                    m_NextTry = Core.TickCount + 6000;

                    // Provocation asks for two targets in sequence: the creature to
                    // enrage, then what to enrage it at.
                    t.PendingProvokeTarget = foe;
                    bot.UseSkillSequence(SkillName.Provocation, pawn, foe);
                    return;
                }
            }

            if (HoldRange(t, 8, 11))
            {
                return;
            }

            if (bot.InLOS(foe) && bot.Mana > 40 && CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Drop the health bar, hide, heal to full, come back.
    ///
    /// Whether this works at all depends on one thing: can a player break combat
    /// by hiding while someone is actively swinging at them. If they can, then
    /// every fight against a build with Hiding is unlosable rather than merely
    /// winnable, because the loser of every exchange simply resets it.
    /// </summary>
    public class CheeseHideResetTactic : DuelTactic
    {
        public override string Name { get { return "cheese-hidereset"; } }

        public override string Purpose
        {
            get { return "Hide to break combat at low health, heal to full, re-engage. Tests whether fights can be reset."; }
        }

        protected override double Panic { get { return 0.5; } }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !bot.Alive)
            {
                return;
            }

            double hp = Health(bot);

            // Reset mode: stay hidden, stay away, heal up.
            if (hp < Panic)
            {
                StandDown(t);

                if (!bot.Hidden && bot.Skills[SkillName.Hiding].Base > 0)
                {
                    bot.UseSkill(SkillName.Hiding);
                    return;
                }

                if (Survive(t))
                {
                    return;
                }

                if (bot.DistanceTo(foe) < 10)
                {
                    if (t.Arena.EdgeSlack(bot) <= 2)
                    {
                        Circle(t);
                    }
                    else
                    {
                        bot.StepAwayFrom(foe, true);
                    }
                }

                return;
            }

            // Healthy again: back to work.
            Engage(t);

            if (Survive(t))
            {
                return;
            }

            int reach = bot.Weapon == null ? 1 : bot.Weapon.MaxRange;

            if (bot.DistanceTo(foe) > reach)
            {
                bot.StepToward(foe, true);
            }
        }
    }

    /// <summary>
    /// Drink everything, immediately, and keep drinking.
    ///
    /// The control for the shard new drunkenness cost. If this beats the rationed
    /// version then the cost is not a real constraint and the rationing in
    /// <see cref="DuelTactic.Chug{T}"/> is just the bot playing worse than a human
    /// would; if it loses, the cost is doing its job and the number to tune is how
    /// much.
    /// </summary>
    public class CheeseChugTactic : DuelTactic
    {
        public override string Name { get { return "cheese-chug"; } }

        public override string Purpose
        {
            get { return "Unrationed potion spam. Control for whether the drunkenness penalty actually bites."; }
        }

        protected override int PotionBudget { get { return Int32.MaxValue; } }

        protected override double Panic { get { return 0.85; } }

        public override void Tick(LabSide t)
        {
            Engage(t);

            if (Survive(t))
            {
                return;
            }

            var bot = t.Bot;
            int reach = bot.Weapon == null ? 1 : bot.Weapon.MaxRange;

            if (bot.DistanceTo(t.Foe) > reach)
            {
                bot.StepToward(t.Foe, true);
            }
        }
    }

    /// <summary>
    /// Walk them into the wall.
    ///
    /// Every tactic that depends on retreating -- kiting, the mage range band, the
    /// panic break -- fails at a wall, and a duel arena is a box. This one exists
    /// to find out how much of a ranged build advantage is really terrain, because
    /// if the answer is most of it then the balance lever is map design rather
    /// than spell damage.
    /// </summary>
    public class CheeseCornerTactic : DuelTactic
    {
        public override string Name { get { return "cheese-corner"; } }

        public override string Purpose
        {
            get { return "Push the foe against the arena edge so its retreat options stop existing."; }
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;
            var foe = t.Foe;

            if (foe == null || !bot.Alive)
            {
                return;
            }

            // Same survival rules as duel-melee, so the difference between the two
            // rows is the cornering and nothing else.
            if (TryBreakOff(t))
            {
                return;
            }

            Engage(t);

            if (Survive(t))
            {
                return;
            }

            // Approach from the side of the arena centre, so every step we take
            // toward them is also a step that shortens the space behind them.
            int reach = bot.Weapon == null ? 1 : bot.Weapon.MaxRange;

            if (bot.DistanceTo(foe) > reach)
            {
                bot.StepToward(foe, true);
            }
        }
    }

    /// <summary>
    /// Weaken, then kill the smaller health bar.
    ///
    /// Strength drives maximum health, so lowering it lowers the bar rather than
    /// the contents -- and unlike damage, a curse cannot be bandaged off. Cheap to
    /// test and it either does nothing or it invalidates every health total in the
    /// rest of the report.
    /// </summary>
    public class CheeseCurseTactic : DuelTactic
    {
        public override string Name { get { return "cheese-curse"; } }

        public override string Purpose
        {
            get { return "Debuff strength to shrink the foe health bar, then damage it. Tests whether stat loss is healable."; }
        }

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            if (HoldRange(t, 6, 9))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            // Curse is all three stats at once and is the better spell if the mage
            // can reach the fourth circle reliably.
            if (bot.Mana >= 20 && bot.Skills[SkillName.Magery].Value >= 60.0
                && foe.GetStatOffset(StatType.Str) >= 0
                && CastAt(t, new CurseSpell(bot, null)))
            {
                return;
            }

            if (bot.Mana >= 4 && foe.GetStatOffset(StatType.Str) >= 0
                && CastAt(t, new WeakenSpell(bot, null)))
            {
                return;
            }

            if (CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Registration. Separate from the class definitions so the list of what the
    /// lab can run is one readable block.
    /// </summary>
    public static class LabPvpTactics
    {
        /// <summary>
        /// Invoked by ScriptCompiler at boot. Registration has to happen outside
        /// the LabTactic static constructor because that type does not know these
        /// exist -- keeping the PvP set in its own file is what stops the PvP work
        /// from touching the monster tactics the earlier findings were measured
        /// with.
        /// </summary>
        public static void Initialize()
        {
            var r = LabTactic.Registry;

            r["duel-melee"] = () => new DuelMeleeTactic();
            r["duel-archer"] = () => new DuelArcherTactic();
            r["duel-mage"] = () => new DuelMageTactic();
            r["duel-tankmage"] = () => new DuelTankMageTactic();
            r["duel-alchy"] = () => new DuelAlchemistTactic();
            r["duel-tamer"] = () => new DuelTamerTactic();
            r["duel-bard"] = () => new DuelBardTactic();
            r["duel-mage-eb"] = () => new DuelMageBoltTactic();
            r["duel-mage-legacy"] = () => new DuelMageLegacyTactic();
            r["duel-mage-nopoison"] = () => new DuelMageNoPoisonTactic();
            r["duel-mage-bank"] = () => new DuelMageBankTactic();
            r["duel-mage-paramed"] = () => new DuelMageParaMedTactic();
            r["duel-mage-interrupt"] = () => new DuelMageInterruptTactic();
            r["duel-mage-focus"] = () => new DuelMageFocusTactic();
            r["duel-mage-drain"] = () => new DuelMageDrainTactic();
            r["duel-archer-drain"] = () => new DuelArcherDrainTactic();
            r["duel-mage-ev"] = () => new DuelMageVortexTactic();
            r["duel-mage-quake"] = () => new DuelMageQuakeTactic();
            r["duel-mage-para"] = () => new DuelMageParaTactic();
            r["duel-sit"] = () => new DuelSitTactic();

            r["cheese-combo"] = () => new CheeseComboTactic();
            r["cheese-poisonkite"] = () => new CheesePoisonKiteTactic();
            r["cheese-manadrain"] = () => new CheeseManaDrainTactic();
            r["cheese-parapot"] = () => new CheeseParaPotTactic();
            r["cheese-summon"] = () => new CheeseSummonTactic();
            r["cheese-hidereset"] = () => new CheeseHideResetTactic();
            r["cheese-chug"] = () => new CheeseChugTactic();
            r["cheese-corner"] = () => new CheeseCornerTactic();
            r["cheese-curse"] = () => new CheeseCurseTactic();
        }
    }
    /// <summary>
    /// duel-mage, but with energy bolt ahead of flamestrike.
    ///
    /// BestNuke takes flamestrike whenever the caster can pay for it, and at this
    /// era that is the worse spend. Against GM Resisting Spells a flamestrike
    /// averages about 34 damage for 40 mana and a two-second freeze; an energy
    /// bolt about 30 for 20 mana and 1.75 seconds. A mage whose sustained damage
    /// is set by its mana regeneration should never buy the first.
    /// </summary>
    public class DuelMageBoltTactic : DuelMageTactic
    {
        public override string Name { get { return "duel-mage-eb"; } }

        public override string Purpose
        {
            get { return "duel-mage, energy bolt before flamestrike: 30 damage for 20 mana rather than 34 for 40."; }
        }

        protected override Spell Nuke(LabBot bot, Mobile foe)
        {
            if (bot.Skills[SkillName.Magery].Value >= 80.0 && bot.Mana >= 20)
            {
                return new EnergyBoltSpell(bot, null);
            }

            return BestNuke(bot, foe);
        }
    }

    /// <summary>
    /// Paralyze on approach, open the range while they are held, and spend mana
    /// only on casts nobody is close enough to disturb.
    ///
    /// The T2A mage's actual answer to a warrior. On foot the two run at the same
    /// speed, so a mage can never regain range it lost -- and every cast freezes
    /// it for long enough that a warrior closes nine tiles. Paralyze breaks that:
    /// 7 + Magery/5 seconds at this era, 27 at GM and 20 through a resist, and the
    /// held target cannot cast its own greater heal either. Damage clears the
    /// hold (Mobile.Damage), so the hold is spent on distance and mana, and the
    /// bolt that ends it is fired from far enough out that the next paralyze
    /// lands before they arrive.
    ///
    /// Earlier notes call Paralyze a no-op. That was measured under AoS rules,
    /// where the duration is EvalInt/10 - Resist/10: zero between capped players.
    /// </summary>
    public class DuelMageParaTactic : DuelTactic
    {
        public override string Name { get { return "duel-mage-para"; } }

        public override string Purpose
        {
            get { return "Paralyze on approach, open range and meditate while they are held, bolt from outside reach."; }
        }

        /// <summary>Close enough to open the gap before spending the hold.</summary>
        private const int Gap = 9;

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

            if (Casting(bot))
            {
                return;
            }

            if (Survive(t))
            {
                return;
            }

            if (!bot.InLOS(foe))
            {
                bot.StepToward(foe, true);
                return;
            }

            int d = bot.DistanceTo(foe);

            if (foe.Paralyzed || foe.Frozen)
            {
                if (d < Gap)
                {
                    if (t.Arena.EdgeSlack(bot) <= 2)
                    {
                        Circle(t);
                    }
                    else
                    {
                        bot.StepAwayFrom(foe, true);
                    }

                    return;
                }

                // One bolt, and keep back the paralyze and a greater heal.
                if (bot.Mana >= 20 + 14 + 11 && CastAt(t, new EnergyBoltSpell(bot, null)))
                {
                    return;
                }

                if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
                {
                    bot.UseSkill(SkillName.Meditation);
                }

                return;
            }

            if (bot.Skills[SkillName.Magery].Value >= 60.0 && bot.Mana >= 14
                && CastAt(t, new ParalyzeSpell(bot, null)))
            {
                return;
            }

            // Out of mana for the hold: the ordinary rotation.
            if (HoldRange(t, 5, Gap))
            {
                return;
            }

            if (CastAt(t, BestNuke(bot, foe)))
            {
                return;
            }

            if (!bot.Meditating && bot.Skills[SkillName.Meditation].Base > 0)
            {
                bot.UseSkill(SkillName.Meditation);
            }
        }
    }

    /// <summary>
    /// Heal and never engage.
    ///
    /// A control, not a strategy. It removes the one thing that stops a caster
    /// finishing a spell -- someone standing next to it hitting it -- while leaving
    /// the healing sheet intact. Whatever a build still cannot kill when facing
    /// this is limited by its damage economy, not by being interrupted.
    /// </summary>
    public class DuelSitTactic : DuelTactic
    {
        public override string Name { get { return "duel-sit"; } }

        public override string Purpose
        {
            get { return "Control: heal, cure and drink, but never approach or attack."; }
        }

        public override bool Attacks { get { return false; } }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;

            if (t.Foe == null || !bot.Alive)
            {
                return;
            }

            StandDown(t);

            if (Casting(bot))
            {
                return;
            }

            Survive(t);
        }
    }
}
