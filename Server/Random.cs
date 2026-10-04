#region References
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
#endregion

namespace Server
{
	/// <summary>
	///     Handles random number generation.
	/// </summary>
	public static class RandomImpl
	{
		private static IRandomImpl _Random;

		static RandomImpl()
		{
			if (Core.Unix && Core.Is64Bit && File.Exists("libdrng.so"))
			{
				_Random = new RDRand64();
			}
			else if (Core.Unix && File.Exists("libdrng.so"))
			{
				_Random = new RDRand32();
			}
			else if (Core.Unix)
			{
				_Random = new SimpleRandom();
			}
			else if (Core.Is64Bit && File.Exists("drng64.dll"))
			{
				_Random = new RDRand64();
			}
			else if (!Core.Is64Bit && File.Exists("drng32.dll"))
			{
				_Random = new RDRand32();
			}
			else
			{
				_Random = new CSPRandom();
			}

			if (_Random is IHardwareRNG)
			{
				if (!((IHardwareRNG)_Random).IsSupported())
				{
					_Random = new CSPRandom();
				}
			}
		}

		/// <summary>
		///     Replace the generator with a seeded one, making a run reproducible.
		///
		///     The default on Windows is CSPRandom -- a cryptographic generator, which is
		///     the right default for a live shard and useless for training: the same batch
		///     run twice produces different fights, so a suspicious trial cannot be
		///     replayed and two policies cannot be compared on identical dice.
		///
		///     Reproducibility needs the call *order* to be fixed as well as the sequence.
		///     That holds under the fast clock, which parks the timer thread and drives
		///     every tick from the main loop, and does not hold otherwise -- so seeding a
		///     normally-running shard buys much less than it looks like it does.
		///
		///     Call from Configure, before anything has drawn a number.
		/// </summary>
		public static void UseSeed(int seed)
		{
			_Random = new SimpleRandom(seed);
			Seed = seed;
			IsSeeded = true;
		}

		/// <summary>Seed passed to <see cref="UseSeed" />, or 0.</summary>
		public static int Seed { get; private set; }

		public static bool IsSeeded { get; private set; }
		public static bool IsHardwareRNG { get { return _Random is IHardwareRNG; } }

		public static Type Type { get { return _Random.GetType(); } }

		#region Per-actor streams

		/// <summary>
		///     The stream the current call should draw from, or null for the global one.
		///
		///     Thread-static because a scope belongs to a call stack, not to the shard.
		///     That is safe here: timer callbacks all execute on the main loop inside
		///     Timer.Slice -- the timer thread only ever promotes timers onto the queue,
		///     it never runs them -- so a scope opened for a mobile's action is closed on
		///     the same thread that opened it.
		/// </summary>
		[ThreadStatic]
		private static IRandomImpl _Scope;

		/// <summary>
		///     Master switch. Off, every call takes the global generator exactly as before
		///     and none of this costs anything beyond one thread-static read.
		/// </summary>
		public static bool PerActor { get; set; }

		public static IRandomImpl Scope { get { return _Scope; } }

		/// <summary>
		///     Mixed into the default per-character seed so that a whole run can be shifted
		///     without touching individual characters. 0 is as good a value as any; it is a
		///     dial for the harness, not a security property.
		/// </summary>
		public static int WorldSeed { get; set; }

		/// <summary>
		///     Draw from <paramref name="stream" /> until the returned scope is disposed.
		///
		///     Nests: the previous scope is restored rather than cleared, so a reactive
		///     ability that opens a scope inside a swing does not strand the swing's.
		/// </summary>
		public static ActorScope Using(IRandomImpl stream)
		{
			var prior = _Scope;

			if (PerActor && stream != null)
			{
				_Scope = stream;
			}

			return new ActorScope(prior);
		}

		/// <summary>Restores the enclosing scope. A struct so that scoping allocates nothing.</summary>
		public struct ActorScope : IDisposable
		{
			private readonly IRandomImpl m_Prior;

			internal ActorScope(IRandomImpl prior)
			{
				m_Prior = prior;
			}

			public void Dispose()
			{
				_Scope = m_Prior;
			}
		}

		#endregion

		#region Leak audit

		/// <summary>
		///     Count draws that reach the global generator while auditing is on.
		///
		///     This is the whole point of the exercise being tractable. Per-actor streams
		///     only isolate the draws that actually run inside a scope; anything reached
		///     from a code path nobody wrapped falls through to the global generator and
		///     silently reintroduces the coupling between concurrent fights. The symptom
		///     is not a crash, it is "reproducibility is mostly fine", which is
		///     indistinguishable from working.
		///
		///     So count them instead of hoping. Turn auditing on around a batch, read
		///     <see cref="Leaks" />, and add scopes until it stops moving.
		/// </summary>
		public static bool Auditing { get; set; }

