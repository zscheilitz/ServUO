using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Server.Mobiles;
using Server.Regions;

namespace Server.Custom.Combat
{
    /// <summary>
    /// A demo encounter: a hostile pack held at a station near a town for a
    /// player to find, with an optional second half -- an allied party that
    /// fights beside the player, or a second hostile side the first one
    /// fights, so there is a battle to walk into rather than a camp to poke.
    /// </summary>
    public sealed class EncounterSpec
    {
        public string Name;
        public string Tier;

        /// <summary>The half the player fights.</summary>
        public PackSpec Hostile;

        /// <summary>The optional second half: on the players' side (ally=) or a hostile side of its own (vs=).</summary>
        public PackSpec Second;
        public bool SecondAllied;

        /// <summary>The slot that numbers its teams: RlEncounters.TeamBase + 2 * Slot (+ 1 for a vs= half).</summary>
        public int Slot;

        public IEnumerable<PackSpec> Packs
        {
            get
            {
                yield return Hostile;

                if (Second != null)
                {
                    yield return Second;
                }
            }
        }

        public int Count { get { return Packs.Sum(p => p.Count); } }

        public int Alive { get { return Packs.Sum(p => RlPacks.Alive(p)); } }

        public Point3D Station { get { return Hostile.Route.Points[0]; } }

        public override string ToString()
        {
            return String.Format("{0} [{1}] {2}{3} at {4}",
                                 Name, Tier, Members(Hostile),
                                 Second == null ? "" : (SecondAllied ? " with allies " : " against ") + Members(Second),
                                 String.Join(" > ", Hostile.Route.Points.Select(p => p.X + "," + p.Y).ToArray()));
        }

        public static string Members(PackSpec p)
        {
            return String.Join("+", p.Members.Select(kv => kv.Value > 1 ? kv.Key + "*" + kv.Value : kv.Key).ToArray());
        }
    }

    /// <summary>
    /// The demo mode: contrived fights and monster packs at fixed stations
    /// near Britain, sized for one player, from Config/RlEncounters.cfg
    /// (Encounter1..32 = name:tier:hostile[:ally=...|vs=...]:x,y;...).
    ///
    /// Each half is an ordinary pack (RlPacks): mustered at its station,
    /// walked between fights by the pack beat whether or not anybody is
    /// near, the fallen replaced after RespawnSeconds, the monsters on the
    /// policy's AI from the moment they stand. What the encounter adds is
    /// the sides. A hostile half carries a team of its own, TeamBase up, a
    /// range the aggro sweep leaves alone, and hunts whatever is nearest
    /// whatever its own fight mode says (a wolf is an Aggressor stock, and
    /// would stand there). An allied half is on the players' side itself,
    /// not the crews': in a fight the policy's ally list then holds the
    /// player, kin aid draws the party into the player's fights, and no
    /// driven ranger can read the player as the nearest enemy. A vs= half
    /// is a second hostile team, everyone's enemy including the first.
    ///
    /// Nothing contrived is kept: the packs are transient, never written to
    /// the packs' book, and a boot reaps whatever an earlier one left by the
    /// team marker before raising its own.
    /// </summary>
    public static class RlEncounters
    {
        public const int TeamBase = 400;
        public const int Slots = 64;
        public const int TeamLimit = TeamBase + Slots * 2;

        /// <summary>Placed when the world starts; [rlworld demo on|off sets it live.</summary>
        public static bool Enabled { get; private set; }

        /// <summary>Whether the encounters stand now.</summary>
        public static bool Active { get; private set; }

        public static double RespawnSeconds { get; private set; }

        /// <summary>One tier, or "all".</summary>
        public static string TierFilter { get; private set; }

        private static readonly List<EncounterSpec> m_Specs = new List<EncounterSpec>();

        private static readonly HashSet<string> m_Tiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "solo-easy", "solo", "solo-hard", "party", "set-piece"
        };

