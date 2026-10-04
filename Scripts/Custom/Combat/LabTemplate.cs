using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Server.Items;
using Server.Mobiles;

namespace Server.Custom.Combat
{
    /// <summary>
    /// A reproducible player build.
    ///
    /// There are two generations of template in here and the difference matters
    /// when reading a report.
    ///
    /// The <c>melee</c>/<c>archer</c>/<c>mage</c>/<c>newbie</c> set predates the
    /// PvP work. It wears no armour and carries its resist profile as a
    /// <see cref="ResistanceMod"/> plus one jewel holding AOS item properties,
    /// deliberately, so that a player-versus-monster trial states its defence
    /// exactly instead of inheriting it from the armour tables. Those templates
    /// are what the earlier monster findings were measured with and they are left
    /// alone so those numbers stay reproducible.
    ///
    /// The <c>gm-*</c> and <c>noob-*</c> set is for PvP and does the opposite. It
    /// wears real <see cref="LabGear"/> suits -- exceptional iron and leather, no
    /// magic, nothing post-T2A -- and lets the resist profile fall out of what a
    /// crafter can actually make. Two builds that differ only in what they can
    /// wear are a real part of the class balance question and synthesising the
    /// answer away would hide it.
    ///
    /// Every PvP template also declares the shard budget it is built to and
    /// refuses to run if it does not add up. See <see cref="Validate"/>.
    /// </summary>
    public class LabTemplate
    {
        public string Name { get; set; }

        public int Str { get; set; }
        public int Dex { get; set; }
        public int Int { get; set; }

        /// <summary>Physical, fire, cold, poison, energy. Offsets, not totals.</summary>
        public int[] Resists { get; set; }

        /// <summary>Hit point bonus from the suit, applied through a jewel.</summary>
        public int BonusHits { get; set; }

        /// <summary>Hit chance / defence chance / swing speed / damage increase, in percent.</summary>
        public int HitChance { get; set; }
        public int DefendChance { get; set; }
        public int SwingSpeed { get; set; }
        public int DamageIncrease { get; set; }
        public int LowerManaCost { get; set; }
        public int FasterCasting { get; set; }

        public Dictionary<SkillName, double> Skills { get; private set; }

        /// <summary>Built fresh per trial. Null means fight bare-handed.</summary>
        public Func<Item> Weapon { get; set; }

        /// <summary>
        /// A <see cref="LabGear"/> suit name. Non-null switches this template onto
        /// real crafted armour and suppresses the AOS property jewel entirely.
        /// </summary>
        public string Suit { get; set; }

        /// <summary>A <see cref="LabGear"/> weapon name. Overrides <see cref="Weapon"/>.</summary>
        public string WeaponName { get; set; }

        /// <summary>Poison laid on the weapon, for a build that has Poisoning.</summary>
        public Poison WeaponPoison { get; set; }
        public int WeaponPoisonCharges { get; set; }

        public int Bandages { get; set; }
        public int HealPotions { get; set; }
        public int CurePotions { get; set; }
        public int RefreshPotions { get; set; }
        public int TotalRefreshPotions { get; set; }
        public int ExplosionPotions { get; set; }

        /// <summary>Of each of the eight reagents. Reagents weigh, so this is not free.</summary>
        public int Reagents { get; set; }

        /// <summary>
        /// Of each gem type.
        ///
        /// The eighth circle costs a gem a cast on this shard
        /// (Custom/Magic/GemReagents.cs): Energy Vortex an amethyst, Earthquake a
        /// tourmaline, Gate Travel a star sapphire, and one each for Resurrection
        /// and the summons. The gem is appended to the spell's own reagent list,
        /// so a caster carrying a full reagent bag and no gems fails the cast
        /// inside CheckSequence, at the branch before mana is taken.
        ///
        /// That failure is completely silent to a bot: no mana is spent, no
        /// creature appears, and the only evidence is a message sent to a client
        /// that does not exist. It cost this lab 267 completed vortex casts, a
        /// full afternoon of instrumenting, and a wrong published conclusion
        /// about Earthquake before anyone thought to check the shard's own rules
        /// rather than the stock spell code.
        /// </summary>
        public int Gems { get; set; }

        /// <summary>Give the bot a horse. Doubles its movement rate -- see the README.</summary>
        public bool Mounted { get; set; }

        /// <summary>Tactic used when the trial does not name one.</summary>
        public string DefaultTactic { get; set; }

        /// <summary>One line for the report, saying what this build is for.</summary>
        public string Notes { get; set; }

        // -- shard budget ----------------------------------------------------
        //
        // Zero means unchecked, which is what the pre-PvP templates are: they were
        // written against a 120-skill cap that no longer describes this shard.

        /// <summary>Total skill points this build is allowed. 700 is the shard cap.</summary>
        public int PointBudget { get; set; }

        /// <summary>Ceiling on any one skill. 100 at cap, 80 at character creation.</summary>
        public int MaxPerSkillPoints { get; set; }

        /// <summary>How many skills may be non-zero. Character creation allows 8.</summary>
        public int MaxSkillsUsed { get; set; }

        /// <summary>Total stat points. 225 is the shard cap, 80 is what creation gives.</summary>
        public int StatBudget { get; set; }

        /// <summary>Ceiling on any one stat.</summary>
        public int MaxStat { get; set; }

        /// <summary>Set by Validate. Non-null means Apply will refuse to run.</summary>
        public string Problem { get; private set; }

        public LabTemplate(string name)
        {
            Name = name;
            Skills = new Dictionary<SkillName, double>();
            Resists = new[] { 0, 0, 0, 0, 0 };
            DefaultTactic = "standfight";
            MaxStat = 125;
        }

        public LabTemplate Skill(SkillName s, double v)
        {
            Skills[s] = v;
            return this;
        }

        public double SkillTotal
        {
            get { return Skills.Values.Sum(); }
        }

        public int StatTotal
        {
            get { return Str + Dex + Int; }
        }

        // -- validation ------------------------------------------------------

        /// <summary>
        /// Checks a build against the shard rules it claims to obey.
        ///
        /// This exists because the most expensive failure mode in this rig is not
        /// a crash, it is a plausible number. A template with 720 points beats one
        /// with 700 and the report calls that a class imbalance; a template with
        /// 90 in a skill the shard caps at 80 makes a noob gang look stronger than
        /// any gang a player can field. Neither shows up as an error anywhere.
        ///
        /// So the budget is declared per template and checked at registration, and
        /// a template that fails refuses to spawn rather than quietly skewing a
        /// matrix that takes an hour to run.
        /// </summary>
        public string Validate()
        {
            var problems = new List<string>();

            if (PointBudget > 0)
            {
                double total = SkillTotal;

                if (Math.Abs(total - PointBudget) > 0.001)
                {
                    problems.Add(String.Format("skill total {0:0.#} != budget {1}", total, PointBudget));
                }
            }

            if (MaxPerSkillPoints > 0)
            {
                foreach (var kvp in Skills)
                {
                    if (kvp.Value > MaxPerSkillPoints + 0.001)
                    {
                        problems.Add(String.Format("{0} is {1:0.#}, over the {2} per-skill cap",
                            kvp.Key, kvp.Value, MaxPerSkillPoints));
                    }
                }
            }

            if (MaxSkillsUsed > 0)
            {
                int used = Skills.Count(kvp => kvp.Value > 0.0);

                if (used > MaxSkillsUsed)
                {
                    problems.Add(String.Format("{0} skills used, only {1} allowed", used, MaxSkillsUsed));
                }
            }

            if (StatBudget > 0 && StatTotal != StatBudget)
            {
                problems.Add(String.Format("stat total {0} != budget {1}", StatTotal, StatBudget));
            }

            if (MaxStat > 0)
            {
                if (Str > MaxStat || Dex > MaxStat || Int > MaxStat)
                {
                    problems.Add(String.Format("a stat exceeds the {0} individual cap", MaxStat));
                }
            }

            if (Suit != null && !LabGear.HasSuit(Suit))
            {
                problems.Add("no such suit: " + Suit);
            }

            if (WeaponName != null && !LabGear.HasWeapon(WeaponName)
                && !WeaponName.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("no such weapon: " + WeaponName);
            }

            Problem = problems.Count == 0 ? null : String.Join("; ", problems);

            return Problem;
        }

