using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

using Server.Commands;

namespace Server.Custom.Combat
{
    /// <summary>
    /// The policy, run in-process: what a body in the world decides with when
    /// no trainer is on the bridge.
    ///
    /// Every fight so far had a Python process on the other end of a socket
    /// -- the trainer, or an evaluator started for the run -- and the bridge
    /// held a body still when there was none ("no trainer attached; holding"),
    /// which is right for a lab and wrong for a shard: a harpy in the hills
    /// at three in the morning has no evaluator, and it should not stand
    /// frozen for the want of one. The policy is two tanh layers and a linear
    /// head over the fixed observation vector, so it is exported flat
    /// (ml/export_policy.py) and done here in a few hundred multiplications
    /// a decision.
    ///
    /// Choosing an action from the logits is the client's skill slider
    /// (ml/uoduel/skill.py) ported line for line: level ten samples the
    /// trained distribution over the legal verbs; below it the top n by
    /// logit at a rising temperature, committed to for k decisions. The
    /// intent read off the distribution beside the action (uoduel/intent.py)
    /// is ported too, so the barks a body makes on its intent work with no
    /// client at all.
    ///
    /// The bridge prefers an attached client -- a trainer can still train on
    /// the live shard -- and falls back to this when there is none
    /// (RlBridge.Flush). `[rlnet check` compares this forward pass with the
    /// exporter's on a file of observations, so a wrong index or a
    /// transposed weight is a number on the console rather than a policy that
    /// merely looks bad.
    /// </summary>
    /// <summary>
    /// The scripted layer's push on a body under the policy: none, press
    /// (close and strike), flee (open and run), stand (hold the ground and
    /// hit back, nothing that opens the range). RlWorld decides it from the
    /// fight -- who outweighs whom, who is nearly dead, what kind of thing it
    /// is -- and RlNet tilts the logits by MotiveWeight before the draw. The
    /// net is not retrained; its distribution is tilted, and the intent
    /// readout reads the tilt.
    /// </summary>
    public static class RlMotives
    {
        public const int None = 0;
        public const int Press = 1;
        public const int Flee = 2;
        public const int Stand = 3;

        public static readonly string[] Names = { "none", "press", "flee", "stand" };

        public static string Name(int motive)
        {
            return motive >= 0 && motive < Names.Length ? Names[motive] : "?";
        }