        /// <summary>
        /// The built-in table: the country round Britain, the easy camps by
        /// the gates and the hard ones out in the hills, clear of the seven
        /// built-in packs' stations and the rangers' round. Stations without
        /// a height take the ground level; one under a roof or in water is
        /// moved to open ground within twelve tiles (PatrolRoute.Resolve).
        ///
        /// Walked on 2026-10-04 with `demo check`: Britain's own region covers
        /// the farms to the west and south (x 1093-1385, y 1538-1907) and
        /// Blackthorn's the island to the north-east, so the hard camps sit
        /// north of y 1538 and the lizardmen east of the castle; the first
        /// draft had put five of them in water, on a mountain top or in a
        /// guard zone. The ratmen stay on the farms (guards answer for players
        /// only, and a farm is rat country).
        /// </summary>
        private static readonly string[] m_Defaults =
        {
            "Orc ambush:solo-easy:Orc*3:1440,1480",
            "Wolves at dusk:solo-easy:GreyWolf*2+TimberWolf*2:1230,1520",
            "Ratman raiders:solo-easy:Ratman*3+RatmanArcher:1190,1745",
            "Lizardman hunt:solo:Lizardman*5:1640,1460",
            "Warband on the road:solo:Orc*4+OrcishMage+OrcishLord:ally=archer-mid*2+warrior-mid+healer-mid:1440,1440;1440,1420",
            "Brigands:solo-hard:Brigand*3+EvilMage:1300,1400",
            "Giants' quarrel:set-piece:Troll*2+Cyclops:vs=Ettin*2+OgreLord:1250,1450",
            "Harpies on the ridge:solo-hard:Harpy*4:1175,1500",
            "The lich's dead:party:Lich+SkeletalMage*2+Skeleton*3+Zombie*2:ally=warrior-mid*2+archer-mid+healer-mid:1384,1470;1400,1490",
            "Daemon's court:party:Daemon+Gargoyle*2+Imp*3:1190,1410",
        };

        public static void Configure()
        {
            Enabled = Config.Get("RlEncounters.Enabled", false);
            RespawnSeconds = Math.Max(10.0, Config.Get("RlEncounters.RespawnSeconds", 240.0));
            TierFilter = Config.Get("RlEncounters.Tier", "all").Trim().ToLowerInvariant();

            if (TierFilter != "all" && !m_Tiers.Contains(TierFilter))
            {
                Console.WriteLine("RlEncounters: no such tier '{0}'; all.", TierFilter);
                TierFilter = "all";
            }

            var lines = new List<string>();

            for (int i = 1; i <= 32; ++i)
            {
                var line = Config.Get("RlEncounters.Encounter" + i, "");

                if (!String.IsNullOrWhiteSpace(line))
                {
                    lines.Add(line);
                }
            }

            Load(lines.Count > 0 ? lines.ToArray() : m_Defaults);
        }

        private static void Load(string[] lines)
        {
            m_Specs.Clear();

            foreach (var line in lines)
            {
                if (m_Specs.Count >= Slots)
                {
                    Console.WriteLine("RlEncounters: more than {0} encounters; the rest are dropped.", Slots);
                    break;
                }

                var spec = Parse(line, m_Specs.Count);

                if (spec != null)
                {
                    m_Specs.Add(spec);
                }
            }
        }

