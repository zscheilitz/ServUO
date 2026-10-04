using System;
using System.Collections.Generic;
using System.Linq;

using Server.Items;
using Server.Mobiles;
using Server.Spells;

namespace Server.Custom.Combat
{
    /// <summary>
    /// One participant in a trial: a bot, the tactic driving it, and whatever it
    /// is currently fighting.
    ///
    /// Tactics operate on a side rather than on the trial so that the same code
    /// runs for both halves of a duel, for every member of a gang, and for a
    /// player-versus-spawn trial -- which is just a trial with one side.
    /// </summary>
    public class LabSide
    {
        public LabTrial Trial { get; private set; }
        public LabBot Bot { get; set; }
        public LabTactic Tactic { get; set; }

        /// <summary>Template this side was built from, for the report.</summary>
        public string TemplateName { get; set; }

        public Arena Arena { get { return Trial.Arena; } }

        /// <summary>Disambiguates the two halves of a duel, and seeds strafe direction.</summary>
        public int Serial { get; set; }

        /// <summary>
        /// Which team this side fights for. Gang trials put several sides on team
        /// one and one on team two; a plain duel is one each.
        /// </summary>
        public int Team { get; set; }

        /// <summary>Nearest living thing this side should be attacking.</summary>
        public Mobile Foe { get; set; }

        // Counters the report reads. Kept per side so a duel reports both.
        public int Swings { get; set; }
        public int SwingsLanded { get; set; }
        public int HitsLow { get; set; }
        public int StamLow { get; set; }
        public double DistanceSum { get; set; }
        public int DistanceSamples { get; set; }
        public int DamageDealt { get; set; }

        /// <summary>
        /// Potions this side has drunk. Tracked on the side rather than read off
        /// the bot because the tactics ration against it, and the shard now
        /// charges blood alcohol per potion -- so the count is both an input to
        /// the decision and a number worth reporting.
        /// </summary>
        public int PotionsDrunk { get; set; }

        /// <summary>Explosion potions thrown. Separate: these are damage, not sustain.</summary>
        public int PotionsThrown { get; set; }

        public LabSide(LabTrial trial)
        {
            Trial = trial;
            Team = 1;
            HitsLow = int.MaxValue;
            StamLow = int.MaxValue;
            m_Minions = new List<BaseCreature>();
            m_Bystanders = new List<BaseCreature>();
        }

        public bool Alive { get { return Bot != null && !Bot.Deleted && Bot.Alive; } }

        public double MeanDistance
        {
            get { return DistanceSamples == 0 ? 0.0 : DistanceSum / DistanceSamples; }
        }

        public void Tick()
        {
            if (Tactic != null && Alive && Foe != null)
            {
                Rearm();
                Tactic.Tick(this);
            }
        }

        // -- re-arming -------------------------------------------------------
        //
        // Every Magery spell clears the caster's hands at this era
        // (Spell.ClearHandsOnCast, Mobile.ClearHands): weapon and shield go to
        // the backpack for the cast. That is the real rule, and a real player
        // answered it with an equip macro the moment the spell resolved.
        //
        // Nothing in the rig did. A bot that cast one greater heal fought the
        // rest of the duel with its fists, and the skill-kit sweep read that as
        // Magery making every warrior 0.14-0.22 worse and every archer 0.10-0.19
        // worse, with a matching 30-40% drop in outgoing damage after an average
        // of two casts. A believable indictment of the hybrid build, and entirely
        // an artefact of the bot throwing its weapon in its pack and never
        // picking it up. gm-tankmage has been paying the same tax on every nuke
        // since the first run of the class matrix.
        //
        // Done here rather than in any tactic so it covers all of them, the RL
        // tactic included. Paced like a player: nothing while a spell is in
        // flight -- equipping mid-cast disturbs it -- and one item per action
        // delay, so a sword and shield cost two actions and the weapon's own
        // OnEquip still resets the swing timer.

        private List<Item> m_Arms;

        /// <summary>Items put back in hand after a cast cleared them. For diagnosis.</summary>
        public int Rearms { get; private set; }

