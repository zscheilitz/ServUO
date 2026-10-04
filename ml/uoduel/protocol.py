"""Wire contract between the shard and the trainer.

This module is the single source of truth for the observation layout, the action
set and the protocol version. The C# side mirrors it in RlBridge.cs and both ends
exchange PROTOCOL_VERSION during the handshake, because the failure mode this
guards against is silent: if the shard adds an observation field and the trainer
does not, nothing errors -- the policy just learns against shifted indices and
the run quietly produces a worse agent for no visible reason.

Design note, and it is the load-bearing one:

    One round trip per step, carrying every arena.

A duel step is ~100ms of virtual time, and the shard runs 60 concurrent trials.
Round-tripping each agent separately would be 120 socket exchanges per step, and
at ~1ms each that is 120ms of wall clock to simulate 100ms of game time -- the
fast clock's 40x would be thrown away entirely on IPC. Batching every agent into
one exchange makes the bridge cost O(1) per step instead of O(agents), which is
also exactly the vectorised-env shape SB3 and CleanRL expect.
"""

from __future__ import annotations

import json
from dataclasses import dataclass
from typing import Any

PROTOCOL_VERSION = 20

# -- observation ------------------------------------------------------------
#
# Fixed-width float32. Everything is normalised to roughly [0, 1] or [-1, 1] so
# the policy sees comparable magnitudes without a running normaliser -- which
# matters here because episodes are short and a VecNormalize warmup would spend a
# meaningful fraction of training just calibrating.