		private static long m_Leaks;

		/// <summary>Global draws taken while <see cref="Auditing" /> was on.</summary>
		public static long Leaks { get { return Interlocked.Read(ref m_Leaks); } }

		public static void ResetLeaks()
		{
			Interlocked.Exchange(ref m_Leaks, 0);
			Interlocked.Exchange(ref m_Sampled, 0);

			lock (m_LeakSites)
			{
				m_LeakSites.Clear();
			}
		}

		private static IRandomImpl Pick()
		{
			var scope = _Scope;

			if (scope != null)
			{
				return scope;
			}

			if (Auditing)
			{
				Interlocked.Increment(ref m_Leaks);

				if (ProfileLeaks)
				{
					RecordLeakSite();
				}
			}

			return _Random;
		}

		/// <summary>
		///     Tally unscoped draws by call site, so the remaining work is a list rather
		///     than a hunt. Sampled and capped: a stack walk per draw would dominate the
		///     very path being measured.
		/// </summary>
		public static bool ProfileLeaks { get; set; }

		private static readonly Dictionary<string, long> m_LeakSites = new Dictionary<string, long>();
		private static long m_Sampled;

		private static void RecordLeakSite()
		{
			if (Interlocked.Increment(ref m_Sampled) > 20000)
			{
				return;
			}

			string site = "?";

			try
			{
				var trace = new StackTrace(2, false);

				for (var i = 0; i < trace.FrameCount && i < 8; i++)
				{
					var method = trace.GetFrame(i).GetMethod();

					if (method == null || method.DeclaringType == null)
					{
						continue;
					}

					var type = method.DeclaringType;

					// Skip the generator and the Utility wrapper: neither is a call site,
					// they are just what every call site goes through.
					if (type == typeof(RandomImpl) || type == typeof(Utility))
					{
						continue;
					}

					site = type.Name + "." + method.Name;
					break;
				}
			}
			catch
			{
				return;
			}

			lock (m_LeakSites)
			{
				long n;
				m_LeakSites.TryGetValue(site, out n);
				m_LeakSites[site] = n + 1;
			}
		}

		/// <summary>Leak call sites, heaviest first.</summary>
		public static List<KeyValuePair<string, long>> LeakSites()
		{
			lock (m_LeakSites)
			{
				var list = new List<KeyValuePair<string, long>>(m_LeakSites);
				list.Sort((a, b) => b.Value.CompareTo(a.Value));
				return list;
			}
		}

		#endregion

		#region Favor

		[ThreadStatic]
		private static Favor _Favor;

		/// <summary>What counts as a good roll right now. See <see cref="Server.Favor" />.</summary>
		public static Favor CurrentFavor { get { return _Favor; } }

		/// <summary>
		///     Declare which way luck should push for the draws made inside this scope.
		///
		///     Wrap the few places where the direction is unambiguous -- a hit check, a
		///     skill check, a damage roll -- and leave everything else fair. A character
		///     with no luck modifier is unaffected either way, so adding a declaration is
		///     never a behaviour change on its own.
		/// </summary>
		public static FavorScope Favoring(Favor favor)
		{
			var prior = _Favor;

			_Favor = favor;

			return new FavorScope(prior);
		}

		public struct FavorScope : IDisposable
		{
			private readonly Favor m_Prior;

			internal FavorScope(Favor prior)
			{
				m_Prior = prior;
			}

			public void Dispose()
			{
				_Favor = m_Prior;
			}
		}

		#endregion

		public static int Next(int c)
		{
			return Pick().Next(c);
		}

		public static bool NextBool()
		{
			return Pick().NextBool();
		}

		public static void NextBytes(byte[] b)
		{
			Pick().NextBytes(b);
		}

		public static double NextDouble()
		{
			return Pick().NextDouble();
		}
	}

	public interface IRandomImpl
	{
		int Next(int c);
		bool NextBool();
		void NextBytes(byte[] b);
		double NextDouble();
	}

	public interface IHardwareRNG
	{
		bool IsSupported();
	}

	/// <summary>
	///     Which direction is lucky for the draw being made.
	///
	///     A generator cannot know this on its own, and that is the whole difficulty with
	///     "make this character luckier". `Utility.Random(100) < chance` wants a LOW roll;
	///     `Utility.Random(minDamage, maxDamage)` wants a HIGH one. Skewing every draw one
	///     way would make a lucky character hit harder and fail more skill checks at the
	///     same time -- which is not luck, it is a personality.
	///
	///     So bias applies only where a call site has said what good means. Undeclared
	///     draws stay fair, which makes the default safe and the feature opt-in.
	/// </summary>
	public enum Favor
	{
		None = 0,
		High,
		Low
	}

