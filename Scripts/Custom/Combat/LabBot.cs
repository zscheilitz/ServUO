using System;
using System.Collections.Generic;

using Server.Items;
using Server.Mobiles;
using Server.Spells;
using Server.Targeting;

namespace Server.Custom.Combat
{
    /// <summary>
    /// A scripted stand-in for a player.
    ///
    /// It is a real <see cref="PlayerMobile"/> on purpose. Damage, swing speed,
    /// resistances, skill checks and special moves all branch on
    /// <see cref="Mobile.Player"/>, so a BaseCreature dressed up as a player would
    /// measure the wrong numbers. What it does not have is a NetState: every
    /// decision that a client would normally send arrives from
    /// <see cref="LabTactic"/> instead.
    /// </summary>
    public class LabBot : PlayerMobile
    {
        /// <summary>The trial driving this bot. Null once torn down.</summary>
        public LabTrial Trial { get; set; }

        /// <summary>The side this bot belongs to. Null before setup completes.</summary>
        public LabSide Side { get; set; }

        /// <summary>Answer fed to any targeting cursor the server opens on us.</summary>
        public object AutoTarget { get; set; }

        /// <summary>Set when a spell or skill opened a cursor we failed to satisfy.</summary>
        public int TargetMisses { get; private set; }

        public LabBot()
        {
            // No account, no NetState. Never logged in, so nothing sends packets.
            Name = "labbot";
            Body = 0x190;
            Female = false;
            Hue = 0x83EA;
            AccessLevel = AccessLevel.Player;
            Blessed = false;
            Kills = 0;

            // Not redundant with being a PlayerMobile. Mobile.Player is a plain flag
            // that only CharacterCreation ever sets, and two separate things depend
            // on it:
            //
            //   - combat branches on it (swing priority, AOS damage, disrupt
            //     thresholds), so a bot without it measures creature mechanics; and
            //   - Sector.OnEnter activates a sector only for mobiles carrying it,
            //     and BaseAI refuses to think in an inactive sector.
            //
            // Leave it false and the spawn stands there for the whole trial without
            // ever taking a swing, which reads exactly like a balance result.
            Player = true;

            // Player caps are irrelevant to a measurement rig, and leaving the
            // defaults in place would silently clamp templates.
            StatCap = 1000;
            SkillsCap = 12000;

            // The same trap as Player, one field along. Mobile.FollowersMax starts
            // at zero and the only place in the tree that raises it is
            // CharacterCreation, so a freshly constructed PlayerMobile can control
            // nothing at all -- and every summon spell checks it before casting:
            // BladeSpirits refuses at (Followers + 2) > FollowersMax, which is
            // (0 + 2) > 0 on an untouched bot.
            //
            // The visible result was a mage playing the summon tactic that cast
            // nothing, kept a full mana bar, and lost thirty duels with zero
            // borrowed skill points -- which reads as the honest finding that
            // summoning is not worth casting. Five is what creation grants.
            FollowersMax = 5;
        }

        public LabBot(Serial s)
            : base(s)
        { }

        /// <summary>
        /// Feeds the pending answer into any cursor the server opens.
        ///
        /// Deferred by a tick rather than answered inline: the setter that raises
        /// this is mid-assignment, and invoking a target from inside it re-enters
        /// the spell that opened it.
        /// </summary>
        protected override void OnTargetChange()
        {
            base.OnTargetChange();

            if (Target == null || Deleted)
            {
                return;
            }

            Timer.DelayCall(TimeSpan.Zero, ResolveTarget);
        }

        /// <summary>
        /// Leave an opened cursor standing instead of answering it.
        ///
        /// This is how the rig reproduces precasting, which is the defining habit
        /// of T2A player-versus-player: a spell is paid for and completed while the
        /// target is still out of reach, the cursor sits, and the spell lands the
        /// instant the caster chooses -- with no cast delay for the victim to react
        /// to. A bot that answers every cursor the moment it opens can only ever
        /// play the slow half of the game, so every burst combo would measure as
        /// weaker than it is.
        /// </summary>
        public bool HoldTarget { get; set; }

