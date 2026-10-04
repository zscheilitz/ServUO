using System;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// What the ground under a tile is, for the planners' step costs: road, open, or
    /// rough.
    ///
    /// Road is <see cref="RoadGraph"/>'s rule -- dirt, cobblestones, pavers, the named
    /// paths and the unnamed brown road tile. Rough is forest floor and marsh: the land
    /// tiles TileData calls "forest" or "jungle"; the unnamed land the later map draws
    /// its marshes with (0x3DC2-0x3DF3: the dark pools at 0x3DE9-0x3DEC, 41,000 tiles in
    /// blobs east of the Britain-Minoc road, south of Britain and around Trinsic, and
    /// the reedy margins around them); and any tile with a "swamp" static standing on
    /// it, which is how the older marshes were made -- statics over grass. Everything
    /// else -- grass, sand, snow, rock, cave, beach, every kind of floor -- is open.
    ///
    /// Names where there are names, for the reasons RoadGraph gives: the ranges are
    /// scattered (forest is 113 land tiles in 16 runs) and a name survives a client
    /// data update that renumbers things. Ids only for the tiles that have no name.
    /// The "decimated_" level-of-detail variants are not ground anybody walks on and
    /// are left out on purpose.
    ///
    /// The rule is part of the HPA* file's identity (<see cref="Signature"/>): a change
    /// here means `walk hpa build`.
    /// </summary>
    public static class Ground
    {
        public static string[] RoughLandNames = { "forest", "jungle" };
        public static string[] RoughStaticNames = { "swamp" };

        /// <summary>Unnamed land that is marsh, as inclusive id ranges.</summary>
        public static int[] RoughLandRanges = { 0x3DC2, 0x3DF3 };

        private static bool[] m_RoughLand;
        private static bool[] m_RoughStatic;

        public static bool IsRoughLand(int id)
        {
            if (m_RoughLand == null)
            {
                BuildMasks();
            }

            return id >= 0 && id < m_RoughLand.Length && m_RoughLand[id];
        }

        public static bool IsRoughStatic(int id)
        {
            if (m_RoughStatic == null)
            {
                BuildMasks();
            }

            return id >= 0 && id < m_RoughStatic.Length && m_RoughStatic[id];
        }

        /// <summary>Forest floor or marsh at a tile: its land, or a static standing on it.</summary>
        public static bool IsRough(Map map, int x, int y)
        {
            if (IsRoughLand(map.Tiles.GetLandTile(x, y).ID & TileData.MaxLandValue))
            {
                return true;
            }

            var statics = map.Tiles.GetStaticTiles(x, y);

            for (var i = 0; i < statics.Length; i++)
            {
                if (IsRoughStatic(statics[i].ID & TileData.MaxItemValue))
                {
                    return true;
                }
            }

            return false;
        }

        public static int RoughLandTiles
        {
            get
            {
                if (m_RoughLand == null)
                {
                    BuildMasks();
                }

                return Count(m_RoughLand);
            }
        }

        public static int RoughStaticKinds
        {
            get
            {
                if (m_RoughStatic == null)
                {
                    BuildMasks();
                }

                return Count(m_RoughStatic);
            }
        }

        /// <summary>The names the masks were built from, for a file to record.</summary>
        public static string Signature()
        {
            return String.Join(",", RoughLandNames) + "|" + String.Join(",", RoughStaticNames) + "|" + String.Join(",", RoughLandRanges);
        }

        private static int Count(bool[] mask)
        {
            var n = 0;

            for (var i = 0; i < mask.Length; i++)
            {
                if (mask[i])
                {
                    n++;
                }
            }

            return n;
        }

        private static bool Named(string name, string[] names)
        {
            if (String.IsNullOrEmpty(name))
            {
                return false;
            }

            name = name.ToLowerInvariant();

            for (var j = 0; j < names.Length; j++)
            {
                if (name == names[j])
                {
                    return true;
                }
            }

            return false;
        }

        private static void BuildMasks()
        {
            var land = new bool[TileData.LandTable.Length];

            for (var i = 0; i < land.Length; i++)
            {
                land[i] = Named(TileData.LandTable[i].Name, RoughLandNames);
            }

            for (var j = 0; j + 1 < RoughLandRanges.Length; j += 2)
            {
                for (var i = RoughLandRanges[j]; i <= RoughLandRanges[j + 1] && i < land.Length; i++)
                {
                    land[i] = true;
                }
            }

            var item = new bool[TileData.ItemTable.Length];

            for (var i = 0; i < item.Length; i++)
            {
                item[i] = Named(TileData.ItemTable[i].Name, RoughStaticNames);
            }

            m_RoughLand = land;
            m_RoughStatic = item;
        }
    }
}