        /// <summary>
        /// name : tier : hostile members [: ally=members | vs=members] : x,y[;x,y;...]
        ///
        /// With a second half and two or more stations the last station is
        /// that half's own and the hostile half keeps the rest; with one
        /// station both stand there and the fight is on before anyone comes.
        /// </summary>
        public static EncounterSpec Parse(string line, int slot)
        {
            var part = line.Split(':');

            if (part.Length < 4 || part.Length > 5)
            {
                Console.WriteLine("RlEncounters: bad encounter '{0}' (name:tier:members[:ally=..|vs=..]:x,y;...)", line);
                return null;
            }

            var spec = new EncounterSpec { Name = part[0].Trim(), Tier = part[1].Trim().ToLowerInvariant(), Slot = slot };

            if (!m_Tiers.Contains(spec.Tier))
            {
                Console.WriteLine("RlEncounters: '{0}': no such tier '{1}'; solo.", spec.Name, spec.Tier);
                spec.Tier = "solo";
            }

            // A pack name with no colon in it: RlPacks.Parse splits its line on
            // colons (name:members:stations), so the first draft, "demo:<name>",
            // read as a pack called demo whose members were the encounter.
            var key = "demo " + spec.Name;
            var stations = part[part.Length - 1].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
            string second = part.Length == 5 ? part[3].Trim() : null;

            var hostileStations = stations;
            var secondStations = stations;

            if (second != null && stations.Count > 1)
            {
                hostileStations = stations.Take(stations.Count - 1).ToList();
                secondStations = stations.Skip(stations.Count - 1).ToList();
            }

            spec.Hostile = Half(key, part[2], hostileStations);

            if (spec.Hostile == null)
            {
                return null;
            }

            // No colon in a side key either: fights.csv writes side:count.
            spec.Hostile.Side = key + "/a";
            spec.Hostile.Team = TeamBase + 2 * slot;
            spec.Hostile.Hostile = true;

            if (second != null)
            {
                bool ally = second.StartsWith("ally=", StringComparison.OrdinalIgnoreCase);
                bool versus = second.StartsWith("vs=", StringComparison.OrdinalIgnoreCase);

                if (!ally && !versus)
                {
                    Console.WriteLine("RlEncounters: '{0}': the second half must be ally=... or vs=...", spec.Name);
                    return null;
                }

                var half = Half(key + (ally ? " allies" : " foes"), second.Substring(second.IndexOf('=') + 1), secondStations);

                if (half == null)
                {
                    return null;
                }

                if (ally)
                {
                    if (!half.IsParty)
                    {
                        Console.WriteLine("RlEncounters: '{0}': allies are party roles only ([rlworld pack roles).", spec.Name);
                        return null;
                    }

                    half.Side = "players";
                    half.Team = RlShard.CrewTeam;
                }
                else
                {
                    half.Side = key + "/b";
                    half.Team = TeamBase + 2 * slot + 1;
                    half.Hostile = true;
                }

                spec.Second = half;
                spec.SecondAllied = ally;
            }

            return spec;
        }

        private static PackSpec Half(string name, string members, List<string> stations)
        {
            var spec = RlPacks.Parse(name + ":" + members.Trim() + ":" + String.Join(";", stations.ToArray()));

            if (spec == null)
            {
                return null;
            }

            spec.Transient = true;
            spec.Respawn = RespawnSeconds;
            return spec;
        }

        // -- standing them up -------------------------------------------------------

        private static IEnumerable<EncounterSpec> Chosen()
        {
            return m_Specs.Where(e => TierFilter == "all" || e.Tier == TierFilter);
        }

