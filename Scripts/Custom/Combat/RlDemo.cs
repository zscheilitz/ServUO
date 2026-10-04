using System;

using Server.Spells;
using Server.Spells.First;
using Server.Spells.Second;
using Server.Spells.Third;
using Server.Spells.Fourth;
using Server.Spells.Fifth;
using Server.Spells.Sixth;
using Server.Spells.Seventh;

namespace Server.Custom.Combat
{
    /// <summary>
    /// Translation between spells and the RL action space.
    ///
    /// Lives apart from RlAgent because both directions need it: RlAgent turns an
    /// index into a spell to execute, and the demonstrator turns a spell the
    /// scripted tactic cast back into an index to learn from. Two copies of this
    /// mapping that disagreed would poison the training labels silently.
    /// </summary>
    public static class RlActions
    {
        /// <summary>Action index for a spell, or 0 (hold) if it is outside the space.</summary>
        public static int ForSpell(Spell spell)
        {
            if (spell == null) return 0;
            if (spell is MagicArrowSpell) return 18;
            if (spell is HarmSpell) return 19;
            if (spell is FireballSpell) return 20;
            if (spell is LightningSpell) return 21;
            if (spell is MindBlastSpell) return 22;
            if (spell is EnergyBoltSpell) return 23;
            if (spell is ExplosionSpell) return 24;
            if (spell is FlameStrikeSpell) return 25;
            if (spell is PoisonSpell) return 26;
            if (spell is CurseSpell) return 27;
            if (spell is ParalyzeSpell) return 28;

            // GreaterHeal before Heal: GreaterHealSpell does not derive from
            // HealSpell, but keeping the more specific test first is the habit
            // that stops this list breaking when somebody changes that.
            if (spell is GreaterHealSpell) return 30;
            if (spell is HealSpell) return 29;
            if (spell is CureSpell) return 31;
            if (spell is MagicReflectSpell) return 52;

            // A scripted tactic casting something the policy cannot choose is a
            // real gap, not an error -- label it hold so the clone at worst learns
            // to do nothing there, rather than learning a wrong action.
            return 0;
        }
    }

    /// <summary>
    /// Runs a scripted tactic and reports what it did, as a training label.
    ///
    /// This is the demonstrator for behaviour cloning. The scripted tactics win
    /// 140 fights per 500 on the melee ladder where 12M steps of PPO managed 17,
    /// and the gap is positional: the policy holds 1.56 tiles against the script's
    /// 1.14 on a reach-1 weapon, so a large share of its swings never land. That
    /// is a hard thing to discover by sampling a 32-way distribution and an easy
    /// thing to imitate, which is exactly the case for cloning first and letting
    /// RL take over from a competent start.
    ///
    /// The bot acts through the inner tactic as usual; this only observes. The
    /// policy's own choice still comes back over the bridge and is discarded,
    /// which costs one forward pass and buys a free measure of how far the clone
    /// has drifted from its teacher.
    /// </summary>
    public class RlDemoTactic : LabTactic
    {
        private readonly string m_InnerName;
        private LabTactic m_Inner;
        private RlAgent m_Agent;
        private int m_Window;
        private bool m_HoldOwed;

        public RlDemoTactic(string inner)
        {
            m_InnerName = inner;
        }

        public override string Name { get { return "rl-demo-" + m_InnerName; } }

        public override string Purpose
        {
            get { return "Runs " + m_InnerName + " and reports its actions as cloning labels."; }
        }

        public override void Setup(LabSide t)
        {
            base.Setup(t);

            m_Inner = LabTactic.Create(m_InnerName);

            if (m_Inner == null)
            {
                throw new InvalidOperationException("rl-demo: no such tactic: " + m_InnerName);
            }

            m_Inner.Setup(t);

            m_Agent = new RlAgent(t, RlTactic.NextId(t));
            RlBridge.Register(m_Agent);
        }