        public static int Parse(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "press": return Press;
                case "flee": return Flee;
                case "stand": return Stand;
                default: return None;
            }
        }
    }

    public static class RlNet
    {
        private sealed class Net
        {
            public int ObsDim, H1, H2, ActDim;
            public float[] W1, B1, W2, B2, Wa, Ba, V1, Bv1, V2, Bv2, Wv, Bv;
            public string[] Fields, Actions;
            public string Model, Exported;
            public readonly Dictionary<string, int> FieldIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> ActionIndex = new Dictionary<string, int>(StringComparer.Ordinal);

            // Scratch, one decision at a time on the drive thread.
            public float[] H1Buf, H2Buf, Logits, Probs;
        }

        private static Net m_Net;

        public static bool Loaded { get { return m_Net != null; } }
        public static string Path { get; private set; }
        public static string Model { get { return m_Net == null ? null : m_Net.Model; } }

        /// <summary>Decisions made here since boot, and the last few milliseconds a batch cost.</summary>
        public static long Decisions { get; private set; }
        public static double LastBatchMs { get; private set; }

        /// <summary>What a draw is worth to the intent readout (uoduel/skill.py's Driver default).</summary>
        public const double DrawValue = -0.75;

        // -- loading ---------------------------------------------------------

        public static string Load(string path)
        {
            var full = System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(Core.BaseDirectory, path);

            if (!File.Exists(full))
            {
                return "no such file: " + full;
            }

            Net net;

            try
            {
                using (var f = File.OpenRead(full))
                using (var r = new BinaryReader(f))
                {
                    net = Read(r);
                }
            }
            catch (Exception ex)
            {
                return "could not read " + path + ": " + ex.Message;
            }

            // A policy of an older protocol is kept: the fields and verbs it
            // predates are appended, never reordered, so reading its own
            // width off the front of the observation is exactly what it was
            // trained on, and a verb past its head is one it never takes
            // (Choose runs to the head's length) -- the same thing
            // train_ppo.grow does on the other side. A wider one is a real
            // mismatch.
            if (net.ObsDim > RlBridge.ObsDim || net.ActDim > RlBridge.ActionDim)
            {
                return String.Format("{0} is {1} x {2}; the shard speaks {3} x {4}", path, net.ObsDim, net.ActDim,
                                     RlBridge.ObsDim, RlBridge.ActionDim);
            }

            // Every field and verb the readout needs, by name: the file says
            // what its indices mean, and the shard refuses one that lacks any.
            foreach (var name in m_NeededFields)
            {
                if (!net.FieldIndex.ContainsKey(name))
                {
                    return path + " has no observation field '" + name + "'";
                }
            }

            foreach (var name in m_NeededActions)
            {
                if (!net.ActionIndex.ContainsKey(name))
                {
                    return path + " has no action '" + name + "'";
                }
            }

            m_Net = net;
            Path = path;
            Console.WriteLine("RlNet: loaded {0} ({1} -> {2} -> {3} -> {4}, exported {5} from {6}){7}.",
                              path, net.ObsDim, net.H1, net.H2, net.ActDim, net.Exported, net.Model,
                              net.ObsDim < RlBridge.ObsDim || net.ActDim < RlBridge.ActionDim
                                  ? String.Format(" -- an older protocol: the last {0} field(s) are not read, the last {1} verb(s) never taken",
                                                  RlBridge.ObsDim - net.ObsDim, RlBridge.ActionDim - net.ActDim)
                                  : "");
            return null;
        }

        public static void Unload()
        {
            m_Net = null;
            Path = null;
        }

        private static Net Read(BinaryReader r)
        {
            int headerLen = r.ReadInt32();

            if (headerLen <= 0 || headerLen > (1 << 20))
            {
                throw new FormatException("bad header length " + headerLen);
            }

            var header = Encoding.UTF8.GetString(r.ReadBytes(headerLen));
            var net = new Net();

            if (JsonString(header, "\"format\"") != "rlnet-1")
            {
                throw new FormatException("not an rlnet-1 file");
            }

            net.ObsDim = (int)JsonNumber(header, "\"obs_dim\"");
            net.ActDim = (int)JsonNumber(header, "\"action_dim\"");

            var hidden = JsonNumbers(header, "\"hidden\"");

            if (hidden.Count != 2)
            {
                throw new FormatException("expected two hidden sizes");
            }

            net.H1 = (int)hidden[0];
            net.H2 = (int)hidden[1];
            net.Fields = JsonStrings(header, "\"obs_fields\"").ToArray();
            net.Actions = JsonStrings(header, "\"actions\"").ToArray();
            net.Model = JsonString(header, "\"model\"");
            net.Exported = JsonString(header, "\"exported\"");

            if (net.Fields.Length != net.ObsDim || net.Actions.Length != net.ActDim)
            {
                throw new FormatException("names do not match the sizes");
            }

            for (int i = 0; i < net.Fields.Length; ++i)
            {
                net.FieldIndex[net.Fields[i]] = i;
            }

            for (int i = 0; i < net.Actions.Length; ++i)
            {
                net.ActionIndex[net.Actions[i]] = i;
            }

            net.W1 = Floats(r, net.H1 * net.ObsDim);
            net.B1 = Floats(r, net.H1);
            net.W2 = Floats(r, net.H2 * net.H1);
            net.B2 = Floats(r, net.H2);
            net.Wa = Floats(r, net.ActDim * net.H2);
            net.Ba = Floats(r, net.ActDim);
            net.V1 = Floats(r, net.H1 * net.ObsDim);
            net.Bv1 = Floats(r, net.H1);
            net.V2 = Floats(r, net.H2 * net.H1);
            net.Bv2 = Floats(r, net.H2);
            net.Wv = Floats(r, net.H2);
            net.Bv = Floats(r, 1);

            net.H1Buf = new float[net.H1];
            net.H2Buf = new float[net.H2];
            net.Logits = new float[net.ActDim];
            net.Probs = new float[net.ActDim];

            return net;
        }

        private static float[] Floats(BinaryReader r, int n)
        {
            var bytes = r.ReadBytes(n * 4);

            if (bytes.Length != n * 4)
            {
                throw new EndOfStreamException("short weights");
            }

            var a = new float[n];
            Buffer.BlockCopy(bytes, 0, a, 0, bytes.Length);
            return a;
        }

        // -- the forward pass --------------------------------------------------

        /// <summary>Logits (unnormalised, unmasked) and the value estimate for one observation.</summary>
        private static double Forward(Net net, double[] obs, float[] logits)
        {
            Layer(obs, net.W1, net.B1, net.H1, net.ObsDim, net.H1Buf, true);
            Layer(net.H1Buf, net.W2, net.B2, net.H2, net.H1, net.H2Buf, true);
            Layer(net.H2Buf, net.Wa, net.Ba, net.ActDim, net.H2, logits, false);

            Layer(obs, net.V1, net.Bv1, net.H1, net.ObsDim, net.H1Buf, true);
            Layer(net.H1Buf, net.V2, net.Bv2, net.H2, net.H1, net.H2Buf, true);

            double v = net.Bv[0];

            for (int j = 0; j < net.H2; ++j)
            {
                v += net.Wv[j] * net.H2Buf[j];
            }

            return v;
        }

        private static void Layer(double[] x, float[] w, float[] b, int rows, int cols, float[] y, bool tanh)
        {
            for (int i = 0; i < rows; ++i)
            {
                double s = b[i];
                int at = i * cols;

                for (int j = 0; j < cols; ++j)
                {
                    s += w[at + j] * x[j];
                }

                y[i] = (float)(tanh ? Math.Tanh(s) : s);
            }
        }

        private static void Layer(float[] x, float[] w, float[] b, int rows, int cols, float[] y, bool tanh)
        {
            for (int i = 0; i < rows; ++i)
            {
                double s = b[i];
                int at = i * cols;

                for (int j = 0; j < cols; ++j)
                {
                    s += w[at + j] * x[j];
                }

                y[i] = (float)(tanh ? Math.Tanh(s) : s);
            }
        }

        // -- deciding ----------------------------------------------------------

        /// <summary>The slider's commitment, per agent: the verb held and decisions left on it.</summary>
        private sealed class Slot
        {
            public int Held;
            public int Left;
        }

        private static readonly ConditionalWeakTable<RlAgent, Slot> m_Slots = new ConditionalWeakTable<RlAgent, Slot>();

        // level -> (top n, temperature, decisions committed); uoduel/skill.py LEVELS.
        private static readonly int[] m_TopN = { 8, 6, 4, 4, 4, 4, 4, 3, 2, 2, 0 };
        private static readonly double[] m_Tau = { 1.0e6, 1.0e6, 1.0e6, 6.0, 4.0, 3.0, 2.0, 1.5, 1.0, 0.5, 1.0 };
        private static readonly int[] m_Commit = { 6, 5, 4, 4, 3, 3, 2, 2, 1, 1, 1 };

        private static readonly double[] m_ObsBuf = new double[RlBridge.ObsDim];
        private static readonly bool[] m_MaskBuf = new bool[RlBridge.ActionDim];

        /// <summary>
        /// One decision for every pending agent: the observation and mask as
        /// the wire would carry them (RlAgent.Snapshot), the forward pass,
        /// the slider's choice, the intent readout; then the action applied
        /// exactly as RlBridge.Apply applies one from a client.
        /// </summary>
        public static void Decide(List<RlAgent> agents)
        {
            var net = m_Net;

            if (net == null)
            {
                return;
            }

            long began = System.Diagnostics.Stopwatch.GetTimestamp();

            for (int i = 0; i < agents.Count; ++i)
            {
                var agent = agents[i];

                agent.Snapshot(m_ObsBuf, m_MaskBuf);

                double value = Forward(net, m_ObsBuf, net.Logits);
                int action = Choose(net, agent, net.Logits, m_MaskBuf, m_ObsBuf);
                int intent = Readout(net, net.Probs, m_ObsBuf, value);

                agent.Execute(action);
                agent.SetIntent(intent, value);
                ++Decisions;
            }

            LastBatchMs = (System.Diagnostics.Stopwatch.GetTimestamp() - began) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        /// <summary>
        /// The masked distribution into net.Probs, and the action by the
        /// agent's level. Level ten is the distribution sampled; an
        /// out-of-range level is the argmax, the bars' convention.
        /// </summary>
        private static int Choose(Net net, RlAgent agent, float[] logits, bool[] mask, double[] obs)
        {
            int n = logits.Length;

            Bias(net, agent, logits, mask, obs);

            // Softmax over the legal verbs; the illegal ones read zero, as
            // MaskableCategorical makes them.
            double max = double.NegativeInfinity;
            int argmax = 0;

            for (int a = 0; a < n; ++a)
            {
                if (mask[a] && logits[a] > max)
                {
                    max = logits[a];
                    argmax = a;
                }
            }

            double sum = 0.0;

            for (int a = 0; a < n; ++a)
            {
                double p = mask[a] ? Math.Exp(logits[a] - max) : 0.0;
                net.Probs[a] = (float)p;
                sum += p;
            }

            if (sum > 0.0)
            {
                for (int a = 0; a < n; ++a)
                {
                    net.Probs[a] = (float)(net.Probs[a] / sum);
                }
            }

            int level = agent.Skill;

            if (level < 0 || level > 10)
            {
                return argmax;
            }

            if (level == 10)
            {
                return Sample(net.Probs, argmax);
            }

            int topN = m_TopN[level];
            double tau = m_Tau[level];
            int commit = m_Commit[level];
            var slot = m_Slots.GetValue(agent, a => new Slot());

            if (slot.Left > 0 && mask[slot.Held])
            {
                --slot.Left;
                return slot.Held;
            }

            // The top n legal verbs by logit, then a draw among them at the
            // level's temperature; nothing legal (never: hold always is)
            // falls back to hold.
            var top = new List<int>(topN);

            for (int k = 0; k < topN; ++k)
            {
                int best = -1;
                double bestLogit = double.NegativeInfinity;

                for (int a = 0; a < n; ++a)
                {
                    if (!mask[a] || top.Contains(a) || logits[a] <= bestLogit)
                    {
                        continue;
                    }

                    bestLogit = logits[a];
                    best = a;
                }

                if (best < 0)
                {
                    break;
                }

                top.Add(best);
            }

            if (top.Count == 0)
            {
                top.Add(0);
            }

            double zmax = double.NegativeInfinity;

            foreach (var a in top)
            {
                zmax = Math.Max(zmax, logits[a] / tau);
            }

            var weights = new double[top.Count];
            double wsum = 0.0;

            for (int k = 0; k < top.Count; ++k)
            {
                weights[k] = Math.Exp(logits[top[k]] / tau - zmax);
                wsum += weights[k];
            }

            double roll = Utility.RandomDouble() * wsum;
            int pick = top[top.Count - 1];

            for (int k = 0; k < top.Count; ++k)
            {
                roll -= weights[k];

                if (roll <= 0.0)
                {
                    pick = top[k];
                    break;
                }
            }

            slot.Held = pick;
            slot.Left = commit - 1;
            return pick;
        }

        private static int Sample(float[] probs, int fallback)
        {
            double roll = Utility.RandomDouble();

            for (int a = 0; a < probs.Length; ++a)
            {
                roll -= probs[a];

                if (roll <= 0.0 && probs[a] > 0.0f)
                {
                    return a;
                }
            }

            return fallback;
        }

        // -- the intent readout (uoduel/intent.py) -----------------------------

        private static readonly string[] m_NeededFields =
        {
            "foe_dx_norm", "foe_dy_norm", "held_harmful", "foe_hp_frac", "self_hp_frac",
            "close_rate", "foe_move_rate", "precast_left",
        };

        private static readonly string[] m_NeededActions =
        {
            "hold", "step_n", "step_nw", "approach", "retreat", "strafe", "attack", "throw_explosion",
            "cast_magic_arrow", "cast_paralyze", "release", "bandage_self", "drink_heal", "drink_refresh",
            "cast_heal_self", "cast_cure_self", "meditate", "cast_magic_reflect",
        };

        // The eight step verbs' bearings in protocol order (n, ne, e, se, s, sw, w, nw): x east, y south.
        private static readonly int[] m_StepDx = { 0, 1, 1, 1, 0, -1, -1, -1 };
        private static readonly int[] m_StepDy = { -1, -1, 0, 1, 1, 1, 0, -1 };

        /// <summary>Logits added for a motive: press lifts closing and striking by this and sinks holding and opening by the same; flee the reverse. Zero removes the tilt; the compulsion below stays.</summary>
        public static double MotiveWeight { get; set; }

        private static bool m_Compel = true;

        /// <summary>Whether press and flee also mask (hold, the wrong-way verbs and the steps) on a tick the body can step; off, the motive is the tilt alone, and at weight zero the net alone.</summary>
        public static bool Compel { get { return m_Compel; } set { m_Compel = value; } }

        /// <summary>
        /// Whether the body could strike where it stands: its weapon's own
        /// reach, with sight of the foe for anything that has to cross the
        /// ground. The compulsion under press used one tile for every body,
        /// so a pressing archer was forbidden to hold, to open the range or
        /// to sidle until it stood at arm's length of what it was shooting
        /// at -- and every step it took there was a shot given up, since the
        /// stand-still rule gates the loose. A bow presses by getting into
        /// bow range; what it does from there is the net's to choose.
        /// </summary>
        public static bool InStrikeRange(Mobile bot, Mobile foe)
        {
            if (bot == null || foe == null)
            {
                return false;
            }

            var weapon = bot.Weapon;
            int reach = weapon == null ? 1 : weapon.MaxRange;

            if (reach <= 1)
            {
                return bot.InRange(foe, 1);
            }

            return bot.InRange(foe, reach) && bot.InLOS(foe);
        }

        private static void Bias(Net net, RlAgent agent, float[] logits, bool[] mask, double[] obs)
        {
            int motive = agent.Motive;

            if (motive == RlMotives.None)
            {
                return;
            }

            var F = net.FieldIndex;
            var A = net.ActionIndex;
            float w = (float)Math.Max(0.0, MotiveWeight);
            float toward, away;

            if (motive == RlMotives.Stand)
            {
                // The ground held and hit back from: nothing that opens the
                // range, the swing lifted, holding and closing as the net has them.
                logits[A["attack"]] += w;
                logits[A["retreat"]] -= w;
                logits[A["strafe"]] -= w;
                toward = 0.0f;
                away = -w;
            }
            else
            {
                float close = motive == RlMotives.Press ? w : -w;

                // Inside its own reach a pressing body is already where it
                // was pushed to go: the swing (or the shot) is lifted, the
                // footwork left to the net. Without this an archer in bow
                // range still had four logits of "walk in" on every tick.
                bool held = motive == RlMotives.Press && InStrikeRange(agent.Body.Mobile, agent.Body.Foe);

                if (!held)
                {
                    logits[A["approach"]] += close;
                }

                logits[A["attack"]] += close;
                logits[A["throw_explosion"]] += close;

                for (int a = A["cast_magic_arrow"]; a <= A["cast_paralyze"]; ++a)
                {
                    logits[a] += close;
                }

                logits[A["retreat"]] -= close;
                logits[A["hold"]] -= w;
                logits[A["strafe"]] -= w;
                toward = close;
                away = -close;
            }

            // Compelled, not only tilted. On a tick it can step (the approach
            // verb is legal exactly then), a pressing body with its foe beyond
            // reach may not hold, open or sidle, and a fleeing body may not
            // hold or close. The tilt alone lost to the net where it wanted
            // the range -- a pressing bear held at four tiles at weight 4 --
            // and a tilt can only be so large. Reach is one tile: within it
            // the swing is the combat timer's, and holding is the swing.
            var bot = agent.Body.Mobile;
            var foe = agent.Body.Foe;
            bool canStep = mask[A["approach"]];
            bool press = m_Compel && motive == RlMotives.Press && canStep && foe != null && bot != null && !InStrikeRange(bot, foe);
            bool flee = m_Compel && motive == RlMotives.Flee && canStep;

            if (press)
            {
                mask[A["hold"]] = false;
                mask[A["retreat"]] = false;
                mask[A["strafe"]] = false;
            }
            else if (flee)
            {
                mask[A["hold"]] = false;
                mask[A["approach"]] = false;
                mask[A["strafe"]] = false;
            }

            if (press || flee)
            {
                // The eight steps off too: approach takes the straight step or
                // the path and retreat the straight step away with a fan-out,
                // while a draw among the oblique steps walked like a drunk.
                for (int d = 0; d < 8; ++d)
                {
                    mask[A["step_n"] + d] = false;
                }
            }

            double dx = obs[F["foe_dx_norm"]];
            double dy = obs[F["foe_dy_norm"]];
            double len = Math.Sqrt(dx * dx + dy * dy);
            int stepN = A["step_n"];

            if (len < 1e-6)
            {
                return;
            }

            // Each step by its cosine to the foe: the one straight at it gets
            // the whole push, an oblique one its share, so a pressed body
            // closes directly instead of sidling; the wrong-way steps are off
            // under the compulsion.
            for (int d = 0; d < 8; ++d)
            {
                double cos = (dx * m_StepDx[d] + dy * m_StepDy[d]) / (len * Math.Sqrt(m_StepDx[d] * m_StepDx[d] + m_StepDy[d] * m_StepDy[d]));

                if (cos > 0.02)
                {
                    logits[stepN + d] += (float)(toward * cos);

                    if (flee)
                    {
                        mask[stepN + d] = false;
                    }
                }
                else if (cos < -0.02)
                {
                    logits[stepN + d] += (float)(away * -cos);

                    if (press)
                    {
                        mask[stepN + d] = false;
                    }
                }
                else if (press || flee)
                {
                    mask[stepN + d] = false;
                }
            }
        }

        /// <summary>The verb's name in the loaded net's table, for the roster.</summary>
        public static string ActionName(int action)
        {
            var net = m_Net;
            return net != null && action >= 0 && action < net.Actions.Length ? net.Actions[action] : action.ToString(CultureInfo.InvariantCulture);
        }

        private static int Readout(Net net, float[] p, double[] obs, double value)
        {
            var F = net.FieldIndex;
            var A = net.ActionIndex;

            double dx = obs[F["foe_dx_norm"]];
            double dy = obs[F["foe_dy_norm"]];
            int stepN = A["step_n"];

            double toward = 0.0, away = 0.0, aside = 0.0;

            for (int d = 0; d < 8; ++d)
            {
                double dot = dx * m_StepDx[d] + dy * m_StepDy[d];
                double q = p[stepN + d];

                if (dot > 0.02)
                {
                    toward += q;
                }
                else if (dot < -0.02)
                {
                    away += q;
                }
                else
                {
                    aside += q;
                }
            }

            double heldHarm = obs[F["held_harmful"]];
            double release = p[A["release"]];

            double close = p[A["approach"]] + toward;
            double open = p[A["retreat"]] + away;
            double lateral = p[A["strafe"]] + aside;
            double offence = p[A["attack"]] + p[A["throw_explosion"]] + Sum(p, A["cast_magic_arrow"], A["cast_paralyze"]) + release * heldHarm;
            double recover = p[A["bandage_self"]] + Sum(p, A["drink_heal"], A["drink_refresh"]) + Sum(p, A["cast_heal_self"], A["cast_cure_self"])
                             + p[A["meditate"]] + p[A["cast_magic_reflect"]] + release * (1.0 - heldHarm);
            double hold = p[A["hold"]];

            double aggressive = close + offence;
            double passive = hold + lateral;

            // np.argmax over (aggressive, open, recover, passive): the first of a tie.
            int dominant = 0;
            double top = aggressive;

            if (open > top) { dominant = 1; top = open; }
            if (recover > top) { dominant = 2; top = recover; }
            if (passive > top) { dominant = 3; }

            double foeHp = obs[F["foe_hp_frac"]];
            double selfHp = obs[F["self_hp_frac"]];
            bool opening = obs[F["close_rate"]] < -0.1 && obs[F["foe_move_rate"]] > 0.2;
            bool losing = value < DrawValue;

            int intent = RlIntents.Hold;

            if (dominant == 0)
            {
                intent = RlIntents.Press;

                if (close > offence && opening)
                {
                    intent = RlIntents.Chase;
                }

                if (selfHp < 0.3 && losing)
                {
                    intent = RlIntents.LastStand;
                }

                if (foeHp < 0.3)
                {
                    intent = RlIntents.Finish;
                }
            }
            else if (dominant == 1)
            {
                intent = losing ? RlIntents.Flee : RlIntents.Kite;
            }
            else if (dominant == 2)
            {
                intent = RlIntents.Recover;
            }

            if (obs[F["precast_left"]] > 0.0)
            {
                intent = RlIntents.Prep;
            }

            return intent;
        }

        private static double Sum(float[] p, int from, int to)
        {
            double s = 0.0;

            for (int a = from; a <= to; ++a)
            {
                s += p[a];
            }

            return s;
        }

        // -- the check -----------------------------------------------------------

        /// <summary>
        /// Reads the exporter's check file -- observations, masks, and the
        /// logits and value Python computed for them -- runs the same
        /// observations here and reports the largest disagreement. Anything
        /// above float noise is a bug in one of the two.
        /// </summary>
        public static string Check(string path)
        {
            var net = m_Net;

            if (net == null)
            {
                return "no net loaded";
            }

            var full = System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(Core.BaseDirectory, path);

            if (!File.Exists(full))
            {
                return "no such file: " + full;
            }

            try
            {
                using (var f = File.OpenRead(full))
                using (var r = new BinaryReader(f))
                {
                    int headerLen = r.ReadInt32();
                    var header = Encoding.UTF8.GetString(r.ReadBytes(headerLen));
                    int n = (int)JsonNumber(header, "\"n\"");
                    int obsDim = (int)JsonNumber(header, "\"obs_dim\"");
                    int actDim = (int)JsonNumber(header, "\"action_dim\"");

                    if (obsDim != net.ObsDim || actDim != net.ActDim)
                    {
                        return "check file is " + obsDim + " x " + actDim + ", net is " + net.ObsDim + " x " + net.ActDim;
                    }

                    var obs = new double[obsDim];
                    var mask = new bool[actDim];
                    var logits = new float[actDim];
                    double worstLogit = 0.0, worstValue = 0.0;
                    int disagree = 0;

                    for (int i = 0; i < n; ++i)
                    {
                        var ob = Floats(r, obsDim);
                        var mb = r.ReadBytes(actDim);
                        var lg = Floats(r, actDim);
                        float vv = r.ReadSingle();

                        for (int k = 0; k < obsDim; ++k)
                        {
                            obs[k] = ob[k];
                        }

                        for (int a = 0; a < actDim; ++a)
                        {
                            mask[a] = mb[a] != 0;
                        }

                        double v = Forward(net, obs, logits);
                        int mine = -1, theirs = -1;
                        double mineBest = double.NegativeInfinity, theirsBest = double.NegativeInfinity;

                        for (int a = 0; a < actDim; ++a)
                        {
                            worstLogit = Math.Max(worstLogit, Math.Abs(logits[a] - lg[a]));

                            if (mask[a] && logits[a] > mineBest) { mineBest = logits[a]; mine = a; }
                            if (mask[a] && lg[a] > theirsBest) { theirsBest = lg[a]; theirs = a; }
                        }

                        worstValue = Math.Max(worstValue, Math.Abs(v - vv));

                        if (mine != theirs)
                        {
                            ++disagree;
                        }
                    }

                    return String.Format(CultureInfo.InvariantCulture,
                        "{0} rows: logits within {1:0.0e+00}, value within {2:0.0e+00}, masked argmax differs on {3} row(s)",
                        n, worstLogit, worstValue, disagree);
                }
            }
            catch (Exception ex)
            {
                return "check failed: " + ex.Message;
            }
        }

        // -- a little JSON, by hand ------------------------------------------------

        private static string JsonString(string json, string key)
        {
            int at = json.IndexOf(key, StringComparison.Ordinal);

            if (at < 0)
            {
                return null;
            }

            at = json.IndexOf('"', json.IndexOf(':', at) + 1);

            if (at < 0)
            {
                return null;
            }

            var sb = new StringBuilder();

            for (int i = at + 1; i < json.Length; ++i)
            {
                char c = json[i];

                if (c == '\\' && i + 1 < json.Length)
                {
                    sb.Append(json[++i]);
                    continue;
                }

                if (c == '"')
                {
                    break;
                }

                sb.Append(c);
            }

            return sb.ToString();
        }

        private static double JsonNumber(string json, string key)
        {
            int at = json.IndexOf(key, StringComparison.Ordinal);

            if (at < 0)
            {
                throw new FormatException("no " + key);
            }

            int i = json.IndexOf(':', at) + 1;

            while (i < json.Length && json[i] == ' ')
            {
                ++i;
            }

            int start = i;

            while (i < json.Length && (Char.IsDigit(json[i]) || json[i] == '-' || json[i] == '.' || json[i] == 'e' || json[i] == 'E' || json[i] == '+'))
            {
                ++i;
            }

            return Double.Parse(json.Substring(start, i - start), CultureInfo.InvariantCulture);
        }

        private static List<double> JsonNumbers(string json, string key)
        {
            var list = new List<double>();
            int at = json.IndexOf(key, StringComparison.Ordinal);

            if (at < 0)
            {
                return list;
            }

            int i = json.IndexOf('[', at) + 1;
            int end = json.IndexOf(']', i);

            foreach (var part in json.Substring(i, end - i).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                list.Add(Double.Parse(part.Trim(), CultureInfo.InvariantCulture));
            }

            return list;
        }

        private static List<string> JsonStrings(string json, string key)
        {
            var list = new List<string>();
            int at = json.IndexOf(key, StringComparison.Ordinal);

            if (at < 0)
            {
                return list;
            }

            int i = json.IndexOf('[', at) + 1;
            int end = json.IndexOf(']', i);
            var sb = new StringBuilder();
            bool inString = false;

            for (; i < end; ++i)
            {
                char c = json[i];

                if (c == '"')
                {
                    if (inString)
                    {
                        list.Add(sb.ToString());
                        sb.Length = 0;
                    }

                    inString = !inString;
                    continue;
                }

                if (inString)
                {
                    sb.Append(c);
                }
            }

            return list;
        }

        // -- the command -----------------------------------------------------------

        public static void Initialize()
        {
            CommandSystem.Register("RlNet", AccessLevel.Administrator, e => Run(Args(e), s => e.Mobile.SendMessage(0x40, s)));
        }

        private static string[] Args(CommandEventArgs e)
        {
            var arg = new string[e.Length + 1];
            arg[0] = "rlnet";
            Array.Copy(e.Arguments, 0, arg, 1, e.Length);
            return arg;
        }

        /// <summary>rlnet status | load path | unload | check path</summary>
        public static void Run(string[] arg, Action<string> reply)
        {
            var verb = arg.Length > 1 ? arg[1].ToLowerInvariant() : "status";

            switch (verb)
            {
                case "status":
                    reply(Loaded
                        ? String.Format(CultureInfo.InvariantCulture, "rlnet: {0} ({1}); {2} decision(s), last batch {3:0.00} ms",
                                        Path, Model, Decisions, LastBatchMs)
                        : "rlnet: nothing loaded");
                    break;

                case "load":
                    if (arg.Length < 3)
                    {
                        reply("rlnet load <path>");
                        break;
                    }

                    reply(Load(arg[2]) ?? ("rlnet: loaded " + arg[2]));
                    break;

                case "unload":
                    Unload();
                    reply("rlnet: unloaded");
                    break;

                case "check":
                    if (arg.Length < 3)
                    {
                        reply("rlnet check <path>");
                        break;
                    }

                    reply("rlnet check: " + Check(arg[2]));
                    break;

                default:
                    reply("rlnet: status | load <path> | unload | check <path>");
                    break;
            }
        }
    }
}