        public static EncounterSpec Find(string name)
        {
            if (String.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            name = name.Trim();

            return m_Specs.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? m_Specs.FirstOrDefault(e => e.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Every chosen encounter registered with the packs; raised now if the packs are deployed, else when they are.</summary>
        public static string Start()
        {
            Active = true;
            int reaped = Reap();
            int on = 0;

            foreach (var e in Chosen())
            {
                Place(e);
                ++on;
            }

            return String.Format("demo on: {0} encounter(s) at their stations (tier {1}){2}{3}",
                                 on, TierFilter, reaped > 0 ? "; " + reaped + " leftover(s) reaped" : "",
                                 RlPacks.Deployed ? "" : "; raised when the packs deploy ([rlworld on)");
        }

        public static string Stop()
        {
            Active = false;
            int gone = 0;

            foreach (var e in m_Specs)
            {
                gone += Recall(e);
            }

            gone += Reap();
            return String.Format("demo off: {0} body(ies) gone", gone);
        }

        public static void Place(EncounterSpec e)
        {
            foreach (var p in e.Packs)
            {
                p.Route.Resolve();
                RlPacks.Register(p);
            }
        }

        public static int Recall(EncounterSpec e)
        {
            return e.Packs.Sum(p => RlPacks.Unregister(p));
        }

        public static bool Standing(EncounterSpec e)
        {
            return RlPacks.Specs.Contains(e.Hostile);
        }

        /// <summary>
        /// Everything that carries this module's team marker, or an
        /// adventurer raised for a demo pack, and belongs to no pack now:
        /// what an earlier boot left standing.
        /// </summary>
        public static int Reap()
        {
            int gone = 0;

            foreach (var m in World.Mobiles.Values.OfType<BaseCreature>().ToList())
            {
                if (m.Deleted || RlPacks.Of(m) != null)
                {
                    continue;
                }

                bool marked = m.Team >= TeamBase && m.Team < TeamLimit;

                if (!marked)
                {
                    var adv = m as Adventurer;
                    marked = adv != null && adv.Pack != null && adv.Pack.StartsWith("demo ", StringComparison.OrdinalIgnoreCase);
                }

                if (marked)
                {
                    m.Delete();
                    ++gone;
                }
            }

            return gone;
        }

        // -- the console --------------------------------------------------------------

        public static string Describe()
        {
            var chosen = Chosen().ToList();
            return String.Format("demo {0}: {1} encounter(s){2}, {3} of {4} standing; respawn {5:0}s",
                                 Active ? "on" : "off", chosen.Count, TierFilter == "all" ? "" : " of tier " + TierFilter,
                                 chosen.Sum(e => e.Alive), chosen.Sum(e => e.Count), RespawnSeconds);
        }

        public static IEnumerable<string> Status()
        {
            yield return Describe();

            foreach (var e in m_Specs)
            {
                var sb = new StringBuilder();
                sb.AppendFormat("  {0,-22} [{1,-9}] ", e.Name, e.Tier);

                if (!Standing(e))
                {
                    sb.Append(TierFilter == "all" || e.Tier == TierFilter ? "not placed" : "not of the tier");
                }
                else
                {
                    sb.AppendFormat("{0}/{1} hostile", RlPacks.Alive(e.Hostile), e.Hostile.Count);

                    if (e.Second != null)
                    {
                        sb.AppendFormat(", {0}/{1} {2}", RlPacks.Alive(e.Second), e.Second.Count, e.SecondAllied ? "allies" : "foes");
                    }

                    var fights = e.Packs.SelectMany(p => RlPacks.MembersOf(p)).Select(m => RlWorld.FightOf(m)).Where(f => f != null).Distinct().ToList();

                    if (fights.Count > 0)
                    {
                        sb.AppendFormat("; in fight {0}", String.Join(", ", fights.Select(f => "#" + f.Id).ToArray()));
                    }
                }

                var s = e.Station;
                sb.AppendFormat(" at {0},{1},{2}", s.X, s.Y, s.Z);
                yield return sb.ToString();
            }
        }

        public static IEnumerable<string> List()
        {
            yield return String.Format("{0} encounter(s); tier filter {1}", m_Specs.Count, TierFilter);

            foreach (var e in m_Specs)
            {
                yield return "  " + e;
            }
        }

        /// <summary>
        /// Every station looked at the way the muster will: the ground
        /// level, whether a body can stand there, whether it is under a
        /// roof or in a guarded town, and how near the nearest other
        /// station is (two packs mustered on one spot fight at once, and
        /// not the player).
        /// </summary>
        public static IEnumerable<string> Check()
        {
            var others = new List<KeyValuePair<string, Point3D>>();

            foreach (var p in RlPacks.Specs.Where(p => !p.Transient))
            {
                foreach (var pt in p.Route.Points)
                {
                    others.Add(new KeyValuePair<string, Point3D>("pack " + p.Name, pt));
                }
            }

            foreach (var r in RlPatrols.Routes)
            {
                foreach (var pt in r.Points)
                {
                    others.Add(new KeyValuePair<string, Point3D>("patrol " + r.Name, pt));
                }
            }

            foreach (var e in m_Specs)
            {
                foreach (var pt in e.Hostile.Route.Points.Concat(e.Second != null ? e.Second.Route.Points : Enumerable.Empty<Point3D>()))
                {
                    others.Add(new KeyValuePair<string, Point3D>("encounter " + e.Name, pt));
                }
            }

            foreach (var e in m_Specs)
            {
                foreach (var pack in e.Packs)
                {
                    var map = pack.Route.Map;

                    foreach (var pt in pack.Route.Points)
                    {
                        int z = pt.Z == Int32.MinValue ? map.GetAverageZ(pt.X, pt.Y) : pt.Z;
                        var p = new Point3D(pt.X, pt.Y, z);
                        var region = Region.Find(p, map);
                        var notes = new List<string>();

                        if (!map.CanSpawnMobile(p.X, p.Y, p.Z))
                        {
                            notes.Add("NOT OPEN GROUND");
                        }

                        if (RlPacks.Indoors(map, p.X, p.Y, p.Z))
                        {
                            notes.Add("INDOORS");
                        }

                        if (region != null && region.IsPartOf<GuardedRegion>())
                        {
                            notes.Add("GUARDED");
                        }

                        if (z <= -10)
                        {
                            notes.Add("LOW (water?)");
                        }

                        var near = others.Where(o => o.Value.X != pt.X || o.Value.Y != pt.Y || !o.Key.EndsWith(e.Name))
                                         .Select(o => new { o.Key, Dist = Math.Max(Math.Abs(o.Value.X - pt.X), Math.Abs(o.Value.Y - pt.Y)) })
                                         .OrderBy(o => o.Dist).FirstOrDefault();

                        yield return String.Format("  {0,-22} {1,-8} {2},{3},{4} {5}{6}; nearest other station {7}",
                                                   e.Name, ReferenceEquals(pack, e.Hostile) ? "hostile" : e.SecondAllied ? "allies" : "foes",
                                                   p.X, p.Y, z, region != null && !String.IsNullOrEmpty(region.Name) ? region.Name : "(no region)",
                                                   notes.Count > 0 ? " " + String.Join(", ", notes.ToArray()) : "",
                                                   near == null ? "none" : near.Dist + " tiles (" + near.Key + ")");
                    }
                }
            }
        }

        /// <summary>demo [status] | on | off | list | check | deploy [name] | recall [name] | clear | tier t | name</summary>
        public static void Run(string[] arg, Action<string> reply)
        {
            var sub = arg.Length > 2 ? arg[2].ToLowerInvariant() : "status";
            var rest = arg.Length > 3 ? String.Join(" ", arg.Skip(3).ToArray()) : "";

            switch (sub)
            {
                case "status":
                    foreach (var line in Status()) reply(line);
                    break;

                case "on":
                    Enabled = true;
                    reply(RlWorld.Enabled ? Start() : "demo: placed when the world starts ([rlworld on)");
                    break;

                case "off":
                    Enabled = false;
                    reply(Stop());
                    break;

                case "list":
                    foreach (var line in List()) reply(line);
                    break;

                case "check":
                    foreach (var line in Check()) reply(line);
                    break;

                case "clear":
                    reply(Stop());
                    break;

                case "tier":
                    {
                        var tier = rest.Trim().ToLowerInvariant();

                        if (tier != "all" && !m_Tiers.Contains(tier))
                        {
                            reply("demo: tiers are " + String.Join(", ", m_Tiers.ToArray()) + ", or all");
                            break;
                        }

                        TierFilter = tier;

                        if (Active)
                        {
                            Stop();
                            reply(Start());
                        }
                        else
                        {
                            reply("demo: tier " + TierFilter);
                        }
                    }
                    break;

                case "deploy":
                case "recall":
                    {
                        if (rest.Length == 0)
                        {
                            reply(sub == "deploy" ? Start() : Stop());
                            break;
                        }

                        var e = Find(rest);

                        if (e == null)
                        {
                            reply("demo: no encounter '" + rest + "'; demo list");
                            break;
                        }

                        if (sub == "deploy")
                        {
                            Place(e);
                            reply(String.Format("demo: {0} placed{1}", e.Name, RlPacks.Deployed ? "" : " (raised when the packs deploy)"));
                        }
                        else
                        {
                            reply(String.Format("demo: {0} recalled, {1} body(ies) gone", e.Name, Recall(e)));
                        }
                    }
                    break;

                default:
                    {
                        var e = Find(String.Join(" ", arg.Skip(2).ToArray()));

                        if (e == null)
                        {
                            reply("demo: status | on | off | list | check | deploy [name] | recall [name] | clear | tier t | <name>");
                            break;
                        }

                        Place(e);
                        reply(String.Format("demo: {0} placed{1}", e.Name, RlPacks.Deployed ? "" : " (raised when the packs deploy)"));
                    }
                    break;
            }
        }
    }
}