        private void Rearm()
        {
            var bot = Bot;

            if (m_Arms == null)
            {
                // Noted on the first tick, which is after the template has
                // equipped the bot. Only what ClearHands would move counts --
                // a spellbook allows an equipped cast and never leaves the hand.
                m_Arms = new List<Item>();

                foreach (var layer in new[] { Layer.OneHanded, Layer.TwoHanded })
                {
                    var held = bot.FindItemOnLayer(layer);

                    if (held != null && held.Movable && !held.AllowEquipedCast(bot))
                    {
                        m_Arms.Add(held);
                    }
                }
            }

            if (m_Arms.Count == 0)
            {
                return;
            }

            // A weapon deliberately put down to drink is not one to snatch back.
            // Re-arming here would beat the tactic to the potion every tick and
            // the bot would disarm and re-arm forever without ever drinking.
            if (bot.DrinkPending)
            {
                return;
            }

            // The same in-flight test the duel tactics use: casting, or cast and
            // still holding a target cursor.
            if (bot.Spell is Spell && ((Spell)bot.Spell).IsCasting)
            {
                return;
            }

            if (bot.CursorOpen && !bot.HoldTarget)
            {
                return;
            }

            if (Core.TickCount - bot.NextActionTime < 0)
            {
                return;
            }

            foreach (var item in m_Arms)
            {
                if (item.Deleted || item.Parent == bot || item.RootParent != bot)
                {
                    continue;
                }

                if (bot.EquipItem(item))
                {
                    bot.NextActionTime = Core.TickCount + Mobile.ActionDelay;
                    ++Rearms;
                }

                return;
            }
        }

        // -- borrowed skill --------------------------------------------------
        //
        // Pets, summons and provoked monsters are the whole reason a seven hundred
        // point cap does not bound what shows up in a fight, so the rig tracks
        // them explicitly rather than leaving them to the follower list. A summon
        // that wandered off is not fighting for this side and should not be
        // counted as though it were.

        private readonly List<BaseCreature> m_Minions;
        private readonly List<BaseCreature> m_Bystanders;

        /// <summary>Creatures fighting for this side: tamed pets and live summons.</summary>
        public List<BaseCreature> Minions { get { return m_Minions; } }

        /// <summary>
        /// Neutral monsters placed in the arena for a bard to provoke. Not on
        /// anybody side until somebody borrows them.
        /// </summary>
        public List<BaseCreature> Bystanders { get { return m_Bystanders; } }

        /// <summary>
        /// Second half of a Provocation answer. Barding opens two cursors in
        /// sequence -- which creature, then at what -- and the bot answers the
        /// first from the call site and the second from here.
        /// </summary>
        public Mobile PendingProvokeTarget { get; set; }

        /// <summary>Total skill points fighting for this side, ours plus borrowed.</summary>
        public double BorrowedPoints
        {
            get
            {
                double total = 0.0;

                foreach (var minion in m_Minions)
                {
                    if (minion == null || minion.Deleted)
                    {
                        continue;
                    }

                    foreach (var skill in minion.Skills)
                    {
                        total += skill.Base;
                    }
                }

                return total;
            }
        }

        /// <summary>Drops dead or vanished minions, and picks up newly arrived ones.</summary>
        public void PruneMinions()
        {
            m_Minions.RemoveAll(m => m == null || m.Deleted || !m.Alive);

            if (Bot == null || Bot.Deleted)
            {
                return;
            }

            // A summon or a tame registers itself as a follower, which is a more
            // reliable place to find it than the return value of the spell: summon
            // spells create their creature inside a timer and hand nothing back.
            foreach (var follower in Bot.AllFollowers)
            {
                var bc = follower as BaseCreature;

                if (bc != null && !bc.Deleted && bc.Alive && !m_Minions.Contains(bc))
                {
                    bc.RangeHome = Arena.Radius;
                    bc.Home = Arena.Center;

                    m_Minions.Add(bc);
                }
            }

            // Uncontrolled summons are not followers, and the two that matter are
            // both uncontrolled.
            //
            // BaseCreature.Summon calls SetControlMaster only when the spell asks
            // for a controlled creature (BaseCreature.cs:6781), and both
            // EnergyVortexSpell and BladeSpiritsSpell pass false. They set
            // SummonMaster and nothing else, so AllFollowers never lists them.
            // The rig could not see the vortex it had just paid fifty mana for:
            // it never pointed it at anything, never counted its skills as
            // borrowed, and an energy vortex with no assigned target simply
            // stands where it was dropped. Measured, that was 1.07 vortices a
            // duel, zero pet damage on either side and zero borrowed points --
            // which reads exactly like summoning being worthless.
            if (Bot.Map != null)
            {
                var eable = Bot.Map.GetMobilesInRange(Arena.Center, Arena.Radius + 2);

                foreach (Mobile m in eable)
                {
                    var bc = m as BaseCreature;

                    if (bc != null && !bc.Deleted && bc.Alive && bc.SummonMaster == Bot
                        && !m_Minions.Contains(bc))
                    {
                        bc.RangeHome = Arena.Radius;
                        bc.Home = Arena.Center;

                        m_Minions.Add(bc);
                    }
                }

                eable.Free();
            }
        }

