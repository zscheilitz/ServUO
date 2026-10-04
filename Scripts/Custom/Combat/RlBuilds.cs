using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

using Server.Items;

namespace Server.Custom.Combat
{
    /// <summary>
    /// One random player body: what it knows, what it is, what it carries.
    /// </summary>
    public sealed class RlBuild
    {
        public readonly string Kind;
        public string Archetype;
        public SkillName WeaponSkill;
        public readonly Dictionary<SkillName, double> Skills = new Dictionary<SkillName, double>();
        public int Str, Dex, Int;

        // What the dice asked for, then what the bell managed (a suit the
        // strength could not carry steps down; a weapon that would not go on
        // stays off).
        public string Weapon;
        public string Suit;
        public int Bandages, Heal, Cure, Refresh, Explosion, Reagents;

        public RlBuild(string kind)
        {
            Kind = kind;
        }

        /// <summary>"dexxer-swords", "archer", "mage", "tankmage-fencing": the archetype and the weapon skill.</summary>
        public string Label
        {
            get
            {
                return WeaponSkill == SkillName.Wrestling || WeaponSkill == SkillName.Archery
                    ? Archetype
                    : Archetype + "-" + WeaponSkill.ToString().ToLowerInvariant();
            }
        }

        public double SkillTotal
        {
            get
            {
                double t = 0.0;
                foreach (var v in Skills.Values) t += v;
                return t;
            }
        }

