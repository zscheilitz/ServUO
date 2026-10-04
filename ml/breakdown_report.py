"""Per-class healing, damage and casting by source, from the CombatLab breakdown columns.

    python ml/breakdown_report.py <trials.csv>

Each trial row carries `breakdown` for the side under test and `foe_breakdown`
for the other side (LabBot.Breakdown): "cast.EnergyBolt=5;heal.GreaterHeal=91;
dmg.weapon=120;...". Every row is read from both ends, so an upper-triangle
matrix still gives each class its full set of opponents. Damage *dealt* by a
class is the other side's damage *taken*, split by source.

Prints markdown tables: healing received per fight, damage dealt per fight,
casts per fight, and realised spell damage per point of mana spent on damage.
"""

import sys

import pandas as pd

MANA = {
    "MagicArrow": 4, "Clumsy": 4, "Feeblemind": 4, "Weaken": 4, "Heal": 4, "NightSight": 4, "ReactiveArmor": 4, "CreateFood": 4,
    "Harm": 6, "Cure": 6, "Agility": 6, "Cunning": 6, "Strength": 6, "Protection": 6, "MagicTrap": 6, "RemoveTrap": 6,
    "Fireball": 9, "Poison": 9, "Bless": 9, "Teleport": 9, "WallOfStone": 9, "Unlock": 9, "MagicLock": 9, "Telekinesis": 9,
    "Lightning": 11, "GreaterHeal": 11, "Curse": 11, "ManaDrain": 11, "FireField": 11, "ArchCure": 11, "ArchProtection": 11, "Recall": 11,
    "MindBlast": 14, "Paralyze": 14, "MagicReflect": 14, "BladeSpirits": 14, "DispelField": 14, "PoisonField": 14, "SummonCreature": 14, "Incognito": 14,
    "EnergyBolt": 20, "Explosion": 20, "Invisibility": 20, "ManaVampire": 20, "MassCurse": 20, "ParalyzeField": 20, "Reveal": 20, "Dispel": 20, "Mark": 20,
    "FlameStrike": 40, "ChainLightning": 40, "EnergyField": 40, "GateTravel": 40, "ManaVampire7": 40, "MassDispel": 40, "MeteorSwarm": 40, "Polymorph": 40,
    "Earthquake": 50, "EnergyVortex": 50, "Resurrection": 50, "SummonAirElemental": 50, "SummonDaemon": 50, "SummonEarthElemental": 50,
    "SummonFireElemental": 50, "SummonWaterElemental": 50,
}
DAMAGE_SPELLS = {"MagicArrow", "Harm", "Fireball", "Lightning", "MindBlast", "EnergyBolt", "Explosion", "FlameStrike", "ChainLightning", "MeteorSwarm", "Earthquake"}


def parse(s):
    out = {}
    if isinstance(s, str) and s:
        for part in s.split(";"):
            if "=" in part:
                k, v = part.split("=", 1)
                out[k] = out.get(k, 0) + int(v)
    return out


def flip(outcome):
    o = str(outcome).lower()
    if o.startswith("win"):
        return "Loss"
    if o.startswith("loss") or o.startswith("lose"):
        return "Win"
    return outcome


def long_records(trials, by_tactic=False):
    rows = []
    for r in trials.itertuples(index=False):
        a, b = str(r.template).split("/")[0], str(r.foe).lstrip("@").split("/")[0]
        if by_tactic:
            # One batch, one template, several rotations: keep them apart.
            a = "%s/%s" % (a, r.tactic)
            b = str(r.foe).lstrip("@")
        mine, theirs = parse(r.breakdown), parse(r.foe_breakdown)
        rows.append(dict(cls=a, opp=b, outcome=r.outcome, seconds=r.seconds, me=mine, them=theirs))
        rows.append(dict(cls=b, opp=a, outcome=flip(r.outcome), seconds=r.seconds, me=theirs, them=mine))
    return rows