        // -- application -----------------------------------------------------

        public void Apply(LabBot bot)
        {
            if (Problem != null)
            {
                throw new InvalidOperationException(String.Format(
                    "Template '{0}' violates the shard build rules and will not be spawned: {1}. " +
                    "An out-of-budget build produces a believable result rather than an error, " +
                    "which is worse than a failed trial.", Name, Problem));
            }

            bot.Name = Name;

            bot.RawStr = Str;
            bot.RawDex = Dex;
            bot.RawInt = Int;

            foreach (var skill in bot.Skills)
            {
                skill.Base = 0.0;
                skill.SetLockNoRelay(SkillLock.Locked);
            }

            foreach (var kvp in Skills)
            {
                var sk = bot.Skills[kvp.Key];
                sk.Cap = Math.Max(120.0, kvp.Value);
                sk.Base = kvp.Value;
                sk.SetLockNoRelay(SkillLock.Locked);
            }

            for (int i = 0; i < 5 && i < Resists.Length; ++i)
            {
                if (Resists[i] != 0)
                {
                    bot.AddResistanceMod(new ResistanceMod((ResistanceType)i, Resists[i]));
                }
            }

            if (bot.Backpack == null)
            {
                var pack = new Backpack();
                pack.Movable = false;
                bot.AddItem(pack);
            }

            if (Suit != null)
            {
                EquipCraftedSuit(bot);
            }
            else
            {
                EquipJewel(bot);
            }

            EquipWeapon(bot);
            Stock(bot);

            if (Mounted)
            {
                var horse = new Horse();
                horse.Rider = bot;
            }

            bot.Hits = bot.HitsMax;
            bot.Mana = bot.ManaMax;
            bot.Stam = bot.StamMax;

            CheckLoad(bot);
        }

        /// <summary>
        /// Puts the suit on, and refuses to continue if any of it will not go on.
        ///
        /// Armour has a strength requirement and <see cref="Mobile.EquipItem"/>
        /// reports failure by returning false. Swallowing that is how the first
        /// run of this matrix produced a seventy-strength character in "full
        /// plate" who was in fact wearing nothing at all, with a resist profile
        /// forty points below the build it was being compared against and no
        /// indication anywhere that anything had gone wrong. A build that cannot
        /// wear its suit is a build that needs a different suit, and the rig
        /// should say so rather than quietly fight naked.
        /// </summary>
        private void EquipCraftedSuit(LabBot bot)
        {
            foreach (var piece in LabGear.BuildSuit(Suit))
            {
                if (bot.EquipItem(piece))
                {
                    continue;
                }

                var armor = piece as BaseArmor;
                var required = armor == null ? 0 : armor.StrRequirement;
                var name = piece.GetType().Name;

                piece.Delete();

                // Strength is the usual reason and not the only one: a chaos or
                // order shield refuses to equip outside the matching guild, and
                // reporting that as a strength problem sends the reader to the
                // wrong file. Say which it is.
                var why = Str < required
                    ? String.Format("it needs {0} strength and the build has {1}", required, Str)
                    : String.Format("strength is fine at {0} against the {1} it needs, so the piece " +
                        "is refusing on its own terms -- check its OnEquip for a guild, karma or " +
                        "race requirement", Str, required);

                throw new InvalidOperationException(String.Format(
                    "Template '{0}' cannot wear its own suit: {1} will not go on -- {2}. Left " +
                    "unchecked the bot would fight with that slot empty, which reads in the " +
                    "report as a weaker class rather than as a loadout that does not fit.",
                    Name, name, why));
            }
        }

        /// <summary>
        /// Carries the suit bonuses without carrying armour. One jewel holds the
        /// lot so that nothing in the armour tables can perturb the resist
        /// profile. Only used by the pre-PvP templates.
        /// </summary>
        private void EquipJewel(LabBot bot)
        {
            var ring = new GoldRing();

            ring.Attributes.BonusHits = BonusHits;
            ring.Attributes.AttackChance = HitChance;
            ring.Attributes.DefendChance = DefendChance;
            ring.Attributes.WeaponSpeed = SwingSpeed;
            ring.Attributes.WeaponDamage = DamageIncrease;
            ring.Attributes.LowerManaCost = LowerManaCost;
            ring.Attributes.CastSpeed = FasterCasting;
            ring.LootType = LootType.Blessed;

            if (!bot.EquipItem(ring))
            {
                ring.Delete();
            }
        }

        private void EquipWeapon(LabBot bot)
        {
            Item weapon = null;

            if (WeaponName != null)
            {
                weapon = LabGear.BuildWeapon(WeaponName);
            }
            else if (Weapon != null)
            {
                weapon = Weapon();

                var bw = weapon as BaseWeapon;

                if (bw != null)
                {
                    bw.LootType = LootType.Blessed;
                    bw.Quality = ItemQuality.Exceptional;
                }
            }

            if (weapon == null)
            {
                return;
            }

            var baseWeapon = weapon as BaseWeapon;

            if (baseWeapon != null && WeaponPoison != null)
            {
                baseWeapon.Poison = WeaponPoison;
                // Poisoning.cs grants 18 - level*2, so a Deadly blade carries 12, not 18.
                baseWeapon.PoisonCharges = WeaponPoisonCharges > 0
                    ? WeaponPoisonCharges
                    : 18 - (WeaponPoison.RealLevel * 2);
            }

            // A two-handed weapon needs the shield hand. Drop whatever is in it
            // rather than silently failing to arm the bot.
            if (baseWeapon != null && baseWeapon.Layer == Layer.TwoHanded)
            {
                var held = bot.FindItemOnLayer(Layer.TwoHanded);

                if (held != null)
                {
                    held.Delete();
                }
            }

            if (bot.EquipItem(weapon))
            {
                StockAmmo(bot, weapon as BaseRanged);
            }
            else
            {
                weapon.Delete();
            }
        }