        public string DescribeSkills()
        {
            var sb = new StringBuilder();

            foreach (var kvp in Skills)
            {
                sb.Append(sb.Length > 0 ? ";" : "").Append(kvp.Key).Append(':').Append(kvp.Value.ToString("0", CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// Random player builds and loadouts, reasonably constrained.
    ///
    /// The eighteen fixed bodies are the builds somebody chose; a player is
    /// whatever they chose, and a policy meant to drive a player's body on
    /// autopilot, or to fight a hundred of them, has to have met the
    /// distribution. So a body of template random-7gm or random-700 is
    /// rolled here at the bell: an archetype (dexxer, archer, mage, tank
    /// mage), the skills the archetype cannot do without, the rest drawn
    /// from what that kind of character actually takes, stats to match, a
    /// weapon of the weapon skill, a suit the strength can carry, a belt.
    /// Nothing a player could not be: seven skills at GM for the first
    /// kind, seven hundred points weighted over seven to nine skills for the
    /// second, 225 stat points with none over a hundred, T2A craftables.
    /// And nothing the policy cannot see: every skill drawn is in the
    /// observation, and so is the kit.
    ///
    /// The mechanism is the open build's (RlVariants.Whole, RlAgent.Outfit):
    /// the template arrives with its 700 points unspent and the dice spend
    /// them where the policy would have, before the window, so the policy
    /// meets a body it did not choose -- which is the point.
    /// </summary>
    public static class RlBuilds
    {
        public const string SevenGm = "random-7gm";
        public const string Weighted = "random-700";

        public static bool IsRandom(LabTemplate t)
        {
            return t != null && t.Name.StartsWith("random-", StringComparison.OrdinalIgnoreCase);
        }

        public static string KindOf(LabTemplate t)
        {
            return t != null && t.Name.Equals(SevenGm, StringComparison.OrdinalIgnoreCase) ? "7gm" : "700";
        }

        private static readonly SkillName[] Melee = { SkillName.Fencing, SkillName.Swords, SkillName.Macing };

        // LabGear's names, by the skill this shard swings them with: polearms
        // and spears are Fencing, axes and the kryss are Swords, the war axe
        // and the staves are Macing.
        private static readonly string[] FencingWeapons = { "Halberd", "Bardiche", "WarFork", "Spear", "ShortSpear", "Pitchfork" };
        private static readonly string[] SwordsWeapons =
        {
            "Katana", "Longsword", "VikingSword", "Broadsword", "Scimitar", "Cutlass",
            "TwoHandedAxe", "ExecutionersAxe", "LargeBattleAxe", "BattleAxe", "DoubleAxe", "Axe", "Kryss",
        };
        private static readonly string[] MacingWeapons =
        {
            "WarHammer", "WarMace", "Maul", "Mace", "HammerPick", "WarAxe", "QuarterStaff", "BlackStaff", "GnarledStaff",
        };
        private static readonly string[] ArcheryWeapons = { "Bow", "Crossbow", "HeavyCrossbow" };

        public static RlBuild Roll(string kind)
        {
            var b = new RlBuild(kind);
            int r = Utility.Random(100);

            b.Archetype = r < 40 ? "dexxer" : r < 55 ? "archer" : r < 85 ? "mage" : "tankmage";

            var core = new List<SkillName>();
            var pool = new List<SkillName>();

            switch (b.Archetype)
            {
                case "dexxer":
                    b.WeaponSkill = Melee[Utility.Random(Melee.Length)];
                    core.AddRange(new[] { b.WeaponSkill, SkillName.Tactics, SkillName.Anatomy, SkillName.Healing, SkillName.MagicResist });
                    pool.AddRange(new[] { SkillName.Parry, SkillName.Magery, SkillName.Poisoning, SkillName.Alchemy });
                    break;

                case "archer":
                    b.WeaponSkill = SkillName.Archery;
                    core.AddRange(new[] { SkillName.Archery, SkillName.Tactics, SkillName.Anatomy, SkillName.Healing, SkillName.MagicResist });
                    pool.AddRange(new[] { SkillName.Magery, SkillName.Alchemy, SkillName.Wrestling, SkillName.Inscribe, SkillName.Poisoning });
                    break;

                case "mage":
                    b.WeaponSkill = SkillName.Wrestling;
                    core.AddRange(new[] { SkillName.Magery, SkillName.EvalInt, SkillName.Meditation, SkillName.MagicResist, SkillName.Wrestling });
                    pool.AddRange(new[] { SkillName.Anatomy, SkillName.Healing, SkillName.Inscribe, SkillName.Poisoning, SkillName.Alchemy, SkillName.Tactics });
                    break;

                default:
                    b.WeaponSkill = Melee[Utility.Random(Melee.Length)];
                    core.AddRange(new[] { b.WeaponSkill, SkillName.Tactics, SkillName.Magery, SkillName.MagicResist });
                    pool.AddRange(new[] { SkillName.EvalInt, SkillName.Meditation, SkillName.Anatomy, SkillName.Healing, SkillName.Parry, SkillName.Inscribe });
                    break;
            }

            Shuffle(pool);

            if (kind == "7gm")
            {
                foreach (var c in core)
                {
                    b.Skills[c] = 100.0;
                }

                for (int i = 0; i < pool.Count && b.Skills.Count < 7; ++i)
                {
                    b.Skills[pool[i]] = 100.0;
                }
            }
            else
            {
                SpendWeighted(b, core, pool);
            }

            RollStats(b);
            RollKit(b);

            return b;
        }

        /// <summary>
        /// Seven hundred points over seven to nine skills: the core at ninety
        /// or a hundred, the rest spread in tens over two to four more, none
        /// under thirty, none over a hundred.
        /// </summary>
        private static void SpendWeighted(RlBuild b, List<SkillName> core, List<SkillName> pool)
        {
            int rest = LabTemplate.GmBudget;

            foreach (var c in core)
            {
                double v = Utility.RandomDouble() < 0.35 ? 90.0 : 100.0;
                b.Skills[c] = v;
                rest -= (int)v;
            }

            int k = Math.Min(pool.Count, Utility.RandomMinMax(2, 4));

            while (k * 100 < rest && k < pool.Count) ++k;
            while (k > 1 && rest < 30 * k) --k;

            var extras = pool.GetRange(0, k);

            foreach (var e in extras)
            {
                b.Skills[e] = 30.0;
                rest -= 30;
            }

            while (rest > 0)
            {
                var open = new List<SkillName>();

                foreach (var e in extras)
                {
                    if (b.Skills[e] < 100.0) open.Add(e);
                }

                if (open.Count == 0)
                {
                    // Everything drawn is at the cap: top up a ninety.
                    foreach (var c in core)
                    {
                        if (b.Skills[c] < 100.0) { open.Add(c); break; }
                    }
                }

                if (open.Count == 0)
                {
                    break;
                }

                b.Skills[open[Utility.Random(open.Count)]] += 10.0;
                rest -= 10;
            }
        }

        /// <summary>225 points, in fives, the archetype's way round, none over a hundred, none under 25.</summary>
        private static void RollStats(RlBuild b)
        {
            switch (b.Archetype)
            {
                case "dexxer":
                    b.Str = Step(85, 100); b.Dex = Step(80, 100); b.Int = LabTemplate.GmStats - b.Str - b.Dex;
                    break;
                case "archer":
                    b.Dex = Step(90, 100); b.Str = Step(70, 100); b.Int = LabTemplate.GmStats - b.Str - b.Dex;
                    break;
                case "mage":
                    b.Int = Step(90, 100); b.Str = Step(40, 100); b.Dex = LabTemplate.GmStats - b.Str - b.Int;
                    break;
                default:
                    b.Str = Step(90, 100); b.Int = Step(70, 100); b.Dex = LabTemplate.GmStats - b.Str - b.Int;
                    break;
            }
        }

        private static int Step(int lo, int hi)
        {
            return lo + 5 * Utility.Random((hi - lo) / 5 + 1);
        }

        private static void RollKit(RlBuild b)
        {
            string[] weapons = b.WeaponSkill == SkillName.Fencing ? FencingWeapons
                             : b.WeaponSkill == SkillName.Swords ? SwordsWeapons
                             : b.WeaponSkill == SkillName.Macing ? MacingWeapons
                             : b.WeaponSkill == SkillName.Archery ? ArcheryWeapons : null;

            bool parry = b.Skills.ContainsKey(SkillName.Parry) && b.Skills[SkillName.Parry] > 0.0;

            if (weapons != null)
            {
                // A body that bought Parry wants a hand free for the shield.
                var pick = new List<string>();

                foreach (var w in weapons)
                {
                    if (!parry || OneHanded(w)) pick.Add(w);
                }

                if (pick.Count == 0) pick.AddRange(weapons);

                b.Weapon = pick[Utility.Random(pick.Count)];
            }

            bool shield = parry && b.Weapon != null && OneHanded(b.Weapon);
            int r = Utility.Random(100);

            switch (b.Archetype)
            {
                case "dexxer":
                case "tankmage":
                    if (b.Str >= 60)
                    {
                        b.Suit = r < 55 ? (shield ? "plate" : "plate-noshield") : r < 75 ? "chain" : r < 90 ? "ring" : (shield ? "studded-shield" : "studded");
                    }
                    else if (b.Str >= 40)
                    {
                        b.Suit = r < 50 ? "ring" : (shield ? "studded-shield" : "studded");
                    }
                    else
                    {
                        b.Suit = r < 60 ? (shield ? "studded-shield" : "studded") : (shield ? "leather-shield" : "leather");
                    }
                    break;

                case "archer":
                    b.Suit = r < 60 ? "studded" : r < 85 ? "ring" : "leather";
                    break;

                default:
                    b.Suit = r < 85 ? "leather" : "studded";
                    break;
            }

            bool healer = b.Skills.ContainsKey(SkillName.Healing) && b.Skills[SkillName.Healing] > 0.0;
            bool caster = b.Skills.ContainsKey(SkillName.Magery) && b.Skills[SkillName.Magery] > 0.0;

            if (b.Archetype == "mage")
            {
                b.Bandages = healer ? Utility.RandomMinMax(30, 100) : 0;
                b.Heal = Utility.RandomMinMax(2, 10);
                b.Cure = Utility.RandomMinMax(2, 8);
                b.Refresh = Utility.RandomMinMax(0, 4);
                b.Explosion = Utility.RandomDouble() < 0.4 ? Utility.RandomMinMax(5, 20) : 0;
            }
            else
            {
                b.Bandages = healer ? Utility.RandomMinMax(40, 150) : Utility.RandomMinMax(0, 20);
                b.Heal = Utility.RandomMinMax(3, 15);
                b.Cure = Utility.RandomMinMax(2, 10);
                b.Refresh = Utility.RandomMinMax(2, 10);
                b.Explosion = Utility.RandomDouble() < 0.3 ? Utility.RandomMinMax(3, 12) : 0;
            }

            b.Reagents = caster ? Utility.RandomMinMax(20, 60) : 0;
        }

        private static readonly Dictionary<string, bool> m_OneHanded = new Dictionary<string, bool>();

        private static bool OneHanded(string weapon)
        {
            bool one;

            if (m_OneHanded.TryGetValue(weapon, out one))
            {
                return one;
            }

            var w = LabGear.BuildWeapon(weapon);
            one = w != null && w.Layer != Layer.TwoHanded;

            if (w != null) w.Delete();

            m_OneHanded[weapon] = one;
            return one;
        }

        private static void Shuffle(List<SkillName> list)
        {
            for (int i = list.Count - 1; i > 0; --i)
            {
                int j = Utility.Random(i + 1);
                var t = list[i]; list[i] = list[j]; list[j] = t;
            }
        }

        /// <summary>The build's skills onto the bot, everything else at zero, as LabTemplate.Apply leaves them.</summary>
        public static void ApplySkills(RlBuild b, LabBot bot)
        {
            foreach (var kvp in b.Skills)
            {
                var sk = bot.Skills[kvp.Key];

                if (sk.Cap < LabTemplate.GmPerSkill)
                {
                    sk.Cap = LabTemplate.GmPerSkill;
                }

                sk.Base = kvp.Value;
                sk.SetLockNoRelay(SkillLock.Locked);
            }
        }

        public static void ApplyStats(RlBuild b, LabBot bot)
        {
            bot.RawStr = b.Str;
            bot.RawDex = b.Dex;
            bot.RawInt = b.Int;
            bot.Hits = bot.HitsMax;
            bot.Mana = bot.ManaMax;
            bot.Stam = bot.StamMax;
        }
    }
}
