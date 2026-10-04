# Builds as a model output

Everything measured so far fixes the character and trains the controller:
`gm-halberd`, plate, 7xGM, against fifteen fixed opponents. The stated goal is
for the model to choose the build too -- skills, stats and gear -- which is a
different kind of decision and needs a different shape of interface.

This is a design note, not a description of working code.

## What the shard already gives us

Verified against the lab source rather than assumed:

| piece | where | shape |
|---|---|---|
| armour sets | `LabGear.SuitNames` / `BuildSuit(name)` | 18 named suits |
| weapons | `LabGear.WeaponNames` / `BuildWeapon(name)` | 32 named weapons |
| a build | `LabTemplate` | stats, `Skills` dictionary, suit, weapon, consumables |
| validation | `LabTemplate.Problem` | null when the build obeys its declared budget |
| application | `LabTemplate.Apply(LabBot)` | sets stats, locks skills, fills the pack |
| lookup | `LabTemplate.Registry` (public) / `Find(name)` | by name, before the trial builds |

Caps are constants: `GmBudget` 700 skill points, `GmPerSkill` 100, `GmStats`
225. The second variant is `NoobBudget` 400, `NoobPerSkill` 80, `NoobSkills` 8,
`NoobStats` 150. Note the 400-point variant caps a single skill at 80, not 70.

`RlVariants` already registers a derived template at `ServerStarted`, so
injecting a build the model chose is the same mechanism with the values coming
off the wire instead of out of a lambda.

## The interface question

A build is chosen once per episode; an action is chosen twenty times a second.
Putting build choice in the existing 32-way action space would mean the policy
spends its first few decisions picking equipment, which is both awkward to mask
and impossible to credit properly -- the build's consequences arrive a hundred
decisions later, spread across the whole fight.

The cleaner shape is a separate exchange before the trial starts:

1. Shard asks for a build, sending the constraints (point budget, per-skill cap,
   stat budget) and whatever context the model is allowed -- **not** the
   opponent, since the decision is meant to be blind.
2. Trainer replies with a build vector.
3. Shard validates it, registers a template, runs the duel, and reports the
   outcome as the reward for that build.

That makes it a contextual bandit sitting on top of the existing controller: one
decision, one delayed scalar. It can share the network or be a separate head;
separate is simpler to reason about and lets the controller keep training
unchanged.

## Encoding the build

Continuous heads, then projected onto the constraint set, rather than discrete
choices that can be individually illegal:

- **skills**: 1 weight per relevant skill, softmaxed and multiplied by the point
  budget, then clamped to the per-skill cap and re-normalised until stable.
  Renormalising is what keeps every sample legal without masking.
- **stats**: 3 weights, same treatment against `GmStats`, floor of 10 each as
  specified.
- **weapon, suit**: categorical over `WeaponNames` and `SuitNames`. These are
  small enough to mask directly, and masking matters -- a bow with no Archery is
  legal to equip and useless.
- **consumables**: integer counts, bounded. Worth including because the potion
  work showed the policy has opinions about them.

Validation stays authoritative: build the `LabTemplate`, check `Problem`, and
reject rather than silently clamp if it is non-null. A rejected build should
cost the episode, so the model learns the constraint rather than relying on the
shard to fix its arithmetic.

## What to watch for

- **Protocol break.** Adding a build exchange changes the wire contract, so
  `ProtocolVersion` goes to 3 and every existing checkpoint becomes
  unloadable if the observation vector changes with it. Do the controller work
  first; this invalidates checkpoints.
- **Co-adaptation.** A build head trained against an incompetent controller
  learns which build survives a flailer. Train it on top of a controller that
  already works, which is now true: about 1190 per 1500 across seeds against
  a scripted 1102.7. (1290 was one lucky seed; its siblings gave 1186 and 1178.)
- **The measurement problem, again.** A build comparison is a comparison of
  distributions over duels, and per-cell noise here is +/- 12 at n=100 with
  totals moving +/- 15 across seeds. A build that looks 10 wins better is not
  better. Budget for repeats from the start.
