using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

using Server.Items;
using Server.Mobiles;
using Server.Spells;
using Server.Targeting;

namespace Server.Custom.Combat
{
    /// <summary>
    /// The AI a creature runs when the policy is driving it (AIType.AI_Rl).
    ///
    /// It decides nothing. The stock AIs decide inside Think, on the creature's
    /// own timer; this one leaves that timer to the passive things it has
    /// always carried -- OnThink for special abilities, OnActionCombat for a
    /// breath -- and hands the creature to an RlAgent that the bridge ticks in
    /// the lab's own pass, at the lab's cadence, exactly as it ticks a bot.
    /// What the AI keeps is the creature's way of moving: DoMoveImpl, with the
    /// creature's speed, its obstacle rules and the pursuit levers on top, so
    /// that when those speeds change the policy is already walking on them.
    ///
    /// Installed through the lab's existing override (<c>ai Troll AI_Rl</c>,
    /// or CombatLab.RlCreatures at boot), so the lab spawns and places the
    /// creature as it always has and only the mind is swapped. A creature so
    /// spawned outside any trial stands still: there is no fallback, for the
    /// reason RlTactic gives.
    /// </summary>
    public class RlCreatureAI : BaseAI
    {
        private static readonly List<RlCreatureAI> m_Unbound = new List<RlCreatureAI>();

        public RlCreatureAI(BaseCreature m)
            : base(m)
        {
            m_Unbound.Add(this);
        }

        /// <summary>The agent driving this creature, once bound to a fight.</summary>
        public RlAgent Agent { get; private set; }

        /// <summary>
        /// The field's binding (RlField.cs): an encounter made the agent
        /// itself, for a creature no trial spawned, and hands it over here
        /// so Bind leaves it alone.
        /// </summary>
        public void Adopt(RlAgent agent)
        {
            Agent = agent;
            Action = ActionType.Combat;
            m_Unbound.Remove(this);
        }

