using System;
using System.Collections.Generic;
using System.Linq;

using Server.Items;

namespace Server.Custom.Combat
{
    /// <summary>
    /// One template per weapon in the T2A catalogue, on a single fixed chassis.
    ///
    /// The hand-written <c>gm-*</c> set answers "which class wins", which is a
    /// different question from "which weapon wins": those builds differ in skills,
    /// armour, poison and tactic all at once, so a weapon effect and a skill effect
    /// are not separable in that table. Here every field but the weapon is frozen.
    ///
    /// Two variants per weapon, because the shield is not a free choice:
    ///
    ///   w-*     full plate, and the suit's heater shield if the weapon leaves a
    ///           hand free. A two-handed weapon silently drops it -- which is the
    ///           real trade and is exactly what we want measured.
    ///   wns-*   the same build in <c>plate-noshield</c>. Identical for two-handed
    ///           weapons, and for one-handed ones it prices the shield on its own.
    ///
    /// The skill is read off the weapon rather than declared, so the sweep follows
    /// the shard's weapon-to-skill mapping automatically. That mapping has already
    /// moved once -- kryss to Swordsmanship, polearms to Fencing -- and five
    /// hand-written templates silently fought at zero skill for a whole run before
    /// anyone noticed. Nothing errored; the matrix just produced a wrong table.
    ///
    /// Registered from <see cref="Initialize"/> rather than a static constructor:
    /// resolving a weapon's layer means constructing one, and <c>BaseWeapon</c>
    /// takes its layer from tiledata.
    /// </summary>
    public static class LabWeaponSweep
    {
        /// <summary>Skill points the chassis is built to; the shard cap.</summary>
        private const int Budget = LabTemplate.GmBudget;

        private const int Bulk = 150;

        private static bool m_Registered;

        public static void Initialize()
        {
            Register();
        }

        /// <summary>Every sweep template name, in registration order.</summary>
        public static List<string> Names { get; private set; }

        public static void Register()
        {
            if (m_Registered)
            {
                return;
            }

            m_Registered = true;
            Names = new List<string>();

            foreach (var weapon in LabGear.WeaponNames.ToArray())
            {
                WeaponFacts facts;

                if (!Probe(weapon, out facts))
                {
                    continue;
                }

                Add("w-" + weapon, weapon, facts.Skill, "plate", facts.TwoHanded);
                Add("wns-" + weapon, weapon, facts.Skill, "plate-noshield", facts.TwoHanded);
            }

            RegisterShields();
            RegisterKits();
        }

        /// <summary>Every shield a T2A crafter can make, on one fixed chassis.</summary>
        private static readonly string[] Shields =
        {
            "noshield", "buckler", "wooden", "bronze", "metal",
            "woodenkite", "metalkite", "heater",
        };

        // Chaos and order shields are deliberately absent. Both refuse to equip
        // outside the matching guild (ChaosShield.Validate), so every trial that
        // wore one faulted -- correctly, but at the cost of 600 duels.

        /// <summary>
        /// The shield ladder.
        ///
        /// Worth a family of its own rather than a footnote on the weapon sweep,
        /// because off the AoS path a shield is not a strictly-better-with-weight
        /// item. <c>BaseShield.OnHit</c> rolls a block at
        /// <c>(Parry - 2*AR) / 100</c> and subtracts <c>AR / 2</c> when it lands,
        /// so expected absorb is <c>AR * (100 - 2*AR) / 200</c> -- a parabola that
        /// peaks at AR 25 and is worth less at AR 31 than at AR 20. The heater
        /// shield in the <c>plate</c> suit is AR 31 once it is exceptional, which
        /// would put every shield-carrying template in this rig on the wrong side
        /// of the peak. Against archery the absorb is the full AR rather than
        /// half, so the ladder may well rank differently versus a bow.
        /// </summary>
        private static void RegisterShields()
        {
            WeaponFacts facts;

            if (!Probe("Katana", out facts))
            {
                return;
            }

            foreach (var shield in Shields)
            {
                Add("sh-" + shield, "Katana", facts.Skill,
                    shield == "noshield" ? "plate-noshield" : "plate-" + shield, false);
            }
        }

