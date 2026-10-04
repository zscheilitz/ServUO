using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Server.Mobiles;

namespace Server.Custom.Combat
{
    /// <summary>
    /// The fight an agent is in: who stands on which side, whether it is
    /// over, and how it came out.
    ///
    /// Until the field (RlField.cs) every fight was a lab trial, and the
    /// agent, the party and the bridge read the trial directly. A fight that
    /// breaks out in the world -- a working crew set upon by whatever lives
    /// in the hills -- has no trial, no arena and no spec, but it has the
    /// same shape: two teams, a clock, a verdict. This is that shape, and the
    /// three readers ask nothing else of a fight. RlTrialFight is a trial
    /// seen through it; RlEncounter is the field.
    /// </summary>
    public abstract class RlFight
    {
        public abstract bool Finished { get; }

        /// <summary>
        /// Torn down without a verdict. The agents of an aborted fight are
        /// discarded -- nothing booked, nothing logged -- because there is
        /// no ending to pay them for.
        /// </summary>
        public abstract bool Aborted { get; }

        /// <summary>Running until it is not; then the verdict, from team one's side.</summary>
        public abstract LabOutcome Outcome { get; }

        /// <summary>
        /// The verdict from one team's side, for a body of it that stands
        /// or fell: a trial's is its outcome read from team one's, turned
        /// round for team two. A fight with more sides (RlWorld.cs) says
        /// for itself whose field it is.
        /// </summary>
        public virtual LabOutcome OutcomeFor(int team, bool alive)
        {
            var outcome = Outcome;

            if (outcome == LabOutcome.Win)
            {
                return team == 1 ? LabOutcome.Win : LabOutcome.Loss;
            }

            if (outcome == LabOutcome.Loss)
            {
                return team == 1 ? LabOutcome.Loss : LabOutcome.Win;
            }

            return outcome;
        }

        /// <summary>The trial's note on how it ended (a chase names the runner), or null.</summary>
        public abstract string Note { get; }

        public abstract TimeSpan Timeout { get; }

        /// <summary>The floor a trial keeps its duellists on; null in the field, where there is no edge.</summary>
        public abstract Arena Arena { get; }

        /// <summary>The trial, for a fight that is one; null in the field.</summary>
        public abstract LabTrial Trial { get; }

        /// <summary>Everything alive on a team.</summary>
        public abstract IEnumerable<Mobile> Members(int team);

        /// <summary>
        /// How many sides stand in it: two for a trial, any number in the
        /// world (RlWorld.cs), where an orc band, a mining crew and a harpy
        /// flock can be one fight. Teams are 1..Sides.
        /// </summary>
        public virtual int Sides { get { return 2; } }

        /// <summary>
        /// What a body is worth to the ledger (protocol 19): its hit
        /// points, the measure the world's Lanchester rule already weighs
        /// a side by, so an ogre lord counts for two ogres. It undersells
        /// a healer; fame would say more for a creature and nothing for a
        /// bot, and one scale for everyone matters more.
        /// </summary>
        public static double Worth(Mobile m)
        {
            return m == null ? 0.0 : Math.Max(1.0, m.HitsMax);
        }

        /// <summary>
        /// The share of this team's worth that has fallen, the body asking
        /// left out (its own death is its own charge): what a win is
        /// diminished by (RlAgent.Settle). Zero where nobody keeps a ledger.
        /// </summary>
        public virtual double FallenShare(int team, Mobile except)
        {
            return 0.0;
        }

        /// <summary>The share of the enemy's worth this team has killed: what a penalty is mitigated by.</summary>
        public virtual double KilledShare(int team)
        {
            return 0.0;
        }

        /// <summary>Everything alive that is not on this team.</summary>
        public virtual IEnumerable<Mobile> Enemies(int team)
        {
            return Members(team == 1 ? 2 : 1);
        }