        protected override bool ThinkCore()
        {
            // Between fights a pack creature's eyes and legs are the pack's (RlPacks).
            if (Agent == null && RlPacks.Beat(m_Mobile, this))
            {
                return true;
            }

            var foe = m_Mobile.Combatant as Mobile;

            // The passive half of a monster's fight: a dragon's breath and the
            // other timed abilities fire from here in the stock AIs too.
            if (foe != null)
            {
                m_Mobile.OnActionCombat();

                // Faced, as the stock AIs face what they fight: the swing does
                // not turn a body, and one that stepped in sideways swung with
                // its back to the foe.
                if (!DirectionLocked && !foe.Deleted && foe.Alive && m_Mobile.InRange(foe, 2) && (Agent == null || !Agent.FeetHeld))
                {
                    var facing = m_Mobile.GetDirectionTo(foe);

                    // Only when it is a turn: the running bit is not one,
                    // and every change is a packet that cuts the swing's
                    // animation short on the client.
                    if ((m_Mobile.Direction & Direction.Mask) != facing)
                    {
                        m_Mobile.Direction = facing;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// A controlled creature is ticked through Obey rather than Think, so while the
        /// policy holds the body this is where its orders would arrive -- and the ones
        /// that would MOVE it are deliberately not obeyed, because the agent owns its
        /// legs and its target and two movers on one body is the whole class of bug
        /// Gait.IsDriving exists to prevent.
        ///
        /// The orders that do not move it are obeyed, and have to be. Before this, every
        /// order went through here and none of them did anything, so a player whose pet
        /// or hireling was in a world fight could not release it, could not transfer it
        /// and could not tell it to stay -- the body simply kept fighting. Stay and Stop
        /// clear the combatant through OnCurrentOrderChanged, which is also how they
        /// disengage.
        ///
        /// A body with no agent but with a master answers normally. Standing still is
        /// RlTactic's rule for a creature nobody is driving, and it is the wrong answer
        /// for somebody's hireling.
        /// </summary>
        public override bool Obey()
        {
            if (Agent == null)
            {
                return m_Mobile.Controlled ? base.Obey() : ThinkCore();
            }

            switch (m_Mobile.ControlOrder)
            {
                case OrderType.Release:
                case OrderType.Transfer:
                case OrderType.Friend:
                case OrderType.Unfriend:
                case OrderType.Drop:
                case OrderType.Stay:
                case OrderType.Stop:
                    return base.Obey();
            }

            return ThinkCore();
        }

        /// <summary>Never the stock flight: whether to run is the policy's.</summary>
        public override bool CheckFlee()
        {
            return false;
        }

        // -- the creature's own movement --------------------------------------

        public bool CanStep { get { return CheckMove() && !m_Mobile.Frozen && !m_Mobile.Paralyzed; } }

        /// <summary>
        /// One step at the creature's own pace. DoMoveImpl moves; the clock
        /// and the running flag are DoMove's, which the policy's step
        /// bypasses -- so a driven body stepped on the pass's cadence with a
        /// walking animation whatever its speed (a human's 0.25 s, a
        /// monster's 0.4-0.8 by Dex). The clock is set here as DoMove sets
        /// it, and the flag by DoMove's rule: running when the delay is
        /// under the run-animation threshold. A turn costs nothing.
        /// </summary>
        public bool Step(Direction d)
        {
            if (!CheckMove())
            {
                return false;
            }

            int delay = (int)(TransformMoveDelay(m_Mobile.CurrentSpeed) * 1000);

            if (CanRun && delay < RlShard.RunAnimationThreshold())
            {
                d |= Direction.Running;
            }

            // Faced first, as DoMove does: Mobile.Move with a new direction
            // only turns, and a turn that cost a step was a pause at every
            // bend of the path.
            m_Mobile.Direction = d;

            var was = m_Mobile.Location;
            var result = DoMoveImpl(d);
            bool ok = result == MoveResult.Success || result == MoveResult.SuccessAutoTurn;

            if (ok && m_Mobile.Location != was)
            {
                NextMove = Core.TickCount + Math.Max(50, delay);
            }

            return ok;
        }

        /// <summary>Seconds a tile, as DoMoveImpl will charge it right now.</summary>
        public double StepDelay { get { return TransformMoveDelay(m_Mobile.CurrentSpeed); } }

        /// <summary>
        /// The stride: the era table's class at the client's step time for
        /// it (RlPace); a walk between fights, unless the pack is charging.
        /// </summary>
        public override double TransformMoveDelay(double delay)
        {
            double stock = base.TransformMoveDelay(delay);
            bool walk = Agent == null && !RlPacks.Hurrying(m_Mobile);

            return RlPace.Stride(m_Mobile, stock, walk);
        }

        // -- binding -----------------------------------------------------------

        /// <summary>
        /// Attaches every creature the lab has spawned with this AI to the
        /// trial it was spawned into, and registers an agent for it. Called at
        /// the top of every drive pass; a creature is bound on the first pass
        /// after the lab pointed it at a bot, which is the same call that
        /// spawned it.
        /// </summary>
        public static void Bind()
        {
            for (int i = m_Unbound.Count - 1; i >= 0; --i)
            {
                var ai = m_Unbound[i];
                var bc = ai.m_Mobile;

                if (bc == null || bc.Deleted || ai.Agent != null)
                {
                    m_Unbound.RemoveAt(i);
                    continue;
                }

                // A foe was pointed at the side under test when it was spawned;
                // a pet has its master. Either names the trial.
                var owner = (bc.Combatant as LabBot) ?? (bc.ControlMaster as LabBot);
                var trial = owner == null ? null : owner.Trial;

                if (trial == null || trial.Finished || !LabTrial.IsLabSpawn(bc))
                {
                    continue;
                }

                int team = trial.Foes.Contains(bc) ? 2 : owner.Side == null ? 1 : owner.Side.Team;

                RlCreatures.Prepare(bc);

                var body = new RlCreatureBody(bc, ai, RlTrialFight.Of(trial), team);

                ai.Agent = new RlAgent(body, RlTactic.NextId() + "/" + bc.GetType().Name);
                ai.Action = ActionType.Combat;

                RlBridge.Register(ai.Agent);
                m_Unbound.RemoveAt(i);
            }
        }
    }

    /// <summary>A creature under the policy: RlBody over a BaseCreature and its AI.</summary>
    public sealed class RlCreatureBody : RlBody
    {
        private readonly BaseCreature m_Creature;
        private readonly RlCreatureAI m_AI;
        private readonly RlFight m_Fight;
        private readonly int m_Team;
        private readonly bool m_Targeting;
        private readonly bool m_Kit;
        private Item m_Rearm;

        private Mobile m_Foe;
        private Mobile m_PrevFoe;
        private int m_PrevHits;
        private int m_PrevFoeHits;
        private int m_Dealt;
        private int m_Taken;
        private object m_AutoTarget;

        /// <param name="targeting">
        /// Whether the agent picks this body's targets (protocol 16). Off for
        /// a lab spawn, which keeps its nearest-enemy rule and is never
        /// offered the party verbs; on in the field.
        /// </param>
        public RlCreatureBody(BaseCreature creature, RlCreatureAI ai, RlFight fight, int team, bool targeting = false)
        {
            m_Creature = creature;
            m_AI = ai;
            m_Fight = fight;
            m_Team = team;
            m_Targeting = targeting;
            m_PrevHits = creature.Hits;

            // A human with a pack has a belt: a field hand carries what the
            // field gave it (RlField.Kit). A monster has none, whatever it
            // loots. Decided once, here, because the role on the wire is a
            // constant of the body's kind.
            m_Kit = creature.Body.IsHuman && creature.Backpack != null;
        }

        public BaseCreature Creature { get { return m_Creature; } }

        public override Mobile Mobile { get { return m_Creature; } }

        /// <summary>
        /// A body with a belt plays as a bot on the wire -- the player
        /// model's side of the split -- because that is what it is: a human
        /// character with bandages and potions, whoever spawned it.
        /// </summary>
        public override string Role { get { return m_Kit ? "bot" : "creature"; } }

        public override RlFight Fight { get { return m_Fight; } }
        public override int Team { get { return m_Team; } }
        public override string TemplateName { get { return m_Creature.GetType().Name; } }
        public override Mobile Foe { get { return m_Foe; } }
        public override bool Targeting { get { return m_Targeting; } }

        /// <summary>A target verb's pick (protocol 16), for a body whose targeting is the agent's.</summary>
        public override bool SetFoe(Mobile foe)
        {
            if (!m_Targeting || foe == null)
            {
                return false;
            }

            m_Foe = foe;
            return true;
        }

        public override bool HasKit { get { return m_Kit; } }

        /// <summary>
        /// LabBot.Bandage for a creature with a pack: one bandage, on itself,
        /// through the same core context a player's goes through.
        /// </summary>
        public override bool Bandage()
        {
            var bc = m_Creature;

            if (!m_Kit || bc.Deleted || !bc.Alive || BandageContext.GetContext(bc) != null)
            {
                return false;
            }

            var pack = bc.Backpack;
            var bandage = pack == null ? null : pack.FindItemByType<Bandage>();

            if (bandage == null || BandageContext.BeginHeal(bc, bc) == null)
            {
                return false;
            }

            bandage.Consume();
            return true;
        }

        /// <summary>
        /// LabBot.Drink for a creature with a pack. The free-hand rule is the
        /// player's (BasePotion enforces it only in OnDoubleClick): hands
        /// full, the weapon goes to the pack and the bottle goes down in the
        /// same call -- one decision where the bot spends two -- and the
        /// weapon comes back on a later tick, after the action delay, as
        /// LabSide re-arms a bot.
        /// </summary>
        public override bool Drink<T>()
        {
            var bc = m_Creature;

            if (!m_Kit || bc.Deleted || !bc.Alive)
            {
                return false;
            }

            var pack = bc.Backpack;
            var potion = pack == null ? null : pack.FindItemByType<T>();

            if (potion == null)
            {
                return false;
            }

            if (potion.RequireFreeHand && !BasePotion.HasFreeHand(bc) && !Disarm())
            {
                return false;
            }

            int before = bc.Hits;
            int beforeMana = bc.Mana;

            potion.Drink(bc);

            return potion.Deleted || bc.Hits != before || bc.Mana != beforeMana;
        }

        private bool Disarm()
        {
            var bc = m_Creature;

            if (Core.TickCount - bc.NextActionTime < 0)
            {
                return false;
            }

            var held = (bc.FindItemOnLayer(Layer.TwoHanded) as BaseWeapon)
                       ?? (bc.FindItemOnLayer(Layer.OneHanded) as BaseWeapon)
                       ?? bc.FindItemOnLayer(Layer.TwoHanded);

            if (held == null || !held.Movable)
            {
                return false;
            }

            bc.AddToBackpack(held);
            bc.NextActionTime = Core.TickCount + global::Server.Mobile.ActionDelay;
            m_Rearm = held;

            return true;
        }

        private void Rearm()
        {
            var bc = m_Creature;
            var item = m_Rearm;

            if (item == null)
            {
                return;
            }

            if (item.Deleted || item.RootParent != bc || item.Parent == bc)
            {
                m_Rearm = null;
                return;
            }

            if ((bc.Spell != null && bc.Spell.IsCasting) || (bc.Target != null && !HoldTarget)
                || Core.TickCount - bc.NextActionTime < 0)
            {
                return;
            }

            // Not now (paralysed, a cursor, a hand full): again next tick, for
            // as long as the item is ours. Cleared on one failure, an archer
            // that drank once wrestled for the rest of its life.
            bc.NextActionTime = Core.TickCount + global::Server.Mobile.ActionDelay;

            if (bc.EquipItem(item))
            {
                m_Rearm = null;
            }
        }
        public override int DamageDealt { get { return m_Dealt; } }
        public override int DamageTaken { get { return m_Taken; } }

        /// <summary>
        /// The creature's own housekeeping, once a lab tick, before the agent
        /// looks: who it is fighting, the war stance and combatant the core
        /// swing timer needs (RlTactic.Tick does the same for a bot), a cursor
        /// answered unless the policy is holding it, and damage read off the
        /// health bars -- a creature has no LabBot.DamageTaken.
        /// </summary>
        public void Tick(RlAgent agent)
        {
            var bc = m_Creature;

            if (bc.Deleted || !bc.Alive)
            {
                return;
            }

            // The nearest enemy, as a lab spawn always took it; in the field
            // the agent's own target while it stands (RlAgent.ResolveTarget),
            // as a bot's is.
            var nearest = FindFoe();

            m_Foe = m_Targeting && agent != null ? agent.ResolveTarget(nearest) : nearest;

            Rearm();

            if (m_Foe != null)
            {
                if (!bc.Warmode)
                {
                    bc.Warmode = true;
                }

                if (bc.Combatant != m_Foe)
                {
                    bc.Combatant = m_Foe;
                }
            }

            var cursor = bc.Target;

            if (cursor != null && !HoldTarget)
            {
                Answer(cursor);
            }

            if (bc.Hits < m_PrevHits)
            {
                m_Taken += m_PrevHits - bc.Hits;
            }

            m_PrevHits = bc.Hits;

            if (m_Foe != null)
            {
                if (!ReferenceEquals(m_Foe, m_PrevFoe))
                {
                    m_PrevFoe = m_Foe;
                }
                else if (m_Foe.Hits < m_PrevFoeHits)
                {
                    m_Dealt += m_PrevFoeHits - m_Foe.Hits;
                }

                m_PrevFoeHits = m_Foe.Hits;
            }
        }

        /// <summary>
        /// The nearest living enemy: for a foe, the side under test and its
        /// minions; for a pet, the other team and the spawned foes. The trial
        /// assigns the bots their targets the same way (LabTrial.NearestEnemy).
        /// </summary>
        private Mobile FindFoe()
        {
            Mobile best = null;
            double bestDist = double.MaxValue;

            foreach (var m in m_Fight.Enemies(m_Team))
            {
                Consider(m, ref best, ref bestDist);
            }

            return best;
        }

        private void Consider(Mobile m, ref Mobile best, ref double bestDist)
        {
            if (m == null || m.Deleted || !m.Alive || m == m_Creature || m.Map != m_Creature.Map || !RlParty.Acceptable(m_Creature, m))
            {
                return;
            }

            double d = m_Creature.GetDistanceToSqrt(m);

            if (d < bestDist)
            {
                bestDist = d;
                best = m;
            }
        }

        // -- moving ------------------------------------------------------------

        public override bool CanStep { get { return !m_Creature.Deleted && m_AI.CanStep; } }

        public override bool Step(Direction d)
        {
            return m_AI.Step(d);
        }

        public override bool StepToward(Mobile foe)
        {
            return foe != null && m_AI.Step(m_Creature.GetDirectionTo(foe));
        }

        public override bool StepAwayFrom(Mobile foe)
        {
            if (foe == null)
            {
                return false;
            }

            // LabBot.StepAwayFrom: straight away, then fan out to either side
            // before giving up, which is what anything cornered does.
            var away = Utility.GetDirection(foe, m_Creature);
            int baseDir = (int)(away & Direction.Mask);

            if (m_AI.Step(away))
            {
                return true;
            }

            for (int i = 1; i <= 3; ++i)
            {
                if (m_AI.Step((Direction)((baseDir + i) & 0x7)) || m_AI.Step((Direction)((baseDir - i) & 0x7)))
                {
                    return true;
                }
            }

            return false;
        }

        public override double StepDelay { get { return m_AI.StepDelay; } }

        // -- casting -----------------------------------------------------------

        /// <summary>
        /// A creature casts as the mage AIs do: the spell, then the cursor it
        /// opens answered from the next tick (Tick) unless held. Reagents are
        /// not consumed below a player (Spell.ConsumeReagents) and a creature's
        /// cast never fizzles (Spell.CheckFizzle); both are the game's rules,
        /// not the harness's.
        /// </summary>
        public override bool Cast(Spell spell, object at)
        {
            var bc = m_Creature;

            if (spell == null || bc.Deleted || !bc.Alive || (bc.Spell != null && bc.Spell.IsCasting))
            {
                return false;
            }

            m_AutoTarget = at;

            return spell.Cast();
        }

        public override bool CursorOpen { get { return m_Creature.Target != null; } }

        public override bool HoldTarget { get; set; }

        public override bool Release(object at)
        {
            var cursor = m_Creature.Target;

            if (cursor == null || at == null)
            {
                return false;
            }

            HoldTarget = false;
            m_AutoTarget = null;

            return Invoke(cursor, at);
        }

        private void Answer(Target cursor)
        {
            object at = m_AutoTarget;

            if (at == null)
            {
                at = (cursor.Flags & TargetFlags.Beneficial) != 0 ? (object)m_Creature : m_Foe;
            }

            m_AutoTarget = null;

            if (at != null)
            {
                Invoke(cursor, at);
            }
        }

        private bool Invoke(Target cursor, object at)
        {
            try
            {
                cursor.Invoke(m_Creature, at);
                return true;
            }
            catch
            {
                m_Creature.Target = null;
                return false;
            }
        }
    }

    /// <summary>
    /// Which creatures the policy drives, and what skills they carry into it.
    ///
    /// Config/CombatLab.cfg:
    ///   RlCreatures=Cyclops,Lich,Daemon     every one of these the lab spawns
    ///                                         gets AI_Rl (LabTrial.AIOverrides,
    ///                                         the same table `ai X AI_Rl` fills)
    ///   RlCreatureSkills=Cyclops:gm-katana   a creature's skills replaced by a
    ///                                         lab template's before its first
    ///                                         decision -- a real skill list for
    ///                                         a body that ships with three
    ///                                         numbers; stats, damage and
    ///                                         abilities stay the creature's.
    /// </summary>
    public static class RlCreatures
    {
        private static readonly Dictionary<string, string> m_Skills =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static void Configure()
        {
            m_Skills.Clear();

            foreach (var name in Split(Config.Get("CombatLab.RlCreatures", "")))
            {
                var type = ScriptCompiler.FindTypeByName(name);

                if (type == null)
                {
                    Console.WriteLine("RlCreatures: no such creature type '{0}'.", name);
                    continue;
                }

                LabTrial.AIOverrides[type.Name] = AIType.AI_Rl;
            }

            foreach (var pair in Split(Config.Get("CombatLab.RlCreatureSkills", "")))
            {
                int colon = pair.IndexOf(':');

                if (colon <= 0 || colon == pair.Length - 1)
                {
                    Console.WriteLine("RlCreatures: cannot read skill assignment '{0}' (want Creature:template).", pair);
                    continue;
                }

                m_Skills[pair.Substring(0, colon).Trim()] = pair.Substring(colon + 1).Trim();
            }
        }

        private static string[] Split(string list)
        {
            return (list ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>Gives a creature its assigned skill list, if it has one.</summary>
        public static void Prepare(BaseCreature bc)
        {
            string templateName;

            if (!m_Skills.TryGetValue(bc.GetType().Name, out templateName))
            {
                return;
            }

            var template = LabTemplate.Find(templateName);

            if (template == null)
            {
                Console.WriteLine("RlCreatures: no template '{0}' for {1}.", templateName, bc.GetType().Name);
                return;
            }

            // LabTemplate.Apply's skill half: the whole list, every other skill
            // to zero, so the creature is the template's skills and nothing
            // it happened to ship with.
            for (int i = 0; i < bc.Skills.Length; ++i)
            {
                bc.Skills[i].Base = 0.0;
            }

            foreach (var kvp in template.Skills)
            {
                var sk = bc.Skills[kvp.Key];

                sk.Cap = Math.Max(120.0, kvp.Value);
                sk.Base = kvp.Value;
            }
        }
    }

    /// <summary>
    /// The pace of a driven body.
    ///
    /// Under SpeedInfo.UseNewSpeeds every wild creature -- IsMonster is "not
    /// controlled", a deer as much as an ogre -- steps at 0.4 to 0.8
    /// seconds a tile by its Dex, and the client draws every step as a walk
    /// of Mobile.WalkFoot (400 ms): a giant crosses its tile and then stands
    /// on it, a wolf never runs, and the run flag (under 400 ms) never
    /// fires. The classic table (SpeedInfo.m_Speeds, RunUO's reading of
    /// OSI) keeps the era's classes -- slow 0.3, medium 0.25, fast 0.2 --
    /// and the client has two gaits, at WalkFoot and RunFoot (400 and 200
    /// ms), the same numbers the routines' gait and the patrol match. So a
    /// driven body takes the table's class and steps at the client's time
    /// for it: the slow class walks, the rest run. A type the table does
    /// not know runs if it is human (the shard's own adventurers; the
    /// table's brigands and mages run) and otherwise by its Dex on the new
    /// scale, under 0.6 s running. Off (RlWorld.Pace=false, `pace off`)
    /// the stride is the stock one.
    /// </summary>
    public static class RlPace
    {
        public static bool Enabled = true;

        private const double SlowFrom = 0.3;
        private const double NewRunBelow = 0.6;
        private static Dictionary<Type, double> m_Era;

        /// <summary>Seconds a tile for this body now: the client's walk or run.</summary>
        public static double Stride(BaseCreature m, double stock, bool walk)
        {
            if (!Enabled || m == null)
            {
                return stock;
            }

            int ms = walk || !Runs(m, stock) ? Mobile.WalkFoot : Mobile.RunFoot;

            return Math.Max(0.1, ms / 1000.0);
        }

        /// <summary>Whether the body's class runs: the era table's, or by kind and Dex.</summary>
        public static bool Runs(BaseCreature m, double stock)
        {
            double era;

            if (Era(m.GetType(), out era))
            {
                return era < SlowFrom;
            }

            return m.Body.IsHuman || stock < NewRunBelow;
        }

        /// <summary>The classic table's active speed for a type, its nearest listed ancestor's failing that.</summary>
        public static bool Era(Type t, out double active)
        {
            if (m_Era == null)
            {
                m_Era = LoadEra();
            }

            for (var k = t; k != null && k != typeof(BaseCreature); k = k.BaseType)
            {
                if (m_Era.TryGetValue(k, out active))
                {
                    return true;
                }
            }

            active = 0.0;
            return false;
        }

        private static Dictionary<Type, double> LoadEra()
        {
            var table = new Dictionary<Type, double>();

            try
            {
                var field = typeof(SpeedInfo).GetField("m_Speeds", BindingFlags.NonPublic | BindingFlags.Static);
                var speeds = field != null ? field.GetValue(null) as SpeedInfo[] : null;

                if (speeds != null)
                {
                    foreach (var info in speeds)
                    {
                        if (info == null || info.Types == null)
                        {
                            continue;
                        }

                        foreach (var type in info.Types)
                        {
                            if (type != null)
                            {
                                table[type] = info.ActiveSpeed;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("RlPace: the classic speed table could not be read ({0}); kinds pace by Dex.", ex.Message);
            }

            Console.WriteLine("RlPace: {0} kind(s) in the classic speed table; the slow class walks at {1} ms, the rest run at {2}.",
                              table.Count, Mobile.WalkFoot, Mobile.RunFoot);
            return table;
        }

        /// <summary>One line for whoever is watching: the class and the stride.</summary>
        public static string Describe(BaseCreature m)
        {
            if (m == null)
            {
                return "-";
            }

            double stock = SpeedInfo.TransformMoveDelay(m, m.CurrentSpeed);
            double era;
            bool listed = Era(m.GetType(), out era);
            bool runs = Runs(m, stock);

            return String.Format(CultureInfo.InvariantCulture, "{0} {1:0.00}s -> {2} {3} ms{4}",
                                 listed ? "table" : m.Body.IsHuman ? "human" : "dex", listed ? era : stock,
                                 runs ? "run" : "walk", runs ? Mobile.RunFoot : Mobile.WalkFoot, Enabled ? "" : " (off)");
        }
    }
}
