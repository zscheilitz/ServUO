using System;
using System.Collections.Generic;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Template variants that exist to answer one question each.
    ///
    /// These are derived at runtime from the templates in LabTemplate rather than
    /// declared alongside them, for two reasons. A variant is only interesting
    /// while its question is open, and a derived copy cannot drift from its
    /// parent: change the halberd build and its no-potion twin changes with it,
    /// which is the whole point of an A/B.
    /// </summary>
    public static class RlVariants
    {
        /// <summary>Invoked by ScriptCompiler at boot.</summary>
        public static void Initialize()
        {
            // ServerStarted rather than here: registration order across Initialize
            // methods is not defined, and the parent template has to exist before
            // it can be copied.
            EventSink.ServerStarted += Register;
        }

        private static void Register()
        {
            // Does drinking heal potions actually help in a melee duel?
            //
            // PPO warm-started from a clone of duel-melee beat its own teacher by
            // 271 duels to 214 per 400, and the only large behavioural difference
            // was that it stopped drinking: 0.0 potions per duel against the
            // script's 1.4 to 2.8, while absorbing the same damage. Either the
            // policy found something, or it is winning despite the omission for
            // some other reason. The same chassis with an empty potion belt,
            // running the same scripted tactic, separates those.
            Derive("gm-halberd", "gm-halberd-nopots", t =>
            {
                t.HealPotions = 0;
                t.CurePotions = 0;
                t.RefreshPotions = 0;
                t.TotalRefreshPotions = 0;
                t.ExplosionPotions = 0;
                t.Notes = "gm-halberd with an empty potion belt. A/B for whether potions help.";
            });

            // Is the policy's whole margin just declining to heal?
            //
            // Under the disarm-to-drink rule every potion costs a swing-timer
            // reset on the way down and another on the way back, and a bandage
            // is seconds of not swinging. The converged policy uses about one
            // potion and no bandages per duel against a mage where the scripted
            // tactic uses eight and eleven -- and kills in 24 seconds instead of
            // 29, dealing twice the damage per second. If the script with no
            // consumables at all closes most of that gap, the policy has not
            // learned to fight so much as learned not to stop fighting.
            Derive("gm-halberd", "gm-halberd-noheal", t =>
            {
                t.HealPotions = 0;
                t.CurePotions = 0;
                t.RefreshPotions = 0;
                t.TotalRefreshPotions = 0;
                t.ExplosionPotions = 0;
                t.Bandages = 0;
                t.Notes = "gm-halberd with no consumables at all. A/B for whether the policy's edge is just not healing.";
            });

            // -- open builds: the class is fixed, the rest is the policy's ----
            //
            // Stats, kit and the two skills that make the class are set here;
            // the other 500 points the policy spends itself, a skill at a time, in
            // the pre-fight window (RlAgent: the train_* actions, protocol 10).
            // The point is to find out what a halberd, an archer and a mage
            // would carry if nobody had decided for them -- whether Healing
            // and Anatomy earn their slots, whether a warrior wants Magery,
            // whether a mage wants Wrestling -- and to let a class that keeps
            // running away rebuild itself before its build is rewritten by
            // hand. Derived, so the kit and consumables follow the parent.
            Derive("gm-halberd", "open-halberd", t =>
            {
                Open(t, SkillName.Fencing, SkillName.Tactics);
                t.Notes = "Halberd in plate, Fencing and Tactics fixed, 500 points the policy's to spend.";
            });

            Derive("gm-archer", "open-archer", t =>
            {
                Open(t, SkillName.Archery, SkillName.Tactics);
                t.Notes = "Heavy crossbow in studded, Archery and Tactics fixed, 500 points the policy's.";
            });

            Derive("gm-mage-str", "open-mage", t =>
            {
                Open(t, SkillName.Magery, SkillName.EvalInt);
                t.Notes = "75-hp mage in leather, Magery and Eval fixed, 500 points the policy's.";
            });

            // The two melee classes the first three left out. The sword body is
            // the one with a shield, so Parry is live here where it was dead on
            // the halberd -- whether the policy keeps it is the question.
            Derive("gm-katana", "open-sword", t =>
            {
                Open(t, SkillName.Swords, SkillName.Tactics);
                t.Notes = "Longsword and shield in plate, Swords and Tactics fixed, 500 points the policy's.";
            });

            Derive("gm-macer", "open-mace", t =>
            {
                Open(t, SkillName.Macing, SkillName.Tactics);
                t.Notes = "War hammer in plate, Macing and Tactics fixed, 500 points the policy's.";
            });

            // -- the whole character: no class, no kit, and (once) no stats --
            //
            // Nothing is fixed but the consumables. The 700 points go wherever
            // the policy puts them, the four weapon skills included, and the
            // kit follows the build at the bell (RlAgent.Outfit): the weapon
            // of the highest weapon skill and the suit its class wears, or
            // leather and bare hands if no weapon skill was bought. Four of
            // them: one with the 225 stat points open too, from a 25/25/25
            // floor in steps of 25 to a hundred, and three with the stats
            // fixed at 100/100/25 with each stat in turn the dump stat --
            // what does a character build when it has no strength, no
            // dexterity, or no intelligence?
            Whole("open-all", 25, 25, 25, "Everything open: 700 skill points and 150 stat points the policy's, kit at the bell.");
            Whole("open-dump-str", 25, 100, 100, "Skills and kit open; 25 strength, 100 dexterity, 100 intelligence.");
            Whole("open-dump-dex", 100, 25, 100, "Skills and kit open; 100 strength, 25 dexterity, 100 intelligence.");
            Whole("open-dump-int", 100, 100, 25, "Skills and kit open; 100 strength, 100 dexterity, 25 intelligence.");

            // -- random player bodies (RlBuilds) -----------------------------
            //
            // The same open chassis, but the dice spend the pool: an
            // archetype, its skills, stats and kit rolled at the bell, so
            // the policy meets the distribution of bodies a player might be
            // instead of the eighteen somebody chose.
            Whole(RlBuilds.SevenGm, 25, 25, 25, "A random player build: seven skills at GM, stats and kit by archetype, rolled at the bell (RlBuilds).");
            Whole(RlBuilds.Weighted, 25, 25, 25, "A random player build: 700 points weighted over seven to nine skills, the rest as random-7gm.");
        }

        /// <summary>A template whose pool is spent at the bell: by the policy (open-*) or the dice (random-*).</summary>
        public static bool IsOpen(LabTemplate t)
        {
            return t != null && (t.Name.StartsWith("open-", StringComparison.OrdinalIgnoreCase)
                                 || t.Name.StartsWith("random-", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Kit and skills open, stats as given. Derived from the 25-strength
        /// mage because that is the body that has to fit: the warrior's belt
        /// alone is 130 stones against the 127 a 25-strength character can
        /// lift, and Apply refuses an overloaded bot. So the bag is the
        /// mage's (100 bandages, 10 heal, 8 cure, 40 of each reagent) and a
        /// body that arms itself at the bell is topped up to the warrior's
        /// belt then, as far as its strength allows (RlAgent.Outfit). The
        /// suit and weapon are left off so Apply hands out nothing but a
        /// zero jewel; Outfit dresses the bot when the window closes.
        /// </summary>
        private static void Whole(string name, int str, int dex, int intel, string notes)
        {
            Derive("gm-mage", name, t =>
            {
                Open(t);
                t.Str = str;
                t.Dex = dex;
                t.Int = intel;
                t.Suit = null;
                t.WeaponName = "none";
                // 75 at the floor is not 225; the stat budget is spent in the
                // window, and StatPool says how much of it there is.
                t.StatBudget = 0;
                t.Notes = notes;
            });
        }

        /// <summary>
        /// Stat points a template leaves for the policy: the shard's 225 less
        /// what the template declares. Zero for every body but open-all.
        /// </summary>
        public static int StatPool(LabTemplate t)
        {
            if (!IsOpen(t))
            {
                return 0;
            }

            return Math.Max(0, LabTemplate.GmStats - t.StatTotal);
        }

        /// <summary>
        /// Whether the body is dressed at the bell rather than by Apply: an
        /// open template with no suit declared.
        /// </summary>
        public static bool KitOpen(LabTemplate t)
        {
            return OpenPool(t) > 0 && t.Suit == null;
        }

        /// <summary>
        /// The kit a weapon skill implies, read off the GM template of that
        /// class so it cannot drift from what the class fights in: the
        /// halberd in plate for Fencing, longsword and shield in plate for
        /// Swords, war hammer in plate for Macing, heavy crossbow in studded
        /// for Archery. No weapon skill is a mage: leather and bare hands.
        /// </summary>
        public static void KitFor(SkillName weaponSkill, out string weapon, out string suit)
        {
            string parent = weaponSkill == SkillName.Fencing ? "gm-halberd"
                          : weaponSkill == SkillName.Swords ? "gm-katana"
                          : weaponSkill == SkillName.Macing ? "gm-macer"
                          : weaponSkill == SkillName.Archery ? "gm-archer" : null;
            var t = parent == null ? null : LabTemplate.Find(parent);

            weapon = t == null ? null : t.WeaponName;
            suit = t == null ? "leather" : t.Suit;
        }

        /// <summary>
        /// Points a template leaves for the policy to spend: the GM budget less
        /// what the template declares. Zero for every ordinary template.
        /// </summary>
        public static int OpenPool(LabTemplate t)
        {
            if (!IsOpen(t))
            {
                return 0;
            }

            return Math.Max(0, LabTemplate.GmBudget - (int)Math.Round(t.SkillTotal));
        }

        private static void Open(LabTemplate t, params SkillName[] keep)
        {
            var drop = new List<SkillName>();

            foreach (var kvp in t.Skills)
            {
                if (Array.IndexOf(keep, kvp.Key) < 0)
                {
                    drop.Add(kvp.Key);
                }
            }

            foreach (var s in drop)
            {
                t.Skills.Remove(s);
            }

            // The kit follows the skill table: LabTemplate.Apply hands out the
            // spellbook and the reagents only to a template that lists Magery.
            // An open body that may train Magery needs the book whether or not
            // it does -- the first open halberd and archer put a hundred points
            // into Magery, had no book, cast nothing all run, and lost 78-22 to
            // their own parents. Listed at zero: the book comes, the points do
            // not, and the pool is still the policy's.
            if (Array.IndexOf(keep, SkillName.Magery) < 0)
            {
                t.Skill(SkillName.Magery, 0.0);
            }
        }

        private static void Derive(string from, string to, Action<LabTemplate> edit)
        {
            var src = LabTemplate.Find(from);

            if (src == null)
            {
                Console.WriteLine("RlVariants: no template '{0}'; '{1}' not registered.", from, to);
                return;
            }

            var copy = new LabTemplate(to)
            {
                Str = src.Str,
                Dex = src.Dex,
                Int = src.Int,
                BonusHits = src.BonusHits,
                HitChance = src.HitChance,
                DefendChance = src.DefendChance,
                SwingSpeed = src.SwingSpeed,
                DamageIncrease = src.DamageIncrease,
                LowerManaCost = src.LowerManaCost,
                FasterCasting = src.FasterCasting,
                Weapon = src.Weapon,
                Suit = src.Suit,
                WeaponName = src.WeaponName,
                WeaponPoison = src.WeaponPoison,
                WeaponPoisonCharges = src.WeaponPoisonCharges,
                Bandages = src.Bandages,
                HealPotions = src.HealPotions,
                CurePotions = src.CurePotions,
                RefreshPotions = src.RefreshPotions,
                TotalRefreshPotions = src.TotalRefreshPotions,
                ExplosionPotions = src.ExplosionPotions,
                Reagents = src.Reagents,
                Mounted = src.Mounted,
                DefaultTactic = src.DefaultTactic,
                Notes = src.Notes,
                PointBudget = src.PointBudget,
                MaxPerSkillPoints = src.MaxPerSkillPoints,
                MaxSkillsUsed = src.MaxSkillsUsed,
                StatBudget = src.StatBudget,
                MaxStat = src.MaxStat,
            };

            foreach (KeyValuePair<SkillName, double> kvp in src.Skills)
            {
                copy.Skill(kvp.Key, kvp.Value);
            }

            edit(copy);

            LabTemplate.Registry[copy.Name] = copy;

            // Said out loud because a silently registered variant is one nobody
            // remembers is in the batch they are reading results from.
            Console.WriteLine("RlVariants: registered '{0}' from '{1}'.", copy.Name, src.Name);
        }
    }
}