        public override void Tick(LabSide t)
        {
            var bot = t.Bot;

            if (bot == null || !bot.Alive || m_Agent == null)
            {
                return;
            }

            // Cleared before the tactic runs, so a tick where it decides to do
            // nothing is labelled hold rather than inheriting the previous action.
            bot.LastAction = 0;

            bool wasHeld = bot.HoldTarget;
            bool wasOpen = bot.CursorOpen;
            bool wasEntranced = bot.Meditating;

            // The inner tactic runs every tick regardless of frame skip. Slowing
            // the demonstrator down to the policy's decision rate would change the
            // very behaviour being demonstrated.
            m_Inner.Tick(t);

            m_Window = Better(m_Window, bot.LastAction);

            // Entering the trance goes through UseSkill, which is not tagged
            // either; the transition is the label.
            if (!wasEntranced && bot.Meditating)
            {
                m_Window = Better(m_Window, 34);
            }

            // The cursor actions leave no LastAction behind: a tactic holds by
            // raising HoldTarget and lands by calling ReleaseTarget, neither of
            // which goes through the tagged LabBot verbs. Read them off the
            // state instead. This is how the policy gets to see a precast at
            // all -- nothing else in 54M steps of PPO ever took one.
            //
            // A script raises the hold and begins the cast in the same tick,
            // and a window carries one label, so the cast keeps this window and
            // the hold is owed to the next: that is the order the policy has to
            // take them in anyway, since hold_cast is only legal once the words
            // are being spoken. A standing cursor that closes under a hold is a
            // release, and outranks the potion thrown in the same tick.
            if (!wasHeld && bot.HoldTarget && bot.Spell != null && bot.Spell.IsCasting)
            {
                m_HoldOwed = true;
            }
            else if (wasHeld && wasOpen && !bot.CursorOpen)
            {
                m_Window = 32;
            }

            if (m_HoldOwed && !RlBridge.DecisionPass)
            {
                // Owed, but not while the cast's own window is still open.
            }
            else if (m_HoldOwed && bot.HoldTarget && bot.Spell != null && bot.Spell.IsCasting && Rank(m_Window) < 2)
            {
                m_Window = 33;
                m_HoldOwed = false;
            }
            else if (m_HoldOwed && (!bot.HoldTarget || bot.Spell == null || !bot.Spell.IsCasting))
            {
                m_HoldOwed = false;
            }

            m_Agent.Watch();

            if (!RlBridge.DecisionPass)
            {
                return;
            }

            m_Agent.DemoAction = m_Window;
            m_Window = 0;

            RlBridge.Submit(m_Agent);
        }

        /// <summary>
        /// Picks the label for a frame-skip window out of the actions taken in it.
        ///
        /// Ranked, not last-wins. A window usually contains several steps and at
        /// most one bandage or cast, and last-wins would therefore label most
        /// windows "move" and bury the decisions worth imitating -- the clone would
        /// learn the expert's footwork and none of its judgement. Discrete actions
        /// outrank movement, movement outranks hold, and ties go to the later one.
        /// </summary>
        private static int Better(int held, int taken)
        {
            return Rank(taken) >= Rank(held) ? taken : held;
        }

        private static int Rank(int action)
        {
            if (action >= 13) return 2;
            if (action >= 1) return 1;
            return 0;
        }
    }

    public static class RlDemoTactics
    {
        /// <summary>Invoked by ScriptCompiler at boot.</summary>
        public static void Initialize()
        {
            var r = LabTactic.Registry;

            r["rl-demo-melee"] = () => new RlDemoTactic("duel-melee");
            r["rl-demo-mage"] = () => new RlDemoTactic("duel-mage");
            r["rl-demo-archer"] = () => new RlDemoTactic("duel-archer");
            r["rl-demo-alchy"] = () => new RlDemoTactic("duel-alchy");
            // The one demonstrator that precasts. Its labels are the only
            // hold_cast and release the clone will ever see.
            r["rl-demo-cheese"] = () => new RlDemoTactic("cheese-combo");
        }
    }
}