        /// <summary>
        /// Casts a summon at a point beside the foe.
        ///
        /// Summon spells want a location rather than a mobile, and where the
        /// location is matters: a blade spirit dropped on top of the caster attacks
        /// whatever is nearest, which at that moment is the caster.
        /// </summary>
        public bool CastSummon(Spell spell)
        {
            if (spell == null || Foe == null || Bot == null)
            {
                return false;
            }

            // Beside the foe, never on it.
            //
            // EnergyVortexSpell.Target and its Blade Spirits twin refuse a tile
            // that cannot hold a mobile (map.CanSpawnMobile), and the foe's own
            // tile never can, because the foe is standing on it. Aiming there
            // cost nothing visible and hid the whole mechanic: the cast counted
            // as started, the spell answered "that location is blocked", no
            // creature was ever created, and the report showed summon tactics
            // casting about one summon a duel for zero pet damage and zero
            // borrowed points -- indistinguishable from summons being useless.
            //
            // One tile behind the foe, on the far side from us.
            //
            // Aiming at the near side looks friendlier -- it is closer to us and
            // further from nothing -- but the foe is walking towards us, so the
            // near tile is exactly the one it steps onto during the cast. The
            // tile is spawnable when the cast begins and occupied when the spell
            // resolves, and the summon is refused at the only moment that counts.
            // The far side is the tile the foe is vacating.
            int dx = Bot.X > Foe.X ? -1 : (Bot.X < Foe.X ? 1 : 0);
            int dy = Bot.Y > Foe.Y ? -1 : (Bot.Y < Foe.Y ? 1 : 0);

            if (dx == 0 && dy == 0)
            {
                dx = 1;
            }

            var where = new Point3D(Foe.X + dx, Foe.Y + dy, Foe.Z);

            // Which gate refuses the summon, if one does.
            //
            // The spell answers its own cursor and then walks three checks before
            // any creature exists -- a spawnable tile, a town, and follower slots
            // -- and every one of them fails silently into a message no bot has a
            // client to read. The cast still counts as completed, so the report
            // showed summons being cast and no creature ever arriving. This
            // mirrors the spell's own surface adjustment and records the verdict.
            IPoint3D probe = where;
            SpellHelper.GetSurfaceTop(ref probe);
            var top = new Point3D(probe);

            if (Bot.Map == null || !Bot.Map.CanSpawnMobile(top.X, top.Y, top.Z))
            {
                Bot.Tally("summon.blocked", 1);
            }
            else if (SpellHelper.IsTown(top, Bot))
            {
                Bot.Tally("summon.town", 1);
            }
            else if (Bot.Followers + 1 > Bot.FollowersMax)
            {
                Bot.Tally("summon.followers", 1);
            }
            else
            {
                Bot.Tally("summon.clear", 1);
            }

            if (Bot.Cast(spell, where))
            {
                ++Bot.SpellsCast;

                // Did a creature actually arrive?
                //
                // Every check above can pass and still leave nothing standing:
                // the spawn tile is re-tested when the spell resolves, and
                // CheckSequence can fizzle the whole thing after the cursor is
                // answered. Without this the report cannot tell a summon that was
                // refused from one that was never aimed.
                var bot = Bot;

                Timer.DelayCall(TimeSpan.FromSeconds(4.0), () =>
                {
                    if (bot == null || bot.Deleted || bot.Map == null)
                    {
                        return;
                    }

                    bool found = false;
                    var eable = bot.Map.GetMobilesInRange(bot.Location, 20);

                    foreach (Mobile m in eable)
                    {
                        var bc = m as BaseCreature;

                        if (bc != null && !bc.Deleted && bc.SummonMaster == bot)
                        {
                            found = true;
                            break;
                        }
                    }

                    eable.Free();

                    bot.Tally(found ? "summon.spawned" : "summon.none", 1);
                });

                return true;
            }

            return false;
        }
    }
}