OBS_FIELDS: list[str] = [
    # -- self (12)
    "self_hp_frac", "self_mana_frac", "self_stam_frac",
    "self_poisoned", "self_paralyzed", "self_casting",
    "self_bandaging", "self_warmode", "self_mounted",
    "self_hp_max_norm", "self_str_norm", "self_dex_norm",
    # -- foe (10)
    "foe_hp_frac", "foe_distance_norm", "foe_dx_norm", "foe_dy_norm",
    "foe_poisoned", "foe_paralyzed", "foe_casting", "foe_mounted",
    "foe_warmode", "foe_los",
    # -- timers (8), all "fraction of the way to ready", 1.0 == ready now
    "swing_ready", "spell_ready", "move_ready", "skill_ready",
    "bandage_ready", "potion_ready", "mana_headroom", "weapon_speed_norm",
    # -- inventory (8)
    "bandages_norm", "heal_pots_norm", "cure_pots_norm", "refresh_pots_norm",
    "expl_pots_norm", "reagents_norm", "weapon_range_norm", "can_cast_norm",
    # -- context (10)
    "episode_progress", "team", "arena_dx", "arena_dy",
    "self_hp_rate", "foe_hp_rate", "damage_dealt_norm", "damage_taken_norm",
    "foe_is_caster", "foe_is_ranged",
    # -- intoxication (4). Added in protocol 2.
    #
    # Potions carry blood alcohol on this shard (Healing.cfg: PotionBac=4,
    # DrunkOnsetBac=12) and crossing the onset degrades EVERY skill by
    # DrunkPenaltyPerDrink, with hysteresis -- impairment lifts only at full
    # sobriety, which takes ~10 minutes for three drinks. So "drink another heal
    # potion" is not a free action, it is a decision with a cliff three potions
    # in and a recovery far longer than any duel.
    #
    # A policy that cannot see blood alcohol cannot learn that cliff: it would
    # observe its own skills silently degrading with no visible cause, which is
    # exactly the kind of hidden state that makes a value function unlearnable.
    # Both sides are exposed because the foe's impairment is a real opening --
    # a drunk opponent is worse at everything, including defending.
    "self_bac_norm", "self_drunk_penalty",
    "foe_bac_norm", "foe_drunk_penalty",
    # -- relative motion (2), protocol 3
    #
    # Every other positional field is a snapshot, so a foe four tiles away
    # closing, fleeing, and standing still are one observation. The policy was
    # being asked to decide whether to chase from a vector that does not say
    # whether anyone is moving.
    #
    # It showed. On the current combat code the policy beats the scripted
    # tactic against every pure melee template and loses gm-alchy 26-96,
    # gm-bowman 26-88, gm-archer 29-89 -- taking about twice the damage in
    # precisely the cells it loses, at a mean engagement distance of 2.96 tiles
    # against the script's 1.80.
    #
    # close_rate is signed tiles per decision, positive while the gap shrinks.
    # foe_move_rate is unsigned distance the foe covered, which is what tells a
    # kiting archer from one holding its ground.
    "close_rate", "foe_move_rate",
    # -- held spell (4), protocol 4
    #
    # A cast now completes onto a standing cursor and lands when the policy
    # releases it (see the `release` action). cursor_open is the policy's own
    # cursor; held_circle_norm is the circle of what stands on it, over eight;
    # held_harmful says whether release will target the foe or the caster.
    # foe_cursor_open is what a human has too: the words of power were spoken
    # and nothing has arrived yet.
    "cursor_open", "held_circle_norm", "held_harmful", "foe_cursor_open",
    # -- own kit (4), protocol 4
    #
    # Weapon speed and reach were observed; how hard it hits was not. Dropped
    # into a war fork from a halberd the policy kept the halberd's plan and lost
    # 35 of 100 where the same model trained in the fork wins 80, and it had
    # no field to tell the bodies apart. (min+max)/80, two-handed, a shield on
    # the off hand, armour rating over sixty.
    "weapon_dmg_norm", "two_handed", "shield", "armor_norm",
    # -- own skills (10), protocol 4. The foe's are hidden by design.
    "skill_weapon", "skill_tactics", "skill_anatomy", "skill_healing",
    "skill_magery", "skill_evalint", "skill_meditation", "skill_resist",
    "skill_poisoning", "skill_parry",
    # -- foe kit (4), protocol 4: what the paperdoll shows.
    "foe_weapon_dmg_norm", "foe_two_handed", "foe_shield", "foe_armor_norm",
    # -- trance (1), protocol 6. See the `meditate` action.
    "self_meditating",
    # -- precast window (1), protocol 7
    #
    # Fraction of the pre-fight window left, zero once the fight is live. For
    # CombatLab.RlPrecastSeconds at the start of every RL trial both duellists
    # stand frozen and blessed and may cast, so a spell can be finished and
    # held before the opponent is reachable -- a precast as a decision made
    # before the fight, not a cast at the start of it. release, attack and
    # throw are masked until the window closes.
    "precast_left",
    # -- swing cycles (3), protocol 8
    #
    # swing_ready counts up over the two seconds before the swing; a halberd
    # waits nearly four, so half of every cycle reads a flat zero. Four-second
    # windows for both sides. The foe's is public: the swing was seen and the
    # weapon is on the paperdoll.
    "swing_left_norm", "foe_swing_left_norm", "foe_weapon_speed_norm",
    # -- foe history (32), protocol 8
    #
    # The policy is an MLP with no memory. Its own timers arrive as fractions
    # to ready; the foe's actions did not arrive at all -- it could see the foe
    # casting, not that the foe swung a second ago and cannot for three. Four
    # slots, newest first, each the kind of thing the foe was seen to do (one
    # hot over swing, harmful cast, self cast, cast ended, potion, bandage), a
    # detail (spell circle over eight; potion 1/4 heal, 1/2 cure, 3/4 refresh,
    # 1 explosion) and its age over ten seconds. All of it is what a player
    # sees on screen; nothing hidden is leaked. An empty slot is zeros with an
    # age of one.
    *(f"foe_ev{s}_{f}" for s in range(4)
      for f in ("swing", "cast_harm", "cast_self", "release", "potion", "bandage", "detail", "age")),
    # -- terrain (19), protocol 9
    #
    # Walls in two layers. The local shape is the policy's: eight rays, one per
    # step action in the same order (n, ne, e, se, s, sw, w, nw), each the
    # number of free tiles that way over four and whether what stops the ray
    # also stops a bolt -- cover. Reachability is the pathfinder's: whether a
    # path to the foe exists, its length over 28, and how much longer it is
    # than the straight line over 8. On open ground the rays read 1/0 and the
    # path reads reachable with no detour, so a checkpoint grown into this
    # protocol plays exactly as it did.
    *(f"ray_{d}_{f}" for d in ("n", "ne", "e", "se", "s", "sw", "w", "nw") for f in ("free", "cover")),
    "path_reachable", "path_len_norm", "path_detour_norm",
    # -- open build (1), protocol 10
    #
    # Points an open template (open-halberd, open-archer, open-mage: stats,
    # kit and the two class skills fixed, 500 points free) still leaves to
    # spend, over 500. Spent with the train_* actions in the pre-fight
    # window; the skills they went into are in the own-skills block. Zero for
    # every ordinary body.
    "skill_pool_norm",
    # -- the rest of the build (7), protocol 11
    #
    # The own-skills block folds the weapon skills into one field by what is
    # in hand, which for a body not yet dressed is nothing. An open-all body
    # (no class, no kit, the four weapon skills on the menu and the kit
    # decided by what it bought when the window closes) needs to see all
    # four, and Wrestling, which was on the menu with no field. Then own
    # intelligence beside the strength and dexterity in the self block, and
    # the stat points still to place over the 150 the one stat-open body
    # starts with. Zero for every ordinary body; the skill pool above stays
    # over 500 so nothing moves under the three bodies that learned on it.
    "skill_fencing", "skill_swords", "skill_macing", "skill_archery", "skill_wrestling",
    "self_int_norm", "stat_pool_norm",
    # -- the stakes (1), protocol 13
    #
    # What getting away is worth to this agent in this fight, on the reward's
    # own scale: one of CombatLab.RlEscapeValues drawn at the start (the
    # user's three: -0.75, +0.75, 0 -- three quarters as bad as dying, three
    # quarters as good as winning, out of the fight and no worse), constant
    # for the fight, the foe's hidden. A detected flight pays the runner
    # exactly this; one policy learns three answers to "should I run".
    "flee_value",
    # -- own pace (1), protocol 14
    #
    # Seconds this body takes over a tile, over the slowest a wild creature
    # is allowed (0.8): a running player reads 0.25, a monster 0.5 or more.
    # Protocol 14 is the one in which the policy drives creatures as well as
    # bots (AIType.AI_Rl, Custom/Combat/RlCreature.cs) -- a body with no belt,
    # no book and no boots, a bite for a weapon (weapon_dmg_norm carries it)
    # and a speed of its own. The field is read off the mover, not assumed,
    # so the pursuit levers and any later change to creature speed reach the
    # policy through it.
    "self_speed_norm",
    # -- the rest of the sheet (5), protocol 15
    #
    # A body that may one day be a player's, on autopilot, has to see the
    # whole of what it is, whether or not it can change any of it. Magic
    # reflection standing on it (the circles left, over the fifteen a GM
    # scribe-mage puts up; every body that can cast it has it up at the bell,
    # see RlTactic.Prebuff, and cast_magic_reflect puts it back), the
    # poison in it by level, its load over what it can carry (a 25-strength
    # body in plate does not run), and the two skills the potions and the
    # reflect draw on that were not in the own-skills block.
    "self_reflect_norm", "self_poison_norm", "self_weight_norm",
    "skill_inscribe", "skill_alchemy",
    # -- repertoire (8), protocol 15
    #
    # What this body knows how to do, one flag a verb group: strafing,
    # holding a cast on its cursor, the belt, the purple potion, bandages,
    # the trance, the three control spells (poison, curse, paralyze) and
    # magic reflection. The shard masks a group that is off; the policy sees
    # the flags because a mask alone is invisible to the value function and
    # the plan has to change with the repertoire, not just the sampling. A
    # training run draws a repertoire per agent per fight (the client's
    # repertoire_drop in the handshake); a persona sets one. This is the
    # character half of the difficulty slider: a farmer with a club does
    # not precast, and loses differently from a hedge mage who cannot heal.
    "rep_strafe", "rep_precast", "rep_potions", "rep_explosion",
    "rep_bandage", "rep_meditate", "rep_control", "rep_reflect",
    # -- the party (69), protocol 16
    #
    # The field beyond the one foe (Custom/Combat/RlParty.cs). There is no
    # party layer above the bodies: each is the duel policy given more to
    # see and more to say, and whatever co-ordination comes of it is learned
    # between bodies in the world. Counts first -- living allies over seven,
    # living enemies over eight, enemies whose combatant is this body over
    # four, allies fighting this body's foe over seven, whether the foe is
    # fighting this body and whether it is fighting an ally -- then the three
    # nearest allies and the three nearest enemies other than the foe, each
    # as presence, offset over sixteen, health and one fact: an ally under
    # attack and whether it casts (a friend's sheet is the party's to know),
    # an enemy fighting this body and whether it is casting (what the screen
    # shows). In a duel every slot is empty and the counts read as they
    # always would have, so a checkpoint grown into this protocol plays the
    # duel it did.
    "allies_alive_norm", "enemies_alive_norm", "enemies_on_me_norm", "allies_on_foe_norm",
    "foe_on_me", "foe_on_ally",
    *(f"ally{k}_{f}" for k in range(3) for f in ("present", "dx", "dy", "hp", "under_attack", "caster")),
    *(f"enemy{k}_{f}" for k in range(3) for f in ("present", "dx", "dy", "hp", "on_me", "casting")),
    # The three newest things said within earshot (RlParty.BarkRange, speech
    # range), newest first: the kind (one hot over focus, help, back, push),
    # whether an ally said it -- an enemy's bark carries too; "On the mage!"
    # from the other side is worth hearing -- where the speaker stood over
    # sixteen, its age over ten seconds, and for a focus bark whether what it
    # named is this body's foe already. The barks are the only channel
    # between party members, and they are spoken in the world: a player
    # standing there hears exactly what the bots told each other.
    *(f"bark{k}_{f}" for k in range(3)
      for f in ("focus", "help", "back", "push", "ally", "dx", "dy", "age", "on_my_foe")),
    # -- the motive (2), protocol 17
    #
    # What this body is for in this fight: the kill weight and the survive
    # weight, summing to one. In the lab a pair is dealt per agent per fight
    # from the trainer's --motive-deal (an evaluator fixes one with --motive);
    # in the world (Custom/Combat/RlWorld.cs) the scripted layer sets it from
    # the body's kind -- a monster 0.7/0.3, a predator 0.5/0.5, prey 0.2/0.8.
    # The reward is weighted by the same pair: damage dealt, the kill, the
    # draw's penalty and the clock by twice the kill weight, damage taken
    # and the death by twice the survive weight, so 0.5/0.5 is the duel
    # reward exactly, 1/0 pays nothing for dying and everything for a draw,
    # and 0/1 the reverse. The world's scripted push (a tilt on the logits
    # and a mask under press and flee) was a proxy for a purpose the net
    # could not see; these are the purpose, so the push can come off.
    "kill_norm", "survive_norm",
    # -- the bow (3), protocol 18. A ranged body could not see what decides
    # how it should move: whether it holds a bow at all (every other kit
    # field is shared with a halberd), whether the shot is ready (the
    # shard's stand-still rule will not loose until the body has stood for
    # one step's delay, so a step is a shot given up), and whether a
    # squadmate is shooting the same foe (with the aggro on it, an archer
    # that keeps the foe walking is worth more than one that stands to
    # shoot -- but only if somebody else is shooting).
    "bow", "shot_ready", "ranged_allies_on_foe",
    # -- the squad's ledger (5), protocol 19. The heal-ally verbs need a
    # target the net can see: the worst-hurt ally within spell reach and
    # sight (one minus its health; zero with none), how far it stands (over
    # twelve; one with none), whether an ally in reach is poisoned. Then what
    # the terminal is weighed by (RlAgent.Settle): the share of the side's
    # worth that has fallen, this body left out, and the share of the enemy's
    # worth it has killed -- a win is paid times one minus survive times the
    # first, a penalty times one minus kill times the second.
    "ally_hurt", "ally_hurt_dist", "ally_poisoned", "allies_fallen", "enemies_fallen",
    # -- the slots' poison (3), protocol 20: the cure-on-a-slot verbs need to
    # know which slot is poisoned. The slot block above predates the field
    # and is not reordered, so it sits here.
    "ally0_poisoned", "ally1_poisoned", "ally2_poisoned",
]