def frame(rows, pick):
    recs = []
    for x in rows:
        d = {k.split(".", 1)[1]: v for k, v in pick(x).items()}
        d["cls"] = x["cls"]
        recs.append(d)
    return pd.DataFrame(recs).fillna(0).groupby("cls").mean(numeric_only=True)


def md(df, fmt="%.1f"):
    cols = list(df.columns)
    print("| class | " + " | ".join(cols) + " |")
    print("|---|" + "---:|" * len(cols))
    for idx, row in df.iterrows():
        print("| %s | %s |" % (idx, " | ".join(fmt % v for v in row.values)))


def main(path):
    trials = pd.read_csv(path)
    for col in ("breakdown", "foe_breakdown"):
        if col not in trials.columns:
            sys.exit("%s has no %s column; run a batch with the breakdown build" % (path, col))
    trials = trials[trials.template != trials.foe.str.lstrip("@").str.split("/").str[0]]  # mirrors read both sides as one class
    rows = long_records(trials, "--by-tactic" in sys.argv)

    fights = pd.DataFrame([dict(cls=x["cls"], seconds=x["seconds"], win=str(x["outcome"]).lower().startswith("win")) for x in rows])
    base = fights.groupby("cls").agg(fights=("seconds", "size"), mean_s=("seconds", "mean"), win=("win", "mean"))

    heal = frame(rows, lambda x: {k: v for k, v in x["me"].items() if k.startswith("heal.")})
    heal["total"] = heal.sum(axis=1)
    order = heal.sort_values("total", ascending=False).index
    print("\n## Healing received per fight (hit points actually restored)")
    md(base.join(heal, how="left").fillna(0).loc[order])

    dealt = frame(rows, lambda x: {k: v for k, v in x["them"].items() if k.startswith("dmg.")})
    dealt["total"] = dealt.sum(axis=1)
    print("\n## Damage dealt per fight, by source (the opponent's damage taken)")
    md(dealt.sort_values("total", ascending=False))

    casts = frame(rows, lambda x: {k: v for k, v in x["me"].items() if k.startswith("cast.")})
    casts = casts.loc[:, casts.sum().sort_values(ascending=False).index]
    print("\n## Casts started per fight")
    md(casts, "%.2f")

    budget = []
    for cls, grp in pd.DataFrame(rows).groupby("cls"):
        spent = {}
        for x in grp.me:
            for k, v in x.items():
                if k.startswith("cast."):
                    spent[k[5:]] = spent.get(k[5:], 0) + MANA.get(k[5:], 0) * v
        total = sum(spent.values())
        if total <= 0:
            continue
        d = {"cls": cls, "mana/fight": total / len(grp), "mana/s": total / grp.seconds.sum()}
        for name in ("Poison", "MagicArrow", "Fireball", "Lightning", "MindBlast", "EnergyBolt", "Explosion", "FlameStrike", "GreaterHeal", "Cure"):
            d[name] = 100.0 * spent.get(name, 0) / total
        budget.append(d)
    if budget:
        print("\n## Mana spent per fight, and where it goes (percent of all mana spent)")
        md(pd.DataFrame(budget).set_index("cls").sort_values("mana/fight", ascending=False), "%.1f")

    eff = []
    for cls, grp in pd.DataFrame(rows).groupby("cls"):
        mana = sum(MANA.get(k[5:], 0) * v for x in grp.me for k, v in x.items() if k.startswith("cast.") and k[5:] in DAMAGE_SPELLS)
        dmg = sum(x.get("dmg.spell", 0) for x in grp.them)
        secs = grp.seconds.sum()
        if mana > 0:
            eff.append(dict(cls=cls, damage_spell_mana_per_fight=mana / len(grp), spell_damage_per_fight=dmg / len(grp),
                            damage_per_mana=dmg / mana, spell_dps=dmg / secs))
    if eff:
        print("\n## Realised spell damage per mana spent on damage spells (includes disturbed and resisted casts)")
        md(pd.DataFrame(eff).set_index("cls").sort_values("damage_per_mana", ascending=False), "%.2f")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    main(sys.argv[1])