	/// <summary>
	///     One character's private stream.
	///
	///     Two jobs. It isolates: a draw taken here cannot be perturbed by anything
	///     happening in another fight, which is what makes hundreds of concurrent trials
	///     reproducible when a single global stream could not be. And it can be skewed,
	///     which is what luck magic wants.
	///
	///     Deliberately unlocked, unlike SimpleRandom. A character's actions resolve on
	///     the main loop -- Timer.Slice runs every callback there -- so the lock would be
	///     uncontended overhead on the hottest path in the server. The invariant is that a
	///     stream is only ever touched from the thread that owns the scope.
	/// </summary>
	public sealed class ActorRandom : IRandomImpl
	{
		private readonly Random m_Random;

		public ActorRandom(int seed)
		{
			m_Random = new Random(seed);
			Seed = seed;
		}

		public int Seed { get; private set; }

		/// <summary>
		///     Signed luck, nominally -1 (cursed) to +1 (blessed), 0 being fair.
		///
		///     Applied as a power transform on the uniform draw: u^(1/(1+t)), where t is
		///     this value oriented by the declared <see cref="Favor" />. That is monotone
		///     and stays inside [0,1), so it skews the odds without ever producing a value
		///     the caller could not have seen anyway -- a blessed character rolls well more
		///     often, never impossibly.
		///
		///     At 0 the transform is skipped entirely and this behaves bit-for-bit like an
		///     ordinary seeded Random, so the machinery costs nothing until it is used.
		/// </summary>
		public double Luck
		{
			get { return m_Luck; }

			// Clamped symmetrically inside (-1, 1), and that bound is load-bearing rather
			// than cosmetic. The exponent is 1/(1+t) where t is this value with its sign
			// flipped for Favor.Low, so |t| >= 1 makes the exponent infinite or negative:
			// at t = -1 every roll collapses to 0, and past it u^negative leaves [0,1)
			// entirely and the skew runs backwards. Measured, a value of 1.0 won 100% of
			// mirror duels and 3.0 won none -- the same bug at both ends.
			set { m_Luck = value < -0.95 ? -0.95 : value > 0.95 ? 0.95 : value; }
		}

		private double m_Luck;

		private bool Skewed { get { return m_Luck != 0.0 && RandomImpl.CurrentFavor != Favor.None; } }

		private double Skew(double u)
		{
			// Favor.Low means a low roll is the good outcome, so blessing pushes down.
			var t = RandomImpl.CurrentFavor == Favor.Low ? -m_Luck : m_Luck;

			return Math.Pow(u, 1.0 / (1.0 + t));
		}

		public int Next(int c)
		{
			if (c <= 0)
			{
				return 0;
			}

			if (!Skewed)
			{
				return m_Random.Next(c);
			}

			var v = (int)(Skew(m_Random.NextDouble()) * c);

			return v >= c ? c - 1 : v < 0 ? 0 : v;
		}

		public bool NextBool()
		{
			return NextDouble() >= 0.5;
		}

		public void NextBytes(byte[] b)
		{
			m_Random.NextBytes(b);
		}

		public double NextDouble()
		{
			var u = m_Random.NextDouble();

			return Skewed ? Skew(u) : u;
		}
	}

	public sealed class SimpleRandom : IRandomImpl
	{
		private readonly Random m_Random;

		public SimpleRandom()
		{
			m_Random = new Random();
		}

		public SimpleRandom(int seed)
		{
			m_Random = new Random(seed);
		}

		public int Next(int c)
		{
            if(c <= 0)
                return 0;
            
			int r;
			lock (m_Random)
				r = m_Random.Next(c);
			return r;
		}

		public bool NextBool()
		{
			return NextDouble() >= .5;
		}

		public void NextBytes(byte[] b)
		{
			lock (m_Random)
				m_Random.NextBytes(b);
		}

		public double NextDouble()
		{
			double r;
			lock (m_Random)
				r = m_Random.NextDouble();
			return r;
		}
	}

	public sealed class CSPRandom : IRandomImpl
	{
		private readonly RNGCryptoServiceProvider _CSP = new RNGCryptoServiceProvider();

		private static int BUFFER_SIZE = 0x4000;
		private static int LARGE_REQUEST = 0x40;

