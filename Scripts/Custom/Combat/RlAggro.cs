using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Server.Mobiles;
using Server.Regions;

namespace Server.Custom.Combat
{
    public enum TribeRole
    {
        /// <summary>A monster: everything not its kin is fair game, and it goes looking.</summary>
        Hostile,

        /// <summary>An animal that hunts: set to look for prey (FightMode.Closest) rather than wait to be hit.</summary>
        Predator,

        /// <summary>An animal that is hunted: on a side of its own so the rest can see it as one, never the aggressor.</summary>
        Prey,
    }

    /// <summary>A kind of creature the world sorts into a side: a name, a role, the types, the team it is put on.</summary>
    public sealed class Tribe
    {
        public string Name { get; private set; }
        public TribeRole Role { get; private set; }
        public int Team { get; internal set; }
        public readonly List<Type> Types = new List<Type>();

        /// <summary>Creatures found on the last sweep, for the status line.</summary>
        public int Count { get; internal set; }

        public Tribe(string name, TribeRole role)
        {
            Name = name;
            Role = role;
        }
    }

    /// <summary>
    /// Who fights whom, decided by putting creatures on teams.
    ///
    /// Stock ServUO makes every monster on the map allies of every other:
    /// BaseCreature.IsEnemy ends with "creatures on other teams are my
    /// enemies", and every spawner puts its creatures on team zero, so an orc
    /// walks through an ettin camp and past a harpy flock and picks a fight
    /// with none of them. Only the three opposition groups (orcs and
    /// savages, fey and undead, terathans and ophidians) ever quarrel. A
    /// field hand is hunted only because the economy put it on a team of its
    /// own, which is the same rule seen from the other side.
    ///
    /// So the sorting is done with the rule that already exists rather than
    /// a new one: a tribe -- the orcs, the undead, the giants, the wolves,
    /// the deer -- is a team, assigned on a sweep of the world and kept up
    /// as spawners make more. A monster then hunts anything not of its own
    /// kind that comes within its perception; a predator, which stock leaves
    /// FightMode.Aggressor and so never runs the perception scan at all
    /// (Fauna/README.md), is set to look; prey is put on a side so that it
    /// reads as quarry and is left FightMode.Aggressor so it never starts
    /// anything. Nothing is edited in the core: Team and FightMode are
    /// properties, and both are saved with the creature, which is why
    /// `[rlworld aggro off` sweeps them back rather than forgetting them.
    ///
    /// Scoped to an area (Config/RlWorld.cfg, AggroArea) because a whole
    /// facet of thirty-five thousand creatures set at each other is a brawl
    /// nobody is watching and a CPU bill somebody is paying; the default is
    /// the country round Britain, and `aggro area all` widens it. Dungeons
    /// are left alone unless asked.
    /// </summary>
    public static class RlAggro
    {
        public static bool Enabled { get; set; }
        public static bool Applied { get; private set; }
        public static bool Dungeons { get; set; }
        public static double SweepSeconds { get; set; }
        public static string Facets { get; set; }

        /// <summary>The box the sweep applies to (inclusive), or null for the whole facet.</summary>
        public static Rectangle2D? Area { get; set; }

        /// <summary>Teams handed to tribes start here; nothing else on the shard uses the range.</summary>
        public const int TeamBase = 100;

        private static readonly List<Tribe> m_Tribes = new List<Tribe>();
        private static readonly Dictionary<Type, Tribe> m_ByType = new Dictionary<Type, Tribe>();
        private static long m_LastSweep;
        private static int m_LastApplied;
        private static double m_LastSweepMs;

        public static IEnumerable<Tribe> Tribes { get { return m_Tribes; } }

        // -- the table -----------------------------------------------------------

