using System;
using System.Collections.Generic;
using System.Linq;

namespace Server.Multis
{
    /// <summary>
    /// Whoever logs out on a ship stays with the ship. A body still in the world is on the deck like
    /// anybody else, and BaseBoat carries it; once it has left the map it is only a place to come back
    /// to (Mobile.LogoutLocation), and that place was left where the ship had been: a passenger whose
    /// ship a friend had sailed on came back into open water and was put on the nearest shore
    /// (Strandedness). Here the place moves and turns with the ship.
    ///
    /// Nothing is saved: at boot everyone off the map whose place lies on a ship is found again.
    /// </summary>
    public static class LoggedOutAboard
    {
        private static readonly Dictionary<BaseBoat, List<Mobile>> m_Aboard = new Dictionary<BaseBoat, List<Mobile>>();

        public static long Carried { get; private set; }

        public static void Initialize()
        {
            // Before the core notes the place, while the body is still on the deck.
            EventSink.Logout += e => Note(e.Mobile, e.Mobile == null ? null : BaseBoat.FindBoatAt(e.Mobile, e.Mobile.Map));
            EventSink.ServerStarted += Find;
        }

        private static void Find()
        {
            foreach (var m in World.Mobiles.Values.Where(m => m.Player && !m.Deleted && m.Map == Map.Internal && m.LogoutMap != null && m.LogoutMap != Map.Internal).ToList())
            {
                Note(m, BaseBoat.FindBoatAt(m.LogoutLocation, m.LogoutMap));
            }
        }

        private static void Note(Mobile m, BaseBoat boat)
        {
            if (m == null || !m.Player || boat == null || boat.Deleted)
            {
                return;
            }

            List<Mobile> list;

            if (!m_Aboard.TryGetValue(boat, out list))
            {
                m_Aboard[boat] = list = new List<Mobile>();
            }

            if (!list.Contains(m))
            {
                list.Add(m);
            }
        }

        /// <summary>Those off the map who come back aboard this ship; whoever has since come back or gone elsewhere is let go.</summary>
        public static IEnumerable<Mobile> On(BaseBoat boat)
        {
            List<Mobile> list;

            if (boat == null || !m_Aboard.TryGetValue(boat, out list))
            {
                return Enumerable.Empty<Mobile>();
            }

            // Logout is raised a moment before the body leaves the map: while it is still there
            // the deck carries it, and it stays on the list.
            list.RemoveAll(m => m.Deleted || m.NetState != null);

            if (list.Count == 0 || boat.Deleted)
            {
                m_Aboard.Remove(boat);
                return Enumerable.Empty<Mobile>();
            }

            return list.Where(m => m.Map == Map.Internal && m.LogoutMap == boat.Map).ToList();
        }

        /// <summary>The ship has gone from here to where she lies now (BaseBoat.OnLocationChange).</summary>
        public static void Moved(BaseBoat boat, Point3D old)
        {
            if (m_Aboard.Count == 0)
            {
                return;
            }

            foreach (var m in On(boat))
            {
                var at = m.LogoutLocation;
                m.LogoutLocation = new Point3D(at.X + boat.X - old.X, at.Y + boat.Y - old.Y, at.Z + boat.Z - old.Z);
                ++Carried;
            }
        }

        /// <summary>The ship has turned this many quarters to starboard (BaseBoat.SetFacing).</summary>
        public static void Turned(BaseBoat boat, int quarters)
        {
            if (m_Aboard.Count == 0)
            {
                return;
            }

            foreach (var m in On(boat))
            {
                m.LogoutLocation = boat.Rotate(m.LogoutLocation, quarters);
                m.Direction = (Direction)(((int)(m.Direction & Direction.Mask) + 2 * quarters) & 7);
                ++Carried;
            }
        }
    }
}
