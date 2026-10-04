using System;
using System.Collections.Generic;
using System.Linq;

using Server.Mobiles;

namespace Server.Custom.Combat
{
    /// <summary>
    /// One thing a party member said, as the others heard it.
    /// </summary>
    public sealed class RlBark
    {
        public int Kind;
        public Mobile Speaker;
        public int Team;

        /// <summary>What a focus bark named: the speaker's target at the time.</summary>
        public Mobile Target;

        public long Tick;
        public Point3D Where;
    }

    /// <summary>
    /// Parties, protocol 16: who is on whose side in a trial, what a body can
    /// see of its friends and of the enemies it is not fighting, and the barks.
    ///
    /// There is no party layer above the bodies. Each agent is the same policy
    /// it was in a duel, given three more things to see -- its nearest allies,
    /// the nearest enemies beyond its own target, and the last few things said
    /// within earshot -- and eight more verbs: four ways to pick a target and
    /// four things to say. Whatever co-ordination comes out of that is learned
    /// between bodies, in the world, and a player standing beside them hears
    /// exactly what they told each other. That is the design constraint the
    /// user set: barks, not an invisible conspiracy. A bark is spoken at speech
    /// range, so an ally out of earshot does not get it, and an enemy in
    /// earshot does -- the policy sees who spoke, and "On the mage!" from the
    /// other side is worth knowing too.
    ///
    /// The four kinds are grounded rather than free symbols. A focus bark names
    /// the speaker's actual target (target_called then picks it up); help,
    /// back and push carry the speaker and its position. A free channel
    /// between two learners becomes a private code nobody else can read; a
    /// grounded one stays a language.
    /// </summary>
    public static class RlParty
    {
        // -- bark kinds: mirror BARKS in ml/uoduel/protocol.py ---------------

        public const int Focus = 0;
        public const int Help = 1;
        public const int Back = 2;
        public const int Push = 3;
        public const int BarkKinds = 4;

        public static readonly string[] BarkNames = { "focus", "help", "back", "push" };

        /// <summary>Barks an agent keeps, newest first; mirrors the bark slots in the observation.</summary>
        public const int HeardSlots = 3;

        /// <summary>Ally and enemy slots in the observation, nearest first.</summary>
        public const int AllySlots = 3;
        public const int EnemySlots = 3;

        /// <summary>Tiles a bark carries. Speech range, near enough.</summary>
        public static int BarkRange { get; set; }

        /// <summary>Real milliseconds of virtual time between one body's barks.</summary>
        public static int BarkCooldownMs { get; set; }

        /// <summary>Say an intent change (RlAgent.IntentChanged) out loud in the world.</summary>
        public static bool IntentBarks { get; set; }

        /// <summary>
        /// And let allies hear it as a bark. Off by default: the intent is read
        /// by the client, and the trainer does not send one, so a channel fed
        /// by it would be silent in training and busy in play. The explicit
        /// bark verbs are the trained channel; the intent lines are for the
        /// people watching.
        /// </summary>
        public static bool IntentBarksHeard { get; set; }

        private static bool m_Configured;

        /// <summary>
        /// Once. ScriptCompiler invokes every static Configure at boot and
        /// RlTactics.Initialize calls this one as well; the config reads are
        /// harmless twice, the subscriptions are not -- every template was
        /// registered twice and every intent would have been said twice.
        /// </summary>
        public static void Configure()
        {
            if (m_Configured)
            {
                return;
            }

            m_Configured = true;

            BarkRange = Config.Get("CombatLab.RlBarkRange", 12);
            BarkCooldownMs = Config.Get("CombatLab.RlBarkCooldownMs", 3000);
            IntentBarks = Config.Get("CombatLab.RlIntentBarks", true);
            IntentBarksHeard = Config.Get("CombatLab.RlIntentBarksHeard", false);

            RlAgent.IntentChanged += OnIntent;

            // After LabTemplate's static constructor has run, like RlVariants.
            EventSink.ServerStarted += RegisterTemplates;
        }

        // -- who is in the fight ---------------------------------------------

        private static readonly Dictionary<RlFight, List<RlAgent>> m_ByFight = new Dictionary<RlFight, List<RlAgent>>();

        public static void Register(RlAgent agent)
        {
            var fight = agent.Fight;

            if (fight == null)
            {
                return;
            }

            List<RlAgent> list;

            if (!m_ByFight.TryGetValue(fight, out list))
            {
                m_ByFight[fight] = list = new List<RlAgent>();
            }

            if (!list.Contains(agent))
            {
                list.Add(agent);
            }
        }

