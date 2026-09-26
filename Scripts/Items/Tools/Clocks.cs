#region References
using System;
using System.Collections.Generic;
using System.Linq;

using Server.Multis;
using Server.Gumps;
using Server.ContextMenus;
using Server.Commands;
#endregion

namespace Server.Items
{
    public enum MoonPhase
    {
        WaxingCrescent,
        FirstQuarter,
        WaxingGibbous,
        Full,
        WaningGibbous,
        LastQuarter,
        WaningCrescent,
        New
    }

    [Flipable(0x104B, 0x104C)]
    public class Clock : Item, ISecurable
    {
        public const double SecondsPerUOMinute = 5.0;
        public const double MinutesPerUODay = SecondsPerUOMinute * 24;

        private static readonly DateTime WorldStart = new DateTime(1997, 9, 1);

        /// <summary>
        /// A shift applied to the whole world clock, for watching behaviour that only
        /// happens at a particular hour without waiting for that hour to come round.
        ///
        /// Applied here rather than in any one consumer on purpose: LightCycle, the moon
        /// phases and anything that schedules by the hour all read GetTime, so shifting
        /// it moves the sky and the schedules together. In the units of Elapsed, so five
        /// minutes of it move the world an hour. Not persisted: a restart drops the shift,
        /// which is the right default for something left set by accident. Set with
        /// [WorldClock offset, in world hours.
        /// </summary>
        public static TimeSpan Offset { get; set; }

        // -- the world clock on the tick -----------------------------------------------
        //
        // Stock world time is the wall clock: UtcNow - WorldStart. With Clock.OnTick it is
        // Core.TickCount instead, the clock every timer and deadline already runs on, so
        // when the tick is driven faster than real time (FastClock) the day compresses
        // with it, and the calendar stands still while the shard is down. The elapsed
        // time is saved with the world (Saves/Clock/Clock.bin) so a fast-forwarded day
        // survives a restart. With no saved clock the shard starts from the wall clock,
        // so switching this on changes nothing until the shard is next compressed or
        // down. The file is written in either mode, so they hand over without a jump.

        private static readonly string FilePath = System.IO.Path.Combine("Saves", "Clock", "Clock.bin");

        private static TimeSpan m_Base;
        private static long m_BaseTick;
        private static bool m_Loaded;

        /// <summary>Whether world time follows Core.TickCount (Clock.OnTick) or the wall clock.</summary>
        public static bool OnTick { get; private set; }

        /// <summary>True when the clock was read from the save rather than the wall clock.</summary>
        public static bool FromSave { get { return m_Loaded; } }

        /// <summary>World time since WorldStart.</summary>
        public static TimeSpan Elapsed
        {
            get
            {
                return OnTick
                    ? m_Base + TimeSpan.FromMilliseconds(Core.TickCount - m_BaseTick)
                    : DateTime.UtcNow - WorldStart;
            }
        }

        /// <summary>
        /// The world's own instant: the epoch plus Elapsed. On the wall clock this is
        /// DateTime.UtcNow. On the tick it runs with the shard, compresses under
        /// FastClock and is saved with the world. Use it to stamp when something happened
        /// in the world and for game deadlines that must survive a restart; keep
        /// DateTime.UtcNow for log stamps, file names and real-world timeouts.
        /// </summary>
        public static DateTime Now { get { return WorldStart + Elapsed; } }

        public static void SetElapsed(TimeSpan elapsed)
        {
            m_Base = elapsed;
            m_BaseTick = Core.TickCount;
        }

        public static void Configure()
        {
            OnTick = Config.Get("Clock.OnTick", false);

            EventSink.WorldLoad += OnLoad;
            EventSink.WorldSave += OnSave;
        }

        private static void OnSave(WorldSaveEventArgs e)
        {
            Persistence.Serialize(
                FilePath,
                writer =>
                {
                    writer.Write(0); // version
                    writer.Write(Elapsed.Ticks);
                });
        }

        private static void OnLoad()
        {
            Persistence.Deserialize(
                FilePath,
                reader =>
                {
                    var version = reader.ReadInt();

                    if (version == 0)
                    {
                        var saved = TimeSpan.FromTicks(reader.ReadLong());

                        if (OnTick)
                        {
                            SetElapsed(saved);
                            m_Loaded = true;
                        }
                    }
                });
        }



		public static DateTime ServerStart { get; private set; }

        [CommandProperty(AccessLevel.GameMaster)]
        public SecureLevel Level { get; set; }

        [Constructable]
        public Clock()
            : this(0x104B)
        {
        }

        [Constructable]
        public Clock(int itemID)
            : base(itemID)
        {
            Weight = 3.0;
            Level = SecureLevel.CoOwners;
        }

        public Clock(Serial serial)
            : base(serial)
        {
        }