        /// <summary>
        /// The tribes when the config names none. The families are the spawn
        /// ecology's (Data/SpawnEcology.xml), split where the ecology does
        /// not care and this does: beasts into the ones that hunt and the
        /// ones that are hunted, and the flyers, the vermin and the plants
        /// each their own kind, since a harpy that sees a mongbat fighting
        /// has no reason to come.
        /// </summary>
        private static readonly string[] m_Defaults =
        {
            "undead:hostile:Skeleton,SkeletalKnight,SkeletalMage,BoneMagi,BoneKnight,Zombie,Ghoul,Spectre,Shade,Wraith,Mummy,Lich,LichLord,RottingCorpse,Bogle,HeadlessOne,AncientLich,SkeletalDragon,SkeletalDrake,RevenantLion,ShadowKnight,DarknightCreeper",
            "orcs:hostile:Orc,OrcishMage,OrcishLord,OrcCaptain,OrcBomber,OrcScout,OrcBrute,OrcChopper",
            "ratmen:hostile:Ratman,RatmanArcher,RatmanMage,GiantRat,Sewerrat",
            "lizardmen:hostile:Lizardman",
            "giants:hostile:Ettin,Ogre,OgreLord,Troll,FrostTroll,Cyclops,Titan,ArcticOgreLord",
            "harpies:hostile:Harpy,StoneHarpy",
            "mongbats:hostile:Mongbat,StrongMongbat,GreaterMongbat",
            "daemons:hostile:Daemon,Imp,Gargoyle,StoneGargoyle,FireGargoyle,Gazer,ElderGazer,GazerLarva,HellHound,HordeMinion",
            "elementals:hostile:AirElemental,EarthElemental,FireElemental,WaterElemental,PoisonElemental,BloodElemental,SnowElemental,IceElemental,Efreet",
            "dragons:hostile:Drake,Dragon,Wyvern,WhiteWyrm,ShadowWyrm,GreaterDragon,SerpentineDragon",
            "brigands:hostile:Brigand,Executioner,EvilMage,EvilMageLord",
            "savages:hostile:Savage,SavageRider,SavageShaman",
            "vermin:hostile:GiantSpider,FrostSpider,DreadSpider,Scorpion,Slime,GiantToad,Snake,GiantSerpent,IceSerpent,LavaLizard",
            "plants:hostile:Corpser,Reaper,WhippingVine,SwampTentacle,BogThing,Bogling",
            // The keep's two nations, each its own side: without a tribe every type
            // was a side of its own and a drone fought its own warrior.
            "terathans:hostile:TerathanWarrior,TerathanDrone,TerathanMatriarch,TerathanAvenger",
            "ophidians:hostile:OphidianWarrior,OphidianMage,OphidianArchmage,OphidianKnight,OphidianMatriarch",
            "predators:predator:GreyWolf,TimberWolf,DireWolf,WhiteWolf,BlackBear,BrownBear,GrizzlyBear,PolarBear,Panther,Cougar,SnowLeopard,Alligator,Eagle",
            "prey:prey:Hind,GreatHart,Boar,Rabbit,JackRabbit,Bird,Chicken,Sheep,Goat,MountainGoat,Cow,Bull,Pig,Llama,Horse,Dog,Cat,Rat,Squirrel,Ferret,Gorilla,Walrus,BullFrog",
        };

        public static void Configure()
        {
            Enabled = Config.Get("RlWorld.Aggro", true);
            Dungeons = Config.Get("RlWorld.AggroDungeons", false);
            SweepSeconds = Math.Max(10.0, Config.Get("RlWorld.AggroSweepSeconds", 60.0));
            Facets = Config.Get("RlWorld.AggroFacets", "Felucca");
            Area = ParseArea(Config.Get("RlWorld.AggroArea", "1000,1300,1750,2000"));

            // The bystanders: types the sweep blesses out of the fray. With
            // the tribes on teams a monster attacks every team-zero body, and
            // the evil healer at the graveyard, a GM mage on its own AI, was
            // killing orcs by the handful. Blessed, nothing attacks it and it
            // starts nothing (its mode is to answer).
            m_Bystanders.Clear();

            foreach (var name in Config.Get("RlWorld.Bystanders", "BaseHealer").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var type = ScriptCompiler.FindTypeByName(name.Trim(), true);

                if (type != null)
                {
                    m_Bystanders.Add(type);
                }
                else
                {
                    Console.WriteLine("RlAggro: no such bystander type '{0}'.", name);
                }
            }

            var lines = new List<string>();

            for (int i = 1; i <= 64; ++i)
            {
                var line = Config.Get("RlWorld.Tribe" + i, "");

                if (!String.IsNullOrWhiteSpace(line))
                {
                    lines.Add(line);
                }
            }

            Load(lines.Count > 0 ? lines.ToArray() : m_Defaults);
        }

        public static Rectangle2D? ParseArea(string spec)
        {
            if (String.IsNullOrWhiteSpace(spec) || spec.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var part = spec.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int x1, y1, x2, y2;

            if (part.Length == 4 && Int32.TryParse(part[0], out x1) && Int32.TryParse(part[1], out y1)
                && Int32.TryParse(part[2], out x2) && Int32.TryParse(part[3], out y2))
            {
                return new Rectangle2D(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1) + 1, Math.Abs(y2 - y1) + 1);
            }

            Console.WriteLine("RlAggro: bad area '{0}'; the whole facet.", spec);
            return null;
        }

