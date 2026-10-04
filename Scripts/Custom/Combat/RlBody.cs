using System;

using Server.Items;
using Server.Mobiles;
using Server.Spells;

namespace Server.Custom.Combat
{
    /// <summary>
    /// What an agent is driving: a lab bot on a side, or a creature the lab
    /// spawned as a foe (RlCreature.cs). The agent encodes, scores and acts
    /// through this seam and never asks which it has, except for the verbs
    /// only a bot owns -- a bandage, a potion, the open build -- which it
    /// asks Bot for and masks off when there is none.
    ///
    /// One policy plays every body. That was the design from protocol 4 on,
    /// and a body that has no belt, no book and no boots but does have a bite,
    /// a breath and a speed of its own is just the far end of the same idea.
    /// </summary>
    public abstract class RlBody
    {
        public abstract Mobile Mobile { get; }

        /// <summary>The bot, or null for a body that is not one.</summary>
        public virtual LabBot Bot { get { return null; } }

        /// <summary>The bot's side, or null.</summary>
        public virtual LabSide Side { get { return null; } }

        /// <summary>
        /// Which side of the split this body is on the wire, `bot` or
        /// `creature`. A constant of the body's kind, never read off the
        /// mobile: a bot's terminal message is written after its trial has been
        /// torn down and its side's Bot set to null, and a role read from that
        /// called every finished bot a creature -- which put a phantom episode
        /// carrying the bot's terminal reward into the creature learner, and
        /// would have dropped every bot's own terminal from the bot learner.
        /// </summary>
        public abstract string Role { get; }

        /// <summary>The fight this body is in (RlFight.cs): a trial, or an encounter in the field.</summary>
        public abstract RlFight Fight { get; }

        /// <summary>The trial, for a body in one; null in the field.</summary>
        public virtual LabTrial Trial
        {
            get
            {
                var fight = Fight;
                return fight == null ? null : fight.Trial;
            }
        }

        public abstract int Team { get; }

        /// <summary>The template name for a bot, the creature type for a creature.</summary>
        public abstract string TemplateName { get; }

        /// <summary>What this body is fighting right now.</summary>
        public abstract Mobile Foe { get; }

        /// <summary>
        /// Points the body at a new foe (protocol 16, the target_* verbs).
        /// False for a body whose targeting is not the agent's to change --
        /// a creature keeps its own nearest-enemy rule -- and the verbs are
        /// masked off it.
        /// </summary>
        public virtual bool SetFoe(Mobile foe)
        {
            return false;
        }

        /// <summary>
        /// Whether the party verbs are this body's (protocol 16): the target
        /// picks and the barks. A bot's always; a creature's only in the
        /// field, where its targeting is the agent's (RlCreatureBody).
        /// </summary>
        public virtual bool Targeting { get { return false; } }

        // -- the belt --------------------------------------------------------

        /// <summary>
        /// A body with a pack to reach into: bandages and potions are its
        /// verbs. A bot's always; a creature's when it is a human with a
        /// pack (a field hand); never a monster's, which has none and is
        /// never offered them.
        /// </summary>
        public virtual bool HasKit { get { return false; } }

        public virtual bool Bandage()
        {
            return false;
        }

        public virtual bool Drink<T>() where T : BasePotion
        {
            return false;
        }

        public Arena Arena
        {
            get
            {
                var fight = Fight;
                return fight == null ? null : fight.Arena;
            }
        }

        public abstract int DamageDealt { get; }
        public abstract int DamageTaken { get; }

        public virtual bool Alive
        {
            get
            {
                var m = Mobile;
                return m != null && !m.Deleted && m.Alive;
            }
        }

        // -- moving ----------------------------------------------------------

        public abstract bool CanStep { get; }
        public abstract bool Step(Direction d);
        public abstract bool StepToward(Mobile foe);
        public abstract bool StepAwayFrom(Mobile foe);

        /// <summary>
        /// Seconds this body takes over one tile right now. A running player
        /// is 0.2; a wild creature is floored at 0.4 and slower with low
        /// dexterity, and the MobAI pursuit levers move it -- so it is read,
        /// not assumed, and the policy sees it.
        /// </summary>
        public abstract double StepDelay { get; }

        // -- casting ---------------------------------------------------------

        public abstract bool Cast(Spell spell, object at);
        public abstract bool CursorOpen { get; }
        public abstract bool HoldTarget { get; set; }
        public abstract bool Release(object at);

        /// <summary>Demonstration label, for bodies that keep one.</summary>
        public virtual void Label(int action)
        {
        }
    }

    /// <summary>A lab bot on its side: what every agent was until protocol 14.</summary>
    public sealed class RlBotBody : RlBody
    {
        private readonly LabSide m_Side;
        private readonly RlTrialFight m_Fight;

        public RlBotBody(LabSide side)
        {
            m_Side = side;
            m_Fight = RlTrialFight.Of(side.Trial);
        }

        public override Mobile Mobile { get { return m_Side.Bot; } }
        public override LabBot Bot { get { return m_Side.Bot; } }
        public override LabSide Side { get { return m_Side; } }
        public override string Role { get { return "bot"; } }
        public override RlFight Fight { get { return m_Fight; } }
        public override LabTrial Trial { get { return m_Side.Trial; } }
        public override int Team { get { return m_Side.Team; } }
        public override string TemplateName { get { return m_Side.TemplateName; } }
        public override Mobile Foe { get { return m_Side.Foe; } }

        public override bool SetFoe(Mobile foe)
        {
            m_Side.Foe = foe;
            return true;
        }

        public override bool Targeting { get { return true; } }
        public override bool HasKit { get { return true; } }

        public override bool Bandage()
        {
            return m_Side.Bot.Bandage();
        }

        public override bool Drink<T>()
        {
            return m_Side.Bot.Drink<T>();
        }

        public override int DamageDealt { get { return m_Side.DamageDealt; } }

        public override int DamageTaken
        {
            get
            {
                var bot = m_Side.Bot;
                return bot == null ? 0 : bot.DamageTaken;
            }
        }

        public override bool CanStep
        {
            get
            {
                var bot = m_Side.Bot;
                return bot != null && !bot.Deleted && bot.CanStep;
            }
        }

        public override bool Step(Direction d)
        {
            return m_Side.Bot.Step(d, true);
        }

        public override bool StepToward(Mobile foe)
        {
            return m_Side.Bot.StepToward(foe, true);
        }

        public override bool StepAwayFrom(Mobile foe)
        {
            return m_Side.Bot.StepAwayFrom(foe, true);
        }

        /// <summary>Bots run, and the throttle is the player's: RunFoot a tile.</summary>
        public override double StepDelay { get { return global::Server.Mobile.RunFoot / 1000.0; } }

        public override bool Cast(Spell spell, object at)
        {
            return m_Side.Bot.Cast(spell, at);
        }

        public override bool CursorOpen { get { return m_Side.Bot.CursorOpen; } }

        public override bool HoldTarget
        {
            get { return m_Side.Bot.HoldTarget; }
            set { m_Side.Bot.HoldTarget = value; }
        }

        public override bool Release(object at)
        {
            return m_Side.Bot.ReleaseTarget(at);
        }

        public override void Label(int action)
        {
            m_Side.Bot.LastAction = action;
        }
    }
}