        /// <summary>Queued answers for skills that open more than one cursor.</summary>
        private readonly System.Collections.Generic.Queue<object> m_Answers =
            new System.Collections.Generic.Queue<object>();

        /// <summary>True while a cursor is standing open and unanswered.</summary>
        public bool CursorOpen { get { return Target != null; } }

        /// <summary>Answers a held cursor. Returns false if none is open.</summary>
        public bool ReleaseTarget(object at)
        {
            var t = Target;

            if (t == null || at == null || Deleted)
            {
                return false;
            }

            try
            {
                t.Invoke(this, at);
                return true;
            }
            catch
            {
                ++TargetMisses;
                Target = null;
                return false;
            }
        }

        /// <summary>
        /// Throws a potion at something.
        ///
        /// Explosion potions are not drunk, they are armed and thrown: Drink opens
        /// a throw cursor and starts the fuse, and the potion detonates on a timer
        /// whether or not it was ever aimed. So this cannot go through
        /// <see cref="Drink{T}"/>, which has no target to give and would leave a
        /// live potion in the bot own hand.
        /// </summary>
        public bool ThrowPotion<T>(object at) where T : BasePotion
        {
            LastAction = 17;

            if (at == null || Backpack == null || Deleted || !Alive)
            {
                return false;
            }

            var potion = Backpack.FindItemByType<T>();

            if (potion == null)
            {
                return false;
            }

            // Throw the way a player does -- double-click the bottle -- rather
            // than calling Drink directly. Every rule that governs throwing a
            // potion lives in BasePotion.OnDoubleClick, not in Drink: the 500ms
            // BeginAction lock held per potion type, RequireFreeHand, the
            // reach and visibility checks, and the Amount > 1 branch that peels
            // one bottle off a stack instead of lighting the whole pile.
            // Calling Drink() skipped all of it and let a tactic start a fresh
            // potion every tick, emptying a twenty-bottle kit in two seconds.
            // Hands full: put the weapon down and throw on a later tick, the
            // same macro the drink path runs. Tested here rather than left to
            // OnDoubleClick because that refuses for several reasons and reports
            // none of them -- a bot that read every refusal as 'disarm' would
            // drop its weapon every time the cooldown was simply still running.
            if (potion.RequireFreeHand && !BasePotion.HasFreeHand(this))
            {
                Tally("throw.handsfull", 1);
                DisarmToDrink();
                return false;
            }

            AutoTarget = at;

            Use(potion);

            // Drink always opens a ThrowTarget, so a cursor means the bottle is
            // lit. No cursor means OnDoubleClick refused -- almost always the
            // per-type lock still being held from the last throw.
            if (Target == null)
            {
                AutoTarget = null;
                Tally("throw.throttled", 1);
                return false;
            }

            DrinkPending = false;

            ++PotionsUsed;
            Tally("throw.made", 1);
            return true;
        }