OBS_DIM = len(OBS_FIELDS)
assert OBS_DIM == 237, f"expected 237 observation fields, got {OBS_DIM}"

# The repertoire groups, in flag order; RlRepertoire.cs mirrors it.
REPERTOIRE: list[str] = ["strafe", "precast", "potions", "explosion", "bandage", "meditate", "control", "reflect"]

# The bark kinds, in wire order; RlParty.cs mirrors it. A focus bark names
# the speaker's target; the others carry the speaker and where it stood.
BARKS: list[str] = ["focus", "help", "back", "push"]

# What the policy is doing, read off its own distribution and value estimate
# (uoduel/intent.py) and sent back with every action so the shard can bark on
# it (RlAgent.IntentChanged). Indices are the wire values; RlIntents.cs mirrors.
INTENTS: list[str] = ["none", "prep", "press", "finish", "last_stand", "hold", "chase", "flee", "kite", "recover"]

OBS_INDEX = {name: i for i, name in enumerate(OBS_FIELDS)}

# -- actions ----------------------------------------------------------------
#
# Discrete and masked. Masking is not an optimisation here: without it the policy
# spends most of early training proposing casts it cannot afford, and the only
# gradient signal it gets is "that did nothing", which is far weaker than simply
# never sampling the action. The shard computes the mask because only the shard
# knows the reagent, mana and cooldown state at the instant the action lands.

