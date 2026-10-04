using System;
using System.Collections.Generic;

using Server.Items;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Suits and weapons a T2A-era crafter can actually make.
    ///
    /// Every piece here is exceptional quality, player constructed, and made of
    /// the only materials a Second Age shard has: iron and regular leather. No
    /// coloured ore, no runic tools, no magic properties, no imbuing -- which is
    /// both the shard ruleset and the condition the balance question was asked
    /// under. If it needs a rare drop or a post-T2A system, it is not in here.
    ///
    /// The exceptional bonus is the one place this deliberately diverges from the
    /// live game. <see cref="BaseArmor.DistributeExceptionalBonuses"/> scatters 15
    /// points at random across the five resists, per piece, so two identically
    /// crafted suits differ by a wide margin and a duel matrix would be measuring
    /// the dice as much as the build. Here the 15 points are laid down on a fixed
    /// schedule instead, so every bot in every trial wears the same numbers and a
    /// difference between two rows is a difference between two builds.
    /// </summary>
    public static class LabGear
    {
        /// <summary>
        /// Points an exceptional crafted piece gains, spread over five resists.
        /// Matches the live value for Core.SE and later.
        /// </summary>
        public const int ExceptionalPoints = 15;

        /// <summary>Full plate plus whichever shield the ladder is testing.</summary>
        private static List<Item> Plate(Item shield)
        {
            return new List<Item>
            {
                new PlateChest(), new PlateLegs(), new PlateArms(),
                new PlateGloves(), new PlateGorget(), new PlateHelm(),
                shield,
            };
        }

        // -- suits -----------------------------------------------------------

        private static readonly Dictionary<string, Func<List<Item>>> m_Suits =
            new Dictionary<string, Func<List<Item>>>(StringComparer.OrdinalIgnoreCase);

        public static IEnumerable<string> SuitNames { get { return m_Suits.Keys; } }

        public static bool HasSuit(string name)
        {
            return !String.IsNullOrEmpty(name) && m_Suits.ContainsKey(name);
        }

        /// <summary>Fresh items for one suit. Empty list for "none" or unknown.</summary>
        public static List<Item> BuildSuit(string name)
        {
            Func<List<Item>> ctor;

            if (String.IsNullOrEmpty(name) || !m_Suits.TryGetValue(name, out ctor))
            {
                return new List<Item>();
            }

            var items = ctor();

            foreach (var item in items)
            {
                Finish(item);
            }

            return items;
        }

        // -- weapons ---------------------------------------------------------

        private static readonly Dictionary<string, Func<BaseWeapon>> m_Weapons =
            new Dictionary<string, Func<BaseWeapon>>(StringComparer.OrdinalIgnoreCase);

        public static IEnumerable<string> WeaponNames { get { return m_Weapons.Keys; } }

        public static bool HasWeapon(string name)
        {
            return !String.IsNullOrEmpty(name) && m_Weapons.ContainsKey(name);
        }

        public static BaseWeapon BuildWeapon(string name)
        {
            Func<BaseWeapon> ctor;

            if (String.IsNullOrEmpty(name) || name.Equals("none", StringComparison.OrdinalIgnoreCase)
                || !m_Weapons.TryGetValue(name, out ctor))
            {
                return null;
            }

            var weapon = ctor();
            Finish(weapon);

            return weapon;
        }

        // -- finishing -------------------------------------------------------

        /// <summary>
        /// Marks an item as the output of a GM crafter and lays the exceptional
        /// bonus down deterministically.
        ///
        /// Blessed because a trial is not a test of corpse looting: an item that
        /// stays on a dead bot is one the teardown can delete, and one that cannot
        /// leak onto the live shard through a corpse the sweep misses.
        /// </summary>
        private static void Finish(Item item)
        {
            item.LootType = LootType.Blessed;

            var armor = item as BaseArmor;

            if (armor != null)
            {
                armor.Resource = ResourceFor(armor);
                armor.Quality = ItemQuality.Exceptional;
                armor.PlayerConstructed = true;

                // 15 points over 5 resists: three apiece, no dice.
                int each = ExceptionalPoints / 5;

                armor.PhysicalBonus = each;
                armor.FireBonus = each;
                armor.ColdBonus = each;
                armor.PoisonBonus = each;
                armor.EnergyBonus = each;

                // Never let a trial end because a suit wore out mid-fight.
                armor.MaxHitPoints = 255;
                armor.HitPoints = 255;

                return;
            }

            var weapon = item as BaseWeapon;

            if (weapon != null)
            {
                weapon.Resource = CraftResource.Iron;
                weapon.Quality = ItemQuality.Exceptional;
                weapon.PlayerConstructed = true;
                weapon.MaxHitPoints = 255;
                weapon.HitPoints = 255;
            }
        }

        private static CraftResource ResourceFor(BaseArmor armor)
        {
            switch (armor.MaterialType)
            {
                case ArmorMaterialType.Leather:
                case ArmorMaterialType.Studded:
                    return CraftResource.RegularLeather;

                default:
                    return CraftResource.Iron;
            }
        }

        // -- registry --------------------------------------------------------

        static LabGear()
        {
            // Full plate and a shield. The heaviest thing a T2A smith can make,
            // and the reason a warrior needs the strength to carry it.
            m_Suits["plate"] = () => new List<Item>
            {
                new PlateChest(), new PlateLegs(), new PlateArms(),
                new PlateGloves(), new PlateGorget(), new PlateHelm(),
                new HeaterShield(),
            };

            // Same plate, no shield. What a two-handed weapon forces you into,
            // and the control that prices the shield.
            m_Suits["plate-noshield"] = () => new List<Item>
            {
                new PlateChest(), new PlateLegs(), new PlateArms(),
                new PlateGloves(), new PlateGorget(), new PlateHelm(),
            };

            // The same plate under every shield a T2A smith or carpenter can
            // make, because at this era the shield is not a monotonic upgrade.
            // BaseShield.OnHit off the AoS path blocks on
            // (Parry - 2*AR)/100 and then subtracts AR/2, so a heavier shield
            // buys a bigger absorb and pays for it in block rate. The product
            // peaks near AR 25 and falls off both sides -- which puts the heater
            // shield the "plate" suit carries on the wrong side of the curve,
            // and makes this ladder worth running rather than assuming.
            m_Suits["plate-buckler"] = () => Plate(new Buckler());
            m_Suits["plate-wooden"] = () => Plate(new WoodenShield());
            m_Suits["plate-bronze"] = () => Plate(new BronzeShield());
            m_Suits["plate-metal"] = () => Plate(new MetalShield());
            m_Suits["plate-woodenkite"] = () => Plate(new WoodenKiteShield());
            m_Suits["plate-metalkite"] = () => Plate(new MetalKiteShield());
            m_Suits["plate-heater"] = () => Plate(new HeaterShield());
            m_Suits["plate-order"] = () => Plate(new OrderShield());
            m_Suits["plate-chaos"] = () => Plate(new ChaosShield());

            // Chain over studded, for the slots chain has no piece for.
            //
            // Deliberately not plate arms and a heater shield, which is the
            // obvious mix and is wrong: those need eighty and ninety strength, so
            // a sixty-strength chain wearer cannot put them on and would silently
            // fight with three slots empty. A bronze shield and studded
            // extremities are what the strength actually buys.
            m_Suits["chain"] = () => new List<Item>
            {
                new ChainChest(), new ChainLegs(), new ChainCoif(),
                new StuddedArms(), new StuddedGloves(), new StuddedGorget(),
                new BronzeShield(),
            };

            m_Suits["ring"] = () => new List<Item>
            {
                new RingmailChest(), new RingmailLegs(), new RingmailArms(),
                new RingmailGloves(), new StuddedGorget(), new LeatherCap(),
                new BronzeShield(),
            };

            // Studded and a wooden shield. What a character who has not yet grown
            // into metal can carry, and the honest starting-tier suit.
            m_Suits["studded-shield"] = () => new List<Item>
            {
                new StuddedChest(), new StuddedLegs(), new StuddedArms(),
                new StuddedGloves(), new StuddedGorget(), new LeatherCap(),
                new WoodenShield(),
            };

            // Half meditation. The compromise suit, and worth measuring rather
            // than assuming: half regeneration may beat a third of the armour.
            m_Suits["studded"] = () => new List<Item>
            {
                new StuddedChest(), new StuddedLegs(), new StuddedArms(),
                new StuddedGloves(), new StuddedGorget(), new LeatherCap(),
            };

            // Full meditation. The only suit a mage can regenerate mana in.
            m_Suits["leather"] = () => new List<Item>
            {
                new LeatherChest(), new LeatherLegs(), new LeatherArms(),
                new LeatherGloves(), new LeatherGorget(), new LeatherCap(),
            };

            // Leather plus a shield. A mage can hold one; whether the parry it
            // does not have makes it worthless is an open question.
            m_Suits["leather-shield"] = () => new List<Item>
            {
                new LeatherChest(), new LeatherLegs(), new LeatherArms(),
                new LeatherGloves(), new LeatherGorget(), new LeatherCap(),
                new HeaterShield(),
            };

            m_Suits["none"] = () => new List<Item>();

            // -- weapons -----------------------------------------------------
            //
            // T2A craftables only: smithy, carpentry and fletching. No composite
            // bow, no AOS weapon, nothing that needs a drop.

            // Swordsmanship
            m_Weapons["Katana"] = () => new Katana();
            m_Weapons["Longsword"] = () => new Longsword();
            m_Weapons["VikingSword"] = () => new VikingSword();
            m_Weapons["Broadsword"] = () => new Broadsword();
            m_Weapons["Scimitar"] = () => new Scimitar();
            m_Weapons["Cutlass"] = () => new Cutlass();
            m_Weapons["Halberd"] = () => new Halberd();
            m_Weapons["Bardiche"] = () => new Bardiche();
            m_Weapons["TwoHandedAxe"] = () => new TwoHandedAxe();
            m_Weapons["ExecutionersAxe"] = () => new ExecutionersAxe();
            m_Weapons["LargeBattleAxe"] = () => new LargeBattleAxe();
            m_Weapons["BattleAxe"] = () => new BattleAxe();
            m_Weapons["DoubleAxe"] = () => new DoubleAxe();
            m_Weapons["Axe"] = () => new Axe();

            // Macefighting
            m_Weapons["WarHammer"] = () => new WarHammer();
            m_Weapons["WarMace"] = () => new WarMace();
            m_Weapons["Maul"] = () => new Maul();
            m_Weapons["Mace"] = () => new Mace();
            m_Weapons["HammerPick"] = () => new HammerPick();
            m_Weapons["WarAxe"] = () => new WarAxe();
            m_Weapons["QuarterStaff"] = () => new QuarterStaff();
            m_Weapons["BlackStaff"] = () => new BlackStaff();
            m_Weapons["GnarledStaff"] = () => new GnarledStaff();

            // Fencing
            m_Weapons["Kryss"] = () => new Kryss();
            m_Weapons["WarFork"] = () => new WarFork();
            m_Weapons["Dagger"] = () => new Dagger();
            m_Weapons["Spear"] = () => new Spear();
            m_Weapons["ShortSpear"] = () => new ShortSpear();
            m_Weapons["Pitchfork"] = () => new Pitchfork();

            // Archery
            m_Weapons["Bow"] = () => new Bow();
            m_Weapons["Crossbow"] = () => new Crossbow();
            m_Weapons["HeavyCrossbow"] = () => new HeavyCrossbow();
        }
    }
}