        private void ResolveTarget()
        {
            var t = Target;

            if (t == null || Deleted || HoldTarget)
            {
                return;
            }

            var answer = m_Answers.Count > 0 ? m_Answers.Dequeue() : AutoTarget;

            if (answer == null)
            {
                ++TargetMisses;
                t.Cancel(this, TargetCancelType.Canceled);
                return;
            }

            // Is the spell that opened this cursor still ours to finish?
            //
            // CheckSequence fizzles silently when Caster.Spell is no longer the
            // spell resolving (Spell.cs:1114), which looks identical in every
            // report to a spell that resolved and did nothing. Summons are where
            // it would show: 267 completed vortex and blade spirit casts have
            // produced no creature at all, with reagents, spawn tile, town,
            // follower slots, cursor delivery and the fizzle roll all eliminated.
            var pending = Spell as Spell;

            Tally("cursor." + (pending == null ? "none" : SpellKey(pending.GetType())), 1);

            // The spawn gate as the spell is about to see it, rather than as it
            // looked when the cast began.
            //
            // Everything checked at cast time passes and no creature ever
            // arrives, and the two moments are two and a half seconds apart with
            // a warrior walking through the gap. Only ground targets are probed:
            // a Mobile is an IPoint3D too, and its own tile is always occupied,
            // which would drown this in false positives.
            if (answer is Point3D && pending != null && Map != null)
            {
                IPoint3D at = (Point3D)answer;
                Server.Spells.SpellHelper.GetSurfaceTop(ref at);

                var top = new Point3D(at);

                Tally(Map.CanSpawnMobile(top.X, top.Y, top.Z) ? "aim.spawnable" : "aim.blocked", 1);
            }

            try
            {
                t.Invoke(this, answer);
            }
            catch
            {
                ++TargetMisses;
                Target = null;
            }
        }

        // -- movement --------------------------------------------------------

        /// <summary>
        /// Mirror of PlayerMobile.FastwalkThreshold, which is private. Burst credit
        /// a player may run ahead of the wall clock.
        /// </summary>
        private const int FastwalkThreshold = 400;