ACTIONS: list[str] = [
    "hold",
    "step_n", "step_ne", "step_e", "step_se",
    "step_s", "step_sw", "step_w", "step_nw",
    "approach", "retreat", "strafe",
    "attack",
    "bandage_self",
    "drink_heal", "drink_cure", "drink_refresh",
    "throw_explosion",
    "cast_magic_arrow", "cast_harm", "cast_fireball", "cast_lightning",
    "cast_mind_blast", "cast_energy_bolt", "cast_explosion", "cast_flamestrike",
    "cast_poison", "cast_curse", "cast_paralyze",
    "cast_heal_self", "cast_greater_heal_self", "cast_cure_self",
    # Protocols 4 and 5: the held cursor.
    #
    # Precasting -- pay for the spell out of reach, walk in holding it, land it
    # with no cast delay for the victim to answer -- is the defining habit of
    # T2A duelling, and a policy whose spells landed the moment they finished
    # could only ever play the slow half of the game.
    #
    # `release` lands a held spell: on the foe for the harmful ones, on the
    # caster for the three self-casts. Legal only while a cursor stands, and
    # casting or throwing is illegal while one does, because a second cursor
    # cancels the first.
    #
    # `hold_cast` (protocol 5) is what makes a cursor stand. Legal only while
    # the words are being spoken, it marks that cast to be held instead of
    # landing on completion. Protocol 4 held every cast and made release a
    # separate decision, with a prior high enough that no spell ever lapsed:
    # after 27M steps the policy had held for zero decisions in every body,
    # and had paid half a decision of latency on every spell for a choice it
    # could not sample. Now the default is what it always was, at no cost, and
    # holding is opted into during the cast, where there are three to five
    # decisions in which to try it.
    "release", "hold_cast",
    # Protocol 6. Enter the meditation trance. On this shard a GM mage in
    # leather keeps it through walking and casting and loses it to damage by
    # a roll (Custom/Magic/FocusedMeditation.cs), so it is two mana a second
    # for one action -- and the policy had found Paralyze on its own (fifteen
    # seconds of frozen foe a landing, against melee) with no way to spend
    # the window on mana. Legal when not entranced, not casting, below full
    # mana and off the skill timer; the scripted mage takes it, so
    # rl-demo-mage labels it too.
    "meditate",
    # -- protocol 10: the build is the policy's
    #
    # Each buys that skill to GM -- a hundred points a pick since protocol
    # 12; 25 before, which sold the weapon skills short (see the README).
    # Legal only inside the pre-fight window of an open template, only
    # while the pool has a skill's worth, only below GM; never legal for an
    # ordinary body. The window is sized to the pool, so there is always
    # time to spend all of it.
    "train_tactics", "train_anatomy", "train_healing", "train_parry", "train_resist",
    "train_magery", "train_evalint", "train_meditation", "train_poisoning", "train_wrestling",
    # -- protocol 11: the whole character
    #
    # The four weapon skills, bought whole, legal only for a body whose kit is
    # still open (open-all and the three dump-stat bodies): the weapon of
    # the highest one is what it fights with, in that class's suit, and no
    # weapon skill is a mage in leather. Then 25 stat points into strength,
    # dexterity or intelligence, from a 25/25/25 floor to the hundred cap,
    # legal only while the stat pool has them -- which is open-all alone.
    "train_fencing", "train_swords", "train_macing", "train_archery",
    "stat_str", "stat_dex", "stat_int",
    # -- protocol 15: magic reflection
    #
    # Fifth circle, fourteen mana, on the caster: the next spell (or few, by
    # circle) bounces. Every body that can cast it stands at the bell with
    # it up, as any T2A duellist did -- the prep time is assumed, not
    # simulated -- so this is the recast once it has been popped, or the
    # cast for a body whose repertoire allows it but whose bell it missed.
    # Legal under the ordinary cast rules, with none standing and the
    # defensive-spell slot free (reactive armour and protection share it).
    "cast_magic_reflect",
    # -- protocol 16: the party
    #
    # Four ways to pick a target: the nearest enemy, the one with the least
    # of its bar left, the one an ally's focus bark named (within ten
    # seconds, still standing), the nearest enemy that is fighting this
    # body. Each is legal only when it would change the target, so in a
    # duel none ever is. The target sticks until it falls; the trial's own
    # pick (the weakest enemy) is what a body starts on and returns to.
    #
    # Four things to say, each spoken in the world at speech range and heard
    # by everyone in it, friend or foe: "On <target>!" names this body's
    # target for the others, "Help!", "Fall back!", "Push!". Legal with an
    # ally alive and three seconds since the last. What they come to mean is
    # the policy's to learn; what they carry is fixed and grounded, so they
    # stay a language rather than a private code.
    "target_nearest", "target_weakest", "target_called", "target_attacker",
    "bark_focus", "bark_help", "bark_back", "bark_push",
    # -- protocol 19: the three mending spells landed on an ally, the one
    # with the least of its bar in spell reach and sight (a poisoned one
    # first for the cure), the nearest in reach when none is hurt. Legal
    # with an ally in reach and the mana; whether the heal is wasted is the
    # net's to learn, as it always was for the self-casts. Until now no
    # body could mend another: every heal in the space was a self-cast.
    "cast_heal_ally", "cast_greater_heal_ally", "cast_cure_ally",
    # -- protocol 20: the same three on the ally the net names -- slot 0, 1
    # or 2, the three nearest allies as the observation orders them
    # (ally{k}_*). Protocol 19's three chose the worst-hurt for it; these
    # let it choose the mage over the tank. Legal with the slot filled, in
    # spell reach and sight, and the mana.
    "cast_heal_ally0", "cast_heal_ally1", "cast_heal_ally2",
    "cast_greater_heal_ally0", "cast_greater_heal_ally1", "cast_greater_heal_ally2",
    "cast_cure_ally0", "cast_cure_ally1", "cast_cure_ally2",
]