        /// <summary>Everything alive on every side.</summary>
        public IEnumerable<Mobile> Everyone()
        {
            for (int t = 1; t <= Sides; ++t)
            {
                foreach (var m in Members(t))
                {
                    yield return m;
                }
            }
        }

        /// <summary>Whether a bark may be said in this fight right now; the world's fights ration them.</summary>
        public virtual bool MayBark()
        {
            return true;
        }

        /// <summary>A bark was said in this fight.</summary>
        public virtual void Barked()
        {
        }
    }

    /// <summary>
    /// A lab trial as a fight: its sides, their minions, and for team two the
    /// creatures it spawned as foes -- the roster LabTrial.EnemiesOf walks,
    /// from the other side. One per trial, so the party's registry and the
    /// bridge can key on it; the table is weak so a finished trial can go.
    /// </summary>
    public sealed class RlTrialFight : RlFight
    {
        private static readonly ConditionalWeakTable<LabTrial, RlTrialFight> m_Of =
            new ConditionalWeakTable<LabTrial, RlTrialFight>();

        private readonly LabTrial m_Trial;

        private RlTrialFight(LabTrial trial)
        {
            m_Trial = trial;
        }

        public static RlTrialFight Of(LabTrial trial)
        {
            return trial == null ? null : m_Of.GetValue(trial, t => new RlTrialFight(t));
        }

        public override bool Finished { get { return m_Trial.Finished; } }

        /// <summary>A trial torn down without Finish -- an abort -- has no sides left.</summary>
        public override bool Aborted { get { return m_Trial.Finished && m_Trial.Sides.Count == 0; } }

        public override LabOutcome Outcome
        {
            get { return m_Trial.Result == null ? LabOutcome.Running : m_Trial.Result.Outcome; }
        }

        public override string Note { get { return m_Trial.Result == null ? null : m_Trial.Result.Note; } }
        public override TimeSpan Timeout { get { return m_Trial.EffectiveTimeout; } }
        public override Arena Arena { get { return m_Trial.Arena; } }
        public override LabTrial Trial { get { return m_Trial; } }

        public override IEnumerable<Mobile> Members(int team)
        {
            foreach (var side in m_Trial.Sides)
            {
                if (side.Team != team)
                {
                    continue;
                }

                var bot = side.Bot;

                if (bot != null && !bot.Deleted && bot.Alive)
                {
                    yield return bot;
                }

                foreach (var minion in side.Minions)
                {
                    if (minion != null && !minion.Deleted && minion.Alive)
                    {
                        yield return minion;
                    }
                }
            }

            if (team == 2)
            {
                foreach (var bc in m_Trial.Foes)
                {
                    if (bc != null && !bc.Deleted && bc.Alive)
                    {
                        yield return bc;
                    }
                }
            }
        }

        public override double FallenShare(int team, Mobile except)
        {
            double all = 0.0, dead = 0.0;
            Ledger(team, except, ref all, ref dead);
            return all > 0.0 ? dead / all : 0.0;
        }

        public override double KilledShare(int team)
        {
            double all = 0.0, dead = 0.0;
            Ledger(3 - team, null, ref all, ref dead);
            return all > 0.0 ? dead / all : 0.0;
        }

        /// <summary>A team's bots and, for team two, the trial's creatures. A summon is a tool, not a life.</summary>
        private void Ledger(int team, Mobile except, ref double all, ref double dead)
        {
            foreach (var side in m_Trial.Sides)
            {
                if (side.Team == team)
                {
                    Count(side.Bot, except, ref all, ref dead);
                }
            }

            if (team == 2)
            {
                foreach (var bc in m_Trial.Foes)
                {
                    Count(bc, except, ref all, ref dead);
                }
            }
        }

        private static void Count(Mobile m, Mobile except, ref double all, ref double dead)
        {
            if (m == null || ReferenceEquals(m, except))
            {
                return;
            }

            double worth = Worth(m);
            all += worth;

            if (m.Deleted || !m.Alive)
            {
                dead += worth;
            }
        }
    }
}