		[CallPriority(-1)]
        public static void Initialize()
        {
			ServerStart = DateTime.UtcNow;

            CommandSystem.Register("WorldClock", AccessLevel.GameMaster, WorldClock_OnCommand);

            if (OnTick)
            {
                if (!m_Loaded)
                {
                    SetElapsed(DateTime.UtcNow - WorldStart);
                }

                int hours, minutes;
                GetTime(null, 0, 0, out hours, out minutes);

                Console.WriteLine(
                    "Clock: world time on the tick, {0} since the epoch ({1}); {2:00}:{3:00} at the origin",
                    Describe(Elapsed), m_Loaded ? "from the save" : "from the wall clock", hours, minutes);
            }

            Timer.DelayCall(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), ClockTime.Tick_Callback);
        }

        private static string Describe(TimeSpan span)
        {
            return span.TotalDays >= 1.0
                ? String.Format("{0:N0} days", span.TotalDays)
                : String.Format("{0:N0} hours", span.TotalHours);
        }

        [Usage("WorldClock [offset <hours>|offset off]")]
        [Description("Reports the world clock where you stand. offset shifts it by that many world hours until the next restart.")]
        private static void WorldClock_OnCommand(CommandEventArgs e)
        {
            var from = e.Mobile;

            if (e.Length > 0)
            {
                var arg = e.Length > 1 ? e.GetString(1) : "";
                double hours;

                if (!e.GetString(0).Equals("offset", StringComparison.OrdinalIgnoreCase))
                {
                    from.SendMessage("Usage: [WorldClock [offset <hours>|offset off]");
                    return;
                }

                if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    Offset = TimeSpan.Zero;
                }
                else if (Double.TryParse(arg, out hours))
                {
                    Offset = TimeSpan.FromSeconds(hours * 60.0 * SecondsPerUOMinute);
                }
                else
                {
                    from.SendMessage("Usage: [WorldClock [offset <hours>|offset off]");
                    return;
                }
            }

            int h, m;
            GetTime(from.Map, from.X, from.Y, out h, out m);