        private static void Load(string[] lines)
        {
            m_Tribes.Clear();
            m_ByType.Clear();

            foreach (var line in lines)
            {
                var part = line.Split(new[] { ':' }, 3);

                if (part.Length != 3)
                {
                    Console.WriteLine("RlAggro: bad tribe '{0}' (name:role:Type,Type,...)", line);
                    continue;
                }

                TribeRole role;

                if (!Enum.TryParse(part[1].Trim(), true, out role))
                {
                    Console.WriteLine("RlAggro: bad role '{0}' in '{1}' (hostile, predator or prey)", part[1], line);
                    continue;
                }

                var tribe = new Tribe(part[0].Trim().ToLowerInvariant(), role);

                foreach (var name in part[2].Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var type = ScriptCompiler.FindTypeByName(name.Trim(), true);

                    if (type == null || !typeof(BaseCreature).IsAssignableFrom(type))
                    {
                        // Not every roster name exists on every publish; a
                        // missing one is a note, not a fault.
                        continue;
                    }

                    if (m_ByType.ContainsKey(type))
                    {
                        Console.WriteLine("RlAggro: {0} is already in '{1}'; not put in '{2}'.", type.Name, m_ByType[type].Name, tribe.Name);
                        continue;
                    }

                    tribe.Types.Add(type);
                    m_ByType[type] = tribe;
                }

                if (tribe.Types.Count == 0)
                {
                    Console.WriteLine("RlAggro: tribe '{0}' names no creature this shard has.", tribe.Name);
                    continue;
                }

                tribe.Team = TeamBase + m_Tribes.Count;
                m_Tribes.Add(tribe);
            }
        }

        /// <summary>The tribe a creature belongs to by its type or any base type, or null.</summary>
        public static Tribe TribeOf(BaseCreature bc)
        {
            return bc == null ? null : TribeOf(bc.GetType());
        }

        public static Tribe TribeOf(Type type)
        {
            for (var t = type; t != null && t != typeof(BaseCreature); t = t.BaseType)
            {
                Tribe tribe;

                if (m_ByType.TryGetValue(t, out tribe))
                {
                    return tribe;
                }
            }

            return null;
        }