        /// <summary>
        /// Refuses to start a trial with a bot that cannot carry its own kit.
        ///
        /// Encumbrance does not degrade movement, it stops it: an overweight player
        /// bleeds stamina per step and is blocked outright at zero
        /// (WeightOverloading.cs:76-84). The failure is invisible in the output --
        /// the bot simply stops retreating partway through a long fight and stands
        /// in melee taking damage, which reads as a tactic that does not work
        /// rather than as a loadout that does not fit.
        ///
        /// It bites much harder now that suits are real. Full exceptional plate is
        /// a serious fraction of what a 100-strength character can lift, and a
        /// low-strength build in plate has no capacity left for reagents.
        /// </summary>
        private void CheckLoad(LabBot bot)
        {
            int carried = Mobile.BodyWeight + bot.TotalWeight;
            int limit = bot.MaxWeight;

            if (carried > limit)
            {
                throw new InvalidOperationException(String.Format(
                    "Template '{0}' is overweight: carrying {1} of {2} stones with {3} strength. " +
                    "An overloaded bot is blocked from moving at zero stamina, so every " +
                    "movement tactic would silently stop working. Lighten the suit, cut the " +
                    "reagents, or raise strength.",
                    Name, carried, limit, Str));
            }
        }

        /// <summary>
        /// Fills the pack with whatever the bow wants.
        ///
        /// A ranged weapon with no ammunition is not a weaker archer, it is an
        /// archer that never fires: <see cref="Server.Items.BaseRanged.OnFired"/>
        /// returns false and the swing is silently discarded. The first run of the
        /// archery matrix lost every trial against every spawn including an Orc,
        /// and the CSV showed a plausible-looking zero rather than an error.
        /// </summary>
        private static void StockAmmo(LabBot bot, BaseRanged ranged)
        {
            if (ranged == null || ranged.AmmoType == null || bot.Backpack == null)
            {
                return;
            }

            var ammo = Activator.CreateInstance(ranged.AmmoType) as Item;

            if (ammo == null)
            {
                return;
            }

            // Deliberately not a huge stack. Ammunition has weight, and an
            // overloaded player is blocked from moving entirely once stamina hits
            // zero (WeightOverloading.cs:76-84) -- which silently converts a kiting
            // archer into a stationary one halfway through a long fight.
            ammo.Amount = 500;
            ammo.LootType = LootType.Blessed;

            bot.Backpack.DropItem(ammo);
        }

        private void Stock(LabBot bot)
        {
            var pack = bot.Backpack;

            if (pack == null)
            {
                return;
            }

            if (Bandages > 0)
            {
                pack.DropItem(new Bandage(Bandages));
            }

            for (int i = 0; i < HealPotions; ++i)
            {
                pack.DropItem(new GreaterHealPotion());
            }

            for (int i = 0; i < CurePotions; ++i)
            {
                pack.DropItem(new GreaterCurePotion());
            }

            for (int i = 0; i < RefreshPotions; ++i)
            {
                pack.DropItem(new RefreshPotion());
            }

            for (int i = 0; i < TotalRefreshPotions; ++i)
            {
                pack.DropItem(new TotalRefreshPotion());
            }

            for (int i = 0; i < ExplosionPotions; ++i)
            {
                pack.DropItem(new GreaterExplosionPotion());
            }

            if (Skills.ContainsKey(SkillName.Magery))
            {
                var book = new Spellbook(UInt64.MaxValue);
                book.LootType = LootType.Blessed;

                if (!bot.EquipItem(book))
                {
                    pack.DropItem(book);
                }

                pack.DropItem(new BagOfAllReagents(Reagents > 0 ? Reagents : 100));
            }

            if (Skills.ContainsKey(SkillName.Musicianship))
            {
                // Barding needs an instrument in the pack and nothing else. A lute
                // is the lightest thing a T2A carpenter can make that works.
                var lute = new Lute();
                lute.UsesRemaining = 1000;
                lute.LootType = LootType.Blessed;
                pack.DropItem(lute);
            }
        }

        // -- registry --------------------------------------------------------

        private static readonly Dictionary<string, LabTemplate> m_Registry =
            new Dictionary<string, LabTemplate>(StringComparer.OrdinalIgnoreCase);

        public static Dictionary<string, LabTemplate> Registry { get { return m_Registry; } }

        public static LabTemplate Find(string name)
        {
            LabTemplate t;
            return m_Registry.TryGetValue(name ?? "", out t) ? t : null;
        }

        /// <summary>Every template whose declared budget does not add up.</summary>
        public static IEnumerable<LabTemplate> Invalid
        {
            get { return m_Registry.Values.Where(t => t.Problem != null); }
        }

        public static string Describe(LabTemplate t)
        {
            var sb = new StringBuilder();

            sb.AppendFormat("{0,-14} {1,3}/{2,3}/{3,3}  {4,5:0.#}pts  {5,-14} {6,-14}",
                t.Name, t.Str, t.Dex, t.Int, t.SkillTotal,
                t.Suit ?? "(jewel)", t.WeaponName ?? "(none)");

            if (t.Problem != null)
            {
                sb.Append("  BAD: ").Append(t.Problem);
            }

            return sb.ToString();
        }

        private static LabTemplate Register(LabTemplate t)
        {
            t.Validate();
            m_Registry[t.Name] = t;
            return t;
        }

        // -- shard rules -----------------------------------------------------
        //
        // Read from the shard config rather than restated here, because a template
        // that silently disagrees with PlayerCaps.cfg is the exact failure the
        // validation above exists to catch.

        /// <summary>Total skill cap. PlayerCaps.cfg TotalSkillCap, in whole points.</summary>
        public const int GmBudget = 700;

        /// <summary>Individual skill cap. PlayerCaps.cfg SkillCap.</summary>
        public const int GmPerSkill = 100;

        /// <summary>Total stat cap. PlayerCaps.cfg TotalStatCap.</summary>
        public const int GmStats = 225;

        /// <summary>StartingSkills.cfg TotalPoints.</summary>
        public const int NoobBudget = 400;

        /// <summary>StartingSkills.cfg MaxPerSkill.</summary>
        public const int NoobPerSkill = 80;

        /// <summary>StartingSkills.cfg MaxSkills.</summary>
        public const int NoobSkills = 8;

        /// <summary>
        /// What a character walks out of creation with. Stats climb far faster
        /// than skills do, so a 400-point character in practice has most of a
        /// stat bar -- but the day-one case is worth having separately.
        /// </summary>
        public const int FreshStats = 80;

        /// <summary>Stats a 400-point character realistically has. Half-grown.</summary>
        public const int NoobStats = 150;

        private static LabTemplate Gm(string name, string suit, string weapon, int str, int dex, int intel)
        {
            return new LabTemplate(name)
            {
                Str = str,
                Dex = dex,
                Int = intel,
                Suit = suit,
                WeaponName = weapon,
                PointBudget = GmBudget,
                MaxPerSkillPoints = GmPerSkill,
                StatBudget = GmStats,
                MaxStat = GmPerSkill,
            };
        }

        private static LabTemplate Noob(string name, string suit, string weapon, int str, int dex, int intel)
        {
            return new LabTemplate(name)
            {
                Str = str,
                Dex = dex,
                Int = intel,
                Suit = suit,
                WeaponName = weapon,
                PointBudget = NoobBudget,
                MaxPerSkillPoints = NoobPerSkill,
                MaxSkillsUsed = NoobSkills,
                StatBudget = NoobStats,
                MaxStat = GmPerSkill,
            };
        }

