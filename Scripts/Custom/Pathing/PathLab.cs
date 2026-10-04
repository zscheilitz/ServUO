using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Server.Commands;
using Server.Mobiles;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// A harness for watching long walks happen.
    ///
    /// Continental pathing cannot be evaluated by reading the code. A route is either
    /// walkable by a real mobile under the real movement rules or it is not, and the
    /// only way to find out is to put a creature on it and see where it stops. That
    /// takes about forty minutes of game time for Trinsic to Minoc, which is why this
    /// is built to run under FastClock and to say everything it knows in a log rather
    /// than to a GM standing there watching.
    ///
    /// Reachable three ways: `[PathLab` in game, a `walk` line on the CombatLab control
    /// channel, and Config/Pathing.cfg for an unattended run at boot.
    /// </summary>
    public static class PathLab
    {
        private static readonly List<ITrip> m_Trips = new List<ITrip>();

        internal interface ITrip
        {
            void Abort(string why);
            string Describe();
        }

        /// <summary>Only the old continental LongWalk area; Lost Lands and dungeons are not road country.</summary>
        public static int NetWidth { get; set; }
        private static StreamWriter m_Log;

        public static bool AutoRun { get; set; }
        public static string AutoRunLine { get; set; }
        public static string LogPath { get; set; }

        public static void Configure()
        {
            AutoRun = Config.Get("Pathing.AutoRun", false);
            AutoRunLine = Config.Get("Pathing.AutoRunLine", "go trinsicwoods minoc 1");
            LogPath = Config.Get("Pathing.LogPath", "Logs/Pathing/pathlab.log");

            RoadGraph.JumpCells = Config.Get("Pathing.RoadJumpCells", RoadGraph.JumpCells);
            RoadGraph.JumpPenalty = Config.Get("Pathing.RoadJumpPenalty", RoadGraph.JumpPenalty);
            RoadGraph.EntryRadius = Config.Get("Pathing.RoadEntryRadius", RoadGraph.EntryRadius);

            RoutePlan.CoarseMax = Config.Get("Pathing.CoarseMax", RoutePlan.CoarseMax);
            RoutePlan.RoadSpacing = Config.Get("Pathing.RoadSpacing", RoutePlan.RoadSpacing);
            RoutePlan.ScanMargin = Config.Get("Pathing.ScanMargin", RoutePlan.ScanMargin);

            NetWidth = Config.Get("Pathing.NetWidth", 5120);
            RoadNetwork.LandmarkSpacing = Config.Get("Pathing.NetLandmarkSpacing", RoadNetwork.LandmarkSpacing);
            RoadNetwork.ShortBridgeTiles = Config.Get("Pathing.NetShortBridgeTiles", RoadNetwork.ShortBridgeTiles);
            RoadNetwork.LongBridgeTiles = Config.Get("Pathing.NetLongBridgeTiles", RoadNetwork.LongBridgeTiles);
            RoadNetwork.MinLongComponent = Config.Get("Pathing.NetMinLongComponent", RoadNetwork.MinLongComponent);
            RoadRouter.GridOnlyMax = Config.Get("Pathing.GridOnlyMax", RoadRouter.GridOnlyMax);
            WalkGrid.OffRoadPercent = Config.Get("Pathing.OffRoadPercent", WalkGrid.OffRoadPercent);
            WalkGrid.Builder.SliceMs = Config.Get("Pathing.GridSliceMs", WalkGrid.Builder.SliceMs);

            // Cell size. Safe to raise now that a cell carries one node per component
            // rather than one node full stop, but it invalidates the cached grid: a file
            // records its pitch and is rejected when it does not match, so changing this
            // means `walk grid build`.
            WalkGrid.Pitch = Math.Max(1, Math.Min(WalkGrid.MaxPitch, Config.Get("Pathing.GridPitch", WalkGrid.Pitch)));

            // The HPA* alternative. Its file records pitch, spacing and off-road percent
            // and is refused if any differ, so a change here means `walk hpa build`.
            HpaGrid.Pitch = Math.Max(HpaGrid.MinPitch, Math.Min(HpaGrid.MaxPitch, Config.Get("Pathing.HpaPitch", HpaGrid.Pitch)));
            HpaGrid.PortalSpacing = Math.Max(1, Config.Get("Pathing.HpaPortalSpacing", HpaGrid.PortalSpacing));
            HpaGrid.OffRoadPercent = HpaGrid.ClampPercent(Config.Get("Pathing.HpaOffRoadPercent", HpaGrid.OffRoadPercent));
            HpaGrid.RoughPercent = HpaGrid.ClampPercent(Config.Get("Pathing.HpaRoughPercent", HpaGrid.RoughPercent));
            HpaGrid.HeuristicPercent = Math.Max(0, Config.Get("Pathing.HpaHeuristicPercent", HpaGrid.HeuristicPercent));
            HpaGrid.Builder.SliceMs = Config.Get("Pathing.HpaSliceMs", HpaGrid.Builder.SliceMs);
            HpaGrid.RouteMemory = Config.Get("Pathing.HpaRouteMemory", HpaGrid.RouteMemory);
            HpaGrid.AutoBuild = Config.Get("Pathing.HpaAutoBuild", HpaGrid.AutoBuild);
            Gait.LeadSteps = Config.Get("Pathing.GaitLeadSteps", Gait.LeadSteps);
            Gait.MinStepMs = Config.Get("Pathing.GaitMinStepMs", Gait.MinStepMs);
            Gait.MatchAnimation = Config.Get("Pathing.GaitMatchAnimation", Gait.MatchAnimation);

            var planner = Config.Get("Pathing.Planner", "road");

            if (JourneyPlanners.Named(planner) == null)
            {
                Console.WriteLine("Pathing: no planner called '{0}' (road or hpa); using road", planner);
            }
            else
            {
                JourneyPlanners.Select(planner);
            }
        }

        public static void Initialize()
        {
            CommandSystem.Register("PathLab", AccessLevel.Administrator, OnCommand);

            EventSink.ServerStarted += () =>
            {
                Sweep();

                if (AutoRun)
                {
                    Timer.DelayCall(TimeSpan.FromSeconds(2.0), () => Execute(AutoRunLine.Split(' '), Say));
                }
            };
        }

        /// <summary>Test creatures are ordinary mobiles and do persist. Clear strays.</summary>
        private static void Sweep()
        {
            var dead = new List<Mobile>();

            foreach (var m in World.Mobiles.Values)
            {
                if (m is PathWalker)
                {
                    dead.Add(m);
                }
            }

            foreach (var m in dead)
            {
                m.Delete();
            }

            if (dead.Count > 0)
            {
                Console.WriteLine("PathLab: removed {0} leftover walker(s).", dead.Count);
            }
        }

        // -- places ------------------------------------------------------------

        private class Place
        {
            public string Name;
            public Point3D Point;
            public Rectangle2D Box;
            public bool Random;
        }

        /// <summary>
        /// Fixed points are moongate arrival tiles where possible -- known standable,
        /// and inside a guarded region. Boxes are sampled per use, which is the point of
        /// "random woods": one lucky clearing proves nothing about a planner.
        /// </summary>
        private static readonly Place[] m_Places =
        {
            new Place { Name = "britain", Point = new Point3D(1336, 1997, 5) },
            new Place { Name = "trinsic", Point = new Point3D(1828, 2948, -20) },
            new Place { Name = "minoc", Point = new Point3D(2476, 413, 15) },
            new Place { Name = "vesper", Point = new Point3D(2899, 676, 0) },
            new Place { Name = "cove", Point = new Point3D(2237, 1214, 0) },
            new Place { Name = "yew", Point = new Point3D(771, 752, 5) },
            new Place { Name = "skara", Point = new Point3D(643, 2067, 5) },
            new Place { Name = "moonglow", Point = new Point3D(4467, 1283, 5) },

            // South of Trinsic's wall, north of the jungle proper: scrub and woodland
            // either side of the road that runs down to the Terathan keep.
            new Place
            {
                Name = "trinsicwoods",
                Box = new Rectangle2D(1760, 3020, 220, 180),
                Random = true
            },

            new Place
            {
                Name = "britainwoods",
                Box = new Rectangle2D(1250, 1450, 240, 200),
                Random = true
            }
        };

        private static bool Resolve(string token, Map map, out Point3D point, out string label)
        {
            point = Point3D.Zero;
            label = token;

            foreach (var p in m_Places)
            {
                if (!Insensitive.Equals(p.Name, token))
                {
                    continue;
                }

                if (!p.Random)
                {
                    point = p.Point;
                    return true;
                }

                for (var attempt = 0; attempt < 400; attempt++)
                {
                    var x = p.Box.X + Utility.Random(p.Box.Width);
                    var y = p.Box.Y + Utility.Random(p.Box.Height);
                    var z = map.GetAverageZ(x, y);

                    if (!map.CanSpawnMobile(x, y, z))
                    {
                        continue;
                    }

                    point = new Point3D(x, y, z);
                    label = String.Format("{0} ({1}, {2}, {3})", token, x, y, z);
                    return true;
                }

                return false;
            }

            var parts = token.Split(',');

            if (parts.Length >= 2)
            {
                int px, py;

                if (Int32.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out px) &&
                    Int32.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out py))
                {
                    var pz = parts.Length > 2
                        ? Int32.Parse(parts[2], CultureInfo.InvariantCulture)
                        : map.GetAverageZ(px, py);

                    point = new Point3D(px, py, pz);
                    return true;
                }
            }

            return false;
        }

        // -- command surface ----------------------------------------------------

        [Usage("PathLab <places|road|go|status|stop> ...")]
        [Description("Plans and runs long-distance walks, logging what happened.")]
        private static void OnCommand(CommandEventArgs e)
        {
            var from = e.Mobile;

            Execute(e.Arguments, text => from.SendMessage(text));
        }

        private static void Say(string text)
        {
            Console.WriteLine("PathLab| {0}", text);
        }

        /// <summary>Shared by the in-game command, the control channel and AutoRun.</summary>
        public static void Execute(string[] arg, Action<string> reply)
        {
            var verb = arg.Length > 0 ? arg[0].ToLowerInvariant() : "status";

            try
            {
                switch (verb)
                {
                    case "places":
                        foreach (var p in m_Places)
                        {
                            reply(String.Format("{0,-14} {1}", p.Name,
                                p.Random ? "random in " + p.Box : p.Point.ToString()));
                        }
                        break;

                    case "road":
                        Road(arg, reply);
                        break;

                    case "tiles":
                        Tiles(arg, reply);
                        break;

                    case "comp":
                        foreach (var line in RoadGraph.Components(Map.Felucca,
                            arg.Length > 1 ? Int32.Parse(arg[1]) : 12))
                        {
                            reply(line);
                        }
                        break;

                    case "plan":
                        PlanOnly(arg, reply);
                        break;

                    case "go":
                        Go(arg, reply);
                        break;

                    case "net":
                        Net(arg, reply);
                        break;

                    case "route":
                        Route(arg, reply);
                        break;

                    case "map":
                        MapAt(arg, reply);
                        break;

                    case "trek":
                        StartTrek(arg, reply);
                        break;

                    case "grid":
                        Grid(arg, reply);
                        break;

                    case "hpa":
                        Hpa(arg, reply);
                        break;

                    case "planner":
                        reply(arg.Length > 1
                            ? JourneyPlanners.Select(arg[1])
                            : String.Format("default planner: {0} (road {1}, hpa {2})", JourneyPlanners.Default.Name,
                                JourneyPlanners.Road.Available(Map.Felucca) ? "built" : "not built",
                                JourneyPlanners.Hpa.Available(Map.Felucca) ? "built" : "not built"));
                        break;

                    // gait [lead <n>|floor <ms>|match on|off] -- the walkers' cadence, and its knobs.
                    case "gait":
                        {
                            int n;

                            if (arg.Length > 2 && Int32.TryParse(arg[2], out n))
                            {
                                if (arg[1] == "lead")
                                {
                                    Gait.LeadSteps = Math.Max(0, Math.Min(5, n));
                                }
                                else if (arg[1] == "floor")
                                {
                                    Gait.MinStepMs = Math.Max(50, n);
                                }
                            }
                            else if (arg.Length > 2 && arg[1] == "match")
                            {
                                Gait.MatchAnimation = arg[2] == "on" || arg[2] == "true" || arg[2] == "1";
                            }

                            reply(Gait.DescribeAll());
                            break;
                        }

                    case "stop":
                        foreach (var t in m_Trips.ToArray())
                        {
                            t.Abort("asked to stop");
                        }
                        reply("stopped");
                        break;

                    case "status":
                        reply(RoadGraph.Describe(Map.Felucca));
                        var loaded = RoadNetwork.Get(Map.Felucca);
                        reply(loaded == null ? "no road network -- net build" : loaded.Describe());
                        var walkGrid = WalkGrid.Get(Map.Felucca);
                        reply(walkGrid == null ? "no walk grid -- grid build" : walkGrid.Describe());
                        if (WalkGrid.Builder.Current != null)
                        {
                            reply("grid build in progress: " + WalkGrid.Builder.Current.Progress);
                        }
                        var hpa = HpaGrid.Get(Map.Felucca);
                        reply(hpa == null ? "no HPA* grid -- hpa build" : hpa.Describe());
                        if (hpa != null)
                        {
                            reply(hpa.DescribeMemory() + "; " + HpaRouter.DescribePrewarm());
                        }
                        if (HpaGrid.Builder.Current != null)
                        {
                            reply("HPA* build in progress: " + HpaGrid.Builder.Current.Progress);
                        }
                        reply("default planner: " + JourneyPlanners.Default.Name);
                        reply(Gait.DescribeAll());
                        reply(Server.Custom.Threading.Offload.Describe());
                        if (m_Trips.Count == 0)
                        {
                            reply("no trip running");
                        }
                        foreach (var t in m_Trips)
                        {
                            reply(t.Describe());
                        }
                        break;

                    default:
                        reply("! usage: places | net [build|image] | grid [build|image|at x y] | hpa [build|image|at x y|map <p> [r]|route a b|trek a b [laps]] | " +
                              "planner [road|hpa] | gait [lead n|floor ms|match on|off] | route <a> <b> | trek <a> <b> [laps] | map <x,y|place> [radius] | " +
                              "road <a> <b> | plan <a> <b> | go <a> <b> [laps] | status | stop");
                        break;
                }
            }
            catch (Exception ex)
            {
                reply("! " + ex.Message);
            }
        }

        /// <summary>
        /// What is actually on the ground in a rectangle, by land tile name and id.
        ///
        /// Here because guessing was wrong. "cobblestones" is the obvious candidate for
        /// a road and it is what towns are paved with, but the intercity roads are a
        /// different tile set entirely, and 55,772 blocks of Trinsic-to-Minoc corridor
        /// yielded 378 cobblestone cells -- essentially the town squares at each end.
        /// </summary>
        private static void Tiles(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;

            Point3D a, b;
            string la, lb;

            if (arg.Length < 3 || !Resolve(arg[1], map, out a, out la) || !Resolve(arg[2], map, out b, out lb))
            {
                reply("! usage: tiles <from> <to>");
                return;
            }

            var x1 = Math.Min(a.X, b.X);
            var y1 = Math.Min(a.Y, b.Y);
            var x2 = Math.Max(a.X, b.X);
            var y2 = Math.Max(a.Y, b.Y);

            var w = x2 - x1 + 1;
            var h = y2 - y1 + 1;
            var grid = new string[w * h];

            var byName = new Dictionary<string, int>();
            var byId = new Dictionary<int, int>();
            var total = 0;

            for (var x = x1; x <= x2; x++)
            {
                for (var y = y1; y <= y2; y++)
                {
                    var id = map.Tiles.GetLandTile(x, y).ID;
                    var name = TileData.LandTable[id & 0x3FFF].Name ?? "?";

                    grid[((y - y1) * w) + (x - x1)] = name;

                    byName[name] = byName.ContainsKey(name) ? byName[name] + 1 : 1;
                    byId[id] = byId.ContainsKey(id) ? byId[id] + 1 : 1;
                    total++;
                }
            }

            // A road is a thin strip; grass and forest are blobs. Averaging how many of
            // a tile's 5x5 neighbours share its name separates the two without knowing
            // anything about what a road is supposed to be called: a 3-wide strip scores
            // about 0.6, open country scores over 0.9.
            var spread = new Dictionary<string, double>();

            foreach (var kvp in byName)
            {
                spread[kvp.Key] = 0.0;
            }

            for (var x = 2; x < w - 2; x++)
            {
                for (var y = 2; y < h - 2; y++)
                {
                    var name = grid[(y * w) + x];
                    var same = 0;

                    for (var dx = -2; dx <= 2; dx++)
                    {
                        for (var dy = -2; dy <= 2; dy++)
                        {
                            if (grid[((y + dy) * w) + x + dx] == name)
                            {
                                same++;
                            }
                        }
                    }

                    spread[name] += same / 25.0;
                }
            }

            reply(String.Format("{0} land tiles in ({1},{2})-({3},{4}), {5} distinct names",
                total, x1, y1, x2, y2, byName.Count));

            var names = new List<KeyValuePair<string, int>>(byName);
            names.Sort((p, q) => q.Value.CompareTo(p.Value));

            for (var i = 0; i < names.Count && i < 20; i++)
            {
                reply(String.Format("  {0,8} {1,6:P2} clump {2,5:F2}  {3}",
                    names[i].Value, names[i].Value / (double)total,
                    spread[names[i].Key] / Math.Max(1, names[i].Value), names[i].Key));
            }

            var filter = arg.Length > 3 ? arg[3].ToLowerInvariant() : null;

            var ids = new List<KeyValuePair<int, int>>(byId);
            ids.Sort((p, q) => q.Value.CompareTo(p.Value));

            if (filter == null)
            {
                var line = "  ids:";

                for (var i = 0; i < ids.Count && i < 24; i++)
                {
                    line += String.Format(" {0:X4}({1})x{2}", ids[i].Key,
                        TileData.LandTable[ids[i].Key & 0x3FFF].Name, ids[i].Value);
                }

                reply(line);
                return;
            }

            // Per-id clump for one name, which is how the road tile set gets chosen:
            // "dirt" is 312 land tiles and covers both the highways and every natural
            // patch of bare ground in the world, so the name alone is not the answer.
            var perId = new Dictionary<int, double>();
            var perIdCount = new Dictionary<int, int>();

            for (var x = 4; x < w - 4; x++)
            {
                for (var y = 4; y < h - 4; y++)
                {
                    var id = map.Tiles.GetLandTile(x1 + x, y1 + y).ID;
                    var name = TileData.LandTable[id & 0x3FFF].Name;

                    if (name == null || name.ToLowerInvariant() != filter)
                    {
                        continue;
                    }

                    var same = 0;

                    for (var dx = -4; dx <= 4; dx++)
                    {
                        for (var dy = -4; dy <= 4; dy++)
                        {
                            if (grid[((y + dy) * w) + x + dx] == name)
                            {
                                same++;
                            }
                        }
                    }

                    perId[id] = (perId.ContainsKey(id) ? perId[id] : 0.0) + (same / 81.0);
                    perIdCount[id] = (perIdCount.ContainsKey(id) ? perIdCount[id] : 0) + 1;
                }
            }

            var keys = new List<int>(perIdCount.Keys);
            keys.Sort((p, q) => perIdCount[q].CompareTo(perIdCount[p]));

            reply(String.Format("  '{0}': {1} distinct ids, 9x9 clump per id", filter, keys.Count));

            var row = "   ";

            for (var i = 0; i < keys.Count; i++)
            {
                row += String.Format(" {0:X4}x{1}/{2:F2}", keys[i], perIdCount[keys[i]],
                    perId[keys[i]] / perIdCount[keys[i]]);

                if (row.Length > 150)
                {
                    reply(row);
                    row = "   ";
                }
            }

            if (row.Length > 3)
            {
                reply(row);
            }
        }

        private static void Road(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;

            Point3D a, b;
            string la, lb;

            if (arg.Length < 3 || !Resolve(arg[1], map, out a, out la) || !Resolve(arg[2], map, out b, out lb))
            {
                reply("! usage: road <from> <to>");
                return;
            }

            RoadGraph.Scan(map,
                Math.Min(a.X, b.X) - RoutePlan.ScanMargin, Math.Min(a.Y, b.Y) - RoutePlan.ScanMargin,
                Math.Max(a.X, b.X) + RoutePlan.ScanMargin, Math.Max(a.Y, b.Y) + RoutePlan.ScanMargin);

            reply(RoadGraph.Describe(map));

            var probe = new PathWalker();
            probe.MoveToWorld(a, map);

            var route = RoadGraph.Route(probe, a, b);

            probe.Delete();

            if (!route.Success)
            {
                reply("! road route failed: " + route.Failure +
                      String.Format(" (expansions {0}, {1:F0}ms)", route.Expansions, route.PlanMs));

                if (route.NearestDistance >= 0)
                {
                    reply(String.Format("  got as close as {0}, {1} tiles short",
                        route.Nearest, route.NearestDistance));
                }

                return;
            }

            var thinned = RoadGraph.Thin(route.Cells, RoutePlan.RoadSpacing);

            reply(String.Format(
                "road {0} -> {1}: {2} cells ({3} tiles of road), {4} gap hops, {5} waypoints, {6} expansions, {7:F0}ms",
                la, lb, route.Cells.Count, route.Cells.Count * RoadGraph.CellSize,
                route.Jumps, thinned.Count, route.Expansions, route.PlanMs));

            reply(String.Format("  entry {0} ({1:F0} tiles off), exit {2} ({3:F0} tiles off)",
                route.Entry, Utility.GetDistanceToSqrt(a, route.Entry),
                route.Exit, Utility.GetDistanceToSqrt(b, route.Exit)));

            var hops = "  hops:";

            foreach (var j in route.JumpList)
            {
                hops += " " + j;

                if (hops.Length > 150)
                {
                    reply(hops);
                    hops = "       ";
                }
            }

            if (hops.Length > 8)
            {
                reply(hops);
            }
        }

        private static void PlanOnly(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;

            Point3D a, b;
            string la, lb;

            if (arg.Length < 3 || !Resolve(arg[1], map, out a, out la) || !Resolve(arg[2], map, out b, out lb))
            {
                reply("! usage: plan <from> <to>");
                return;
            }

            var probe = new PathWalker();
            probe.MoveToWorld(a, map);

            var plan = RoutePlan.Build(probe, a, b);

            probe.Delete();

            reply(String.Format("plan {0} -> {1}: {2}", la, lb,
                plan.Success ? "ok" : "FAILED: " + plan.Failure));

            reply(String.Format(
                "  mode {0}, {1} waypoints, {2:F0}ms, road cells {3} (+{4} hops, {8} bridged), coarse nodes {5}/{6} exp, {7} blocks scanned",
                plan.Mode, plan.Waypoints.Count, plan.PlanMs, plan.RoadCells, plan.RoadJumps,
                plan.CoarseNodes, plan.CoarseExpansions, plan.BlocksScanned, plan.GapsBridged));

            var tried = "  tried:";

            foreach (var t in plan.Tried)
            {
                tried += " " + t;

                if (tried.Length > 150)
                {
                    reply(tried);
                    tried = "        ";
                }
            }

            if (tried.Length > 9)
            {
                reply(tried);
            }

            var hops = "  hops:";

            foreach (var j in plan.Jumps)
            {
                hops += " " + j;

                if (hops.Length > 150)
                {
                    reply(hops);
                    hops = "       ";
                }
            }

            if (hops.Length > 8)
            {
                reply(hops);
            }
        }

        private static void Go(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;

            Point3D a, b;
            string la, lb;

            if (arg.Length < 3 || !Resolve(arg[1], map, out a, out la) || !Resolve(arg[2], map, out b, out lb))
            {
                reply("! usage: go <from> <to> [laps]");
                return;
            }

            var laps = 1;

            if (arg.Length > 3)
            {
                Int32.TryParse(arg[3], out laps);
            }

            var trip = new Trip(map, a, b, la, lb, Math.Max(1, laps));

            m_Trips.Add(trip);

            reply(String.Format("walking {0} -> {1}, {2} lap(s). {3:F0} tiles each way. Log: {4}",
                la, lb, laps, Utility.GetDistanceToSqrt(a, b), LogPath));
        }

        // -- logging -------------------------------------------------------------

        public static void Log(string format, params object[] args)
        {
            var line = String.Format(format, args);

            Console.WriteLine("PathLab| {0}", line);

            try
            {
                if (m_Log == null)
                {
                    var dir = Path.GetDirectoryName(LogPath);

                    if (!String.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    m_Log = new StreamWriter(LogPath, true) { AutoFlush = true };
                    m_Log.WriteLine("### {0:u} ###", DateTime.UtcNow);
                }

                m_Log.WriteLine(line);
            }
            catch (IOException)
            { }
        }

        internal static void Retire(ITrip trip)
        {
            m_Trips.Remove(trip);
        }

        // -- the road network ----------------------------------------------------------

        private static void Net(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;
            var sub = arg.Length > 1 ? arg[1].ToLowerInvariant() : "info";

            if (sub == "build")
            {
                var area = new Rectangle2D(0, 0, Math.Min(map.Width, NetWidth), map.Height);

                reply(String.Format("building the {0} road network over {1} -- this blocks the game loop", map, area));

                var built = RoadNetwork.Build(map, area, line => Log("net| {0}", line));

                reply(built.Describe());

                foreach (var line in built.Report.Lines())
                {
                    reply(line);
                }

                for (var i = 0; i < built.Report.Failures.Count && i < 12; i++)
                {
                    reply(String.Format("  failure at {0}: {1}", built.Report.Failures[i], built.Report.FailureWhy[i]));
                }

                reply("saved " + RoadNetwork.FileFor(map));
                reply("map: " + RenderNetwork(built, "network"));
                return;
            }

            var net = RoadNetwork.Get(map);

            if (net == null)
            {
                reply("no road network for " + map + " -- run: net build");
                return;
            }

            reply(net.Describe());

            if (sub == "image")
            {
                reply("map: " + RenderNetwork(net, "network"));
            }
            else if (sub == "places")
            {
                var counts = new SortedDictionary<string, int>();

                foreach (var n in net.Nodes)
                {
                    if (n.Place != null)
                    {
                        counts[n.Place] = counts.ContainsKey(n.Place) ? counts[n.Place] + 1 : 1;
                    }
                }

                var line = " ";

                foreach (var kv in counts)
                {
                    line += String.Format(" {0}({1})", kv.Key, kv.Value);

                    if (line.Length > 150)
                    {
                        reply(line);
                        line = " ";
                    }
                }

                reply(line);
            }
        }

        private static void Route(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;

            Point3D a, b;
            string la, lb;

            if (arg.Length < 3 || !Resolve(arg[1], map, out a, out la) || !Resolve(arg[2], map, out b, out lb))
            {
                reply("! usage: route <from> <to>");
                return;
            }

            Route(JourneyPlanners.Default, map, a, b, la, lb, reply);
        }

        private static void Route(IJourneyPlanner planner, Map map, Point3D a, Point3D b, string la, string lb, Action<string> reply)
        {
            // Planned on a worker; the reply comes when it is done.
            planner.PlanAsync(map, a, b, null, j => RouteReport(planner, map, j, a, b, la, lb, reply));
        }

        private static void RouteReport(IJourneyPlanner planner, Map map, Journey j, Point3D a, Point3D b, string la, string lb,
            Action<string> reply)
        {
            reply(String.Format("route {0} -> {1} ({2:F0} tiles apart) by {3}: {4}", la, lb, Utility.GetDistanceToSqrt(a, b),
                planner.Name, j.Summary()));

            if (j.Via.Count > 0)
            {
                reply("  via " + String.Join(", ", j.Via));
            }

            reply("  tried: " + String.Join(" ", j.Tried));

            if (j.Success)
            {
                reply("map: " + RenderJourney(map, j, "route-" + planner.Name + "-" + la + "-" + lb, a, b, null));
                return;
            }

            // A failed route is exactly when a picture is needed: which piece of the
            // network each end joined, and where the two pieces fail to meet.
            var failed = RoadNetwork.Get(map);

            if (failed == null)
            {
                return;
            }

            using (var img = MapImage.Area(map, Math.Min(a.X, b.X) - 200, Math.Min(a.Y, b.Y) - 200,
                Math.Max(a.X, b.X) + 201, Math.Max(a.Y, b.Y) + 201, 1400))
            {
                DrawNetwork(img, failed, true, ComponentColors(failed, img));

                img.Mark(a, System.Drawing.Color.LimeGreen, "start");
                img.Mark(b, System.Drawing.Color.Cyan, "goal");
                img.Note(String.Format("route {0} -> {1}: {2}", la, lb, j.Summary()));
                img.Note("tried: " + String.Join(" ", j.Tried));

                reply("map: " + img.Save("route-failed-" + la + "-" + lb));
            }
        }

        private static void MapAt(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;

            Point3D p;
            string label;

            if (arg.Length < 2 || !Resolve(arg[1], map, out p, out label))
            {
                reply("! usage: map <x,y|place> [radius] [name]");
                return;
            }

            var radius = 40;

            if (arg.Length > 2)
            {
                Int32.TryParse(arg[2], out radius);
            }

            var name = arg.Length > 3 ? arg[3] : String.Format("at-{0}-{1}-r{2}", p.X, p.Y, radius);

            using (var img = MapImage.Area(map, p.X - radius, p.Y - radius, p.X + radius + 1, p.Y + radius + 1, 900))
            {
                var net = RoadNetwork.Get(map);

                var walkGrid = WalkGrid.Get(map);

                if (walkGrid != null && img.PixelsPerTile >= 4)
                {
                    DrawGrid(img, walkGrid);
                }

                if (net != null)
                {
                    DrawNetwork(img, net, true);
                }

                img.Cross(p, System.Drawing.Color.Red, label);
                img.Note(String.Format("{0} {1}", label, p));

                reply("map: " + img.Save(name));
            }
        }

        private static void StartTrek(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;

            Point3D a, b;
            string la, lb;

            if (arg.Length < 3 || !Resolve(arg[1], map, out a, out la) || !Resolve(arg[2], map, out b, out lb))
            {
                reply("! usage: trek <from> <to> [laps]");
                return;
            }

            StartTrek(JourneyPlanners.Default, map, a, b, la, lb, arg.Length > 3 ? arg[3] : null, reply);
        }

        private static void StartTrek(IJourneyPlanner planner, Map map, Point3D a, Point3D b, string la, string lb, string lapsArg,
            Action<string> reply)
        {
            var laps = 1;

            if (lapsArg != null)
            {
                Int32.TryParse(lapsArg, out laps);
            }

            var trek = new Trek(map, a, b, la, lb, Math.Max(1, laps), planner);

            m_Trips.Add(trek);

            reply(String.Format("trek {0} -> {1} by {2}, {3} lap(s), {4:F0} tiles apart. Log: {5}",
                la, lb, planner.Name, laps, Utility.GetDistanceToSqrt(a, b), LogPath));
        }

        private static readonly System.Drawing.Color RoadColor = System.Drawing.Color.FromArgb(200, 255, 230, 60);
        private static readonly System.Drawing.Color OffRoadColor = System.Drawing.Color.FromArgb(220, 255, 80, 255);

        private static readonly System.Drawing.Color[] ComponentPalette =
        {
            System.Drawing.Color.FromArgb(230, 255, 230, 60),
            System.Drawing.Color.FromArgb(230, 255, 130, 0),
            System.Drawing.Color.FromArgb(230, 120, 255, 60),
            System.Drawing.Color.FromArgb(230, 255, 105, 180),
            System.Drawing.Color.FromArgb(230, 0, 230, 230),
            System.Drawing.Color.FromArgb(230, 180, 140, 255)
        };

        /// <summary>
        /// Colour each road by which connected piece of the network it is in, biggest
        /// first. A break in a highway is invisible when everything is yellow and obvious
        /// when the far half turns orange.
        /// </summary>
        private static Func<RoadNetwork.Edge, System.Drawing.Color> ComponentColors(RoadNetwork net, MapImage img)
        {
            var parent = new int[net.Nodes.Count];

            for (var i = 0; i < parent.Length; i++)
            {
                parent[i] = i;
            }

            int Find(int i)
            {
                while (parent[i] != i)
                {
                    parent[i] = parent[parent[i]];
                    i = parent[i];
                }

                return i;
            }

            foreach (var e in net.Edges)
            {
                parent[Find(e.A)] = Find(e.B);
            }

            var tiles = new Dictionary<int, int>();

            foreach (var e in net.Edges)
            {
                var r = Find(e.A);
                tiles[r] = (tiles.ContainsKey(r) ? tiles[r] : 0) + e.Length;
            }

            var ranked = new List<int>(tiles.Keys);
            ranked.Sort((a, b) => tiles[b].CompareTo(tiles[a]));

            var rank = new Dictionary<int, int>();

            for (var i = 0; i < ranked.Count; i++)
            {
                rank[ranked[i]] = i;
            }

            if (img != null)
            {
                var top = new List<string>();

                for (var i = 0; i < ranked.Count && i < 6; i++)
                {
                    top.Add(tiles[ranked[i]].ToString());
                }

                img.Note(String.Format("{0} connected pieces; tiles of track in the largest: {1} (yellow, orange, green, pink, cyan, violet, then grey)",
                    ranked.Count, String.Join(", ", top)));
            }

            return e =>
            {
                var r = rank[Find(e.A)];

                return r < ComponentPalette.Length ? ComponentPalette[r] : System.Drawing.Color.FromArgb(170, 190, 190, 190);
            };
        }

        private static void DrawNetwork(MapImage img, RoadNetwork net, bool nodes,
            Func<RoadNetwork.Edge, System.Drawing.Color> colorOf = null)
        {
            var width = img.PixelsPerTile > 0 ? Math.Max(1.5f, img.PixelsPerTile * 0.35f) : 1.2f;

            foreach (var e in net.Edges)
            {
                if (e.MaxX < img.X1 || e.MaxY < img.Y1 || e.MinX >= img.X2 || e.MinY >= img.Y2)
                {
                    continue;
                }

                img.Path(e.Tiles, colorOf != null ? colorOf(e) : e.OffRoad > 0 ? OffRoadColor : RoadColor, width);
            }

            if (!nodes)
            {
                return;
            }

            var labelled = new HashSet<string>();

            foreach (var n in net.Nodes)
            {
                if (!img.Contains(n.Loc.X, n.Loc.Y, 0))
                {
                    continue;
                }

                var label = n.Place != null && labelled.Add(n.Place) ? n.Place : null;

                if (img.PixelsPerTile > 1 || label != null)
                {
                    img.Mark(n.Loc, System.Drawing.Color.Orange, label);
                }
            }
        }

        private static string RenderNetwork(RoadNetwork net, string name)
        {
            var map = net.Map;

            using (var img = MapImage.Area(map, 0, 0, Math.Min(map.Width, NetWidth), map.Height, 1600))
            {
                DrawNetwork(img, net, true, ComponentColors(net, img));

                if (net.Report != null)
                {
                    for (var i = 0; i < net.Report.Bridges.Count; i++)
                    {
                        img.Path(net.Report.Bridges[i],
                            net.Report.BridgeLong[i] ? System.Drawing.Color.Magenta : System.Drawing.Color.Cyan, 2f);
                    }

                    foreach (var f in net.Report.Failures)
                    {
                        img.Cross(f, System.Drawing.Color.Red, null);
                    }

                    foreach (var line in net.Report.Lines())
                    {
                        img.Note(line.Trim());
                    }
                }

                img.Note(net.Describe());
                img.Note("thick magenta: off-road crossing, thick cyan: short bridge, red x: failed walk");

                return img.Save(name);
            }
        }

        private static string RenderJourney(Map map, Journey j, string name, Point3D a, Point3D b, RoadWalker walker)
        {
            int x1 = Math.Min(a.X, b.X), y1 = Math.Min(a.Y, b.Y), x2 = Math.Max(a.X, b.X), y2 = Math.Max(a.Y, b.Y);

            foreach (var t in j.Tiles)
            {
                x1 = Math.Min(x1, t.X);
                y1 = Math.Min(y1, t.Y);
                x2 = Math.Max(x2, t.X);
                y2 = Math.Max(y2, t.Y);
            }

            using (var img = MapImage.Area(map, x1 - 48, y1 - 48, x2 + 49, y2 + 49, 1400))
            {
                var net = RoadNetwork.Get(map);

                if (net != null)
                {
                    DrawNetwork(img, net, true);
                }

                img.Path(j.Tiles, System.Drawing.Color.FromArgb(230, 230, 20, 20), img.PixelsPerTile > 0 ? 3f : 2.5f);

                if (walker != null)
                {
                    img.Path(walker.Trail, System.Drawing.Color.FromArgb(230, 40, 120, 255), 2f);
                }

                img.Mark(a, System.Drawing.Color.LimeGreen, "start");
                img.Mark(b, System.Drawing.Color.Cyan, "goal");

                if (j.Mode == "road")
                {
                    img.Mark(j.Entry, System.Drawing.Color.White, "on road");
                    img.Mark(j.Exit, System.Drawing.Color.White, "off road");
                }
                else if (j.Mode == "hpa" && img.PixelsPerTile >= 2)
                {
                    // The portals the route passes through, so a bend at a cluster border
                    // can be told from a bend round something real.
                    for (var k = 0; k < j.Tiles.Count && k < j.EdgeOf.Count; k++)
                    {
                        if (j.EdgeOf[k] >= 0)
                        {
                            img.Dot(j.Tiles[k], System.Drawing.Color.White, 2f);
                        }
                    }
                }

                img.Note(j.Summary());

                if (j.Via.Count > 0)
                {
                    img.Note("via " + String.Join(", ", j.Via));
                }

                img.Note("red: planned track" + (walker != null ? ", blue: walked" : ""));

                return img.Save(name);
            }
        }

        // -- the walk grid --------------------------------------------------------------

        private static void Grid(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;
            var sub = arg.Length > 1 ? arg[1].ToLowerInvariant() : "info";

            if (sub == "build")
            {
                reply(WalkGrid.Builder.Start(map, NetWidth, line => Log("grid| {0}", line), built =>
                {
                    reply(built.Describe());
                    reply("saved " + WalkGrid.FileFor(map));
                    reply("map: " + RenderGrid(built, "walkgrid"));
                }));

                return;
            }

            if (WalkGrid.Builder.Current != null)
            {
                reply("grid build in progress: " + WalkGrid.Builder.Current.Progress);
            }

            var grid = WalkGrid.Get(map);

            if (grid == null)
            {
                reply("no walk grid for " + map + " -- run: grid build");
                return;
            }

            reply(grid.Describe());

            if (sub == "image")
            {
                reply("map: " + RenderGrid(grid, "walkgrid"));
            }

            // grid at <x> <y> [x2 y2] -- what the grid thinks of a spot, and whether two
            // spots are joined. The question that matters when an NPC cannot leave a
            // building is never the aggregate piece count, it is this one.
            if (sub == "at" && arg.Length >= 4)
            {
                int x, y;

                if (!Int32.TryParse(arg[2], out x) || !Int32.TryParse(arg[3], out y))
                {
                    reply("! grid at <x> <y> [<x2> <y2>]");
                    return;
                }

                var a = Describe(grid, map, x, y, reply);

                if (arg.Length >= 6)
                {
                    int x2, y2;

                    if (Int32.TryParse(arg[4], out x2) && Int32.TryParse(arg[5], out y2))
                    {
                        var b = Describe(grid, map, x2, y2, reply);

                        reply(String.Format("  joined: {0}", grid.Connected(a, b) ? "YES" : "NO"));
                    }
                }
            }
        }

        /// <summary>One spot, as the walk grid sees it.</summary>
        private static int Describe(WalkGrid grid, Map map, int x, int y, Action<string> reply)
        {
            var z = map.GetAverageZ(x, y);
            var owning = grid.NodeOwning(x, y);
            var node = owning >= 0 ? owning : grid.NodeAt(new Point3D(x, y, z));

            if (node < 0)
            {
                reply(String.Format("  ({0},{1}) no node, and none within two cells", x, y));
                return -1;
            }

            var rep = grid.Rep(node);
            var comp = grid.Component(node);

            reply(String.Format(
                "  ({0},{1}) node {2}{3} cell {4} ord {5} | rep ({6},{7},{8}){9} | piece {10} rank {11} | {12} out, {13} in",
                x, y, node, owning >= 0 ? " owns the tile," : " NEAREST (tile unowned),",
                grid.NodeCell(node), grid.Ordinal(node), rep.X, rep.Y, rep.Z,
                grid.IsRoad(node) ? " road" : String.Empty,
                comp, grid.ComponentRank(comp), grid.Degree(node), grid.InDegree(node)));

            return node;
        }

        private static readonly int[] GridTints =
        {
            0x5028E040, 0x70FF9000, 0x7000D0FF, 0x70FF40C0, 0x70A060FF, 0x70FFFF00
        };

        /// <summary>
        /// Every standable cell, tinted by which connected piece of ground it is on:
        /// green for the largest, then orange, cyan, pink, violet and yellow, red for the
        /// rest. Red inside a town means ground the grid thinks is shut in.
        /// </summary>
        private static string RenderGrid(WalkGrid grid, string name)
        {
            var map = grid.Map;

            using (var img = MapImage.Area(map, 0, 0, grid.Cols * WalkGrid.Pitch, map.Height, 1600))
            {
                img.Tint((x, y) =>
                {
                    // Per tile, not per cell: a node owns particular tiles now, so the
                    // two halves of a cell a wall runs through tint separately.
                    var n = grid.NodeOwning(x, y);

                    if (n < 0)
                    {
                        return 0;
                    }

                    var rank = grid.ComponentRank(grid.Component(n));

                    return rank < GridTints.Length ? GridTints[rank] : unchecked((int)0x90FF2020);
                });

                img.Note(grid.Describe());
                img.Note("tint: connected ground -- green largest, then orange, cyan, pink, violet, yellow; red the rest");

                return img.Save(name);
            }
        }

        /// <summary>Nodes and edges, for close-up maps. Grey both ways, orange one way only.</summary>
        private static void DrawGrid(MapImage img, WalkGrid grid)
        {
            var both = System.Drawing.Color.FromArgb(120, 230, 230, 230);
            var oneWay = System.Drawing.Color.FromArgb(200, 255, 140, 0);

            var pitch = grid.BuiltPitch;

            for (var cy = Math.Max(0, img.Y1 / pitch); cy <= (img.Y2 - 1) / pitch; cy++)
            {
                for (var cx = Math.Max(0, img.X1 / pitch); cx <= (img.X2 - 1) / pitch; cx++)
                {
                    var cell = grid.Index(cx, cy);

                    if (!grid.HasCell(cell))
                    {
                        continue;
                    }

                    // A cell can hold several nodes now -- one per component of standable
                    // ground inside it -- so this draws each, and a cell split by a wall
                    // shows two dots with no edge between them.
                    for (var k = 0; k < grid.NodesIn(cell); k++)
                    {
                        var n = grid.NodeIn(cell, k);
                        var p = grid.Rep(n);

                        for (int i = 0, e = grid.Degree(n); i < e; i++)
                        {
                            var m = grid.EdgeTarget(n, i);

                            if (m < 0)
                            {
                                continue;
                            }

                            var back = grid.HasEdge(m, n);

                            // Drawn once per pair when it is mutual, hence the tie-break
                            // on node index rather than on direction.
                            if (back && n < m)
                            {
                                img.Segment(p, grid.Rep(m), both, 1f);
                            }
                            else if (!back)
                            {
                                img.Segment(p, grid.Rep(m), oneWay, 1.5f);
                            }
                        }

                        img.Dot(p, grid.IsRoad(n) ? System.Drawing.Color.Gold : System.Drawing.Color.WhiteSmoke, 1.5f);
                    }
                }
            }
        }

        // -- the HPA* grid ---------------------------------------------------------------

        private static void Hpa(string[] arg, Action<string> reply)
        {
            var map = Map.Felucca;
            var sub = arg.Length > 1 ? arg[1].ToLowerInvariant() : "info";

            if (sub == "build")
            {
                reply(HpaGrid.Builder.Start(map, NetWidth, line => Log("hpa| {0}", line), built =>
                {
                    reply(built.Describe());
                    reply("saved " + HpaGrid.FileFor(map));
                    reply("map: " + RenderHpa(built, "hpagrid"));
                }));

                return;
            }

            // hpa set <pitch|spacing|offroad|rough|heuristic> <n> -- tune without a restart.
            // All but the heuristic weight are baked into the file and need `hpa build`
            // after; the heuristic weight is read at search time and takes effect at once.
            if (sub == "set")
            {
                int value;

                if (arg.Length < 4 || !Int32.TryParse(arg[3], out value))
                {
                    reply("! hpa set <pitch|spacing|offroad|rough|heuristic> <n>");
                    return;
                }

                switch (arg[2].ToLowerInvariant())
                {
                    case "pitch":
                        HpaGrid.Pitch = Math.Max(HpaGrid.MinPitch, Math.Min(HpaGrid.MaxPitch, value));
                        reply(String.Format("pitch = {0}; hpa build to apply", HpaGrid.Pitch));
                        break;

                    case "spacing":
                        HpaGrid.PortalSpacing = Math.Max(1, value);
                        reply(String.Format("portal spacing = {0}; hpa build to apply", HpaGrid.PortalSpacing));
                        break;

                    case "offroad":
                        HpaGrid.OffRoadPercent = HpaGrid.ClampPercent(value);
                        reply(String.Format("off-road = {0}%; hpa build to apply", HpaGrid.OffRoadPercent));
                        break;

                    case "rough":
                        HpaGrid.RoughPercent = HpaGrid.ClampPercent(value);
                        reply(String.Format("rough = {0}%; hpa build to apply", HpaGrid.RoughPercent));
                        break;

                    case "heuristic":
                        HpaGrid.HeuristicPercent = Math.Max(0, value);
                        reply(String.Format("heuristic = {0}%", HpaGrid.HeuristicPercent));
                        break;

                    default:
                        reply("! hpa set <pitch|spacing|offroad|rough|heuristic> <n>");
                        break;
                }

                return;
            }

            if (sub == "memory")
            {
                var g = HpaGrid.Get(map);
                reply(g == null ? "no HPA* grid" : g.DescribeMemory() + "; " + HpaRouter.DescribePrewarm());
                return;
            }

            if (sub == "route" || sub == "trek")
            {
                Point3D a, b;
                string la, lb;

                if (arg.Length < 4 || !Resolve(arg[2], map, out a, out la) || !Resolve(arg[3], map, out b, out lb))
                {
                    reply("! usage: hpa " + sub + " <from> <to>" + (sub == "trek" ? " [laps]" : ""));
                    return;
                }

                if (sub == "route")
                {
                    Route(JourneyPlanners.Hpa, map, a, b, la, lb, reply);
                }
                else
                {
                    StartTrek(JourneyPlanners.Hpa, map, a, b, la, lb, arg.Length > 4 ? arg[4] : null, reply);
                }

                return;
            }

            if (HpaGrid.Builder.Current != null)
            {
                reply("HPA* build in progress: " + HpaGrid.Builder.Current.Progress);
            }

            var grid = HpaGrid.Get(map);

            if (grid == null)
            {
                reply("no HPA* grid for " + map + " -- run: hpa build");
                return;
            }

            reply(grid.Describe());

            if (sub == "image")
            {
                reply("map: " + RenderHpa(grid, "hpagrid"));
            }
            else if (sub == "at" && arg.Length >= 4)
            {
                int x, y;

                if (!Int32.TryParse(arg[2], out x) || !Int32.TryParse(arg[3], out y))
                {
                    reply("! hpa at <x> <y>");
                    return;
                }

                DescribeHpa(grid, map, x, y, reply);
            }
            else if (sub == "map" && arg.Length >= 3)
            {
                Point3D p;
                string label;

                if (!Resolve(arg[2], map, out p, out label))
                {
                    reply("! hpa map <x,y|place> [radius]");
                    return;
                }

                var radius = 40;

                if (arg.Length > 3)
                {
                    Int32.TryParse(arg[3], out radius);
                }

                using (var img = MapImage.Area(map, p.X - radius, p.Y - radius, p.X + radius + 1, p.Y + radius + 1, 1000))
                {
                    DrawHpa(img, grid);

                    var net = RoadNetwork.Get(map);

                    if (net != null)
                    {
                        DrawNetwork(img, net, false);
                    }

                    img.Cross(p, System.Drawing.Color.Red, label);
                    img.Note(String.Format("{0} {1}: HPA* clusters (grey), portals (white; gold on road, orange one-way)", label, p));

                    reply("map: " + img.Save(String.Format("hpa-at-{0}-{1}-r{2}", p.X, p.Y, radius)));
                }
            }
        }

        /// <summary>One spot, as the HPA* grid sees it: the tile, then its cluster's portals.</summary>
        private static void DescribeHpa(HpaGrid grid, Map map, int x, int y, Action<string> reply)
        {
            if (!grid.InArea(x, y))
            {
                reply(String.Format("  ({0},{1}) is outside the covered area", x, y));
                return;
            }

            var i = grid.TileIndex(x, y);
            var cluster = grid.ClusterAt(x, y);

            if (!grid.Owned(i))
            {
                var near = grid.TileAt(new Point3D(x, y, map.GetAverageZ(x, y)));

                reply(String.Format("  ({0},{1}) tile unowned; nearest owned {2}", x, y,
                    near < 0 ? "none within two" : grid.TilePoint(near).ToString()));
            }
            else
            {
                reply(String.Format("  ({0},{1}) z {2}{3} | steps {4} | cluster {5} ({6},{7})",
                    x, y, grid.Z(i), grid.IsRoad(i) ? " road" : grid.IsRough(i) ? " rough" : "", grid.DescribeSteps(i),
                    cluster, cluster % grid.Cols, cluster / grid.Cols));
            }

            var n = grid.NodesIn(cluster);

            reply(String.Format("  cluster {0}: {1} portal node(s)", cluster, n));

            for (var k = 0; k < n && k < 24; k++)
            {
                var node = grid.NodeIn(cluster, k);
                var p = node >> 1;

                reply(String.Format("    node {0} portal {1}{2} at {3}{4} | {5} intra-edge(s), cross {6} | piece {7} rank {8}",
                    node, p, (node & 1) == 0 ? "a" : "b", grid.TilePoint(grid.NodeTile(node)),
                    grid.IsRoadPortal(p) ? " road" : "", grid.Degree(node), grid.CanCross(node) ? "yes" : "no",
                    grid.Component(node), grid.ComponentRank(grid.Component(node))));
            }
        }

        private static readonly int[] HpaTints =
        {
            0x5028E040, 0x70FF9000, 0x7000D0FF, 0x70FF40C0, 0x70A060FF, 0x70FFFF00
        };

        /// <summary>
        /// Every walkable tile, tinted by the best-connected piece any portal of its
        /// cluster belongs to: green for the largest, then orange, cyan, pink, violet and
        /// yellow; red where the cluster has no portal at all.
        /// </summary>
        private static string RenderHpa(HpaGrid grid, string name)
        {
            var map = grid.Map;

            using (var img = MapImage.Area(map, 0, 0, grid.Width, grid.Height, 1600))
            {
                var rankOf = new int[grid.ClusterCount];

                for (var c = 0; c < grid.ClusterCount; c++)
                {
                    var best = Int32.MaxValue;

                    for (int k = 0, n = grid.NodesIn(c); k < n; k++)
                    {
                        best = Math.Min(best, grid.ComponentRank(grid.Component(grid.NodeIn(c, k))));
                    }

                    rankOf[c] = best;
                }

                img.Tint((x, y) =>
                {
                    if (!grid.InArea(x, y) || !grid.Owned(grid.TileIndex(x, y)))
                    {
                        return 0;
                    }

                    var rank = rankOf[grid.ClusterAt(x, y)];

                    return rank < HpaTints.Length ? HpaTints[rank] : unchecked((int)0x90FF2020);
                });

                img.Note(grid.Describe());
                img.Note("tint: piece of the abstract graph -- green largest, then orange, cyan, pink, violet, yellow; red no portal");

                return img.Save(name);
            }
        }

        /// <summary>Cluster borders, portals and (close up) the step table, for a close-up map.</summary>
        private static void DrawHpa(MapImage img, HpaGrid grid)
        {
            var border = System.Drawing.Color.FromArgb(90, 200, 200, 200);
            var step = System.Drawing.Color.FromArgb(60, 230, 230, 230);
            var P = grid.BuiltPitch;

            img.Draw(g =>
            {
                using (var pen = new System.Drawing.Pen(border, 1f))
                {
                    for (var x = (img.X1 / P) * P; x <= img.X2; x += P)
                    {
                        var a = img.ToPixel(x, img.Y1);
                        var b = img.ToPixel(x, img.Y2);
                        g.DrawLine(pen, a, b);
                    }

                    for (var y = (img.Y1 / P) * P; y <= img.Y2; y += P)
                    {
                        var a = img.ToPixel(img.X1, y);
                        var b = img.ToPixel(img.X2, y);
                        g.DrawLine(pen, a, b);
                    }
                }
            });

            if (img.PixelsPerTile >= 6)
            {
                for (var y = Math.Max(0, img.Y1); y < Math.Min(grid.Height, img.Y2); y++)
                {
                    for (var x = Math.Max(0, img.X1); x < Math.Min(grid.Width, img.X2); x++)
                    {
                        var i = grid.TileIndex(x, y);

                        if (!grid.Owned(i))
                        {
                            continue;
                        }

                        var p = grid.TilePoint(i);

                        img.Dot(p, grid.IsRoad(i) ? System.Drawing.Color.Gold : grid.IsRough(i) ? System.Drawing.Color.YellowGreen : System.Drawing.Color.WhiteSmoke, 0.8f);

                        // Only the four forward directions, so a mutual step is drawn once.
                        for (var d = 1; d <= 4; d++)
                        {
                            if (grid.CanStep(i, d))
                            {
                                var q = new Point3D(x + new[] { 0, 1, 1, 1, 0 }[d], y + new[] { -1, -1, 0, 1, 1 }[d], p.Z);
                                img.Segment(p, q, step, 1f);
                            }
                        }
                    }
                }
            }

            for (var cy = Math.Max(0, img.Y1 / P); cy <= Math.Min(grid.Rows - 1, (img.Y2 - 1) / P); cy++)
            {
                for (var cx = Math.Max(0, img.X1 / P); cx <= Math.Min(grid.Cols - 1, (img.X2 - 1) / P); cx++)
                {
                    var c = (cy * grid.Cols) + cx;

                    for (int k = 0, n = grid.NodesIn(c); k < n; k++)
                    {
                        var node = grid.NodeIn(c, k);

                        if ((node & 1) != 0)
                        {
                            continue;
                        }

                        var p = node >> 1;
                        var a = grid.TilePoint(grid.PortalTileA(p));
                        var b = grid.TilePoint(grid.PortalTileB(p));
                        var oneWay = !grid.CanCross(node) || !grid.CanCross(HpaGrid.Twin(node));

                        img.Segment(a, b, oneWay ? System.Drawing.Color.Orange : System.Drawing.Color.White, 2f);
                        img.Dot(a, grid.IsRoadPortal(p) ? System.Drawing.Color.Gold : System.Drawing.Color.White, 2f);
                    }
                }
            }
        }

        // -- the trek: RoadWalker on a planner -------------------------------------------

        internal class Trek : ITrip
        {
            private static int m_NextId;

            private readonly int m_Id = ++m_NextId;
            private readonly Map m_Map;
            private readonly PathWalker m_Walker;
            private readonly Point3D m_A, m_B;
            private readonly string m_LabelA, m_LabelB;
            private readonly int m_Laps;
            private readonly Timer m_Timer;
            private readonly IJourneyPlanner m_Planner;

            private RoadWalker m_Walk;
            private int m_Lap;
            private bool m_Outbound = true;
            private long m_LegStart, m_LastReport;
            private int m_Images;

            public Trek(Map map, Point3D a, Point3D b, string la, string lb, int laps, IJourneyPlanner planner)
            {
                m_Map = map;
                m_A = a;
                m_B = b;
                m_LabelA = la;
                m_LabelB = lb;
                m_Laps = laps;
                m_Planner = planner ?? JourneyPlanners.Default;

                m_Walker = new PathWalker();
                m_Walker.MoveToWorld(a, map);

                Log("=== trek {0}: {1} -> {2} by {3}, {4} lap(s), {5:F0} tiles apart ===", m_Id, la, lb, m_Planner.Name, laps,
                    Utility.GetDistanceToSqrt(a, b));

                BeginLeg(b);

                m_Timer = Timer.DelayCall(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), Tick);
            }

            private string LegName
            {
                get { return String.Format("trek{0}-{1}-lap{2}-{3}", m_Id, m_Planner.Name, m_Lap, m_Outbound ? "out" : "back"); }
            }

            private void BeginLeg(Point3D goal)
            {
                m_LegStart = Core.TickCount;

                m_Walk = new RoadWalker(m_Walker, goal, m_Planner)
                {
                    Log = (w, text) =>
                    {
                        Log("  {0} at {1} (track {2}/{3}): {4}", LegName, w.Mobile.Location, w.Index,
                            w.Journey == null ? 0 : w.Journey.Tiles.Count, text);

                        if (text.StartsWith("re-route"))
                        {
                            Snapshot("reroute");
                        }
                    },

                    Planned = w =>
                    {
                        var j = w.Journey;

                        Log("  {0} plan #{1} from {2}: {3}", LegName, w.Plans, w.Mobile.Location, j.Summary());

                        if (j.Via.Count > 0)
                        {
                            Log("    via {0}", String.Join(", ", j.Via));
                        }

                        Log("    tried: {0}", String.Join(" ", j.Tried));

                        if (j.Success && w.Plans == 1)
                        {
                            Log("    map: {0}", RenderJourney(m_Map, j, LegName + "-plan", w.Mobile.Location, w.Goal, null));
                        }
                    }
                };

                m_Walk.Start();
            }

            /// <summary>What the walker was looking at when something went wrong.</summary>
            private void Snapshot(string tag)
            {
                if (m_Images++ >= 16)
                {
                    return;
                }

                var loc = m_Walker.Location;

                using (var img = MapImage.Around(m_Map, loc, 40, 10))
                {
                    var net = RoadNetwork.Get(m_Map);

                    if (net != null)
                    {
                        DrawNetwork(img, net, false);

                        foreach (var id in m_Walk.Banned)
                        {
                            img.Path(net.Edges[id].Tiles, System.Drawing.Color.FromArgb(200, 90, 90, 90), 4f);
                        }
                    }

                    if (m_Planner == JourneyPlanners.Hpa)
                    {
                        var hpa = HpaGrid.Get(m_Map);

                        if (hpa != null)
                        {
                            DrawHpa(img, hpa);
                        }
                    }
                    else
                    {
                        var walkGrid = WalkGrid.Get(m_Map);

                        if (walkGrid != null)
                        {
                            DrawGrid(img, walkGrid);
                        }
                    }

                    if (m_Walk.Journey != null)
                    {
                        img.Path(m_Walk.Journey.Tiles, System.Drawing.Color.FromArgb(230, 230, 20, 20), 3f);
                    }

                    img.Path(m_Walk.Trail, System.Drawing.Color.FromArgb(230, 40, 120, 255), 2f);
                    img.Mark(m_Walk.TrackTile, System.Drawing.Color.Yellow, "track");
                    img.Mark(loc, System.Drawing.Color.White, "walker");

                    img.Note(String.Format("{0} {1} at {2}", LegName, tag, loc));
                    img.Note(String.Format("{0} steps, {1} detours, {2} re-routes; red plan, blue walked, grey closed",
                        m_Walk.Steps, m_Walk.Detours, m_Walk.Reroutes));

                    Log("    map: {0}", img.Save(String.Format("{0}-{1}-{2}-{3}_{4}", LegName, m_Images, tag, loc.X, loc.Y)));
                }
            }

            private void Tick()
            {
                if (m_Walker.Deleted)
                {
                    Finish("walker was deleted");
                    return;
                }

                if (m_Walk.Step())
                {
                    Report();
                    return;
                }

                if (m_Walk.Failed)
                {
                    Log("{0} FAILED at {1}, {2:F0} tiles short: {3} ({4} steps, {5} detours, {6} re-routes)",
                        LegName, m_Walker.Location, Utility.GetDistanceToSqrt(m_Walker.Location, m_Walk.Goal),
                        m_Walk.Failure, m_Walk.Steps, m_Walk.Detours, m_Walk.Reroutes);

                    Log("    {0}", m_Walk.CostSummary());
                    Snapshot("failed");
                    Finish("leg failed");
                    return;
                }

                Log("{0} reached {1} in {2:F0}s virtual: {3} steps, {4} detours, {5} re-routes",
                    LegName, m_Walker.Location, (Core.TickCount - m_LegStart) / 1000.0,
                    m_Walk.Steps, m_Walk.Detours, m_Walk.Reroutes);

                Log("    {0}", m_Walk.CostSummary());

                if (m_Walk.Reroutes > 0 || m_Walk.Detours > 0)
                {
                    Log("    map: {0}", RenderJourney(m_Map, m_Walk.Journey, LegName + "-walked", m_Outbound ? m_A : m_B,
                        m_Walk.Goal, m_Walk));
                }

                if (m_Outbound)
                {
                    m_Outbound = false;
                    BeginLeg(m_A);
                    return;
                }

                m_Outbound = true;
                m_Lap++;

                if (m_Lap >= m_Laps)
                {
                    Finish("done");
                    return;
                }

                BeginLeg(m_B);
            }

            private void Report()
            {
                if (Core.TickCount - m_LastReport < 30000 || m_Walk.Journey == null || m_Walk.Planning)
                {
                    return;
                }

                m_LastReport = Core.TickCount;

                Log("  {0} at {1}, {2:F0} to go, track {3}/{4}, {5} steps, {6} detours, {7} re-routes",
                    LegName, m_Walker.Location, Utility.GetDistanceToSqrt(m_Walker.Location, m_Walk.Goal),
                    m_Walk.Index, m_Walk.Journey.Tiles.Count, m_Walk.Steps, m_Walk.Detours, m_Walk.Reroutes);
            }

            public void Abort(string why)
            {
                Finish(why);
            }

            public string Describe()
            {
                return String.Format("trek {0} lap {1}/{2}, at {3}, {4:F0} to go, track {5}/{6}, {7} steps",
                    m_Id, m_Lap + 1, m_Laps, m_Walker.Location,
                    Utility.GetDistanceToSqrt(m_Walker.Location, m_Walk.Goal),
                    m_Walk.Index, m_Walk.Journey == null ? 0 : m_Walk.Journey.Tiles.Count, m_Walk.Steps);
            }

            private void Finish(string why)
            {
                m_Timer.Stop();

                if (m_Walk != null)
                {
                    m_Walk.Stop();
                }

                Log("RESULT trek {0}: {1} -- {2} lap(s) of {3}, ended at {4}", m_Id, why, m_Lap, m_Laps, m_Walker.Location);

                m_Walker.Delete();
                Retire(this);
            }
        }

        // -- the trip -------------------------------------------------------------

        internal class Trip : ITrip
        {
            private readonly PathWalker m_Walker;
            private readonly Point3D m_A, m_B;
            private readonly string m_LabelA, m_LabelB;
            private readonly int m_Laps;
            private readonly Timer m_Timer;

            private LongWalk m_Walk;
            private int m_Lap;
            private int m_Steps;
            private int m_LegSteps;
            private Point3D m_Last;
            private long m_LegStart;
            private long m_LastReport;
            private bool m_Outbound = true;
            private int m_StuckLogged;

            public Trip(Map map, Point3D a, Point3D b, string la, string lb, int laps)
            {
                LongWalk.OnStuck = (who, walk, probe) =>
                {
                    if (m_StuckLogged++ > 24)
                    {
                        return;
                    }

                    Log("  STUCK at {0} facing {1}: wp {2}/{3} is {4} ({5:F1} tiles), {6}",
                        who.Location, who.Direction, walk.WaypointIndex, walk.WaypointCount,
                        walk.CurrentWaypoint,
                        Utility.GetDistanceToSqrt(who.Location, walk.CurrentWaypoint), probe);
                };

                m_A = a;
                m_B = b;
                m_LabelA = la;
                m_LabelB = lb;
                m_Laps = laps;

                m_Walker = new PathWalker();
                m_Walker.MoveToWorld(a, map);

                m_Last = a;

                Log("=== {0} -> {1}, {2} lap(s), {3:F0} tiles ===", la, lb, laps,
                    Utility.GetDistanceToSqrt(a, b));

                BeginLeg(b);

                m_Timer = Timer.DelayCall(
                    TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), Tick);
            }

            private void BeginLeg(Point3D goal)
            {
                m_LegSteps = 0;
                m_LegStart = Core.TickCount;

                var began = DateTime.UtcNow;

                m_Walk = new LongWalk(m_Walker, goal);

                var plan = m_Walk.LastPlan;
                var real = (DateTime.UtcNow - began).TotalMilliseconds;

                if (plan == null)
                {
                    Log("LEG {0}: no plan at all", m_Lap);
                    return;
                }

                Log("LEG {0} {1}: plan mode={2} waypoints={3} roadcells={4} hops={5}/{12}bridged " +
                    "coarse={6}n/{7}exp blocks={8} plan={9:F0}ms real={10:F0}ms {11}",
                    m_Lap, m_Outbound ? "out" : "back",
                    plan.Mode, plan.Waypoints.Count, plan.RoadCells, plan.RoadJumps,
                    plan.CoarseNodes, plan.CoarseExpansions, plan.BlocksScanned,
                    plan.PlanMs, real,
                    plan.Success ? "" : "FAILED: " + plan.Failure, plan.GapsBridged);

                if (plan.Success && m_StuckLogged > 0)
                {
                    var head = "  first waypoints:";

                    for (var i = 0; i < plan.Waypoints.Count && i < 8; i++)
                    {
                        head += " " + plan.Waypoints[i];
                    }

                    Log(head);
                }
            }

            private void Tick()
            {
                if (m_Walker.Deleted)
                {
                    Finish("walker was deleted");
                    return;
                }

                if (m_Walk.Step(true))
                {
                    if (m_Walker.Location != m_Last)
                    {
                        m_Steps++;
                        m_LegSteps++;
                        m_Last = m_Walker.Location;
                    }

                    Report();
                    return;
                }

                if (m_Walk.Failed)
                {
                    Log("LEG {0} FAILED at {1}, {2:F0} tiles short: {3} (wp {4}/{5}, {6} steps, " +
                        "{7} skips, {8} reroutes, {9} retreats)",
                        m_Lap, m_Walker.Location,
                        Utility.GetDistanceToSqrt(m_Walker.Location, m_Walk.Goal),
                        m_Walk.Failure, m_Walk.WaypointIndex, m_Walk.WaypointCount,
                        m_LegSteps, m_Walk.Skips, m_Walk.Reroutes, m_Walk.Retreats);

                    Finish("leg failed");
                    return;
                }

                Log("LEG {0} {1}: reached {2} in {3:F0}s virtual, {4} steps, {5} skips, {6} reroutes, {7} retreats",
                    m_Lap, m_Outbound ? "out" : "back", m_Walker.Location,
                    (Core.TickCount - m_LegStart) / 1000.0, m_LegSteps,
                    m_Walk.Skips, m_Walk.Reroutes, m_Walk.Retreats);

                if (m_Outbound)
                {
                    m_Outbound = false;
                    BeginLeg(m_A);
                    return;
                }

                m_Outbound = true;
                m_Lap++;

                if (m_Lap >= m_Laps)
                {
                    Finish("done");
                    return;
                }

                BeginLeg(m_B);
            }

            private void Report()
            {
                if (Core.TickCount - m_LastReport < 20000)
                {
                    return;
                }

                m_LastReport = Core.TickCount;

                Log("  at {0}, {1:F0} to go, wp {2}/{3}, {4} steps, {5} skips, {6} reroutes, {7} retreats",
                    m_Walker.Location,
                    Utility.GetDistanceToSqrt(m_Walker.Location, m_Walk.Goal),
                    m_Walk.WaypointIndex, m_Walk.WaypointCount,
                    m_LegSteps, m_Walk.Skips, m_Walk.Reroutes, m_Walk.Retreats);
            }

            public void Abort(string why)
            {
                Finish(why);
            }

            public string Describe()
            {
                return String.Format("lap {0}/{1}, at {2}, {3:F0} to go, wp {4}/{5}, {6} steps",
                    m_Lap + 1, m_Laps, m_Walker.Location,
                    Utility.GetDistanceToSqrt(m_Walker.Location, m_Walk.Goal),
                    m_Walk.WaypointIndex, m_Walk.WaypointCount, m_Steps);
            }

            private void Finish(string why)
            {
                m_Timer.Stop();

                Log("RESULT: {0} -- {1} lap(s) of {2}, {3} steps total, ended at {4}",
                    why, m_Lap, m_Laps, m_Steps, m_Walker.Location);

                m_Walker.Delete();
                Retire(this);
            }
        }
    }

    /// <summary>
    /// A disposable body to walk the route with.
    ///
    /// It has an AI because LongWalk drives BaseAI.MoveTo, but PlayerRangeSensitive is
    /// left on so that with nobody watching the AI timer deactivates itself and stops
    /// trying to wander while we are steering. Movement still works from our own timer:
    /// an inactive sector stops the AI, not the mobile.
    /// </summary>
    public class PathWalker : BaseCreature
    {
        [Constructable]
        public PathWalker()
            : base(AIType.AI_Animal, FightMode.None, 10, 1, 0.2, 0.4)
        {
            Name = "a path walker";
            Body = 0x190;
            Hue = Utility.RandomSkinHue();
            Blessed = true;
            CantWalk = false;

            SetStr(100);
            SetDex(100);
            SetInt(100);
            SetHits(100);
        }

        public PathWalker(Serial serial)
            : base(serial)
        { }

        public override bool DeleteCorpseOnDeath { get { return true; } }
        public override bool CanRummageCorpses { get { return false; } }
        public override bool AlwaysMurderer { get { return false; } }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write(0);
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            reader.ReadInt();
        }
    }
}
