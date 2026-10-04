import sys, numpy as np
sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import OBS_FIELDS, ACTIONS
X = {n: i for i, n in enumerate(OBS_FIELDS)}
A = {n: i for i, n in enumerate(ACTIONS)}
d = np.load(sys.argv[1])
print("keys:", list(d.keys()))
obs, act = d["obs"], d["action"]
mask = d["mask"] if "mask" in d else None
hp = obs[:, X["self_hp_frac"]]
los = obs[:, X["foe_los"]]
hurt = obs[:, X["ally_hurt"]] if "ally_hurt" in X else None
sh = np.isin(act, [A["cast_heal_self"], A["cast_greater_heal_self"]])
whole = sh & (hp > 0.95)
print(f"decisions {len(act)}; self heals {sh.sum()}; at full health {whole.sum()} ({100*whole.sum()/max(1,sh.sum()):.0f}%)")
print(f"  foe in LOS when healing whole: {100*np.mean(los[whole] > 0.5):.0f}%   (all decisions: {100*np.mean(los > 0.5):.0f}%)")
if hurt is not None:
    print(f"  an ally hurt (ally_hurt>0) when healing whole: {100*np.mean(hurt[whole] > 0):.0f}%   (all decisions: {100*np.mean(hurt > 0):.0f}%)")
if mask is not None:
    harm = mask[:, A["cast_magic_arrow"]:A["cast_paralyze"] + 1].any(axis=1)
    print(f"  a harmful cast legal when healing whole: {100*np.mean(harm[whole]):.0f}%   (all decisions: {100*np.mean(harm):.0f}%)")
    ally = mask[:, A["cast_heal_ally"]:].any(axis=1)
    print(f"  an ally verb legal when healing whole: {100*np.mean(ally[whole]):.0f}%")
gh = act == A["cast_greater_heal_self"]
print(f"greater heal self: {gh.sum()} decisions, {100*np.mean(hp[gh] > 0.95):.0f}% at full health; heal self: {(act == A['cast_heal_self']).sum()}")
# by kind of body? the trace has no kind; by hp band
for lo, hi in [(0, .5), (.5, .8), (.8, .95), (.95, 1.01)]:
    sel = (hp >= lo) & (hp < hi)
    print(f"  hp {lo:.2f}-{hi:.2f}: {sel.sum():6d} decisions, self-heal rate {100*np.mean(sh[sel]):.2f}%")

# The measure that matters for the ally verbs: with an ally hurt in reach,
# does the net heal the ally or itself? Decisions with ally_hurt > 0, the
# self at >= 80%: self-heals against ally-heals, and the share of each.
if hurt is not None:
    ctx = (hurt > 0) & (hp >= 0.8)
    ally_verbs = [i for n, i in A.items() if n.startswith("cast_heal_ally") or n.startswith("cast_greater_heal_ally") or n.startswith("cast_cure_ally")]
    ah = np.isin(act, ally_verbs)
    print(f"with an ally hurt and self >= 80%: {ctx.sum()} decisions; self-heals {sh[ctx].sum()} ({100*np.mean(sh[ctx]):.2f}%), ally-heals {ah[ctx].sum()} ({100*np.mean(ah[ctx]):.2f}%)")
    print(f"  all decisions: self-heals {100*np.mean(sh):.2f}%, ally-heals {100*np.mean(ah):.2f}%; ally-heals when no ally hurt: {ah[hurt == 0].sum()}")
    cure = act == A["cast_cure_self"]
    poisoned = obs[:, X["self_poisoned"]] if "self_poisoned" in X else None
    if poisoned is not None and cure.any():
        print(f"cure self: {cure.sum()} decisions, {100*np.mean(poisoned[cure] > 0.5):.0f}% while poisoned")