        static LabTemplate()
        {
            RegisterLegacy();
            RegisterGm();
            RegisterOverCap();
            RegisterNoobs();
            RegisterAged();
        }

        // -- legacy: player versus monster -----------------------------------

        private static void RegisterLegacy()
        {
            var seventies = new[] { 70, 70, 70, 70, 70 };

            // The reference endgame melee character: capped resists, a 70 suit,
            // maxed weapon skill, and the consumables everybody actually carries.
            Register(new LabTemplate("melee")
            {
                Str = 125,
                Dex = 125,
                Int = 25,
                Resists = seventies,
                BonusHits = 25,
                HitChance = 45,
                DefendChance = 45,
                SwingSpeed = 40,
                DamageIncrease = 100,
                Weapon = () => new Katana(),
                Bandages = 200,
                HealPotions = 20,
                CurePotions = 10,
                TotalRefreshPotions = 10,
                DefaultTactic = "standfight",
            })
                .Skill(SkillName.Swords, 120.0)
                .Skill(SkillName.Tactics, 120.0)
                .Skill(SkillName.Anatomy, 120.0)
                .Skill(SkillName.Parry, 120.0)
                .Skill(SkillName.Healing, 120.0)
                .Skill(SkillName.MagicResist, 120.0);

            // Same character, no suit and no consumables. The lower bound that
            // tells you how much of a result came from gear.
            Register(new LabTemplate("melee-bare")
            {
                Str = 125,
                Dex = 125,
                Int = 25,
                Resists = new[] { 0, 0, 0, 0, 0 },
                Weapon = () => new Katana(),
                DefaultTactic = "standfight",
            })
                .Skill(SkillName.Swords, 120.0)
                .Skill(SkillName.Tactics, 120.0)
                .Skill(SkillName.Anatomy, 120.0)
                .Skill(SkillName.MagicResist, 120.0);

            Register(new LabTemplate("archer")
            {
                Str = 100,
                Dex = 125,
                Int = 50,
                Resists = seventies,
                BonusHits = 25,
                HitChance = 45,
                DefendChance = 45,
                SwingSpeed = 40,
                DamageIncrease = 100,
                Weapon = () => new CompositeBow(),
                Bandages = 200,
                HealPotions = 20,
                CurePotions = 10,
                TotalRefreshPotions = 10,
                DefaultTactic = "kite",
            })
                .Skill(SkillName.Archery, 120.0)
                .Skill(SkillName.Tactics, 120.0)
                .Skill(SkillName.Anatomy, 120.0)
                .Skill(SkillName.Healing, 120.0)
                .Skill(SkillName.MagicResist, 120.0);

            Register(new LabTemplate("mage")
            {
                Str = 70,
                Dex = 70,
                Int = 125,
                Resists = seventies,
                BonusHits = 25,
                LowerManaCost = 40,
                FasterCasting = 2,
                DefendChance = 45,
                Weapon = null,
                Bandages = 200,
                HealPotions = 20,
                CurePotions = 10,
                DefaultTactic = "nuke",
            })
                .Skill(SkillName.Magery, 120.0)
                .Skill(SkillName.EvalInt, 120.0)
                .Skill(SkillName.Meditation, 120.0)
                .Skill(SkillName.Inscribe, 100.0)
                .Skill(SkillName.MagicResist, 120.0);

            // A character three weeks old. Most of a shard population fights
            // like this, and content tuned only against the reference build is
            // usually unplayable here.
            Register(new LabTemplate("newbie")
            {
                Str = 65,
                Dex = 65,
                Int = 20,
                Resists = new[] { 20, 10, 10, 10, 10 },
                Weapon = () => new Katana(),
                Bandages = 50,
                HealPotions = 5,
                DefaultTactic = "standfight",
            })
                .Skill(SkillName.Swords, 60.0)
                .Skill(SkillName.Tactics, 55.0)
                .Skill(SkillName.Anatomy, 40.0)
                .Skill(SkillName.Healing, 50.0)
                .Skill(SkillName.MagicResist, 30.0);
        }

        // -- 7x GM duellists -------------------------------------------------
        //
        // Seven skills at 100 is exactly the 700-point cap, which is why "7x GM"
        // is the natural unit on a T2A shard: it is the whole budget, spent.
        //
        // Every one of these is a build people actually ran in 1999, not a
        // synthetic corner of the design space. Where a real build had a choice
        // of seventh skill, the variants are separate templates so the report can
        // price the choice instead of assuming it.

        private static void RegisterGm()
        {
            const int Bulk = 150;

            // -- warriors -----------------------------------------------------
            //
            // Rebuilt on the weapon and skill-kit sweeps
            // (Custom/Combat/FINDINGS-WEAPONS.md).
            //
            // The old layout -- weapon, Tactics, Anatomy, Healing, Parry, Resist,
            // Wrestling -- was four or five live skills on this ruleset. Wrestling
            // never rolls for a defender holding a weapon (GetDefendSkillValue
            // reads the weapon's skill); Parry only rolls behind a shield, because
            // CheckParry is AoS-only and the era's block lives in BaseShield.OnHit;
            // Lumberjacking and Anatomy no longer scale damage; Alchemy no longer
            // scales potions, since BasePotion.Scale returns early off the AoS
            // path.
            //
            // The kit sweep then priced every live replacement against that layout
            // over the whole class roster. Magery in place of Wrestling, with 25
            // dexterity moved to intelligence for the mana, was worth +0.15 to
            // +0.20 on all five weapons tested. Magery and Poisoning together on a
            // poisonable blade were worth +0.20 to +0.27. Nothing else came close,
            // and none of it was visible until LabSide learned to re-equip after a
            // cast: before that, Magery measured as a heavy loss.
            //
            // Handles are unchanged, because two dozen batch files and the RL
            // pretraining configs name them. gm-katana no longer carries a katana
            // and gm-fencer no longer carries a kryss; the Notes say what each is.
            //
            // A two-handed weapon has one unavoidable dead slot. With no shield
            // Parry never rolls, and a plate warrior has no seventh live skill to
            // buy instead -- Meditation does nothing in plate and EvalInt nothing
            // for duel-melee. Those builds keep Parry and say so.

            Register(Gm("gm-katana", "plate", "Longsword", 100, 75, 50))
                .Skill(SkillName.Swords, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Longsword and shield, Magery for heals. Handle kept; the katana ranked 27th of 32 weapons.";
                });