            from.SendMessage(
                "World time here is {0:00}:{1:00}; {2} since the epoch, {3}{4}.",
                h,
                m,
                Describe(Elapsed),
                OnTick ? (m_Loaded ? "on the tick from the save" : "on the tick from the wall clock") : "on the wall clock",
                Offset == TimeSpan.Zero ? "" : String.Format(", shifted {0:+0.##;-0.##} world hours", Offset.TotalSeconds / (60.0 * SecondsPerUOMinute)));
        }

        public override void GetContextMenuEntries(Mobile from, List<ContextMenuEntry> list)
        {
            base.GetContextMenuEntries(from, list);

            SetSecureLevelEntry.AddTo(from, this, list);
        }

        public static MoonPhase GetMoonPhase(Map map, int x, int y)
        {
            int hours, minutes, totalMinutes;

            GetTime(map, x, y, out hours, out minutes, out totalMinutes);

            if (map != null)
			{
				totalMinutes /= 10 + (map.MapIndex * 20);
			}

            return (MoonPhase)(totalMinutes % 8);
        }

        public static void GetTime(Map map, int x, int y, out int hours, out int minutes)
        {
            int totalMinutes;

            GetTime(map, x, y, out hours, out minutes, out totalMinutes);
        }

        public static void GetTime(Map map, int x, int y, out int hours, out int minutes, out int totalMinutes)
        {
			var timeSpan = Elapsed + Offset;

            totalMinutes = (int)(timeSpan.TotalSeconds / SecondsPerUOMinute);

            if (map != null)
			{
                totalMinutes += map.MapIndex * 320;
			}

            // Really on OSI this must be by subserver
            totalMinutes += x / 16;

            hours = (totalMinutes / 60) % 24;
            minutes = totalMinutes % 60;
        }

        public static void GetTime(out int generalNumber, out string exactTime)
        {
            GetTime(null, 0, 0, out generalNumber, out exactTime);
        }

        public static void GetTime(Mobile from, out int generalNumber, out string exactTime)
        {
            GetTime(from.Map, from.X, from.Y, out generalNumber, out exactTime);
        }

        public static void GetTime(Map map, int x, int y, out int generalNumber, out string exactTime)
        {
            int hours, minutes;

            GetTime(map, x, y, out hours, out minutes);

            // 00:00 AM - 00:59 AM : Witching hour
            // 01:00 AM - 03:59 AM : Middle of night
            // 04:00 AM - 07:59 AM : Early morning
            // 08:00 AM - 11:59 AM : Late morning
            // 12:00 PM - 12:59 PM : Noon
            // 01:00 PM - 03:59 PM : Afternoon
            // 04:00 PM - 07:59 PM : Early evening
            // 08:00 PM - 11:59 AM : Late at night

            if (hours >= 20)
			{
                generalNumber = 1042957; // It's late at night
			}
            else if (hours >= 16)
			{
                generalNumber = 1042956; // It's early in the evening
			}
            else if (hours >= 13)
			{
                generalNumber = 1042955; // It's the afternoon
			}
            else if (hours >= 12)
			{
                generalNumber = 1042954; // It's around noon
			}
            else if (hours >= 08)
			{
                generalNumber = 1042953; // It's late in the morning
			}
            else if (hours >= 04)
			{
                generalNumber = 1042952; // It's early in the morning
			}
            else if (hours >= 01)
			{
                generalNumber = 1042951; // It's the middle of the night
			}
            else
			{
                generalNumber = 1042950; // 'Tis the witching hour. 12 Midnight.
			}

            hours %= 12;

            if (hours == 0)
			{
                hours = 12;
			}

            exactTime = String.Format("{0}:{1:D2}", hours, minutes);
        }

        public override void OnDoubleClick(Mobile from)
        {
            int genericNumber;
            string exactTime;

            GetTime(from, out genericNumber, out exactTime);

            SendLocalizedMessageTo(from, genericNumber);
            SendLocalizedMessageTo(from, 1042958, exactTime); // ~1_TIME~ to be exact
        }        

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write((int)1); // version

            writer.Write((int)Level);
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            int version = reader.ReadInt();

            switch (version)
            {
                case 1:
                    Level = (SecureLevel)reader.ReadInt();
                    break;
                case 0:
                    break;
            }
        }
    }

    public class ClockTime : Clock
    {
        private static List<ClockTime> _Instances = new List<ClockTime>();        

        [Constructable]
        public ClockTime()
            : this(0x104B)
        {
        }

        [Constructable]
        public ClockTime(int itemID)
            : base(itemID)
        {
            Weight = 10.0;
            LootType = LootType.Blessed;            
            _Instances.Add(this);
        }

        public ClockTime(Serial serial)
            : base(serial)
        {
        }

        public override void Delete()
        {
            base.Delete();

            _Instances.Remove(this);
        }

        public static void Tick_Callback()
        {
            foreach (var clock in _Instances.Where(p => p != null && !p.Deleted && p.IsLockedDown))
            {
                IPooledEnumerable ie = clock.GetMobilesInRange(10);

                foreach (Mobile m in ie)
                {
                    if (m.Player)
                    {
                        int hours, minutes;

                        GetTime(m.Map, m.X, m.Y, out hours, out minutes);

                        if (minutes == 00 && (hours == 12 || hours == 00 || hours == 06 || hours == 18))
                            m.PlaySound(1634);
                        else if (minutes == 00)
                            m.PlaySound(1635);
                    }
                }

                ie.Free();
            }
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);

            writer.Write(0);
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);

            reader.ReadInt();
            
            _Instances.Add(this);
        }
    }

    [Flipable(0x104B, 0x104C)]
    public class ClockRight : Clock
    {
        [Constructable]
        public ClockRight()
            : base(0x104B)
        {
        }

        public ClockRight(Serial serial)
            : base(serial)
        {
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write((int)0); // version
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            int version = reader.ReadInt();
        }
    }

    [Flipable(0x104B, 0x104C)]
    public class ClockLeft : Clock
    {
        [Constructable]
        public ClockLeft()
            : base(0x104C)
        {
        }

        public ClockLeft(Serial serial)
            : base(serial)
        {
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write((int)0); // version
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            int version = reader.ReadInt();
        }
    }

    [Flipable(0x44DD, 0x44E1)]
    public class LargeGrandfatherClock : ClockTime
    {
        public override int LabelNumber { get { return 1149902; } } // Large Grandfather Clock

        [Constructable]
        public LargeGrandfatherClock()
            : base(0x44DD)
        {
        }

        public LargeGrandfatherClock(Serial serial)
            : base(serial)
        {
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write((int)0); // version
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            int version = reader.ReadInt();
        }
    }

    [Flipable(0x44D5, 0x44D9)]
    public class SmallGrandfatherClock : ClockTime
    {
        public override int LabelNumber { get { return 1149901; } } // Small Grandfather Clock

        [Constructable]
        public SmallGrandfatherClock()
            : base(0x44D5)
        {
        }

        public SmallGrandfatherClock(Serial serial)
            : base(serial)
        {
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write((int)0); // version
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            int version = reader.ReadInt();
        }
    }

    [Flipable(0x48D4, 0x48D8)]
    public class WhiteGrandfatherClock : ClockTime
    {
        public override int LabelNumber { get { return 1149903; } } // White Grandfather Clock

        [Constructable]
        public WhiteGrandfatherClock()
            : base(0x48D4)
        {
        }

        public WhiteGrandfatherClock(Serial serial)
            : base(serial)
        {
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write((int)0); // version
        }

        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            int version = reader.ReadInt();
        }
    }
}