ACTION_DIM = len(ACTIONS)
assert ACTION_DIM == 73, f"expected 73 actions, got {ACTION_DIM}"

ACTION_INDEX = {name: i for i, name in enumerate(ACTIONS)}


@dataclass(frozen=True)
class AgentStep:
    """One agent's slice of a step."""

    agent_id: str
    obs: list[float]
    mask: list[bool]
    reward: float
    done: bool
    info: dict[str, Any]
    # Which side this agent is, `bot` or `creature` (protocol 14). An env
    # built for one role slots only that role and drives the other from a
    # frozen checkpoint, so a run trains one side of the fight.
    role: str = "bot"
    # The difficulty level the shard asks for this agent (protocol 15), ten
    # being the policy's best. A persona sets it; the client applies it
    # (uoduel/skill.py) and it never touches training.
    skill: int = 10

    def validate(self) -> None:
        if len(self.obs) != OBS_DIM:
            raise ValueError(f"{self.agent_id}: obs has {len(self.obs)} fields, expected {OBS_DIM}")
        if len(self.mask) != ACTION_DIM:
            raise ValueError(f"{self.agent_id}: mask has {len(self.mask)} entries, expected {ACTION_DIM}")
        if not any(self.mask):
            raise ValueError(f"{self.agent_id}: mask forbids every action; 'hold' must always be legal")


def encode(payload: dict[str, Any]) -> bytes:
    """One message, one line. Newline-delimited JSON keeps the shard side free of
    a framing library and is trivially inspectable with a socket dump when the
    bridge misbehaves -- which, at 3am, is worth more than the bytes it costs."""
    return (json.dumps(payload, separators=(",", ":")) + "\n").encode("utf-8")


def decode(line: bytes) -> dict[str, Any]:
    return json.loads(line.decode("utf-8"))