        // -- skill kits ----------------------------------------------------------

        /// <summary>
        /// Four skill slots on top of the three every warrior keeps.
        ///
        /// The weapon sweep found that a T2A warrior's seven skills are not seven
        /// live skills. Wrestling only counts when the defender holds
        /// <c>Fists</c> (<c>GetDefendSkillValue</c> reads the defender's own
        /// weapon skill); Parry only counts behind a shield, because
        /// <c>CheckParry</c> is AoS-only and the era's parry lives in
        /// <c>BaseShield.OnHit</c>; Lumberjacking and Anatomy no longer scale
        /// damage; Alchemy no longer scales potions, because
        /// <c>BasePotion.Scale</c> returns early off the AoS path; and
        /// <c>duel-melee</c> never casts offensively, so EvalInt buys nothing
        /// for it either.
        ///
        /// What is left that can actually move a duel is short: Magery, for the
        /// greater heal and cure that <c>LabPvpTactic.Survive</c> already casts
        /// when it can; Poisoning, on a one-handed slashing or piercing blade;
        /// Parry, behind a shield; and Healing with Anatomy, if a bandage ever
        /// gets to finish under the combat-bandaging rule.
        ///
        /// Every kit keeps the weapon's own skill, Tactics and MagicResist and
        /// fills the other four slots. Where a kit has to reach 700 without a
        /// live skill to spend it on it pads with Wrestling, Arms Lore and
        /// Lumberjacking, which are the dead weight the kit is measuring against.
        /// Comparing any kit to <c>ctl</c> therefore prices exactly the skills
        /// it swapped in.
        /// </summary>
        private sealed class Kit
        {
            public string Id;
            public SkillName[] Slots;
            public int Str, Dex, Int;

            /// <summary>Deadly on the blade. Skipped on a weapon that cannot carry it.</summary>
            public bool Poison;

            public string Reads;
        }