		private byte[] _Working = new byte[BUFFER_SIZE];
		private byte[] _Buffer = new byte[BUFFER_SIZE];

		private int _Index;

		private readonly object _sync = new object();
		private readonly object _syncB = new object();

		public CSPRandom()
		{
			_CSP.GetBytes(_Working);
			ThreadPool.QueueUserWorkItem(Fill);
		}

		private void CheckSwap(int c)
		{
			lock (_sync)
			{
				if (_Index + c < BUFFER_SIZE)
				{
					return;
				}

				lock (_syncB)
				{
					var b = _Working;
					_Working = _Buffer;
					_Buffer = b;
					_Index = 0;
				}
			}
			ThreadPool.QueueUserWorkItem(Fill);
		}

		private void Fill(object o)
		{
			lock (_syncB)
				lock (_CSP)
					_CSP.GetBytes(_Buffer);
		}

		private void _GetBytes(byte[] b)
		{
			int c = b.Length;

			CheckSwap(c);

			lock (_sync)
			{
				Buffer.BlockCopy(_Working, _Index, b, 0, c);
				_Index += c;
			}
		}

		private void _GetBytes(byte[] b, int offset, int count)
		{
			CheckSwap(count);

			lock (_sync)
			{
				Buffer.BlockCopy(_Working, _Index, b, offset, count);
				_Index += count;
			}
		}

		public int Next(int c)
		{
			return (int)(c * NextDouble());
		}

		public bool NextBool()
		{
			return (NextByte() & 1) == 1;
		}

		private byte NextByte()
		{
			CheckSwap(1);

			lock (_sync)
				return _Working[_Index++];
		}

		public void NextBytes(byte[] b)
		{
			int c = b.Length;

			if (c >= LARGE_REQUEST)
			{
				lock (_CSP)
					_CSP.GetBytes(b);
				return;
			}
			_GetBytes(b);
		}

		public unsafe double NextDouble()
		{
			var b = new byte[8];

			if (BitConverter.IsLittleEndian)
			{
				b[7] = 0;
				_GetBytes(b, 0, 7);
			}
			else
			{
				b[0] = 0;
				_GetBytes(b, 1, 7);
			}

			ulong r = 0;
			fixed (byte* buf = b)
			{
				r = *(ulong*)(&buf[0]) >> 3;
			}

			/* double: 53 bits of significand precision
			 * ulong.MaxValue >> 11 = 9007199254740991
			 * 2^53 = 9007199254740992
			 */

			return (double)r / 9007199254740992;
		}
	}

	public sealed class RDRand32 : IRandomImpl, IHardwareRNG
	{
		internal class SafeNativeMethods
		{
			[DllImport("drng32")]
			internal static extern RDRandError rdrand_32(ref uint rand, bool retry);

			[DllImport("drng32")]
			internal static extern RDRandError rdrand_get_bytes(int n, byte[] buffer);
		}

		private static int BUFFER_SIZE = 0x10000;
		private static int LARGE_REQUEST = 0x40;

		private byte[] _Working = new byte[BUFFER_SIZE];
		private byte[] _Buffer = new byte[BUFFER_SIZE];

		private int _Index;

		private readonly object _sync = new object();
		private readonly object _syncB = new object();

		public RDRand32()
		{
			SafeNativeMethods.rdrand_get_bytes(BUFFER_SIZE, _Working);
			ThreadPool.QueueUserWorkItem(Fill);
		}

		public bool IsSupported()
		{
			uint r = 0;
			return SafeNativeMethods.rdrand_32(ref r, true) == RDRandError.Success;
		}

		private void CheckSwap(int c)
		{
			lock (_sync)
			{
				if (_Index + c < BUFFER_SIZE)
				{
					return;
				}

				lock (_syncB)
				{
					var b = _Working;
					_Working = _Buffer;
					_Buffer = b;
					_Index = 0;
				}
			}
			ThreadPool.QueueUserWorkItem(Fill);
		}

		private void Fill(object o)
		{
			lock (_syncB)
				SafeNativeMethods.rdrand_get_bytes(BUFFER_SIZE, _Buffer);
		}

		private void _GetBytes(byte[] b)
		{
			int c = b.Length;

			CheckSwap(c);

			lock (_sync)
			{
				Buffer.BlockCopy(_Working, _Index, b, 0, c);
				_Index += c;
			}
		}

		private void _GetBytes(byte[] b, int offset, int count)
		{
			CheckSwap(count);

			lock (_sync)
			{
				Buffer.BlockCopy(_Working, _Index, b, offset, count);
				_Index += count;
			}
		}

