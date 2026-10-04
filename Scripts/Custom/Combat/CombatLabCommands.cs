using System;
using System.Collections.Generic;
using System.Linq;

using Server.Commands;

namespace Server.Custom.Combat
{
    public class CombatLabCommands
    {
        public static void Initialize()
        {
            CommandSystem.Register("CombatLab", AccessLevel.Administrator, OnCommand);
        }

        [Usage("CombatLab [status|scan|run|batch|abort|sweep|templates|tactics|report|goto]")]
        [Description("Headless combat testing: runs scripted players against spawns and reports the numbers.")]
        private static void OnCommand(CommandEventArgs e)
        {
            var from = e.Mobile;
            var sub = e.Length > 0 ? e.GetString(0).ToLowerInvariant() : "status";

            try
            {
                switch (sub)
                {
                    case "status":
                        Status(from);
                        break;

                    case "scan":
                        from.SendMessage(0x40, "{0} arena site(s) available.", ArenaPool.Rescan());
                        break;

                    case "run":
                        Run(from, e);
                        break;

                    case "batch":
                        Batch(from, e);
                        break;

                    case "abort":
                        CombatLab.Abort();
                        from.SendMessage(0x22, "CombatLab aborted.");
                        break;

                    case "sweep":
                        from.SendMessage(0x40, "Swept {0} mobile(s).", CombatLab.Sweep("manual"));
                        break;

                    case "templates":
                        foreach (var t in LabTemplate.Registry.Values)
                        {
                            from.SendMessage(0x3B2, "{0}: {1}/{2}/{3}, {4} skills, default tactic {5}",
                                t.Name, t.Str, t.Dex, t.Int, t.Skills.Count, t.DefaultTactic);
                        }
                        break;

                    case "tactics":
                        foreach (var kvp in LabTactic.Registry)
                        {
                            var inst = kvp.Value();
                            from.SendMessage(0x3B2, "{0}: {1}", inst.Name, inst.Purpose);
                        }
                        break;

                    case "report":
                        Report(from);
                        break;

                    case "goto":
                        Goto(from);
                        break;

                    default:
                        from.SendMessage(0x22, "Usage: [CombatLab status|scan|run|batch|abort|sweep|templates|tactics|report|goto");
                        break;
                }
            }
            catch (Exception ex)
            {
                from.SendMessage(0x22, "CombatLab: {0}", ex.Message);
            }
        }

        private static void Status(Mobile from)
        {
            ArenaPool.EnsureScanned();

            from.SendMessage(0x40, "CombatLab v{0}. {1} arena(s), {2} in use.",
                CombatLab.Version, ArenaPool.SiteCount, ArenaPool.InUseCount);

            from.SendMessage(0x40, "{0} running, {1} pending, {2} result(s) in batch '{3}'.",
                CombatLab.Active.Count, CombatLab.PendingCount, CombatLab.ResultCount, CombatLab.BatchName ?? "-");

            if (!LabBot.MovementClockAvailable)
            {
                from.SendMessage(0x22,
                    "WARNING: the player movement clock could not be reached. Archery and kiting results will be wrong.");
            }

            foreach (var t in CombatLab.Active)
            {
                from.SendMessage(0x3B2, "  #{0} {1} at {2}", t.Serial, t.Spec.Label, t.Arena);
            }
        }

        /// <summary>[CombatLab run &lt;template&gt; &lt;tactic&gt; &lt;foe&gt; [count] [repeat]</summary>
        private static void Run(Mobile from, CommandEventArgs e)
        {
            if (e.Length < 4)
            {
                from.SendMessage(0x22, "Usage: [CombatLab run <template> <tactic> <foe> [foecount] [repeat]");
                return;
            }

            var spec = new LabTrialSpec
            {
                Template = e.GetString(1),
                Tactic = e.GetString(2),
                Foe = e.GetString(3),
                FoeCount = e.Length > 4 ? e.GetInt32(4) : 1,
                Group = "adhoc",
            };

            int repeat = e.Length > 5 ? e.GetInt32(5) : 1;

            if (LabTemplate.Find(spec.Template) == null)
            {
                from.SendMessage(0x22, "No such template: {0}", spec.Template);
                return;
            }

            if (LabTactic.Create(spec.Tactic) == null)
            {
                from.SendMessage(0x22, "No such tactic: {0}", spec.Tactic);
                return;
            }

            if (ScriptCompiler.FindTypeByName(spec.Foe) == null)
            {
                from.SendMessage(0x22, "No such creature: {0}", spec.Foe);
                return;
            }

            if (!CombatLab.IsRunning)
            {
                CombatLab.BeginBatch("adhoc");
            }

            for (int i = 0; i < repeat; ++i)
            {
                CombatLab.Enqueue(spec);
            }

            from.SendMessage(0x40, "Queued {0} x {1}.", repeat, spec.Label);
        }

        private static void Batch(Mobile from, CommandEventArgs e)
        {
            if (e.Length < 2)
            {
                from.SendMessage(0x22, "Usage: [CombatLab batch <file>");
                return;
            }

            var path = e.GetString(1);
            var specs = LabBatchFile.Load(path);

            CombatLab.BeginBatch(System.IO.Path.GetFileNameWithoutExtension(path));

            CombatLab.BatchComplete = results =>
            {
                var outPath = LabReport.Write(results, CombatLab.BatchName);
                from.SendMessage(0x40, "CombatLab: {0} trial(s) done -> {1}", results.Count, outPath);

                foreach (var line in LabReport.Summarize(results))
                {
                    from.SendMessage(0x3B2, line);
                }
            };

            CombatLab.EnqueueAll(specs);

            from.SendMessage(0x40, "Queued {0} trial(s) from {1}.", specs.Count, path);
        }

        private static void Report(Mobile from)
        {
            if (CombatLab.ResultCount == 0)
            {
                from.SendMessage(0x22, "No results yet.");
                return;
            }

            foreach (var line in LabReport.Summarize(CombatLab.Results))
            {
                from.SendMessage(0x3B2, line);
            }
        }

        private static void Goto(Mobile from)
        {
            ArenaPool.EnsureScanned();

            var live = CombatLab.Active.FirstOrDefault();
            var arena = live != null ? live.Arena : ArenaPool.Sites.FirstOrDefault();

            if (arena == null)
            {
                from.SendMessage(0x22, "No arena sites found. Try [CombatLab scan.");
                return;
            }

            from.MoveToWorld(arena.Center, arena.Map);
            from.SendMessage(0x40, "Moved to arena {0}.", arena);
        }
    }
}
