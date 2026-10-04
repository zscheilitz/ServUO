using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Server.Mobiles;

namespace Server.Custom.Combat
{
    /// <summary>
    /// A command channel for a shard that stays up.
    ///
    /// The autorun path -- start, drain a batch, exit -- costs a world load and a
    /// script compile per experiment, and it forces a restart to change anything.
    /// This watches a text file instead: append a line, it runs, the reply lands in
    /// a sibling <c>.out</c>. One shard can then serve an entire session of
    /// experiments while a GM stands in an arena and watches them happen.
    ///
    /// Deliberately a file rather than a socket. It needs no port, no auth, no
    /// protocol, it works identically from a shell and from an editor, and the
    /// transcript of what was run is the file itself.
    /// </summary>
    public static class LabControl
    {
        public static string Path { get; set; }
        public static bool Enabled { get; set; }

        private static Timer m_Watcher;
        private static int m_Consumed;
        private static DateTime m_LastWrite = DateTime.MinValue;

        public static string OutPath { get { return Path + ".out"; } }

        public static void Configure()
        {
            Enabled = Config.Get("CombatLab.ControlEnabled", true);
            Path = Config.Get("CombatLab.ControlFile", "Logs/CombatLab/control.txt");
        }

        public static void Start()
        {
            if (!Enabled || m_Watcher != null)
            {
                return;
            }

            var dir = System.IO.Path.GetDirectoryName(Path);

            if (!String.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Start from the end of whatever is already there: a control file left
            // over from a previous session must not replay itself on boot.
            m_Consumed = File.Exists(Path) ? File.ReadAllLines(Path).Length : 0;

            m_Watcher = Timer.DelayCall(TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(1.0), Poll);

            Console.WriteLine("CombatLab: control channel at {0} (replies in {1}).", Path, OutPath);
            Reply("# ready. commands: batch, run, duel, status, abort, sweep, set, scan, routine, castle, god, live, dupes, era, atlas, ecology, quit");
        }

        private static void Poll()
        {
            try
            {
                if (!File.Exists(Path))
                {
                    return;
                }

                var stamp = File.GetLastWriteTimeUtc(Path);

                if (stamp == m_LastWrite)
                {
                    return;
                }

                m_LastWrite = stamp;

                var lines = File.ReadAllLines(Path);

                // Truncating the file is how a caller resets the transcript.
                if (lines.Length < m_Consumed)
                {
                    m_Consumed = 0;
                }

                for (int i = m_Consumed; i < lines.Length; ++i)
                {
                    Execute(lines[i]);
                }

                m_Consumed = lines.Length;
            }
            catch (IOException)
            {
                // Caught mid-write by the other side. It will still be there in a
                // second, and the timestamp has not been consumed.
                m_LastWrite = DateTime.MinValue;
            }
            catch (Exception ex)
            {
                Reply("! " + ex.Message);
            }
        }

        public static void Reply(string text)
        {
            try
            {
                File.AppendAllText(OutPath, text + Environment.NewLine);
            }
            catch (IOException)
            { }

            Console.WriteLine("CombatLab| {0}", text);
        }

        private static void Execute(string raw)
        {
            var line = (raw ?? "").Trim();

            if (line.Length == 0 || line.StartsWith("#"))
            {
                return;
            }

            var arg = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var verb = arg[0].ToLowerInvariant();

            Reply("> " + line);

            try
            {
                switch (verb)
                {
                    case "batch":
                        RunBatch(arg);
                        break;

                    case "run":
                        RunAdHoc(arg);
                        break;

                    case "duel":
                        RunDuel(arg);
                        break;

                    case "status":
                        Reply(String.Format(
                            "arenas {0} ({1} busy), running {2}, pending {3}, results {4}, batch '{5}'",
                            ArenaPool.SiteCount, ArenaPool.InUseCount, CombatLab.Active.Count,
                            CombatLab.PendingCount, CombatLab.ResultCount, CombatLab.BatchName ?? "-"));
                        Reply(FastClock.Status());
                        break;

                    case "abort":
                        CombatLab.Abort();
                        Reply("aborted");
                        break;

                    case "sweep":
                        Reply(String.Format("swept {0}", CombatLab.Sweep("control")));
                        break;

                    case "scan":
                        Reply(String.Format("{0} arena site(s)", ArenaPool.Rescan()));
                        break;

                    case "set":
                        Set(arg);
                        break;

                    case "ai":
                        SwapAI(arg);
                        break;

                    case "templates":
                        Templates(arg);
                        break;

                    case "weapons":
                        WeaponTable();
                        break;

                    case "tactics":
                        foreach (var kvp in LabTactic.Registry.OrderBy(k => k.Key))
                        {
                            var t = kvp.Value();
                            Reply(String.Format("{0,-18} {1}", kvp.Key, t.Purpose));
                        }
                        break;

                    // Not combat, but it wants the same thing the lab wants: an
                    // unattended shard, a compressed clock and a transcript. Sharing
                    // the channel beats standing up a second file watcher.
                    case "walk":
                        Server.Custom.Pathing.PathLab.Execute(arg.Skip(1).ToArray(), Reply);
                        break;

                    case "gear":
                        GearCheck(arg);
                        break;

                    // A headless session has no GM to type [save, and the world
                    // save is the one subsystem on this shard that has actually
                    // hung -- so the lab needs to be able to provoke one on demand
                    // and check what it wrote.
                    case "save":
                        Reply("saving");
                        World.Save(false, false);
                        Reply(String.Format("save finished: strategy {0}", SaveStrategy.Acquire().Name));
                        break;

                    case "quit":
                        Reply("shutting down");
                        Core.Kill(false);
                        break;

                    default:
                        Reply("! unknown command: " + verb);
                        break;
                }
            }
            catch (Exception ex)
            {
                Reply("! " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>Lists builds, with the budget arithmetic they claim to satisfy.</summary>
        private static void Templates(string[] arg)
        {
            var filter = arg.Length > 1 ? arg[1] : null;

            Reply(String.Format("{0,-14} {1,11}  {2,5}     {3,-14} {4,-14}",
                "name", "str/dex/int", "pts", "suit", "weapon"));

            foreach (var t in LabTemplate.Registry.Values.OrderBy(x => x.Name))
            {
                if (filter != null && t.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                Reply(LabTemplate.Describe(t));
            }

            int bad = LabTemplate.Invalid.Count();

            Reply(bad == 0
                ? "all templates within their declared budgets"
                : String.Format("! {0} template(s) out of budget and blocked from spawning", bad));
        }

        /// <summary>
        /// Spawns one bot, reads what it is actually wearing, and deletes it.
        ///
        /// The resist profile of a crafted suit is not written down anywhere -- it
        /// is the sum of six pieces, a material and an exceptional bonus, resolved
        /// at equip time. Reading it off a live bot is the only way to know what a
        /// row in the report was defended by, and cheaper than reading six armour
        /// tables and hoping.
        /// </summary>
        /// <summary>
        /// The weapon catalogue as the shard actually resolves it: skill, hand
        /// count, swing rate and damage band.
        ///
        /// Worth having as a command rather than reading off the class files,
        /// because two of the four columns are not in them. The skill comes from
        /// a base class through <c>Skill</c>, which picks the era's mapping at
        /// run time, and the layer for most weapons comes from tiledata rather
        /// than any override -- so static analysis reports the wrong hand count
        /// and the stock skill for a shard that has remapped either.
        /// </summary>
        private static void WeaponTable()
        {
            Reply(String.Format("{0,-17}{1,-9}{2,-11}{3,4}{4,9}{5,5}{6,8}{7,8}",
                "weapon", "skill", "hands", "spd", "damage", "str", "swing", "dps"));

            var rows = new List<string>();

            foreach (var name in LabGear.WeaponNames.ToArray())
            {
                var w = LabGear.BuildWeapon(name);

                if (w == null)
                {
                    continue;
                }

                try
                {
                    // 80 stamina, not the 100 the melee templates declare. A full
                    // plate suit is -20 dexterity (PlateChest alone is -8), and
                    // stamina tracks dexterity, so every plate wearer in this rig
                    // swings at 80. Quoting the delay at 100 would overstate every
                    // weapon by 11% and would not be a number any of them ever hit.
                    const int Stam = 80;

                    double delay = 15000.0 / ((Stam + 100) * (double)w.Speed);
                    double avg = (w.MinDamage + w.MaxDamage) / 2.0;

                    rows.Add(String.Format("{0,-17}{1,-9}{2,-11}{3,4}{4,9}{5,5}{6,8:0.00}{7,8:0.00}",
                        name,
                        w.Skill,
                        w.Layer == Layer.TwoHanded ? "two" : "one",
                        w.Speed,
                        w.MinDamage + "-" + w.MaxDamage,
                        w.StrRequirement,
                        delay,
                        avg / delay));
                }
                finally
                {
                    w.Delete();
                }
            }

            foreach (var r in rows.OrderBy(x => x))
            {
                Reply(r);
            }

            Reply(String.Format("{0} weapon(s). Swing is at 80 stamina -- what full plate leaves of a " +
                "100 dexterity build. Damage is the raw band before tactics, strength and quality.", rows.Count));
        }

        private static void GearCheck(string[] arg)
        {
            if (arg.Length < 2)
            {
                Reply("! usage: gear <template> | gear all");
                return;
            }

            // "gear all" is the pre-flight check. Every failure mode a template
            // has -- out of budget, overweight, a suit it cannot lift -- throws at
            // spawn, and a matrix that hits one of those an hour in has wasted the
            // hour. Proving the whole registry spawns takes a few seconds.
            if (arg[1].Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                int ok = 0;
                var bad = new List<string>();

                foreach (var t in LabTemplate.Registry.Values.OrderBy(x => x.Name))
                {
                    try
                    {
                        SpawnAndDrop(t);
                        ++ok;
                    }
                    catch (Exception ex)
                    {
                        bad.Add(t.Name);
                        Reply(String.Format("! {0}: {1}", t.Name, ex.Message));
                    }
                }

                Reply(String.Format("{0} template(s) spawn cleanly, {1} broken{2}",
                    ok, bad.Count, bad.Count == 0 ? "" : ": " + String.Join(", ", bad)));

                return;
            }

            var template = LabTemplate.Find(arg[1]);

            if (template == null)
            {
                Reply("! no such template: " + arg[1]);
                return;
            }

            if (template.Problem != null)
            {
                Reply("! out of budget: " + template.Problem);
                return;
            }

            var arena = ArenaPool.Acquire();

            if (arena == null)
            {
                Reply("! no free arena");
                return;
            }

            LabBot bot = null;

            try
            {
                bot = new LabBot();
                bot.MoveToWorld(arena.Center, arena.Map);
                template.Apply(bot);

                Reply(String.Format("{0}: {1} str / {2} dex / {3} int -> {4} hp, {5} mana, {6} stam",
                    template.Name, bot.Str, bot.Dex, bot.Int, bot.HitsMax, bot.ManaMax, bot.StamMax));

                Reply(String.Format("  resists phys {0} fire {1} cold {2} poison {3} energy {4}",
                    bot.PhysicalResistance, bot.FireResistance, bot.ColdResistance,
                    bot.PoisonResistance, bot.EnergyResistance));

                var weapon = bot.Weapon as Server.Items.BaseWeapon;

                Reply(String.Format("  weapon {0}, reach {1}, poison {2}",
                    weapon == null ? "(fists)" : weapon.GetType().Name,
                    weapon == null ? 1 : weapon.MaxRange,
                    weapon == null || weapon.Poison == null ? "none" : weapon.Poison.Name));

                Reply(String.Format("  load {0} of {1} stones, skills {2:0.#} pts",
                    Mobile.BodyWeight + bot.TotalWeight, bot.MaxWeight, template.SkillTotal));

                // List the pieces. The resist line above is a sum of six items, a
                // material and a skill, and there is no way to tell a full suit
                // from an empty one by looking at it.
                var worn = bot.Items
                              .OfType<Server.Items.BaseArmor>()
                              .Select(a => String.Format("{0}({1}/{2}/{3}/{4}/{5})",
                                  a.GetType().Name, a.PhysicalResistance, a.FireResistance,
                                  a.ColdResistance, a.PoisonResistance, a.EnergyResistance))
                              .ToList();

                Reply(String.Format("  worn {0}: {1}", worn.Count,
                    worn.Count == 0 ? "nothing" : String.Join(" ", worn)));

                Reply(String.Format("  resist skill contributes: magic resist {0:0.#}",
                    bot.Skills[SkillName.MagicResist].Value));

                if (!String.IsNullOrEmpty(template.Notes))
                {
                    Reply("  " + template.Notes);
                }
            }
            finally
            {
                if (bot != null)
                {
                    bot.Delete();
                }

                ArenaPool.Release(arena);
            }
        }

        /// <summary>Builds one bot from a template and immediately deletes it.</summary>
        private static void SpawnAndDrop(LabTemplate template)
        {
            var arena = ArenaPool.Acquire();

            if (arena == null)
            {
                throw new InvalidOperationException("no free arena");
            }

            LabBot bot = null;

            try
            {
                bot = new LabBot();
                bot.MoveToWorld(arena.Center, arena.Map);
                template.Apply(bot);
            }
            finally
            {
                if (bot != null)
                {
                    bot.Delete();
                }

                ArenaPool.Release(arena);
            }
        }

        private static void RunBatch(string[] arg)
        {
            if (arg.Length < 2)
            {
                Reply("! usage: batch <file>");
                return;
            }

            var specs = LabBatchFile.Load(arg[1]);

            CombatLab.BeginBatch(System.IO.Path.GetFileNameWithoutExtension(arg[1]));

            CombatLab.BatchComplete = results =>
            {
                var path = LabReport.Write(results, CombatLab.BatchName);
                Reply(String.Format("done: {0} trial(s) -> {1}", results.Count, path));

                foreach (var l in LabReport.Summarize(results))
                {
                    Reply(l);
                }
            };

            CombatLab.EnqueueAll(specs);
            Reply(String.Format("queued {0} trial(s)", specs.Count));
        }

        private static void RunAdHoc(string[] arg)
        {
            if (arg.Length < 4)
            {
                Reply("! usage: run <template> <tactic> <foe> [count] [repeat]");
                return;
            }

            var spec = new LabTrialSpec
            {
                Template = arg[1],
                Tactic = arg[2],
                Foe = arg[3],
                FoeCount = arg.Length > 4 ? Int32.Parse(arg[4]) : 1,
                Group = "adhoc",
            };

            Queue(spec, arg.Length > 5 ? Int32.Parse(arg[5]) : 1);
        }

        private static void RunDuel(string[] arg)
        {
            if (arg.Length < 5)
            {
                Reply("! usage: duel <template> <tactic> <template2> <tactic2> [repeat]");
                return;
            }

            var spec = new LabTrialSpec
            {
                Template = arg[1],
                Tactic = arg[2],
                Foe = "@" + arg[3],
                DuelTactic = arg[4],
                Group = "duel",
            };

            Queue(spec, arg.Length > 5 ? Int32.Parse(arg[5]) : 1);
        }

        private static void Queue(LabTrialSpec spec, int repeat)
        {
            if (!CombatLab.IsRunning)
            {
                CombatLab.BeginBatch("adhoc");

                CombatLab.BatchComplete = results =>
                {
                    foreach (var l in LabReport.Summarize(results))
                    {
                        Reply(l);
                    }
                };
            }

            for (int i = 0; i < repeat; ++i)
            {
                CombatLab.Enqueue(spec);
            }

            Reply(String.Format("queued {0} x {1}", repeat, spec.Label));
        }

        private static void Set(string[] arg)
        {
            if (arg.Length < 2)
            {
                Reply("! usage: set <key> <value>");
                return;
            }

            var key = arg[1].ToLowerInvariant();

            // rlreward reports rather than assigns, so it is the one key that is
            // complete without a value. Checking arity per key rather than up
            // front is what lets a query read as a query.
            if (arg.Length < 3 && key != "rlreward")
            {
                Reply("! usage: set <key> <value>");
                return;
            }

            var val = arg.Length > 2 ? arg[2] : null;

            switch (key)
            {
                case "concurrency":
                    CombatLab.Concurrency = Int32.Parse(val);
                    break;

                // Reward shape, live. These exist so a reward ablation is a
                // control command rather than a config edit and a reboot: an arm
                // is one line, and the shard, the arenas and the world stay
                // exactly as they were between arms, which is most of what makes
                // two arms comparable in the first place.
                case "rlskip":
                    RlBridge.FrameSkip = Math.Max(1, Int32.Parse(val));
                    break;

                case "rlwin":
                    RlBridge.WinReward = Dbl(val);
                    break;

                case "rlloss":
                    RlBridge.LossReward = Dbl(val);
                    break;

                case "rldraw":
                    RlBridge.TimeoutPenalty = Dbl(val);
                    break;

                case "rlspeed":
                    RlBridge.WinSpeedBonus = Dbl(val);
                    break;

                case "rlshaping":
                    RlBridge.ShapingScale = Dbl(val);
                    break;

                case "rlstepcost":
                    RlBridge.StepCost = Dbl(val);
                    break;

                case "rlmotion":
                    RlBridge.MotionFields = Dbl(val) != 0.0;
                    break;

                // One line naming every term, so a run log records the reward the
                // numbers underneath it were actually produced by. Reconstructing
                // that afterwards from shell history is how ablations get mixed up.
                case "rlreward":
                    Reply(String.Format(
                        "skip={0} win={1} loss={2} draw={3} speed={4} shaping={5} stepcost={6} motion={7}",
                        RlBridge.FrameSkip, RlBridge.WinReward, RlBridge.LossReward,
                        RlBridge.TimeoutPenalty, RlBridge.WinSpeedBonus,
                        RlBridge.ShapingScale, RlBridge.StepCost,
                        RlBridge.MotionFields ? 1 : 0));
                    return;

                case "timeout":
                    CombatLab.TrialTimeout = TimeSpan.FromSeconds(Dbl(val));
                    break;

                // Returns its own reply rather than falling through to the generic
                // echo below: engaging can refuse, and the refusal is the interesting part.
                case "fast":
                    Reply(FastClock.Apply(val));
                    return;

                // Duels only work on a Felucca-ruleset map: TrammelRules route
                // every player-on-player harmful action through AllowHarmfulHandler,
                // which refuses, so a duel there is two bots standing still.
                case "map":
                    var map = Map.Parse(val);

                    if (map == null || map == Map.Internal)
                    {
                        Reply("! no such map: " + val);
                        return;
                    }

                    CombatLab.ArenaMap = map;
                    Reply(String.Format("map = {0}, {1} arena site(s)", map, ArenaPool.Rescan()));
                    return;

                default:
                    Reply("! unknown key: " + key);
                    return;
            }

            Reply(String.Format("{0} = {1}", key, val));
        }

        /// <summary>
        /// Repoints every spawn of a type at a different AI, live.
        ///
        /// This is the closest thing to hot-swapping behaviour that the engine
        /// allows: script assemblies are compiled once at boot, but which AI object
        /// a creature runs is just a field, and BaseCreature.AI rebuilds it.
        /// </summary>
        private static void SwapAI(string[] arg)
        {
            if (arg.Length < 3)
            {
                Reply("! usage: ai <CreatureType> <AIType>   e.g. ai Troll AI_Archer");
                return;
            }

            var type = ScriptCompiler.FindTypeByName(arg[1]);

            if (type == null)
            {
                Reply("! no such creature type: " + arg[1]);
                return;
            }

            AIType ai;

            try
            {
                ai = (AIType)Enum.Parse(typeof(AIType), arg[2], true);
            }
            catch
            {
                Reply("! no such AIType: " + arg[2] + " (try AI_Melee, AI_Mage, AI_Archer)");
                return;
            }

            int n = 0;

            foreach (var m in World.Mobiles.Values)
            {
                var bc = m as BaseCreature;

                if (bc != null && !bc.Deleted && type.IsInstanceOfType(bc))
                {
                    bc.AI = ai;
                    ++n;
                }
            }

            // Also remember it, so spawns the lab creates from here on get it too.
            LabTrial.AIOverrides[type.Name] = ai;

            Reply(String.Format("repointed {0} live {1}(s) at {2}, and every {1} spawned from now on",
                n, type.Name, ai));
        }

        private static bool Truthy(string s)
        {
            return s == "1" || s.Equals("on", StringComparison.OrdinalIgnoreCase)
                || s.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        private static double Dbl(string s)
        {
            return Double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
