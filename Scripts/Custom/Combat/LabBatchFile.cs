using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Reads a batch of trials from a text file.
    ///
    /// Two line kinds. <c>trial</c> is one fight, repeated. <c>matrix</c> is the
    /// cross product of comma separated lists, which is what nearly every real
    /// question turns out to be -- "these builds against these spawns using these
    /// tactics" -- and writing that out by hand invites a missing cell.
    ///
    ///     defaults repeat=5 timeout=120
    ///     matrix group=baseline template=melee,archer tactic=standfight,kite foe=Ogre,Troll
    ///     trial template=newbie tactic=standfight foe=Ogre repeat=20
    /// </summary>
    public static class LabBatchFile
    {
        public static List<LabTrialSpec> Load(string path)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Batch file not found.", path);
            }

            return Parse(File.ReadAllLines(path));
        }

        public static List<LabTrialSpec> Parse(IEnumerable<string> lines)
        {
            var specs = new List<LabTrialSpec>();
            var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            int lineNo = 0;

            foreach (var raw in lines)
            {
                ++lineNo;

                var line = raw.Trim();

                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//"))
                {
                    continue;
                }

                var space = line.IndexOf(' ');
                var kind = (space < 0 ? line : line.Substring(0, space)).ToLowerInvariant();
                var rest = space < 0 ? "" : line.Substring(space + 1);

                var fields = ParseFields(rest);

                switch (kind)
                {
                    case "defaults":
                        foreach (var kvp in fields)
                        {
                            defaults[kvp.Key] = kvp.Value;
                        }
                        break;

                    case "trial":
                        specs.AddRange(BuildTrials(Merge(defaults, fields), lineNo));
                        break;

                    case "matrix":
                        specs.AddRange(BuildMatrix(Merge(defaults, fields), lineNo));
                        break;

                    default:
                        throw new FormatException(
                            String.Format("Line {0}: expected defaults/trial/matrix, got {1}.", lineNo, kind));
                }
            }

            return specs;
        }

        private static Dictionary<string, string> Merge(
            Dictionary<string, string> defaults, Dictionary<string, string> fields)
        {
            var merged = new Dictionary<string, string>(defaults, StringComparer.OrdinalIgnoreCase);

            foreach (var kvp in fields)
            {
                merged[kvp.Key] = kvp.Value;
            }

            return merged;
        }

        private static Dictionary<string, string> ParseFields(string s)
        {
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var token in s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = token.IndexOf('=');

                if (eq <= 0)
                {
                    throw new FormatException("Expected key=value, got: " + token);
                }

                fields[token.Substring(0, eq)] = token.Substring(eq + 1);
            }

            return fields;
        }

        private static IEnumerable<LabTrialSpec> BuildMatrix(Dictionary<string, string> f, int lineNo)
        {
            var templates = Split(Get(f, "template", lineNo));
            var tactics = Split(Get(f, "tactic", lineNo));
            var foes = Split(Get(f, "foe", lineNo));
            var counts = Split(f.ContainsKey("count") ? f["count"] : "1");

            // Gang size is the axis most of the player-versus-player questions
            // sweep, so it crosses like everything else: acount=1,2,3,4,5 is the
            // whole "how many of them does it take" experiment on one line.
            var teamCounts = Split(f.ContainsKey("acount") ? f["acount"] : "1");
            var pets = Split(f.ContainsKey("pet") ? f["pet"] : "-");

            foreach (var template in templates)
            {
                foreach (var tactic in tactics)
                {
                    foreach (var foe in foes)
                    {
                        foreach (var count in counts)
                        {
                            foreach (var teamCount in teamCounts)
                            {
                                foreach (var pet in pets)
                                {
                                    var cell = new Dictionary<string, string>(f, StringComparer.OrdinalIgnoreCase)
                                    {
                                        ["template"] = template,
                                        ["tactic"] = tactic,
                                        ["foe"] = foe,
                                        ["count"] = count,
                                        ["acount"] = teamCount,
                                    };

                                    if (pet == "-")
                                    {
                                        cell.Remove("pet");
                                    }
                                    else
                                    {
                                        cell["pet"] = pet;
                                    }

                                    foreach (var spec in BuildTrials(cell, lineNo))
                                    {
                                        yield return spec;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        private static IEnumerable<LabTrialSpec> BuildTrials(Dictionary<string, string> f, int lineNo)
        {
            int repeat = Int(f, "repeat", 1);

            for (int i = 0; i < repeat; ++i)
            {
                yield return new LabTrialSpec
                {
                    Template = Get(f, "template", lineNo),
                    Tactic = Tactic(f, "tactic"),
                    Foe = Get(f, "foe", lineNo),
                    FoeCount = Int(f, "count", 1),
                    TeamCount = Int(f, "acount", 1),
                    StartDistance = Int(f, "start", 6),
                    DuelTactic = Tactic(f, "foetactic"),
                    Pet = f.ContainsKey("pet") ? f["pet"] : null,
                    PetCount = Int(f, "petcount", 1),
                    FoePet = f.ContainsKey("foepet") ? f["foepet"] : null,
                    FoePetCount = Int(f, "foepetcount", 1),
                    Bystander = f.ContainsKey("bystander") ? f["bystander"] : null,
                    BystanderCount = Int(f, "bystandercount", 1),
                    Focus = !f.ContainsKey("focus") || f["focus"] != "false",
                    Reengage = !f.ContainsKey("reengage") || f["reengage"] != "false",
                    Timeout = TimeSpan.FromSeconds(Dbl(f, "timeout", 0.0)),
                    Group = f.ContainsKey("group") ? f["group"] : null,
                };
            }
        }

        /// <summary>
        /// A tactic name, where <c>default</c> means "whatever that build plays".
        ///
        /// The matrix line needs a tactic for every cell, but a class-versus-class
        /// matrix wants each build playing its own style -- an archer kiting and a
        /// mage casting -- not all twelve of them standing and swinging. Without
        /// this the only way to express that is twelve separate lines, and the one
        /// that gets mistyped is the one that reads as a class being weak.
        /// </summary>
        private static string Tactic(Dictionary<string, string> f, string key)
        {
            string v;

            if (!f.TryGetValue(key, out v) || v == "default" || v == "-")
            {
                return null;
            }

            return v;
        }

        private static string[] Split(string s)
        {
            return s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim())
                    .Where(x => x.Length > 0)
                    .ToArray();
        }

        private static string Get(Dictionary<string, string> f, string key, int lineNo)
        {
            string v;

            if (!f.TryGetValue(key, out v))
            {
                throw new FormatException(String.Format("Line {0}: missing required field {1}.", lineNo, key));
            }

            return v;
        }

        private static int Int(Dictionary<string, string> f, string key, int fallback)
        {
            string v;
            int r;
            return f.TryGetValue(key, out v) && Int32.TryParse(v, out r) ? r : fallback;
        }

        private static double Dbl(Dictionary<string, string> f, string key, double fallback)
        {
            string v;
            double r;
            return f.TryGetValue(key, out v)
                && Double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out r) ? r : fallback;
        }
    }
}