        public static void Unregister(RlAgent agent)
        {
            var fight = agent.Fight;
            List<RlAgent> list;

            if (fight == null || !m_ByFight.TryGetValue(fight, out list))
            {
                return;
            }

            list.Remove(agent);

            if (list.Count == 0)
            {
                m_ByFight.Remove(fight);
            }
        }

        /// <summary>The agents in a fight, both teams.</summary>
        public static IEnumerable<RlAgent> AgentsOf(RlFight fight)
        {
            List<RlAgent> list;

            return fight != null && m_ByFight.TryGetValue(fight, out list) ? list : Enumerable.Empty<RlAgent>();
        }

        /// <summary>
        /// Everything alive on a team: in a trial its bots, their pets and
        /// summons, and for team two the creatures the trial spawned as foes
        /// (RlTrialFight); in the field the crew and what set upon it
        /// (RlEncounter).
        /// </summary>
        public static IEnumerable<Mobile> Members(RlFight fight, int team)
        {
            return fight == null ? Enumerable.Empty<Mobile>() : fight.Members(team);
        }

        public static IEnumerable<Mobile> Enemies(RlFight fight, int team)
        {
            return fight == null ? Enumerable.Empty<Mobile>() : fight.Enemies(team);
        }

        public static IEnumerable<Mobile> Everyone(RlFight fight)
        {
            return fight == null ? Enumerable.Empty<Mobile>() : fight.Everyone();
        }

        public static IEnumerable<Mobile> Allies(RlFight fight, int team, Mobile self)
        {
            foreach (var m in Members(fight, team))
            {
                if (!ReferenceEquals(m, self))
                {
                    yield return m;
                }
            }
        }

