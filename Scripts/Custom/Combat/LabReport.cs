using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Server.Custom.Combat
{
    /// <summary>Aggregated numbers for one template/tactic/foe cell.</summary>
    public class LabCell
    {
        public string Group { get; set; }
        public string Template { get; set; }
        public string Tactic { get; set; }
        public string Foe { get; set; }
        public int FoeCount { get; set; }

        /// <summary>
        /// Bots on the side under test.
        ///
        /// Part of the cell key, which matters more than it looks: gang size is
        /// swept on one matrix line, so leaving it out of the key would collapse
        /// one-versus-one and five-versus-one into a single row with an averaged
        /// win rate somewhere in between -- a number that describes no fight that
        /// was ever run.
        /// </summary>
        public int TeamSize { get; set; }

        /// <summary>Pet the side under test fielded. Part of the key.</summary>
        public string Pet { get; set; }

        public List<LabResult> Rows { get; private set; }

        public LabCell()
        {
            Rows = new List<LabResult>();
        }

        public int Trials { get { return Rows.Count; } }
        public int Wins { get { return Rows.Count(r => r.Outcome == LabOutcome.Win); } }
        public int Losses { get { return Rows.Count(r => r.Outcome == LabOutcome.Loss); } }
        public int Timeouts { get { return Rows.Count(r => r.Outcome == LabOutcome.Timeout); } }

        /// <summary>Fights where both sides died. Neither a win nor a loss.</summary>
        public int Draws { get { return Rows.Count(r => r.Outcome == LabOutcome.Draw); } }
        public int Faults { get { return Rows.Count(r => r.Outcome == LabOutcome.Fault); } }

        public double WinRate { get { return Trials == 0 ? 0.0 : (double)Wins / Trials; } }

        /// <summary>Wins in which the player was never touched. The cheese signal.</summary>
        public int UntouchedWins { get { return Rows.Count(r => r.Untouched); } }

        public double MeanKillSeconds
        {
            get
            {
                var wins = Rows.Where(r => r.Outcome == LabOutcome.Win).ToList();
                return wins.Count == 0 ? 0.0 : wins.Average(r => r.Seconds);
            }
        }

        public double MeanDamageTaken { get { return Trials == 0 ? 0.0 : Rows.Average(r => (double)r.DamageTaken); } }
        public double MeanIncomingDps { get { return Trials == 0 ? 0.0 : Rows.Average(r => r.DamageTakenPerSecond); } }
        public double MeanOutgoingDps { get { return Trials == 0 ? 0.0 : Rows.Average(r => r.DamageDealtPerSecond); } }
        public double MeanBandages { get { return Trials == 0 ? 0.0 : Rows.Average(r => (double)r.Bandages); } }
        public double MeanPotions { get { return Trials == 0 ? 0.0 : Rows.Average(r => (double)r.Potions); } }
        public double MeanDistance { get { return Trials == 0 ? 0.0 : Rows.Average(r => r.MeanDistance); } }

        /// <summary>
        /// Worst health the player ever reached, averaged over wins. A win rate of
        /// 1.0 says nothing on its own -- this says whether it was ever close.
        /// </summary>
        public double MeanLowHealthFraction
        {
            get
            {
                var wins = Rows.Where(r => r.Outcome == LabOutcome.Win && r.BotHitsMax > 0).ToList();
                return wins.Count == 0 ? 0.0 : wins.Average(r => (double)r.BotHitsLow / r.BotHitsMax);
            }
        }

        /// <summary>
        /// Members of the side under test who died, averaged. A gang can win a
        /// trial and still have been a disaster, and the win rate alone hides it.
        /// </summary>
        public double MeanTeamDeaths
        {
            get { return Trials == 0 ? 0.0 : Rows.Average(r => (double)r.TeamDeaths); }
        }

        public double MeanFoeDeaths
        {
            get { return Trials == 0 ? 0.0 : Rows.Average(r => (double)r.FoeDeaths); }
        }

        /// <summary>
        /// Peak skill points fighting for the side under test that its build budget
        /// never paid for. Zero for an honest build; several hundred for anything
        /// with a pet or a summon.
        /// </summary>
        public double MeanBorrowed
        {
            get { return Trials == 0 ? 0.0 : Rows.Average(r => (double)r.BorrowedPoints); }
        }

        public double MeanFoeBorrowed
        {
            get { return Trials == 0 ? 0.0 : Rows.Average(r => (double)r.FoeBorrowedPoints); }
        }

        public string Key
        {
            get { return String.Format("{0}x{1}|{2}|{3}|x{4}", Template, TeamSize, Tactic, Foe, FoeCount); }
        }
    }

    public static class LabReport
    {
        public static List<LabCell> Aggregate(IEnumerable<LabResult> results)
        {
            var cells = new Dictionary<string, LabCell>();

            foreach (var r in results)
            {
                var key = String.Format("{0}|{1}|{2}|{3}|{4}|{5}",
                    r.Group, r.Template, r.Tactic, r.Foe, r.FoeCount, r.TeamSize) + "|" + (r.Pet ?? "");

                LabCell cell;

                if (!cells.TryGetValue(key, out cell))
                {
                    cell = new LabCell
                    {
                        Group = r.Group,
                        Template = r.Template,
                        Tactic = r.Tactic,
                        Foe = r.Foe,
                        FoeCount = r.FoeCount,
                        TeamSize = r.TeamSize,
                        Pet = r.Pet,
                    };

                    cells[key] = cell;
                }

                cell.Rows.Add(r);
            }

            return cells.Values
                        .OrderBy(c => c.Group)
                        .ThenBy(c => c.Foe)
                        .ThenBy(c => c.Template)
                        .ThenBy(c => c.Tactic)
                        .ToList();
        }

        /// <summary>Writes the per-trial CSV and the aggregate CSV; returns the directory.</summary>
        public static string Write(IEnumerable<LabResult> results, string batchName)
        {
            var rows = results.ToList();

            var dir = CombatLab.OutputDirectory;
            Directory.CreateDirectory(dir);

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var safe = String.IsNullOrEmpty(batchName) ? "batch" : batchName;

            var trialsPath = Path.Combine(dir, String.Format("{0}-{1}-trials.csv", stamp, safe));
            var cellsPath = Path.Combine(dir, String.Format("{0}-{1}-summary.csv", stamp, safe));

            WriteTrials(trialsPath, rows);
            WriteCells(cellsPath, Aggregate(rows));

            return cellsPath;
        }

        private static void WriteTrials(string path, List<LabResult> rows)
        {
            var sb = new StringBuilder();

            sb.AppendLine(String.Join(",",
                "group", "template", "tactic", "foe", "count", "team_size", "pet", "outcome", "seconds",
                "team_deaths", "foe_deaths", "borrowed_pts", "foe_borrowed_pts",
                "hits_max", "hits_left", "hits_low", "stam_low", "dmg_taken", "dmg_dealt", "foe_hp_pool",
                "dps_in", "dps_out", "swings", "swings_hit", "bandages", "potions", "spells",
                "mean_distance", "target_misses", "note",
                "spells_disturbed", "foe_paralyzed_s", "breakdown", "foe_breakdown"));

            foreach (var r in rows)
            {
                sb.AppendLine(String.Join(",",
                    Csv(r.Group), Csv(r.Template), Csv(r.Tactic), Csv(r.Foe), r.FoeCount, r.TeamSize, Csv(r.Pet),
                    r.Outcome, F(r.Seconds),
                    r.TeamDeaths, r.FoeDeaths, r.BorrowedPoints, r.FoeBorrowedPoints,
                    r.BotHitsMax, r.BotHitsLeft, r.BotHitsLow, r.BotStamLow, r.DamageTaken, r.DamageDealt, r.FoeHitsTotal,
                    F(r.DamageTakenPerSecond), F(r.DamageDealtPerSecond),
                    r.Swings, r.SwingsHit, r.Bandages, r.Potions, r.Spells,
                    F(r.MeanDistance), r.TargetMisses, Csv(r.Note),
                    r.SpellsDisturbed, F(r.FoeParalyzedSeconds), Csv(r.Breakdown), Csv(r.FoeBreakdown)));
            }

            File.WriteAllText(path, sb.ToString());
        }

        private static void WriteCells(string path, List<LabCell> cells)
        {
            var sb = new StringBuilder();

            sb.AppendLine(String.Join(",",
                "group", "template", "tactic", "foe", "count", "team_size", "pet", "trials",
                "wins", "losses", "timeouts", "draws", "faults", "win_rate", "untouched_wins",
                "mean_team_deaths", "mean_foe_deaths", "mean_borrowed_pts", "mean_foe_borrowed_pts",
                "mean_kill_s", "mean_dmg_taken", "mean_dps_in", "mean_dps_out",
                "mean_low_hp_frac", "mean_bandages", "mean_potions", "mean_distance"));

            foreach (var c in cells)
            {
                sb.AppendLine(String.Join(",",
                    Csv(c.Group), Csv(c.Template), Csv(c.Tactic), Csv(c.Foe), c.FoeCount, c.TeamSize, Csv(c.Pet), c.Trials,
                    c.Wins, c.Losses, c.Timeouts, c.Draws, c.Faults, F(c.WinRate), c.UntouchedWins,
                    F(c.MeanTeamDeaths), F(c.MeanFoeDeaths), F(c.MeanBorrowed), F(c.MeanFoeBorrowed),
                    F(c.MeanKillSeconds), F(c.MeanDamageTaken), F(c.MeanIncomingDps), F(c.MeanOutgoingDps),
                    F(c.MeanLowHealthFraction), F(c.MeanBandages), F(c.MeanPotions), F(c.MeanDistance)));
            }

            File.WriteAllText(path, sb.ToString());
        }

        public static void WriteConsoleSummary(IEnumerable<LabResult> results)
        {
            foreach (var line in Summarize(results))
            {
                Console.WriteLine(line);
            }
        }

        /// <summary>Fixed-width summary, shared by the console and the in-game command.</summary>
        public static List<string> Summarize(IEnumerable<LabResult> results)
        {
            var cells = Aggregate(results);
            var lines = new List<string>();

            lines.Add(String.Format(
                "{0,-22} {1,-13} {2,-15} {3,3} {4,6} {5,7} {6,7} {7,7} {8,7} {9,5} {10,6}",
                "foe", "template", "tactic", "n", "win%", "kill_s", "dmg_in", "dps_in", "low_hp",
                "dead", "borrow"));

            foreach (var c in cells)
            {
                lines.Add(String.Format(
                    "{0,-22} {1,-13} {2,-15} {3,3} {4,5:0}% {5,7:0.0} {6,7:0} {7,7:0.0} {8,6:0}% {9,5:0.0} {10,6:0}",
                    Trim(c.Foe + (c.FoeCount > 1 ? " x" + c.FoeCount : ""), 22),
                    Trim(c.Template + (c.TeamSize > 1 ? " x" + c.TeamSize : ""), 13),
                    Trim(c.Tactic, 15),
                    c.Trials,
                    c.WinRate * 100.0,
                    c.MeanKillSeconds,
                    c.MeanDamageTaken,
                    c.MeanIncomingDps,
                    c.MeanLowHealthFraction * 100.0,
                    c.MeanTeamDeaths,
                    c.MeanBorrowed));
            }

            return lines;
        }

        private static string Trim(string s, int n)
        {
            s = s ?? "";
            return s.Length <= n ? s : s.Substring(0, n);
        }

        private static string F(double d)
        {
            return d.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string Csv(string s)
        {
            if (String.IsNullOrEmpty(s))
            {
                return "";
            }

            return s.IndexOfAny(new[] { ',', '"', '\n' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
        }
    }
}