        public static Tribe Named(string name)
        {
            return m_Tribes.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsTribeTeam(int team)
        {
            return team >= TeamBase && team < TeamBase + m_Tribes.Count;
        }

        public static bool IsPrey(BaseCreature bc)
        {
            var t = TribeOf(bc);
            return t != null && t.Role == TribeRole.Prey;
        }

        /// <summary>Something that hunts: a listed monster or predator, or an unlisted creature that looks for fights and is nobody's pet.</summary>
        public static bool IsHunter(BaseCreature bc)
        {
            if (bc == null)
            {
                return false;
            }

            var t = TribeOf(bc);

            if (t != null)
            {
                return t.Role != TribeRole.Prey;
            }

            return bc.FightMode != FightMode.Aggressor && bc.FightMode != FightMode.None && bc.GetMaster() == null && bc.Karma < 0;
        }

        // -- the sweep -----------------------------------------------------------

        /// <summary>Put every creature of a tribe in the area on its team, and start keeping it so.</summary>
        public static int Apply()
        {
            Applied = true;
            return Sweep(true);
        }

        /// <summary>Everything back on team zero (a predator back to waiting), and no more sweeps.</summary>
        public static int Revoke()
        {
            Applied = false;
            return Sweep(false);
        }

        public static void Tick(long now)
        {
            if (!Applied || now - m_LastSweep < SweepSeconds * 1000.0)
            {
                return;
            }

            Sweep(true);
        }

        /// <summary>
        /// A creature this is allowed to sort: on the facet, in the area,
        /// nobody's pet or summon, not in a dungeon unless dungeons are on,
        /// and of a tribe.
        /// </summary>
        private static readonly List<Type> m_Bystanders = new List<Type>();

        /// <summary>A healer or whatever else RlWorld.Bystanders names: blessed by the sweep, out of every fight.</summary>
        public static bool IsBystander(BaseCreature bc)
        {
            if (bc == null)
            {
                return false;
            }

            var type = bc.GetType();

            for (int i = 0; i < m_Bystanders.Count; ++i)
            {
                if (m_Bystanders[i].IsAssignableFrom(type))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool Eligible(BaseCreature bc, List<Map> facets, out Tribe tribe)
        {
            tribe = null;

            if (bc == null || bc.Deleted || bc.Map == null || bc.Map == Map.Internal || !facets.Contains(bc.Map))
            {
                return false;
            }

            if (bc.Controlled || bc.Summoned || bc.GetMaster() != null || bc.IsBonded || bc.Blessed)
            {
                return false;
            }

            tribe = TribeOf(bc);

            if (tribe == null)
            {
                return false;
            }

            var area = Area;

            if (area != null && !area.Value.Contains(new Point2D(bc.X, bc.Y)))
            {
                return false;
            }

            if (!Dungeons && bc.Region != null && bc.Region.IsPartOf<DungeonRegion>())
            {
                return false;
            }

            return true;
        }

        private static List<Map> FacetList()
        {
            var list = new List<Map>();

            foreach (var name in (Facets ?? "Felucca").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var map = Map.Parse(name.Trim());

                if (map != null && map != Map.Internal && !list.Contains(map))
                {
                    list.Add(map);
                }
            }

            return list;
        }

        private static int Sweep(bool apply)
        {
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            var facets = FacetList();
            int touched = 0;

            foreach (var t in m_Tribes)
            {
                t.Count = 0;
            }

            // A snapshot: a sweep that sets a team is a tick in which a
            // spawner may add to the table it is walking.
            var mobiles = World.Mobiles.Values.ToList();

            foreach (var m in mobiles)
            {
                var bc = m as BaseCreature;
                Tribe tribe;

                if (apply)
                {
                    // A camp's prisoner (BaseCamp) is nobody's enemy: blessed, so
                    // the orcs that hold it do not kill it now that they hunt.
                    if (bc != null && !bc.Deleted && (bc.IsPrisoner || IsBystander(bc)) && !bc.Blessed)
                    {
                        bc.Blessed = true;
                        ++touched;
                    }

                    if (!Eligible(bc, facets, out tribe))
                    {
                        continue;
                    }

                    ++tribe.Count;

                    bool changed = false;

                    // A team a spawner or another module set is left alone;
                    // team zero and this module's own teams are ours to sort.
                    if (bc.Team != tribe.Team && (bc.Team == 0 || IsTribeTeam(bc.Team)))
                    {
                        bc.Team = tribe.Team;
                        changed = true;
                    }

                    if (tribe.Role == TribeRole.Predator && bc.FightMode == FightMode.Aggressor)
                    {
                        bc.FightMode = FightMode.Closest;
                        changed = true;
                    }

                    if (changed)
                    {
                        ++touched;
                    }
                }
                else
                {
                    // Revoke reaches every creature we could have touched,
                    // wherever it has wandered: by team, not by area.
                    if (bc == null || bc.Deleted)
                    {
                        continue;
                    }

                    tribe = TribeOf(bc);

                    if (tribe == null)
                    {
                        continue;
                    }

                    bool changed = false;

                    if (IsTribeTeam(bc.Team))
                    {
                        bc.Team = 0;
                        changed = true;
                    }

                    if (tribe.Role == TribeRole.Predator && bc.FightMode == FightMode.Closest)
                    {
                        bc.FightMode = FightMode.Aggressor;
                        changed = true;
                    }

                    if (changed)
                    {
                        ++touched;
                    }
                }
            }

            m_LastSweep = Core.TickCount;
            m_LastApplied = touched;
            m_LastSweepMs = (System.Diagnostics.Stopwatch.GetTimestamp() - began) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            return touched;
        }

        public static string Describe()
        {
            var sb = new StringBuilder();

            sb.AppendFormat(CultureInfo.InvariantCulture, "aggro {0}{1}; area {2}; dungeons {3}; last sweep touched {4} in {5:0.#} ms; tribes:",
                Enabled ? "on" : "off", Applied ? " (applied)" : "", Area == null ? "all" : Area.Value.ToString(),
                Dungeons ? "on" : "off", m_LastApplied, m_LastSweepMs);

            foreach (var t in m_Tribes)
            {
                sb.AppendFormat(" {0}={1}", t.Name, t.Count);
            }

            return sb.ToString();
        }

        public static IEnumerable<string> Table()
        {
            foreach (var t in m_Tribes)
            {
                yield return String.Format("{0,-11} {1,-9} team {2,-4} {3,4} on the map: {4}", t.Name, t.Role.ToString().ToLowerInvariant(), t.Team, t.Count,
                                           String.Join(",", t.Types.Select(x => x.Name).ToArray()));
            }
        }
    }
}