        private static readonly Kit[] Kits =
        {
            new Kit
            {
                Id = "ctl", Str = 100, Dex = 100, Int = 25,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Parry, SkillName.Wrestling },
                Reads = "control -- the current gm-* warrior layout",
            },
            new Kit
            {
                Id = "mag", Str = 100, Dex = 100, Int = 25,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Parry, SkillName.Magery },
                Reads = "Magery for Wrestling, stats unchanged: two greater heals of mana",
            },
            new Kit
            {
                Id = "magi", Str = 100, Dex = 75, Int = 50,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Parry, SkillName.Magery },
                Reads = "Magery for Wrestling, 25 dexterity moved to intelligence",
            },
            new Kit
            {
                Id = "nohl", Str = 100, Dex = 100, Int = 25,
                Slots = new[] { SkillName.Parry, SkillName.Wrestling, SkillName.ArmsLore, SkillName.Lumberjacking },
                Reads = "no Healing or Anatomy -- prices the bandage",
            },
            new Kit
            {
                Id = "noprr", Str = 100, Dex = 100, Int = 25,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Wrestling, SkillName.ArmsLore },
                Reads = "no Parry -- prices the block, and should equal ctl on a two-hander",
            },
            new Kit
            {
                Id = "nomag", Str = 100, Dex = 75, Int = 50,
                Slots = new[] { SkillName.Parry, SkillName.Magery, SkillName.Wrestling, SkillName.ArmsLore },
                Reads = "Magery in place of Healing and Anatomy",
            },
            new Kit
            {
                Id = "pois", Str = 100, Dex = 100, Int = 25, Poison = true,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Parry, SkillName.Poisoning },
                Reads = "Poisoning for Wrestling, deadly on the blade",
            },
            new Kit
            {
                Id = "mp", Str = 100, Dex = 75, Int = 50, Poison = true,
                Slots = new[] { SkillName.Healing, SkillName.Parry, SkillName.Magery, SkillName.Poisoning },
                Reads = "Magery and Poisoning, Anatomy and Wrestling dropped",
            },
        };

        /// <summary>
        /// One representative of each shape the weapon sweep found worth having:
        /// the best two-handed macer and polearm, the best one-handed weapon, the
        /// best one-handed mace and the best sword.
        /// </summary>
        private static readonly string[] KitWeapons =
        {
            "WarHammer", "Halberd", "WarFork", "HammerPick", "Longsword",
        };

        /// <summary>
        /// The same question for archery, which has its own two dead slots.
        ///
        /// <c>gm-archer</c> and <c>gm-bowman</c> carry Wrestling and Alchemy. A
        /// player holding a bow defends with Archery, so Wrestling never rolls;
        /// and Alchemy was there "for stronger potions", which
        /// <c>BasePotion.Scale</c> stopped providing off the AoS path. That is 200
        /// of 700 points buying nothing on both builds.
        ///
        /// <c>duel-archer</c> calls <c>Survive</c>, so a greater heal is live the
        /// moment the bot has Magery and reagents. Studded leather allows half
        /// meditation, so Meditation is live too -- unlike on the plate warriors,
        /// where it would be another dead slot.
        /// </summary>
        private static readonly Kit[] ArcherKits =
        {
            new Kit
            {
                Id = "actl", Str = 100, Dex = 100, Int = 25,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Wrestling, SkillName.Alchemy },
                Reads = "control -- the current gm-archer layout",
            },
            new Kit
            {
                Id = "amag", Str = 100, Dex = 100, Int = 25,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Magery, SkillName.Meditation },
                Reads = "Magery and Meditation for Wrestling and Alchemy",
            },
            new Kit
            {
                Id = "amagi", Str = 100, Dex = 75, Int = 50,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Magery, SkillName.Meditation },
                Reads = "the same, 25 dexterity moved to intelligence",
            },
            new Kit
            {
                Id = "amagw", Str = 100, Dex = 75, Int = 50,
                Slots = new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Magery, SkillName.Wrestling },
                Reads = "Magery without Meditation -- prices the regeneration",
            },
        };

        private static readonly string[] ArcherKitWeapons = { "Bow", "HeavyCrossbow" };

        private static void RegisterKits()
        {
            foreach (var weapon in KitWeapons)
            {
                WeaponFacts facts;

                if (!Probe(weapon, out facts))
                {
                    continue;
                }

                foreach (var kit in Kits)
                {
                    // A poison kit on a weapon that cannot deliver poison is just
                    // the control with a dead skill in it. Not worth a row.
                    if (kit.Poison && !facts.Poisonable)
                    {
                        continue;
                    }

                    AddKit(weapon, facts, kit, "plate", "duel-melee");
                }
            }

            foreach (var weapon in ArcherKitWeapons)
            {
                WeaponFacts facts;

                if (!Probe(weapon, out facts))
                {
                    continue;
                }

                foreach (var kit in ArcherKits)
                {
                    AddKit(weapon, facts, kit, "studded", "duel-archer");
                }
            }
        }

        private static void AddKit(string weapon, WeaponFacts facts, Kit kit, string suit, string tactic)
        {
            var t = new LabTemplate("k-" + weapon + "-" + kit.Id)
            {
                Str = kit.Str,
                Dex = kit.Dex,
                Int = kit.Int,
                Suit = suit,
                WeaponName = weapon,
                PointBudget = Budget,
                MaxPerSkillPoints = LabTemplate.GmPerSkill,
                StatBudget = LabTemplate.GmStats,
                MaxStat = LabTemplate.GmPerSkill,
                Bandages = Bulk,
                HealPotions = 15,
                CurePotions = 8,
                TotalRefreshPotions = 8,
                DefaultTactic = tactic,
            };

            t.Skill(facts.Skill, 100);
            t.Skill(SkillName.Tactics, 100);
            t.Skill(SkillName.MagicResist, 100);

            foreach (var slot in kit.Slots)
            {
                t.Skill(slot, 100);
            }

            if (kit.Slots.Contains(SkillName.Magery))
            {
                // Twenty-five of each is a whole duel of greater heals and cures
                // at 11 and 6 mana, and a fraction of the weight of the default
                // hundred -- which on top of full plate is a real encumbrance.
                t.Reagents = 25;
            }

            if (kit.Poison)
            {
                t.WeaponPoison = Poison.Deadly;
            }

            t.Notes = String.Format("{0}, {1}, {2} -- kit {3}: {4}.",
                weapon, suit, facts.TwoHanded ? "two-handed" : "one-handed with shield", kit.Id, kit.Reads);

            t.Validate();

            LabTemplate.Registry[t.Name] = t;
            Names.Add(t.Name);
        }

        // -- probing ---------------------------------------------------------------

        private struct WeaponFacts
        {
            public SkillName Skill;
            public bool TwoHanded;

            /// <summary>The gate WeaponPoisonDelivery.CanDeliver applies.</summary>
            public bool Poisonable;
        }

        /// <summary>
        /// Builds one of the weapon and asks it what it is. Deleted immediately --
        /// this runs before any arena exists and must not leave an item in the
        /// world for the save to pick up.
        /// </summary>
        private static bool Probe(string name, out WeaponFacts facts)
        {
            facts = new WeaponFacts { Skill = SkillName.Wrestling };

            var probe = LabGear.BuildWeapon(name);

            if (probe == null)
            {
                return false;
            }

            try
            {
                facts.Skill = probe.Skill;
                facts.TwoHanded = probe.Layer == Layer.TwoHanded;
                facts.Poisonable = probe.Layer == Layer.OneHanded
                    && (probe.Type == WeaponType.Slashing || probe.Type == WeaponType.Piercing);
            }
            finally
            {
                probe.Delete();
            }

            return true;
        }

        private static void Add(string name, string weapon, SkillName skill, string suit, bool twoHanded)
        {
            // The gm-* warrior layout as rebuilt on the skill-kit sweep: the
            // weapon's own skill, Tactics, Anatomy, Healing, Parry, MagicResist
            // and Magery, at 100/75/50 for the mana. It replaced Wrestling at
            // 100/100/25, which never rolls for an armed defender; the kit sweep
            // priced the change at +0.15 to +0.20 on every weapon it tested.
            //
            // Parry stays for every weapon on purpose. It is live behind a shield
            // and dead without one, and that difference is part of what a
            // one-handed weapon is buying -- so a two-handed weapon here carries
            // exactly the dead slot a player choosing it would carry.
            //
            // The w-, wns- and sh- families all share this chassis. Tables from
            // before the rebuild used the Wrestling layout and are not comparable
            // cell for cell.
            var t = new LabTemplate(name)
            {
                Str = 100,
                Dex = 75,
                Int = 50,
                Suit = suit,
                WeaponName = weapon,
                PointBudget = Budget,
                MaxPerSkillPoints = LabTemplate.GmPerSkill,
                StatBudget = LabTemplate.GmStats,
                MaxStat = LabTemplate.GmPerSkill,
                Bandages = Bulk,
                HealPotions = 15,
                CurePotions = 8,
                TotalRefreshPotions = 8,
                Reagents = 25,
            };

            t.Skill(skill, 100);
            t.Skill(SkillName.Tactics, 100);
            t.Skill(SkillName.Anatomy, 100);
            t.Skill(SkillName.Healing, 100);
            t.Skill(SkillName.Parry, 100);
            t.Skill(SkillName.MagicResist, 100);
            t.Skill(SkillName.Magery, 100);

            t.DefaultTactic = skill == SkillName.Archery ? "duel-archer" : "duel-melee";

            t.Notes = String.Format("{0}, {1}, {2} -- sweep chassis.",
                weapon, skill,
                twoHanded ? "two-handed, no shield possible"
                    : suit == "plate-noshield" ? "one-handed, shield withheld"
                    : suit);

            t.Validate();

            LabTemplate.Registry[t.Name] = t;
            Names.Add(t.Name);
        }
    }
}
