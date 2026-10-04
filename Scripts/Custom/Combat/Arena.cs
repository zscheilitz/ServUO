using System;
using System.Collections.Generic;

using Server.Regions;

namespace Server.Custom.Combat
{
    /// <summary>
    /// One reserved patch of flat, empty, walkable ground. Trials get one each so
    /// that two fights can never see or aggro one another.
    /// </summary>
    public class Arena
    {
        public Point3D Center { get; private set; }
        public Map Map { get; private set; }
        public int Radius { get; private set; }
        public bool InUse { get; set; }

        public Arena(Map map, Point3D center, int radius)
        {
            Map = map;
            Center = center;
            Radius = radius;
        }

        public Point3D PointAt(int dx, int dy)
        {
            return new Point3D(Center.X + dx, Center.Y + dy, Center.Z);
        }

        /// <summary>Clamps a point back inside the flat floor, so a fleeing bot cannot leave it.</summary>
        public Point3D Clamp(Point3D p)
        {
            int x = Math.Max(Center.X - Radius, Math.Min(Center.X + Radius, p.X));
            int y = Math.Max(Center.Y - Radius, Math.Min(Center.Y + Radius, p.Y));
            return new Point3D(x, y, Center.Z);
        }

        public bool Contains(IPoint2D p)
        {
            return Math.Abs(p.X - Center.X) <= Radius && Math.Abs(p.Y - Center.Y) <= Radius;
        }

        /// <summary>Distance from the centre to the nearest edge of the floor, along a point.</summary>
        public int EdgeSlack(IPoint2D p)
        {
            int dx = Radius - Math.Abs(p.X - Center.X);
            int dy = Radius - Math.Abs(p.Y - Center.Y);
            return Math.Min(dx, dy);
        }

        public override string ToString()
        {
            return String.Format("({0}, {1}, {2}) {3}", Center.X, Center.Y, Center.Z, Map);
        }
    }

    /// <summary>
    /// Finds and hands out arenas. Sites are discovered once by scanning the
    /// configured region for square patches of uniform-Z open ground.
    /// </summary>
    public static class ArenaPool
    {
        private static readonly List<Arena> m_Sites = new List<Arena>();
        private static bool m_Scanned;

        public static int SiteCount { get { return m_Sites.Count; } }

        public static List<Arena> Sites { get { return m_Sites; } }

        public static int InUseCount
        {
            get
            {
                int n = 0;

                foreach (var a in m_Sites)
                {
                    if (a.InUse)
                    {
                        ++n;
                    }
                }

                return n;
            }
        }

        public static Arena Acquire()
        {
            EnsureScanned();

            foreach (var a in m_Sites)
            {
                if (!a.InUse)
                {
                    a.InUse = true;
                    return a;
                }
            }

            return null;
        }

        public static void Release(Arena a)
        {
            if (a != null)
            {
                a.InUse = false;
            }
        }

        public static void ReleaseAll()
        {
            foreach (var a in m_Sites)
            {
                a.InUse = false;
            }
        }

        public static void EnsureScanned()
        {
            if (!m_Scanned)
            {
                Rescan();
            }
        }

        /// <summary>
        /// Walks the configured search box on a stride equal to one arena diameter
        /// plus a gap, testing each candidate centre. The gap matters: creature
        /// perception reaches 18 tiles on the worst spawns, so arenas that touch
        /// would let a trial pull its neighbour.
        /// </summary>
        public static int Rescan()
        {
            m_Sites.Clear();
            m_Scanned = true;

            var map = CombatLab.ArenaMap;
            int radius = CombatLab.ArenaRadius;
            int stride = (radius * 2) + Gap;

            var origin = CombatLab.ArenaSearchOrigin;

            for (int y = origin.Y; y < origin.Y + CombatLab.ArenaSearchHeight; y += stride)
            {
                for (int x = origin.X; x < origin.X + CombatLab.ArenaSearchWidth; x += stride)
                {
                    if (x < 0 || y < 0 || x >= map.Width || y >= map.Height)
                    {
                        continue;
                    }

                    int z = map.GetAverageZ(x, y);

                    if (IsUsable(map, new Point3D(x, y, z), radius))
                    {
                        m_Sites.Add(new Arena(map, new Point3D(x, y, z), radius));
                    }
                }
            }

            Console.WriteLine("CombatLab: {0} arena site(s) found in {1} at {2},{3}+{4}x{5}.",
                m_Sites.Count, map, origin.X, origin.Y,
                CombatLab.ArenaSearchWidth, CombatLab.ArenaSearchHeight);

            return m_Sites.Count;
        }

        /// <summary>Tiles of empty ground between neighbouring arenas.</summary>
        public const int Gap = 24;

        /// <summary>
        /// Every tile in the square must accept a standing mobile at exactly the
        /// centre Z. Requiring one Z for the whole floor is what guarantees the
        /// floor is flat -- a slope fails because there is no surface at that Z.
        /// </summary>
        private static bool IsUsable(Map map, Point3D center, int radius)
        {
            if (map == null || map == Map.Internal)
            {
                return false;
            }

            var region = Region.Find(center, map);

            if (region != null && (region.IsPartOf<GuardedRegion>() || region.IsPartOf<HouseRegion>()))
            {
                return false; // guards would settle the fight for us
            }

            for (int dx = -radius; dx <= radius; ++dx)
            {
                for (int dy = -radius; dy <= radius; ++dy)
                {
                    int x = center.X + dx;
                    int y = center.Y + dy;

                    if (x < 0 || y < 0 || x >= map.Width || y >= map.Height)
                    {
                        return false;
                    }

                    if (!map.CanFit(x, y, center.Z, 16, false, true, true))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }
}