            Register(Gm("gm-katana-studded", "studded-shield", "Longsword", 100, 75, 50))
                .Skill(SkillName.Swords, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-katana in studded and shield. Same build, lighter suit: isolates what armour weight is worth with Parry still live.";
                });
            Register(Gm("gm-katana-leather", "leather", "Longsword", 100, 75, 50))
                .Skill(SkillName.Swords, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-katana in leather, no shield. Pays full weapon damage and cannot Parry, but carries no armour offset at all -- no fatigue, no meditation penalty.";
                });
            Register(Gm("gm-axe", "plate-noshield", "TwoHandedAxe", 100, 75, 50))
                .Skill(SkillName.Swords, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Two-handed axe, Magery for heals. Parry is a dead slot without a shield.";
                });

            Register(Gm("gm-halberd", "plate-noshield", "Halberd", 100, 75, 50))
                .Skill(SkillName.Fencing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Halberd -- a Fencing weapon on this shard -- with Magery for heals. Parry is a dead slot.";
                });

            Register(Gm("gm-macer", "plate-noshield", "WarHammer", 100, 75, 50))
                .Skill(SkillName.Macing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "War hammer, Magery for heals. The strongest weapon measured; Parry is a dead slot.";
                });

            Register(Gm("gm-fencer", "plate", "WarFork", 100, 75, 50))
                .Skill(SkillName.Fencing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "War fork and shield, Magery for heals. The best one-handed weapon measured. Handle kept.";
                });

            // Same chassis as gm-fencer with Poisoning in place of Anatomy and a
            // deadly blade. The kit sweep's strongest build: 0.91 against the old
            // roster. Anatomy is what goes because it only feeds bandages, which
            // the combat-bandaging rule rarely lets finish.
            Register(Gm("gm-poisoner", "plate", "WarFork", 100, 75, 50))
                .Skill(SkillName.Fencing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Healing, 100).Skill(SkillName.Parry, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.Poisoning, 100)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Deadly;
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Deadly war fork and shield, Magery for heals.";
                });

            // -- archers -------------------------------------------------------
            //
            // Wrestling and Alchemy out: a player holding a bow defends with
            // Archery, and Alchemy no longer strengthens potions. Magery and
            // Meditation in, with 25 dexterity moved to intelligence. Studded
            // leather allows half meditation, so unlike on the warriors Meditation
            // is live here. Worth +0.11 on the bow and +0.17 on the heavy crossbow.

            Register(Gm("gm-archer", "studded", "HeavyCrossbow", 100, 75, 50))
                .Skill(SkillName.Archery, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.Meditation, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-archer";
                    t.Notes = "Heavy crossbow in studded leather, Magery and Meditation for sustain.";
                });

            Register(Gm("gm-bowman", "studded", "Bow", 100, 75, 50))
                .Skill(SkillName.Archery, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.Meditation, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-archer";
                    t.Notes = "Bow instead of crossbow: less per shot, more shots.";
                });

            // The 5x mage with two skills left over. Leather, because it is the
            // only suit that does not break Meditation.
            Register(Gm("gm-mage", "leather", "none", 25, 100, 100))
                .Skill(SkillName.Magery, 100).Skill(SkillName.EvalInt, 100)
                .Skill(SkillName.Meditation, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Wrestling, 100).Skill(SkillName.Anatomy, 100)
                .Skill(SkillName.Inscribe, 100)
                .Also(t =>
                {
                    t.Bandages = 100;
                    t.HealPotions = 10;
                    t.CurePotions = 8;
                    t.Reagents = 40;
                    t.DefaultTactic = "duel-mage-legacy";
                    t.Notes = "Pure mage, 25 strength. Glass, and the lowest health bar on the shard.";
                });

            // Same seven skills, strength moved out of Intelligence. Fewer casts,
            // more health -- the trade every mage on a T2A shard argues about.
            Register(Gm("gm-mage-str", "leather", "none", 75, 75, 75))
                .Skill(SkillName.Magery, 100).Skill(SkillName.EvalInt, 100)
                .Skill(SkillName.Meditation, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Wrestling, 100).Skill(SkillName.Anatomy, 100)
                .Skill(SkillName.Inscribe, 100)
                .Also(t =>
                {
                    t.Bandages = 100;
                    t.HealPotions = 10;
                    t.CurePotions = 8;
                    t.Reagents = 40;
                    t.DefaultTactic = "duel-mage-legacy";
                    t.Notes = "Mage with the stat bar spread evenly. More health, less mana.";
                });

            // Healing and Anatomy instead of Inscription and Meditation: the
            // bandage mage. Whether that beats mana regeneration is the point.
            Register(Gm("gm-medmage", "leather", "none", 50, 100, 75))
                .Skill(SkillName.Magery, 100).Skill(SkillName.EvalInt, 100)
                .Skill(SkillName.Meditation, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Wrestling, 100).Skill(SkillName.Anatomy, 100)
                .Skill(SkillName.Healing, 100)
                .Also(t =>
                {
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 10;
                    t.Reagents = 40;
                    t.DefaultTactic = "duel-mage-legacy";
                    t.Notes = "Mage that bandages. Anatomy and Wrestling also enable the stun punch.";
                });

            // Plate on a caster. No Meditation -- it does nothing in metal -- so
            // the points go into a weapon skill and the mage fights in melee.
            //
            // A war hammer rather than the katana it carried: the katana ranked
            // 27th of 32 weapons, and this build has no Parry, so a one-handed
            // weapon's shield would never roll anyway. Every row this build posted
            // before LabSide learned to re-equip after a cast was measured with the
            // weapon in its backpack after the first nuke.
            Register(Gm("gm-tankmage", "plate-noshield", "WarHammer", 100, 75, 50))
                .Skill(SkillName.Magery, 100).Skill(SkillName.EvalInt, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Macing, 100)
                .Skill(SkillName.Tactics, 100).Skill(SkillName.Anatomy, 100)
                .Skill(SkillName.Healing, 100)
                .Also(t =>
                {
                    t.Bandages = Bulk;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-tankmage";
                    t.Notes = "Plate-wearing caster. No Meditation, so mana is a hard budget.";
                });

            // Alchemy buys nothing but the potions themselves: since
            // Custom/Ruleset/ThrownPotions.cs the thrower's skill adds no damage,
            // which is the T2A rule. What the build still has is a projectile
            // that ignores armour entirely.
            Register(Gm("gm-alchy", "leather", "none", 50, 100, 75))
                .Skill(SkillName.Alchemy, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.EvalInt, 100).Skill(SkillName.Meditation, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Wrestling, 100)
                .Skill(SkillName.Anatomy, 100)
                .Also(t =>
                {
                    t.Bandages = 100;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.ExplosionPotions = 20;
                    t.Reagents = 30;
                    t.DefaultTactic = "duel-alchy";
                    t.Notes = "Explosion potions. Damage is fixed by the bottle and bypasses armour.";
                });

            // The same alchemist with his hands full. Exists to measure the
            // free-hand rule on thrown potions (Config/Ruleset.cfg,
            // ThrowRequiresFreeHand): identical in every respect to gm-alchy
            // except that he is holding a war hammer, so every throw costs him a
            // disarm and a re-arm. He swings at zero Macing, so the hammer is a
            // liability rather than a second option -- which is the point. This
            // is the cost of carrying purples as a warrior.
            Register(Gm("gm-alchy-armed", "leather", "WarHammer", 50, 100, 75))
                .Skill(SkillName.Alchemy, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.EvalInt, 100).Skill(SkillName.Meditation, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Wrestling, 100)
                .Skill(SkillName.Anatomy, 100)
                .Also(t =>
                {
                    t.Bandages = 100;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.ExplosionPotions = 20;
                    t.Reagents = 30;
                    t.DefaultTactic = "duel-alchy";
                    t.Notes = "gm-alchy with a weapon in hand: must disarm to throw.";
                });

            // The first of the borrowed-skill builds. Spends 300 of its 700 points
            // on a creature that brings several hundred of its own.
            Register(Gm("gm-tamer", "leather", "none", 50, 75, 100))
                .Skill(SkillName.AnimalTaming, 100).Skill(SkillName.AnimalLore, 100)
                .Skill(SkillName.Veterinary, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.EvalInt, 100).Skill(SkillName.Meditation, 100)
                .Skill(SkillName.MagicResist, 100)
                .Also(t =>
                {
                    t.Bandages = 100;
                    t.HealPotions = 10;
                    t.CurePotions = 8;
                    t.Reagents = 40;
                    t.DefaultTactic = "duel-tamer";
                    t.Notes = "Tamer. Fields a pet whose own skills are not paid for from the 700.";
                });

            // The second. Provocation borrows a monster outright.
            Register(Gm("gm-bard", "leather", "none", 50, 100, 75))
                .Skill(SkillName.Musicianship, 100).Skill(SkillName.Provocation, 100)
                .Skill(SkillName.Discordance, 100).Skill(SkillName.Peacemaking, 100)
                .Skill(SkillName.Magery, 100).Skill(SkillName.Meditation, 100)
                .Skill(SkillName.MagicResist, 100)
                .Also(t =>
                {
                    t.Bandages = 100;
                    t.HealPotions = 10;
                    t.CurePotions = 8;
                    t.Reagents = 40;
                    t.DefaultTactic = "duel-bard";
                    t.Notes = "Bard. Provoke turns a nearby monster into a weapon that costs no points.";
                });

            // Pure defence and nothing else, as a control: if this build cannot be
            // killed by anything, the sustain numbers are the problem, not the
            // damage numbers.
            Register(Gm("gm-turtle", "plate", "none", 100, 100, 25))
                .Skill(SkillName.Healing, 100).Skill(SkillName.Anatomy, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Parry, 100)
                .Skill(SkillName.Wrestling, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Meditation, 100)
                .Also(t =>
                {
                    t.Bandages = 250;
                    t.HealPotions = 25;
                    t.CurePotions = 15;
                    t.TotalRefreshPotions = 10;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Maximum sustain, bare hands. Control for whether anything can out-damage healing.";
                });
        }

        // -- fresh characters ------------------------------------------------
        //
        // 400 points, 80 to a skill, at most eight skills: exactly what the
        // character-creation gump in Custom/CharGen will hand out. Four hundred
        // points is a lot more than stock ServUO gives, so how far short of a
        // capped character it leaves you is a real question rather than a
        // rhetorical one.

        // -- over and under the cap ------------------------------------------
        //
        // What is the seven hundred point cap actually worth? Not a rhetorical
        // question: the answer decides whether the cap is the thing holding the
        // shard together or a number that stopped mattering.
        //
        // Two directions. Upward, builds spending 800 and 900 points, to price the
        // marginal point past the cap. Downward, the same winning build with its
        // dead points removed -- because gm-fencer carries 100 Wrestling it never
        // uses while holding a kryss, which means the best build in the class
        // table is really a 600 point build and there is a hundred points of
        // headroom inside the existing cap that nobody is spending.
        //
        // If 800 points beats 700 by a wide margin, the cap is load-bearing and
        // every borrowed-skill system is a hole in it. If it barely moves, the cap
        // is not the binding constraint and the dead-point slack matters more.

        private static LabTemplate OverCap(string name, int budget, string suit, string weapon,
            int str, int dex, int intel)
        {
            return new LabTemplate(name)
            {
                Str = str,
                Dex = dex,
                Int = intel,
                Suit = suit,
                WeaponName = weapon,
                PointBudget = budget,
                MaxPerSkillPoints = GmPerSkill,
                StatBudget = GmStats,
                MaxStat = GmPerSkill,
            };
        }

        private static void RegisterOverCap()
        {
            // gm-fencer with its dead Wrestling removed. Six skills, 600 points,
            // and nothing else changed -- the control that prices the slack.
            Register(OverCap("cap-600", 600, "plate", "Kryss", 100, 100, 25))
                .Skill(SkillName.Fencing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Also(t =>
                {
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-fencer minus the Wrestling it never uses. 600 points, same fight.";
                });

            // The same six, plus Poisoning and Alchemy: 800 points, and both of the
            // additions do something a kryss fighter can use.
            Register(OverCap("cap-800", 800, "plate", "Kryss", 100, 100, 25))
                .Skill(SkillName.Fencing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Poisoning, 100).Skill(SkillName.Alchemy, 100)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Deadly;
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "800 points: a capped fencer plus poison and stronger potions.";
                });

            // 900, with Magery and Evaluating Intelligence on top of a full
            // warrior. Every point is in something that fires in a duel.
            Register(OverCap("cap-900", 900, "plate", "Kryss", 100, 75, 50))
                .Skill(SkillName.Fencing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Poisoning, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.EvalInt, 100)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Deadly;
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-tankmage";
                    t.Notes = "900 points: full warrior plus a real spellbook. Nothing idle.";
                });
        }

        private static void RegisterNoobs()
        {
            Register(Noob("noob-swords", "studded-shield", "Katana", 70, 55, 25))
                .Skill(SkillName.Swords, 80).Skill(SkillName.Tactics, 80)
                .Skill(SkillName.Anatomy, 80).Skill(SkillName.Healing, 80)
                .Skill(SkillName.MagicResist, 80)
                .Also(t =>
                {
                    t.Bandages = 80;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Five skills at 80. The obvious first melee character.";
                });

            Register(Noob("noob-halberd", "studded", "Halberd", 80, 45, 25))
                .Skill(SkillName.Fencing, 80).Skill(SkillName.Tactics, 80)
                .Skill(SkillName.Anatomy, 80).Skill(SkillName.Healing, 80)
                .Skill(SkillName.Parry, 80)
                .Also(t =>
                {
                    t.Bandages = 80;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "All damage, no resist. What a gang member actually wants to be.";
                });

            Register(Noob("noob-mage", "leather", "none", 30, 45, 75))
                .Skill(SkillName.Magery, 80).Skill(SkillName.EvalInt, 80)
                .Skill(SkillName.Meditation, 80).Skill(SkillName.MagicResist, 80)
                .Skill(SkillName.Wrestling, 80)
                .Also(t =>
                {
                    t.Bandages = 60;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.Reagents = 30;
                    t.DefaultTactic = "duel-mage-legacy";
                    t.Notes = "Eighty Magery reaches sixth circle. Energy bolt, not flamestrike.";
                });

            Register(Noob("noob-archer", "studded", "Crossbow", 60, 65, 25))
                .Skill(SkillName.Archery, 80).Skill(SkillName.Tactics, 80)
                .Skill(SkillName.Anatomy, 80).Skill(SkillName.Healing, 80)
                .Skill(SkillName.MagicResist, 80)
                .Also(t =>
                {
                    t.Bandages = 80;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.DefaultTactic = "duel-archer";
                    t.Notes = "Crossbow. Range is the one advantage that does not need skill.";
                });

            // Poison used to be the cheapest way for an unskilled character to
            // matter, because the flat delivery roll ignored how hard the blow
            // landed. Now that it scales with damage dealt, this row measures
            // whether a weak swing can still carry venom.
            Register(Noob("noob-poison", "studded-shield", "Kryss", 70, 55, 25))
                .Skill(SkillName.Swords, 80).Skill(SkillName.Tactics, 80)
                .Skill(SkillName.Anatomy, 80).Skill(SkillName.Poisoning, 80)
                .Skill(SkillName.Healing, 80)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Greater;
                    t.Bandages = 80;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Poisoned kryss at 80 Poisoning. Greater, so 14 charges.";
                });

            // Same idea, no weapon skill at all: the potion does the work.
            Register(Noob("noob-alchy", "leather", "none", 40, 45, 65))
                .Skill(SkillName.Alchemy, 80).Skill(SkillName.Magery, 80)
                .Skill(SkillName.EvalInt, 80).Skill(SkillName.Wrestling, 80)
                .Skill(SkillName.MagicResist, 80)
                .Also(t =>
                {
                    t.Bandages = 60;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.ExplosionPotions = 20;
                    t.Reagents = 20;
                    t.DefaultTactic = "duel-alchy";
                    t.Notes = "Explosion potions. The one attack whose damage barely depends on the thrower.";
                });

            // Eight skills at fifty. The build the gump invites you to make, and
            // almost certainly a trap.
            Register(Noob("noob-spread", "studded-shield", "Katana", 70, 55, 25))
                .Skill(SkillName.Swords, 50).Skill(SkillName.Tactics, 50)
                .Skill(SkillName.Anatomy, 50).Skill(SkillName.Healing, 50)
                .Skill(SkillName.MagicResist, 50).Skill(SkillName.Parry, 50)
                .Skill(SkillName.Magery, 50).Skill(SkillName.Wrestling, 50)
                .Also(t =>
                {
                    t.Bandages = 80;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.Reagents = 20;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Eight skills at 50, the maximum spread. Tests whether breadth is punished.";
                });

            // Day one, before any stat gain. Eighty stat points cannot carry
            // plate, which is itself the finding.
            Register(Noob("fresh-swords", "leather", "Katana", 40, 25, 15))
                .Skill(SkillName.Swords, 80).Skill(SkillName.Tactics, 80)
                .Skill(SkillName.Anatomy, 80).Skill(SkillName.Healing, 80)
                .Skill(SkillName.MagicResist, 80)
                .Also(t =>
                {
                    t.StatBudget = FreshStats;
                    t.Bandages = 40;
                    t.HealPotions = 4;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "Straight out of creation: 400 skill points, 80 stat points, leather.";
                });
        }

        // -- ages under a growing pan-skill cap -------------------------------
        //
        // UO-Blackrock docs/03-skill-budget.md. The total skill cap stops being a
        // fixed 700 and grows with a character's active age, weighted by the
        // square of each skill: a skill at v costs v*v/100 units, so 100 costs
        // 100 and 50 costs 25. 300 units at creation, 500 at one year, 700 at two,
        // 1100 at four.
        //
        // What these answer is axiom 3's question: can fresh characters still take
        // older ones. Each defender keeps one chassis across all three ages, so the
        // budget is the only thing that differs -- gm-poisoner and gm-macer are the
        // two-year rows. Gangs come under three creation rules: today's 400 linear
        // points (noob-*), 300 square units (sq-noob-*, one skill trimmed to 66),
        // and 300 linear points (lin-noob-*, a whole skill gone).
        //
        // PointBudget stays linear, because that is what Validate checks. Each
        // template's square units are in its Notes.

        private static LabTemplate Aged(string name, int linearBudget, int perSkill, int stats,
            string suit, string weapon, int str, int dex, int intel)
        {
            return new LabTemplate(name)
            {
                Str = str,
                Dex = dex,
                Int = intel,
                Suit = suit,
                WeaponName = weapon,
                PointBudget = linearBudget,
                MaxPerSkillPoints = perSkill,
                StatBudget = stats,
                MaxStat = GmPerSkill,
            };
        }

        private static void RegisterAged()
        {
            // -- one year: 500 units --------------------------------------------
            //
            // Seven skills at 84-85: 3 x 85^2 + 4 x 84^2 = 499.0 units, 591 linear.
            // The per-skill calendar clock would allow about 96 by now from an
            // 80 start, so it is the pan-skill cap that binds at one year.

            Register(Aged("yr1-poisoner", 591, GmPerSkill, GmStats, "plate", "WarFork", 100, 75, 50))
                .Skill(SkillName.Fencing, 85).Skill(SkillName.Tactics, 85)
                .Skill(SkillName.Healing, 85).Skill(SkillName.Parry, 84)
                .Skill(SkillName.MagicResist, 84).Skill(SkillName.Magery, 84)
                .Skill(SkillName.Poisoning, 84)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Greater;
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-poisoner at one year: 499 square units. Greater poison, not deadly, at 84 Poisoning.";
                });

            Register(Aged("yr1-macer", 591, GmPerSkill, GmStats, "plate-noshield", "WarHammer", 100, 75, 50))
                .Skill(SkillName.Macing, 85).Skill(SkillName.Tactics, 85)
                .Skill(SkillName.Healing, 85).Skill(SkillName.Anatomy, 84)
                .Skill(SkillName.Parry, 84).Skill(SkillName.MagicResist, 84)
                .Skill(SkillName.Magery, 84)
                .Also(t =>
                {
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-macer at one year: 499 square units.";
                });

            // -- front-loaded growth: 300 + 800(1 - 2^-t), floored at 100 a year ----
            //
            // 400 units in the first year and 200 in the second. The budget runs
            // ahead of the per-skill clock early, so from about nine months it is
            // the clock that decides how high a warrior's skills are. These two
            // rows are what that curve lets a warrior hold: four core skills
            // started at 80 and three support skills started at 66.
            //
            // Six months: 534 units allowed. 4 x 90, 2 x 84, 1 x 83 = 534.0 units,
            // 611 linear, with the clock allowing 90 on the core skills.
            // One year: 700 allowed, and the clock binds at 96 core / 92 support.
            // 4 x 96 + 3 x 92 = 622.6 units, 660 linear.

            Register(Aged("yr6m-poisoner", 611, GmPerSkill, GmStats, "plate", "WarFork", 100, 75, 50))
                .Skill(SkillName.Fencing, 90).Skill(SkillName.Tactics, 90)
                .Skill(SkillName.Healing, 90).Skill(SkillName.Poisoning, 90)
                .Skill(SkillName.Parry, 84).Skill(SkillName.MagicResist, 84)
                .Skill(SkillName.Magery, 83)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Greater;
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-poisoner at six months on the front-loaded curve: 534 square units.";
                });

            Register(Aged("yr1c-poisoner", 660, GmPerSkill, GmStats, "plate", "WarFork", 100, 75, 50))
                .Skill(SkillName.Fencing, 96).Skill(SkillName.Tactics, 96)
                .Skill(SkillName.Healing, 96).Skill(SkillName.Poisoning, 96)
                .Skill(SkillName.Parry, 92).Skill(SkillName.MagicResist, 92)
                .Skill(SkillName.Magery, 92)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Deadly;
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-poisoner at one year on the front-loaded curve: clock-bound, 622.6 square units.";
                });

            Register(Aged("yr6m-macer", 611, GmPerSkill, GmStats, "plate-noshield", "WarHammer", 100, 75, 50))
                .Skill(SkillName.Macing, 90).Skill(SkillName.Tactics, 90)
                .Skill(SkillName.Healing, 90).Skill(SkillName.Anatomy, 90)
                .Skill(SkillName.Parry, 84).Skill(SkillName.MagicResist, 84)
                .Skill(SkillName.Magery, 83)
                .Also(t =>
                {
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-macer at six months on the front-loaded curve: 534 square units.";
                });

            Register(Aged("yr1c-macer", 660, GmPerSkill, GmStats, "plate-noshield", "WarHammer", 100, 75, 50))
                .Skill(SkillName.Macing, 96).Skill(SkillName.Tactics, 96)
                .Skill(SkillName.Healing, 96).Skill(SkillName.Anatomy, 96)
                .Skill(SkillName.Parry, 92).Skill(SkillName.MagicResist, 92)
                .Skill(SkillName.Magery, 92)
                .Also(t =>
                {
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-macer at one year on the front-loaded curve: clock-bound, 622.6 square units.";
                });

            // -- four years: 1100 units -------------------------------------------
            //
            // The two-year build plus four more grandmaster skills: whatever a
            // warrior of that chassis could plausibly use, dead or alive. Whether
            // breadth past seven buys anything in a fight is the point.

            Register(Aged("yr4-poisoner", 1100, GmPerSkill, GmStats, "plate", "WarFork", 100, 75, 50))
                .Skill(SkillName.Fencing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Healing, 100).Skill(SkillName.Parry, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.Poisoning, 100).Skill(SkillName.Anatomy, 100)
                .Skill(SkillName.EvalInt, 100).Skill(SkillName.Meditation, 100)
                .Skill(SkillName.Wrestling, 100)
                .Also(t =>
                {
                    t.WeaponPoison = Poison.Deadly;
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-poisoner at four years: 1100 units, adding Anatomy, EvalInt, Meditation, Wrestling.";
                });

            Register(Aged("yr4-macer", 1100, GmPerSkill, GmStats, "plate-noshield", "WarHammer", 100, 75, 50))
                .Skill(SkillName.Macing, 100).Skill(SkillName.Tactics, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Parry, 100).Skill(SkillName.MagicResist, 100)
                .Skill(SkillName.Magery, 100).Skill(SkillName.EvalInt, 100)
                .Skill(SkillName.Meditation, 100).Skill(SkillName.Wrestling, 100)
                .Skill(SkillName.ArmsLore, 100)
                .Also(t =>
                {
                    t.Bandages = 150;
                    t.HealPotions = 15;
                    t.CurePotions = 8;
                    t.TotalRefreshPotions = 8;
                    t.Reagents = 25;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "gm-macer at four years: 1100 units, adding EvalInt, Meditation, Wrestling, Arms Lore.";
                });

            // The one archetype whose extra breadth can plausibly fire in the same
            // fight: a caster-tamer who also bandages and wrestles. If a growing
            // budget breaks axiom 3 anywhere, it is here, because pets already field
            // points the budget never paid for (Custom/Combat/PVP-FINDINGS.md, s.4).
            Register(Aged("yr4-tamer", 1100, GmPerSkill, GmStats, "leather", "none", 50, 75, 100))
                .Skill(SkillName.AnimalTaming, 100).Skill(SkillName.AnimalLore, 100)
                .Skill(SkillName.Veterinary, 100).Skill(SkillName.Magery, 100)
                .Skill(SkillName.EvalInt, 100).Skill(SkillName.Meditation, 100)
                .Skill(SkillName.MagicResist, 100).Skill(SkillName.Wrestling, 100)
                .Skill(SkillName.Anatomy, 100).Skill(SkillName.Healing, 100)
                .Skill(SkillName.Inscribe, 100)
                .Also(t =>
                {
                    t.Bandages = 100;
                    t.HealPotions = 10;
                    t.CurePotions = 8;
                    t.Reagents = 40;
                    t.DefaultTactic = "duel-tamer";
                    t.Notes = "gm-tamer at four years: 1100 units, adding Wrestling, Anatomy, Healing, Inscription.";
                });

            // -- creation under the alternatives ----------------------------------

            Register(Aged("sq-noob-swords", 386, NoobPerSkill, NoobStats, "studded-shield", "Katana", 70, 55, 25))
                .Skill(SkillName.Swords, 80).Skill(SkillName.Tactics, 80)
                .Skill(SkillName.Anatomy, 66).Skill(SkillName.Healing, 80)
                .Skill(SkillName.MagicResist, 80)
                .Also(t =>
                {
                    t.MaxSkillsUsed = NoobSkills;
                    t.Bandages = 80;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "noob-swords under 300 square units (299.6): Anatomy trimmed to 66.";
                });

            Register(Aged("sq-noob-mage", 386, NoobPerSkill, NoobStats, "leather", "none", 30, 45, 75))
                .Skill(SkillName.Magery, 80).Skill(SkillName.EvalInt, 80)
                .Skill(SkillName.Meditation, 80).Skill(SkillName.MagicResist, 80)
                .Skill(SkillName.Wrestling, 66)
                .Also(t =>
                {
                    t.MaxSkillsUsed = NoobSkills;
                    t.Bandages = 60;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.Reagents = 30;
                    t.DefaultTactic = "duel-mage-legacy";
                    t.Notes = "noob-mage under 300 square units (299.6): Wrestling trimmed to 66.";
                });

            Register(Aged("lin-noob-swords", 300, NoobPerSkill, NoobStats, "studded-shield", "Katana", 70, 55, 25))
                .Skill(SkillName.Swords, 80).Skill(SkillName.Tactics, 80)
                .Skill(SkillName.Healing, 80).Skill(SkillName.MagicResist, 60)
                .Also(t =>
                {
                    t.MaxSkillsUsed = NoobSkills;
                    t.Bandages = 80;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.DefaultTactic = "duel-melee";
                    t.Notes = "noob-swords under 300 linear points: no Anatomy, Resist 60 (228 square units).";
                });

            Register(Aged("lin-noob-mage", 300, NoobPerSkill, NoobStats, "leather", "none", 30, 45, 75))
                .Skill(SkillName.Magery, 80).Skill(SkillName.EvalInt, 80)
                .Skill(SkillName.Meditation, 70).Skill(SkillName.MagicResist, 70)
                .Also(t =>
                {
                    t.MaxSkillsUsed = NoobSkills;
                    t.Bandages = 60;
                    t.HealPotions = 8;
                    t.CurePotions = 4;
                    t.Reagents = 30;
                    t.DefaultTactic = "duel-mage-legacy";
                    t.Notes = "noob-mage under 300 linear points: no Wrestling, Meditation and Resist 70 (226 square units).";
                });
        }
    }

    /// <summary>
    /// Lets a template chain its non-skill fields after the skill list, so a build
    /// reads as one statement instead of a constructor split around it.
    /// </summary>
    public static class LabTemplateExtensions
    {
        public static LabTemplate Also(this LabTemplate t, Action<LabTemplate> f)
        {
            f(t);

            // The budget was checked at registration, before this ran. Anything
            // changed in here -- a suit, a weapon, a stat budget override -- has to
            // be rechecked or the guard has a hole in it exactly where the
            // interesting templates are.
            t.Validate();

            return t;
        }
    }
}