        public static bool IsEnemy(RlFight fight, int team, Mobile m)
        {
            if (m == null || m.Deleted || !m.Alive)
            {
                return false;
            }

            foreach (var e in Enemies(fight, team))
            {
                if (ReferenceEquals(e, m))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Living enemies whose combatant is this body.</summary>
        public static int EnemiesOn(RlFight fight, int team, Mobile self)
        {
            int n = 0;

            foreach (var e in Enemies(fight, team))
            {
                if (ReferenceEquals(e.Combatant, self))
                {
                    ++n;
                }
            }

            return n;
        }

        /// <summary>Nearest living enemy to a body, or null.</summary>
        /// <summary>
        /// A target the body itself would fight. A world fight has as many
        /// sides as turn up and every other side is the fight's enemy, but a
        /// party drawn in beside a deer or a hire-fighter must not turn on
        /// the innocent (the guards saw to Debra at the gate): a creature's
        /// own IsEnemy decides, and anything already on the body is fair.
        /// </summary>
        public static bool Acceptable(Mobile self, Mobile e)
        {
            var bc = self as BaseCreature;
            return bc == null || e == null || ReferenceEquals(e.Combatant, self) || bc.IsEnemy(e);
        }

        public static Mobile Nearest(RlFight fight, int team, Mobile self)
        {
            Mobile best = null;
            double bestDist = double.MaxValue;

            foreach (var e in Enemies(fight, team))
            {
                if (!Acceptable(self, e))
                {
                    continue;
                }

                double d = self.GetDistanceToSqrt(e);

                if (d < bestDist)
                {
                    bestDist = d;
                    best = e;
                }
            }

            return best;
        }

        /// <summary>The enemy with the least of its bar left, as LabTrial.WeakestEnemy picks it.</summary>
        public static Mobile Weakest(RlFight fight, int team)
        {
            return Weakest(fight, team, null);
        }

        public static Mobile Weakest(RlFight fight, int team, Mobile self)
        {
            Mobile best = null;
            double bestScore = double.MaxValue;

            foreach (var e in Enemies(fight, team))
            {
                if (!Acceptable(self, e))
                {
                    continue;
                }

                double score = e.HitsMax <= 0 ? 1.0 : (double)e.Hits / e.HitsMax;

                if (score < bestScore)
                {
                    bestScore = score;
                    best = e;
                }
            }

            return best;
        }

        /// <summary>The nearest living enemy that is fighting this body, or null.</summary>
        public static Mobile Attacker(RlFight fight, int team, Mobile self)
        {
            Mobile best = null;
            double bestDist = double.MaxValue;

            foreach (var e in Enemies(fight, team))
            {
                if (!ReferenceEquals(e.Combatant, self))
                {
                    continue;
                }

                double d = self.GetDistanceToSqrt(e);

                if (d < bestDist)
                {
                    bestDist = d;
                    best = e;
                }
            }

            return best;
        }

        // -- barks -----------------------------------------------------------

        /// <summary>What each kind sounds like. {0} is the target's name.</summary>
        private static readonly string[] m_Lines = { "On {0}!", "Help!", "Fall back!", "Push!" };

        /// <summary>
        /// The same four, from something that has no words: a harpy in the
        /// field (RlField) says them as a harpy would, and the meaning is in
        /// the world for whoever knows the sound.
        /// </summary>
        private static readonly string[] m_BeastLines = { "*shrieks at {0}*", "*shrieks*", "*wheels away, screeching*", "*screeches, and presses in*" };

        public static string Line(int kind, Mobile target)
        {
            return Line(kind, target, null);
        }

        public static string Line(int kind, Mobile target, Mobile speaker)
        {
            if (kind < 0 || kind >= BarkKinds)
            {
                return "...";
            }

            var lines = speaker != null && !speaker.Body.IsHuman ? m_BeastLines : m_Lines;

            return kind == Focus
                ? String.Format(lines[kind], target == null ? "them" : (target.Name ?? "them"))
                : lines[kind];
        }

        /// <summary>
        /// Says it in the world and delivers it to every agent in earshot,
        /// friend or foe, the speaker excepted.
        /// </summary>
        public static void Bark(RlAgent speaker, int kind, Mobile target)
        {
            var m = speaker.Body.Mobile;

            if (m == null || m.Deleted || !m.Alive)
            {
                return;
            }

            var bark = new RlBark
            {
                Kind = kind,
                Speaker = m,
                Team = speaker.Body.Team,
                Target = kind == Focus ? target : null,
                Tick = Core.TickCount,
                Where = m.Location,
            };

            Speak(m, Line(kind, target, m));
            Deliver(speaker.Fight, bark);

            var bot = m as LabBot;

            if (bot != null)
            {
                bot.Tally("bark." + BarkNames[kind], 1);
            }
        }

        private static void Speak(Mobile m, string text)
        {
            try
            {
                m.Say(text);
            }
            catch
            {
                // Speech is for whoever is watching; a failure to render it is
                // not a reason to lose the fight.
            }
        }

        private static void Deliver(RlFight fight, RlBark bark)
        {
            foreach (var a in AgentsOf(fight))
            {
                if (a.Done)
                {
                    continue;
                }

                var l = a.Body.Mobile;

                if (l == null || l.Deleted || !l.Alive || ReferenceEquals(l, bark.Speaker) || l.Map != bark.Speaker.Map)
                {
                    continue;
                }

                if (!Utility.InRange(l.Location, bark.Where, BarkRange))
                {
                    continue;
                }

                a.Hear(bark);
            }
        }

        /// <summary>
        /// The intent readout, said out loud. The client reads the policy's
        /// head and sends the label back with each action (protocol 15); when
        /// it settles on a new one the body says so, in words a player would
        /// use. Heard by the party only if IntentBarksHeard, and then as the
        /// nearest of the four kinds.
        /// </summary>
        private static void OnIntent(RlAgent agent, int was, int now)
        {
            if (!IntentBarks || agent == null || agent.Done)
            {
                return;
            }

            var m = agent.Body.Mobile;

            // Words are for people; a monster's intent is its posture.
            if (m == null || m.Deleted || !m.Alive || !m.Body.IsHuman)
            {
                return;
            }

            string line;
            int kind = -1;

            switch (now)
            {
                case RlIntents.Flee: line = "I'm out!"; kind = Back; break;
                case RlIntents.LastStand: line = "To me!"; kind = Help; break;
                case RlIntents.Finish: line = "Finish it!"; kind = Push; break;
                case RlIntents.Chase: line = "After it!"; break;
                case RlIntents.Kite: line = "Keep off me."; break;
                case RlIntents.Recover: line = "Hold on..."; break;
                case RlIntents.Hold: line = "Steady."; break;
                case RlIntents.Press: line = was == RlIntents.None || was == RlIntents.Prep ? "Have at you!" : null; break;
                default: line = null; break;
            }

            if (line == null)
            {
                return;
            }

            Speak(m, line);

            if (IntentBarksHeard && kind >= 0)
            {
                Deliver(agent.Fight, new RlBark
                {
                    Kind = kind,
                    Speaker = m,
                    Team = agent.Body.Team,
                    Target = null,
                    Tick = Core.TickCount,
                    Where = m.Location,
                });
            }
        }

        // -- the gatherers ---------------------------------------------------
        //
        // Bodies for the first group fights the user asked for: "~4 gatherers
        // with fairly modest fighting skills against some of our PvP
        // archetypes". A working character, not a duellist: four hundred
        // points under the creation rules (eighty a skill, eight skills),
        // half of them in a trade, a weapon that is a tool or nearly one,
        // leather, a few bandages and a potion or two. None of them wins a
        // duel against a GM template; the question is what four of them do.

        private static LabTemplate Gatherer(string name, string weapon, int str, int dex, int intel, string tactic, string notes)
        {
            return new LabTemplate(name)
            {
                Str = str,
                Dex = dex,
                Int = intel,
                Suit = "leather",
                WeaponName = weapon,
                PointBudget = LabTemplate.NoobBudget,
                MaxPerSkillPoints = LabTemplate.NoobPerSkill,
                MaxSkillsUsed = LabTemplate.NoobSkills,
                StatBudget = LabTemplate.NoobStats,
                MaxStat = LabTemplate.GmPerSkill,
                Bandages = 20,
                HealPotions = 2,
                CurePotions = 1,
                DefaultTactic = tactic,
                Notes = notes,
            };
        }

        private static void Put(LabTemplate t)
        {
            var problem = t.Validate();

            if (problem != null)
            {
                Console.WriteLine("RlParty: template '{0}' is BAD: {1}", t.Name, problem);
                return;
            }

            LabTemplate.Registry[t.Name] = t;
            Console.WriteLine("RlParty: registered '{0}'.", t.Name);
        }

        private static void RegisterTemplates()
        {
            Put(Gatherer("gatherer-woodsman", "Axe", 65, 50, 35, "duel-melee",
                    "A lumberjack with his axe. Swords 60, the rest is trade.")
                .Skill(SkillName.Lumberjacking, 80).Skill(SkillName.Swords, 60)
                .Skill(SkillName.Tactics, 50).Skill(SkillName.Anatomy, 40)
                .Skill(SkillName.Healing, 40).Skill(SkillName.MagicResist, 40)
                .Skill(SkillName.Camping, 50).Skill(SkillName.Carpentry, 40));

            Put(Gatherer("gatherer-miner", "HammerPick", 70, 45, 35, "duel-melee",
                    "A miner with a hammer pick. Macing 60, the rest is trade.")
                .Skill(SkillName.Mining, 80).Skill(SkillName.Macing, 60)
                .Skill(SkillName.Tactics, 50).Skill(SkillName.Anatomy, 40)
                .Skill(SkillName.Healing, 40).Skill(SkillName.MagicResist, 40)
                .Skill(SkillName.Blacksmith, 60).Skill(SkillName.Tinkering, 30));

            Put(Gatherer("gatherer-fisher", "Spear", 55, 60, 35, "duel-melee",
                    "A fisher with a spear. Fencing 60, the rest is trade.")
                .Skill(SkillName.Fishing, 80).Skill(SkillName.Fencing, 60)
                .Skill(SkillName.Tactics, 50).Skill(SkillName.Anatomy, 40)
                .Skill(SkillName.Healing, 40).Skill(SkillName.MagicResist, 30)
                .Skill(SkillName.Cooking, 50).Skill(SkillName.Camping, 50));

            Put(Gatherer("gatherer-farmer", "Pitchfork", 60, 55, 35, "duel-melee",
                    "A farmer with a pitchfork. Fencing 60, the rest is trade.")
                .Skill(SkillName.Fencing, 60).Skill(SkillName.Tactics, 50)
                .Skill(SkillName.Anatomy, 40).Skill(SkillName.Healing, 40)
                .Skill(SkillName.MagicResist, 40).Skill(SkillName.Cooking, 60)
                .Skill(SkillName.AnimalLore, 50).Skill(SkillName.Camping, 60));

            var herbalist = Gatherer("gatherer-herbalist", "none", 40, 45, 65, "duel-mage-legacy",
                    "A herbalist who casts a little. Magery 60 reaches the fourth circle; a healer for the others.")
                .Skill(SkillName.Magery, 60).Skill(SkillName.EvalInt, 40)
                .Skill(SkillName.Meditation, 40).Skill(SkillName.MagicResist, 50)
                .Skill(SkillName.Wrestling, 40).Skill(SkillName.Alchemy, 60)
                .Skill(SkillName.Cooking, 50).Skill(SkillName.Healing, 60);

            herbalist.Reagents = 20;
            herbalist.Bandages = 30;
            herbalist.HealPotions = 3;
            herbalist.CurePotions = 2;

            Put(herbalist);
        }
    }
}