		public int Next(int c)
		{
			return (int)(c * NextDouble());
		}

		public bool NextBool()
		{
			return (NextByte() & 1) == 1;
		}

		private byte NextByte()
		{
			CheckSwap(1);

			lock (_sync)
				return _Working[_Index++];
		}

		public void NextBytes(byte[] b)
		{
			int c = b.Length;

			if (c >= LARGE_REQUEST)
			{
				SafeNativeMethods.rdrand_get_bytes(c, b);
				return;
			}
			_GetBytes(b);
		}

		public unsafe double NextDouble()
		{
			var b = new byte[8];

			if (BitConverter.IsLittleEndian)
			{
				b[7] = 0;
				_GetBytes(b, 0, 7);
			}
			else
			{
				b[0] = 0;
				_GetBytes(b, 1, 7);
			}

			ulong r = 0;
			fixed (byte* buf = b)
			{
				r = *(ulong*)(&buf[0]) >> 3;
			}

			/* double: 53 bits of significand precision
			 * ulong.MaxValue >> 11 = 9007199254740991
			 * 2^53 = 9007199254740992
			 */

			return (double)r / 9007199254740992;
		}
	}

	public sealed class RDRand64 : IRandomImpl, IHardwareRNG
	{
		internal class SafeNativeMethods
		{
			[DllImport("drng64")]
			internal static extern RDRandError rdrand_64(ref ulong rand, bool retry);

			[DllImport("drng64")]
			internal static extern RDRandError rdrand_get_bytes(int n, byte[] buffer);
		}

		private static int BUFFER_SIZE = 0x10000;
		private static int LARGE_REQUEST = 0x40;

		private byte[] _Working = new byte[BUFFER_SIZE];
		private byte[] _Buffer = new byte[BUFFER_SIZE];

		private int _Index;

		private readonly object _sync = new object();
		private readonly object _syncB = new object();

		public RDRand64()
		{
			SafeNativeMethods.rdrand_get_bytes(BUFFER_SIZE, _Working);
			ThreadPool.QueueUserWorkItem(Fill);
		}

		public bool IsSupported()
		{
			ulong r = 0;
			return SafeNativeMethods.rdrand_64(ref r, true) == RDRandError.Success;
		}

		private void CheckSwap(int c)
		{
			lock (_sync)
			{
				if (_Index + c < BUFFER_SIZE)
				{
					return;
				}

				lock (_syncB)
				{
					var b = _Working;
					_Working = _Buffer;
					_Buffer = b;
					_Index = 0;
				}
			}
			ThreadPool.QueueUserWorkItem(Fill);
		}

		private void Fill(object o)
		{
			lock (_syncB)
				SafeNativeMethods.rdrand_get_bytes(BUFFER_SIZE, _Buffer);
		}

		private void _GetBytes(byte[] b)
		{
			int c = b.Length;

			CheckSwap(c);

			lock (_sync)
			{
				Buffer.BlockCopy(_Working, _Index, b, 0, c);
				_Index += c;
			}
		}

		private void _GetBytes(byte[] b, int offset, int count)
		{
			CheckSwap(count);

			lock (_sync)
			{
				Buffer.BlockCopy(_Working, _Index, b, offset, count);
				_Index += count;
			}
		}

		public int Next(int c)
		{
			return (int)(c * NextDouble());
		}

		public bool NextBool()
		{
			return (NextByte() & 1) == 1;
		}

		private byte NextByte()
		{
			CheckSwap(1);

			lock (_sync)
				return _Working[_Index++];
		}

		public void NextBytes(byte[] b)
		{
			int c = b.Length;

			if (c >= LARGE_REQUEST)
			{
				SafeNativeMethods.rdrand_get_bytes(c, b);
				return;
			}
			_GetBytes(b);
		}

		public unsafe double NextDouble()
		{
			var b = new byte[8];

			if (BitConverter.IsLittleEndian)
			{
				b[7] = 0;
				_GetBytes(b, 0, 7);
			}
			else
			{
				b[0] = 0;
				_GetBytes(b, 1, 7);
			}

			ulong r = 0;
			fixed (byte* buf = b)
			{
				r = *(ulong*)(&buf[0]) >> 3;
			}

			/* double: 53 bits of significand precision
			 * ulong.MaxValue >> 11 = 9007199254740991
			 * 2^53 = 9007199254740992
			 */

			return (double)r / 9007199254740992;
		}
	}

	public enum RDRandError
	{
		Unknown = -4,
		Unsupported = -3,
		Supported = -2,
		NotReady = -1,

		Failure = 0,

		Success = 1,
	}
}