        private static readonly System.Reflection.FieldInfo m_NextMovementTimeField =
            typeof(PlayerMobile).GetField(
                "m_NextMovementTime",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        /// <summary>
        /// True if the rig can reproduce player movement throttling exactly. If the
        /// upstream field is ever renamed this goes false and the lab refuses to
        /// report, rather than quietly measuring a bot that moves like nothing real.
        /// </summary>
        public static bool MovementClockAvailable { get { return m_NextMovementTimeField != null; } }

        /// <summary>
        /// Players have no server-side movement timer: the client asks and
        /// <see cref="PlayerMobile.Move"/> charges the request against
        /// <c>m_NextMovementTime</c>, while the network layer decides whether to
        /// accept it at all. With no client, both halves are missing here.
        ///
        /// Resetting the clock is not cosmetic. <c>m_NextMovementTime</c> starts at
        /// zero and only ever advances by the cost of accepted steps, so on a bot
        /// that has never had a packet throttled it trails real time by the whole
        /// server uptime. <see cref="Server.Items.BaseRanged.OnSwing"/> reads that
        /// same field to decide whether an archer has stood still long enough to
        /// fire -- so leaving it stale gives every kiting archer a free shot after
        /// every step, and the lab would report archery cheese that does not exist.
        /// </summary>
        private void SyncMovementClock(long now)
        {
            if (m_NextMovementTimeField != null)
            {
                m_NextMovementTimeField.SetValue(this, now);
            }
        }

        public bool CanStep
        {
            get
            {
                long ts = NextMovementTime - Core.TickCount;
                return ts < FastwalkThreshold;
            }
        }

        /// <summary>Steps one tile, subject to the real player movement throttle.</summary>
        public bool Step(Direction d, bool running)
        {
            // Directions are North=0..Up=7, and the protocol lists step_n..step_nw
            // at 1..8 in that same order, so this is an offset rather than a table.
            LastAction = 1 + ((int)d & 0x7);

            if (Deleted || !Alive)
            {
                return false;
            }

            long now = Core.TickCount;
            long ts = NextMovementTime - now;

            if (ts < 0)
            {
                // Idle long enough that the credit lapsed -- this is the branch
                // MovementThrottle_Callback takes, and it must not be skipped.
                SyncMovementClock(now);
            }
            else if (ts >= FastwalkThreshold)
            {
                return false;
            }

            if (running)
            {
                d |= Direction.Running;
            }

            return Move(d);
        }

        public bool StepToward(IPoint2D p, bool running)
        {
            if (p == null)
            {
                return false;
            }

            bool moved = Step(Utility.GetDirection(this, p), running);

            // Step recorded the compass direction it happened to take. What was
            // decided was "close on the target", and for a demonstration label
            // that difference decides fights: a compass direction is stale the
            // moment the target moves, while approach re-aims every time it is
            // applied. A clone taught in compass directions held 4.2 tiles
            // against archers and won none of 100, while its teacher won 95.
            LastAction = 9;

            return moved;
        }

        public bool StepAwayFrom(IPoint2D p, bool running)
        {
            if (p == null)
            {
                return false;
            }

            var away = Utility.GetDirection(p, this);
            bool moved = Step(away, running);

            if (!moved)
            {
                // Cornered. Fan out to either side of straight-away before giving
                // up, which is what a player does against a wall.
                int baseDir = (int)(away & Direction.Mask);

                for (int i = 1; i <= 3 && !moved; ++i)
                {
                    moved = Step((Direction)((baseDir + i) & 0x7), running)
                        || Step((Direction)((baseDir - i) & 0x7), running);
                }
            }

            // Relabelled like StepToward: what was decided was "break away", not
            // whichever compass direction the attempt resolved to. Set after the
            // fan-out so a cornered retreat is still labelled a retreat.
            LastAction = 10;

            return moved;
        }

        public int DistanceTo(IPoint2D p)
        {
            return p == null ? int.MaxValue : (int)GetDistanceToSqrt(p);
        }

        // -- actions ---------------------------------------------------------

        /// <summary>Casts a spell at a target, answering the cursor it opens.</summary>
        public bool Cast(Spell spell, object at)
        {
            LastAction = RlActions.ForSpell(spell);

            if (spell == null || Deleted || !Alive)
            {
                return false;
            }

            if (Spell != null && Spell.IsCasting)
            {
                return false;
            }

            AutoTarget = at;

            if (!spell.Cast())
            {
                return false;
            }

            Tally("cast." + SpellKey(spell.GetType()), 1);
            return true;
        }

        // -- where it came from ----------------------------------------------

        /// <summary>
        /// Casts started, healing received and damage taken, by source. Keys are
        /// "cast.EnergyBolt", "heal.GreaterHeal", "heal.potion", "heal.bandage",
        /// "dmg.weapon", "dmg.pet", "dmg.spell", "dmg.poison", "dmg.explosion" and so on.
        ///
        /// Healing counts hit points actually restored, so overheal is excluded.
        ///
        /// Attributed by walking the call stack at the moment it happens. That is
        /// slow, but it needs no hook in the shared tree and it is exact for
        /// everything that runs synchronously. Spell damage with a travel delay
        /// arrives from SpellHelper's timer with no spell attached, so all spell
        /// damage is filed under "dmg.spell"; the cast counts say which spells
        /// were thrown.
        /// </summary>
        public Dictionary<string, int> Breakdown { get { return m_Breakdown; } }

        private readonly Dictionary<string, int> m_Breakdown = new Dictionary<string, int>();

        public void Tally(string key, int amount)
        {
            int have;
            m_Breakdown.TryGetValue(key, out have);
            m_Breakdown[key] = have + amount;
        }

        /// <summary>
        /// Casts that survived their cast delay, tallied as "done.EnergyBolt".
        ///
        /// Set against the "cast." counts, which are starts, this separates a
        /// spell that was interrupted from one that resolved and then did
        /// nothing -- the difference between a bot that cannot cast and a rule
        /// that silently refuses the spell. Fires from Spell.CastTimer as the
        /// spell enters Sequencing (Spell.cs:1352), so it is counted before
        /// OnCast runs its own gates: reagents, fizzle, town and target checks
        /// all happen after this.
        /// </summary>
        public override void OnSpellCast(ISpell spell)
        {
            var s = spell as Spell;

            if (s != null)
            {
                Tally("done." + SpellKey(s.GetType()), 1);
            }

            base.OnSpellCast(spell);
        }

        public override int Heal(int amount, Mobile from, bool message)
        {
            int before = Hits;
            int result = base.Heal(amount, from, message);

            if (Hits > before)
            {
                Tally("heal." + Source(), Hits - before);
            }

            return result;
        }

        private static string SpellKey(Type type)
        {
            var name = type.Name;
            return name.Length > 5 && name.EndsWith("Spell") ? name.Substring(0, name.Length - 5) : name;
        }

        /// <summary>Innermost recognisable source on the call stack.</summary>
        private static string Source()
        {
            var frames = new System.Diagnostics.StackTrace(2, false).GetFrames();

            if (frames == null)
            {
                return "other";
            }

            foreach (var frame in frames)
            {
                var method = frame.GetMethod();

                // Walk out through nested types: timers and targets live inside
                // the spell or item that owns them.
                for (var type = method == null ? null : method.DeclaringType; type != null; type = type.DeclaringType)
                {
                    if (typeof(Spell).IsAssignableFrom(type))
                    {
                        var key = SpellKey(type);
                        return key == "GreaterHeal" || key == "Heal" ? key : "spell";
                    }

                    if (type.Name.StartsWith("SpellDamageTimer"))
                    {
                        return "spell";
                    }

                    if (typeof(BaseWeapon).IsAssignableFrom(type))
                    {
                        return "weapon";
                    }

                    if (typeof(BaseExplosionPotion).IsAssignableFrom(type))
                    {
                        return "explosion";
                    }

                    if (typeof(BaseHealPotion).IsAssignableFrom(type))
                    {
                        return "potion";
                    }

                    if (type.Name == "BandageContext")
                    {
                        return "bandage";
                    }

                    if (type.Name == "PoisonImpl" || type.Name == "PoisonTimer")
                    {
                        return "poison";
                    }
                }
            }

            return "other";
        }

        /// <summary>Summed breakdown for a side, as "key=value;key=value", sorted.</summary>
        public static string Describe(IEnumerable<LabSide> sides)
        {
            var total = new SortedDictionary<string, int>(StringComparer.Ordinal);

            foreach (var side in sides)
            {
                // Dead bots included: the counters outlive the mobile, and a
                // breakdown that dropped the loser would describe only winners.
                if (side == null || side.Bot == null)
                {
                    continue;
                }

                foreach (var kv in side.Bot.Breakdown)
                {
                    int have;
                    total.TryGetValue(kv.Key, out have);
                    total[kv.Key] = have + kv.Value;
                }
            }

            var parts = new List<string>();

            foreach (var kv in total)
            {
                parts.Add(kv.Key + "=" + kv.Value);
            }

            return String.Join(";", parts);
        }

        public bool UseSkillOn(SkillName skill, object at)
        {
            AutoTarget = at;
            return UseSkill(skill);
        }

        /// <summary>
        /// Answers a sequence of cursors, in order.
        ///
        /// Some skills ask twice. Provocation wants the creature to enrage and
        /// then what to enrage it at, and a single standing answer would send the
        /// monster after itself -- which succeeds, produces no error, and reads in
        /// the report as provocation simply not being very good.
        /// </summary>
        /// <remarks>
        /// Deliberately not an overload of <see cref="UseSkillOn(SkillName, object)"/>.
        /// It was, and the two collided in exactly the way that does not produce a
        /// compiler error: calling it with an explicit <c>object[]</c> binds to the
        /// single-object overload, because an exact match beats a params expansion.
        /// Provocation therefore answered its first cursor with the array itself,
        /// the target failed, no monster was ever enraged, and the report showed a
        /// bard with zero borrowed skill losing every duel -- which reads exactly
        /// like the honest finding that provocation is weak.
        /// </remarks>
        public bool UseSkillSequence(SkillName skill, params object[] answers)
        {
            m_Answers.Clear();

            foreach (var answer in answers)
            {
                m_Answers.Enqueue(answer);
            }

            return UseSkill(skill);
        }

        /// <summary>Applies a bandage to ourselves. Returns false if none are carried.</summary>
        public bool Bandage()
        {
            LastAction = 13;

            if (BandageContext.GetContext(this) != null)
            {
                return false; // already bandaging
            }

            var bandage = Backpack == null ? null : Backpack.FindItemByType<Bandage>();

            if (bandage == null)
            {
                return false;
            }

            var ctx = BandageContext.BeginHeal(this, this);

            if (ctx == null)
            {
                return false;
            }

            bandage.Consume();
            ++BandagesUsed;
            return true;
        }

        /// <summary>
        /// True while this bot has put a weapon down in order to drink and has
        /// not drunk yet.
        ///
        /// <see cref="LabSide"/> re-arms at the top of every tick, which without
        /// this flag would snatch the weapon back before the potion went down and
        /// spin disarm-rearm forever, never drinking.
        /// </summary>
        public bool DrinkPending { get; private set; }

        /// <summary>
        /// Puts down whatever is stopping a drink, the way the standard macro
        /// does: the weapon goes to the pack, and the re-arm on a later tick
        /// picks it back up.
        ///
        /// The weapon is preferred over the shield because that is what an
        /// arm/disarm macro is bound to, and because it is the honest cost --
        /// BaseWeapon.OnRemoved pushes the swing timer out by a full delay, and
        /// OnEquip does it again on the way back.
        /// </summary>
        private bool DisarmToDrink()
        {
            if (Core.TickCount - NextActionTime < 0)
            {
                return false;
            }

            Item held = FindItemOnLayer(Layer.TwoHanded) as BaseWeapon;

            if (held == null)
            {
                held = FindItemOnLayer(Layer.OneHanded) as BaseWeapon;
            }

            // Unarmed but holding a shield: that alone refuses a drink, because
            // HasFreeHand wants one of the two layers empty.
            if (held == null)
            {
                held = FindItemOnLayer(Layer.TwoHanded);
            }

            if (held == null || !held.Movable)
            {
                return false;
            }

            AddToBackpack(held);

            NextActionTime = Core.TickCount + Mobile.ActionDelay;
            DrinkPending = true;
            ++PotionDisarms;
            Tally("potion.disarm", 1);

            return true;
        }

        /// <summary>Times the bot put a weapon down to drink. For diagnosis.</summary>
        public int PotionDisarms { get; private set; }

        /// <summary>Drinks the first potion of a type in the pack.</summary>
        public bool Drink<T>() where T : BasePotion
        {
            var dt = typeof(T);
            LastAction = dt == typeof(GreaterHealPotion) ? 14
                       : dt == typeof(GreaterCurePotion) ? 15
                       : dt == typeof(TotalRefreshPotion) ? 16 : 0;

            var potion = Backpack == null ? null : Backpack.FindItemByType<T>();

            if (potion == null)
            {
                return false;
            }

            // The free-hand rule, which BasePotion enforces only in
            // OnDoubleClick -- Drink(Mobile) itself has no check, so calling it
            // directly walked straight past the gate every player is held to.
            if (potion.RequireFreeHand && !BasePotion.HasFreeHand(this))
            {
                Tally("potion.handsfull", 1);
                DisarmToDrink();
                return false;
            }

            Tally("potion.handsfree", 1);

            int before = Hits;
            int beforeMana = Mana;

            DrinkPending = false;

            potion.Drink(this);

            if (potion.Deleted || Hits != before || Mana != beforeMana)
            {
                ++PotionsUsed;
                return true;
            }

            return false;
        }

        // -- counters the report reads --------------------------------------

        /// <summary>
        /// Index of the last action this bot took, in the RL action space defined
        /// by ACTIONS in ml/uoduel/protocol.py. Zero means nothing happened.
        ///
        /// This exists so the scripted tactics can be used as demonstrators. They
        /// were written to call Step/Cast/Bandage directly rather than to return a
        /// decision, so the only trustworthy way to label what a tactic did on a
        /// given tick is to have the action methods themselves record it -- the
        /// alternative, diffing bot state before and after, silently mislabels
        /// every tick where two things changed at once.
        ///
        /// The coupling to the protocol's numbering is deliberate and documented
        /// in both files: a label that disagrees with the policy's action space is
        /// worse than no label, because supervised training would happily fit it.
        /// </summary>
        public int LastAction { get; set; }

        public int BandagesUsed { get; set; }
        public int PotionsUsed { get; set; }
        public int SpellsCast { get; set; }
        public int SpellsFizzled { get; set; }
        public int SwingsMade { get; set; }
        public int SwingsHit { get; set; }
        public int DamageDealt { get; set; }
        public int DamageTaken { get; set; }

        public override void OnDamage(int amount, Mobile from, bool willKill)
        {
            DamageTaken += amount;
            Tally("dmg." + (from is BaseCreature ? "pet" : Source()), amount);
            base.OnDamage(amount, from, willKill);
        }

        /// <summary>
        /// Casts lost to damage. Counted in <see cref="Damage"/> rather than in
        /// <see cref="OnDamage"/>, because Mobile.Damage disturbs the spell before
        /// it calls OnDamage -- by then <c>Spell</c> is already null.
        /// </summary>
        public int SpellsDisturbed { get; set; }

        public override int Damage(int amount, Mobile from, bool informMount, bool checkDisrupt)
        {
            // Mirrors Spell.Disturb off the AoS path: any damage stops a cast in
            // progress, except that a first-circle Magery spell shrugs it off.
            // The Protection spell's chance to ignore it is not modelled; no
            // lab tactic casts Protection.
            var spell = Spell as Server.Spells.Spell;

            if (checkDisrupt && amount > 0 && spell != null && spell.IsCasting && CanBeDamaged())
            {
                var magery = spell as Server.Spells.MagerySpell;

                if (Core.AOS || magery == null || magery.Circle != Server.Spells.SpellCircle.First)
                {
                    ++SpellsDisturbed;
                }
            }

            return base.Damage(amount, from, informMount, checkDisrupt);
        }

        // Landed swings are counted by LabTrial rather than hooked here:
        // OnGaveMeleeAttack / OnGotMeleeAttack are declared on BaseCreature, not
        // on Mobile, so a player attacker has no hook to override.

        // -- lifecycle -------------------------------------------------------

        /// <summary>
        /// Bots never die properly. Death would create a corpse, a ghost, and a
        /// resurrect gump with no client to answer it; the trial reads
        /// <see cref="Mobile.Alive"/> and tears us down instead.
        /// </summary>
        public override bool OnBeforeDeath()
        {
            if (Trial != null)
            {
                Trial.NoteBotDeath(this);
            }

            return base.OnBeforeDeath();
        }

        public override void OnDeath(Container c)
        {
            base.OnDeath(c);

            if (c != null)
            {
                c.Delete();
            }
        }

        public override void Serialize(GenericWriter writer)
        {
            base.Serialize(writer);
            writer.Write(0); // version
        }

        /// <summary>
        /// A bot should never reach a world save -- the lab disables autosave while
        /// a batch runs and sweeps on startup. This exists so that a save taken
        /// mid-batch still loads, and the bot it restores deletes itself.
        /// </summary>
        public override void Deserialize(GenericReader reader)
        {
            base.Deserialize(reader);
            reader.ReadInt();

            Timer.DelayCall(TimeSpan.Zero, Delete);
        }

        public override bool CanBeDamaged()
        {
            return true;
        }

        /// <summary>Never let the lab grief a live shard: bots ignore all speech.</summary>
        public override void OnSpeech(SpeechEventArgs e)
        { }

        public override void Delete()
        {
            var pack = Backpack;

            base.Delete();

            if (pack != null && !pack.Deleted)
            {
                pack.Delete();
            }
        }
    }
}
