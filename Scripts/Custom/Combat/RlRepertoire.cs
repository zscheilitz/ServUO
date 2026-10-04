using System;
using System.Collections.Generic;
using System.Text;

namespace Server.Custom.Combat
{
    /// <summary>
    /// What a body knows how to do, as a mask over the verb groups (protocol
    /// 15). The shard refuses a verb whose group is off (RlAgent.Legal) and
    /// the policy sees the eight flags in its observation, because a mask
    /// alone is invisible to the value function: a body that cannot precast
    /// has to plan a different fight, not just sample a different action.
    ///
    /// Mirrors REPERTOIRE in ml/uoduel/protocol.py, flag for flag.
    ///
    /// This is the character half of the difficulty slider. The other half,
    /// the noise, lives on the client and never trains; this half is
    /// trained: a run draws a repertoire per agent per fight (the client's
    /// repertoire_drop in the handshake) so the one policy can play a farmer
    /// with a club, who does not precast, and a hedge mage, who cannot heal,
    /// and lose the way each of them would. A persona sets the mask on its
    /// agent; the lab deals it.
    /// </summary>
    public static class RlRepertoire
    {
        public const int Strafe = 1;
        public const int Precast = 2;
        public const int Potions = 4;
        public const int Explosion = 8;
        public const int Bandage = 16;
        public const int Meditate = 32;
        public const int Control = 64;
        public const int Reflect = 128;

        public const int Count = 8;
        public const int All = 255;

        public static readonly string[] Names =
        {
            "strafe", "precast", "potions", "explosion", "bandage", "meditate", "control", "reflect",
        };

        /// <summary>Whether the mask leaves this action on. Everything not in a group is always on.</summary>
        public static bool Allows(int repertoire, int action)
        {
            switch (action)
            {
                case 11: return (repertoire & Strafe) != 0;
                case 13: return (repertoire & Bandage) != 0;
                case 14:
                case 15:
                case 16: return (repertoire & Potions) != 0;
                case 17: return (repertoire & Explosion) != 0;
                case 26:
                case 27:
                case 28: return (repertoire & Control) != 0;
                case 33: return (repertoire & Precast) != 0;
                case 34: return (repertoire & Meditate) != 0;
                case 52: return (repertoire & Reflect) != 0;
            }

            return true;
        }

        /// <summary>A comma list of flag names to a mask; empty is everything.</summary>
        public static int Parse(string list)
        {
            if (String.IsNullOrEmpty(list) || list.Trim().Length == 0)
            {
                return All;
            }

            int mask = 0;

            foreach (var part in list.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int k = Array.IndexOf(Names, part.Trim().ToLowerInvariant());

                if (k >= 0)
                {
                    mask |= 1 << k;
                }
            }

            return mask;
        }

        public static string Describe(int repertoire)
        {
            if (repertoire == All)
            {
                return "all";
            }

            var sb = new StringBuilder();

            for (int k = 0; k < Count; ++k)
            {
                if ((repertoire & (1 << k)) != 0)
                {
                    sb.Append(sb.Length > 0 ? "," : "").Append(Names[k]);
                }
            }

            return sb.Length == 0 ? "none" : sb.ToString();
        }

        /// <summary>
        /// The repertoire an agent is dealt for a fight: the attached client's
        /// fixed set, with each flag then dropped at the client's drop chance.
        /// No client, or a client that asked for nothing: everything.
        /// </summary>
        public static int Draw()
        {
            int mask = RlBridge.Repertoire;
            double drop = RlBridge.RepertoireDrop;

            if (drop <= 0.0)
            {
                return mask;
            }

            for (int k = 0; k < Count; ++k)
            {
                if ((mask & (1 << k)) != 0 && Utility.RandomDouble() < drop)
                {
                    mask &= ~(1 << k);
                }
            }

            return mask;
        }
    }

    /// <summary>
    /// What the policy is doing, as the client reads it off its own head each
    /// decision (ml/uoduel/intent.py) and sends back with the action. Indices
    /// are the wire values; mirrors INTENTS in ml/uoduel/protocol.py.
    /// </summary>
    public static class RlIntents
    {
        public const int None = 0;
        public const int Prep = 1;
        public const int Press = 2;
        public const int Finish = 3;
        public const int LastStand = 4;
        public const int Hold = 5;
        public const int Chase = 6;
        public const int Flee = 7;
        public const int Kite = 8;
        public const int Recover = 9;

        public static readonly string[] Names =
        {
            "none", "prep", "press", "finish", "last_stand", "hold", "chase", "flee", "kite", "recover",
        };

        public static string Name(int intent)
        {
            return intent >= 0 && intent < Names.Length ? Names[intent] : "?";
        }
    }
}
