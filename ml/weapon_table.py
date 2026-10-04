"""Round-robin matrix as a workbook and two CSVs, with the outliers marked.

    python ml/weapon_table.py <summary.csv> [out_dir] [--kind weapon|class] [--name stem]

Works on any upper-triangle-plus-diagonal duel batch: the 32-weapon sweep
(templates w-*) or the gm-* class matrix. --kind picks which rows are read and
whether the ranking sheet carries weapon stats; the default is inferred from the
template names.

Every matrix sheet has margins. The right-hand column is the ROW aggregate --
how that row's weapon or class does against everything, which is what the sheet
is sorted by, best first. The bottom row is the COLUMN aggregate -- how
everything does against that column, so a low number there means the column is
hard to beat. On a reflected round robin the two are mirror images (a column's
aggregate is 1 minus that entry's row aggregate, up to timeouts), which makes
the bottom row a cheap check that the reflection is right.

Two different things get called an outlier, kept apart on purpose:

  An EDGE is a cell far from 0.5 -- the row reliably beats or loses to the
  column. Most edges are boring: everything beats a dagger. Binomial, 2 sigma.

  An UPSET is a cell far from what the two entries' overall strength predicts.
  That is the rock-paper-scissors signal, and it is what a player would exploit.
  Expectation from a Bradley-Terry fit over every decided fight; flagged at
  |z| >= 3, which on a few hundred pairings leaves about one flag by chance.

Timeouts are carried in the counts and left out of every rate: a stalemate is a
statement about sustain, not about which side is better.
"""
import math
import os
import sys

import numpy as np
import pandas as pd
from openpyxl import Workbook
from openpyxl.formatting.rule import ColorScaleRule
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.utils import get_column_letter

UPSET_Z = 3.0
EDGE_Z = 2.0

# Decided fights below which a win-rate cell is shown but de-emphasised. On a
# chassis that heals, many fights end on the clock and a cell can rest on three
# decided fights; a 3-0 reads as a dominant 100 and is nothing of the kind.
THIN_SAMPLE = 10

# Half a win and half a loss added to every pairing before the strength fit. An
# entry that never wins -- the dagger, the pitchfork, gm-turtle -- otherwise has a
# strength of exactly zero and every expectation involving it goes to 0 or 1.
PRIOR = 0.5

args = [a for a in sys.argv[1:] if not a.startswith("--")]
opts = {}
it = iter(sys.argv[1:])
for a in it:
    if a.startswith("--"):
        opts[a[2:]] = next(it, "")

src = args[0]
out_dir = args[1] if len(args) > 1 else os.path.join(os.path.dirname(os.path.abspath(__file__)), "reports")
os.makedirs(out_dir, exist_ok=True)

df = pd.read_csv(src)
kind = opts.get("kind") or ("weapon" if df["template"].str.startswith("w-").any() else "class")
stem = opts.get("name") or ("weapon-vs-weapon" if kind == "weapon" else "class-vs-class")

if kind == "weapon":
    from weapon_spec import SPEC
    df = df[df["template"].str.startswith("w-")]
    strip = "^w-"
else:
    SPEC = {}
    df = df[df["template"].str.startswith("gm-")]
    strip = "^$"

df = df.copy()
df["a"] = df["template"].str.replace(strip, "", regex=True)
df["b"] = (df["foe"].str.replace("^@", "", regex=True).str.split("/").str[0]
           .str.replace(strip, "", regex=True))

# -- reflect the upper triangle into a full square ----------------------------
cells = {}
for _, r in df.iterrows():
    cells[(r["a"], r["b"])] = (int(r["wins"]), int(r["losses"]), int(r["timeouts"]))
    if r["a"] != r["b"]:
        cells[(r["b"], r["a"])] = (int(r["losses"]), int(r["wins"]), int(r["timeouts"]))

names = sorted({a for a, _ in cells} | {b for _, b in cells})
if kind == "weapon":
    missing = [w for w in names if w not in SPEC]
    if missing:
        sys.exit("No spec for: " + ", ".join(missing) + " -- add them to ml/weapon_spec.py")

k = len(names)
ix = {w: i for i, w in enumerate(names)}
W = np.zeros((k, k))
for (a, b), (w, l, t) in cells.items():
    if a != b:
        W[ix[a], ix[b]] = w

# -- Bradley-Terry strength, by Zermelo's iteration --------------------------
Wp = W + PRIOR
np.fill_diagonal(Wp, 0.0)
N = Wp + Wp.T
p = np.ones(k)
for _ in range(10000):
    denom = N / (p[:, None] + p[None, :])
    np.fill_diagonal(denom, 0.0)
    new = Wp.sum(axis=1) / denom.sum(axis=1)
    new /= math.exp(np.log(new).mean())
    if np.abs(new - p).max() < 1e-12:
        p = new
        break
    p = new
E = p[:, None] / (p[:, None] + p[None, :])

# -- per-cell scoring ----------------------------------------------------------
rows = []
for a in names:
    for b in names:
        w, l, t = cells.get((a, b), (0, 0, 0))
        n = w + l
        wr = w / n if n else float("nan")
        mirror = a == b
        exp = 0.5 if mirror else float(E[ix[a], ix[b]])
        edge_z = (w - n / 2) / math.sqrt(n / 4) if n else float("nan")
        e = min(max(exp, 0.02), 0.98)
        upset_z = (w - n * e) / math.sqrt(n * e * (1 - e)) if n >= THIN_SAMPLE and not mirror else float("nan")
        rows.append(dict(
            row=a, col=b, mirror=mirror,
            wins=w, losses=l, timeouts=t, decided=n,
            win_rate=round(wr, 4) if n else None,
            expected=round(exp, 4),
            edge_z=round(edge_z, 2) if n else None,
            upset_z=round(upset_z, 2) if not math.isnan(upset_z) else None,
            edge=(("high" if edge_z > 0 else "low")
                  if n and not mirror and abs(edge_z) >= EDGE_Z else ""),
            upset=(("over" if upset_z > 0 else "under")
                   if not math.isnan(upset_z) and abs(upset_z) >= UPSET_Z else ""),
        ))
long = pd.DataFrame(rows)
cross = long[~long["mirror"]]


def agg(g):
    w, l, t = g["wins"].sum(), g["losses"].sum(), g["timeouts"].sum()
    return pd.Series(dict(wins=w, losses=l, timeouts=t,
                          pooled=w / max(1, w + l),
                          mean_cell=g["win_rate"].mean(),
                          stalemate=t / max(1, w + l + t)))


rank = cross.groupby("row").apply(agg, include_groups=False).sort_values("mean_cell", ascending=False)
order = list(rank.index)
rank["strength"] = [math.log(p[ix[w]]) for w in order]
# How everyone does AGAINST each entry: the column aggregate.
against = cross.groupby("col").apply(agg, include_groups=False).reindex(order)

# -- CSVs ----------------------------------------------------------------------
matrix = long.pivot(index="row", columns="col", values="win_rate").reindex(index=order, columns=order)
matrix["ROW AGGREGATE"] = rank["mean_cell"]
matrix.loc["COLUMN AGGREGATE"] = list(against["mean_cell"]) + [float("nan")]
matrix.to_csv(os.path.join(out_dir, stem + "-winrate.csv"), float_format="%.3f")
(long.assign(_r=long["row"].map(order.index), _c=long["col"].map(order.index))
     .sort_values(["_r", "_c"]).drop(columns=["_r", "_c"])
     .rename(columns={"row": "row_" + kind, "col": "col_" + kind})
     .to_csv(os.path.join(out_dir, stem + "-cells.csv"), index=False))

# -- workbook ------------------------------------------------------------------
THIN = Side(style="thin", color="D0D0D0")
THICK = Side(style="thick", color="000000")
MED = Side(style="medium", color="000000")
GRID = Border(left=THIN, right=THIN, top=THIN, bottom=THIN)
BOXED = Border(left=THICK, right=THICK, top=THICK, bottom=THICK)
HEAD = Font(bold=True)
MIRROR = PatternFill("solid", fgColor="BFBFBF")
MARGIN = PatternFill("solid", fgColor="F2F2F2")
QUIET = Font(color="9A9A9A")
LOUD = Font(bold=True)
CENTER = Alignment(horizontal="center", vertical="center")
LABEL = "weapon" if kind == "weapon" else "class"

n_by_cell = {(r.row, r.col): r for r in long.itertuples()}
mirrors = long[long["mirror"] & (long["decided"] >= THIN_SAMPLE)]
per_cell = int(df[["wins", "losses", "timeouts"]].sum(axis=1).mode().iloc[0])
K = len(order)
AGG_COL = K + 2      # right-hand margin column
AGG_ROW = K + 4      # bottom margin row


def header(ws, title, cell_width=5.4):
    ws["A1"] = title
    ws["A1"].font = Font(bold=True, size=13)
    for j, w in enumerate(order):
        c = ws.cell(row=3, column=j + 2, value=w)
        c.font = HEAD
        c.alignment = Alignment(text_rotation=90, horizontal="center", vertical="bottom")
    for i, w in enumerate(order):
        ws.cell(row=i + 4, column=1, value=w).font = HEAD
    ws.column_dimensions["A"].width = 18
    for j in range(K):
        ws.column_dimensions[get_column_letter(j + 2)].width = cell_width
    ws.row_dimensions[3].height = 105
    ws.freeze_panes = "B4"


def margins(ws, row_values, col_values, title_row, title_col, fmt="0", scale=100):
    """Row aggregate down the right edge, column aggregate along the bottom."""
    c = ws.cell(row=3, column=AGG_COL, value=title_row)
    c.font = HEAD
    c.alignment = Alignment(text_rotation=90, horizontal="center", vertical="bottom", wrap_text=True)
    ws.column_dimensions[get_column_letter(AGG_COL)].width = 7
    for i, v in enumerate(row_values):
        c = ws.cell(row=i + 4, column=AGG_COL, value=None if v is None or pd.isna(v) else round(v * scale, 1))
        c.number_format = fmt
        c.font = HEAD
        c.fill = MARGIN
        c.alignment = CENTER
        c.border = Border(left=MED, right=THIN, top=THIN, bottom=THIN)
    ws.cell(row=AGG_ROW, column=1, value=title_col).font = HEAD
    for j, v in enumerate(col_values):
        c = ws.cell(row=AGG_ROW, column=j + 2, value=None if v is None or pd.isna(v) else round(v * scale, 1))
        c.number_format = fmt
        c.font = HEAD
        c.fill = MARGIN
        c.alignment = CENTER
        c.border = Border(top=MED, left=THIN, right=THIN, bottom=THIN)


def grid_ref():
    return "B4:%s%d" % (get_column_letter(K + 1), K + 3)


def margin_refs():
    return ("%s4:%s%d" % (get_column_letter(AGG_COL), get_column_letter(AGG_COL), K + 3),
            "B%d:%s%d" % (AGG_ROW, get_column_letter(K + 1), AGG_ROW))


def red_green(ws, ref):
    ws.conditional_formatting.add(ref, ColorScaleRule(
        start_type="num", start_value=0, start_color="E8615A",
        mid_type="num", mid_value=50, mid_color="FFFFFF",
        end_type="num", end_value=100, end_color="4FAE6A"))


wb = Workbook()

# Win rate
ws = wb.active
ws.title = "Win rate"
header(ws, "Decided win rate, row %s against column %s (%d fights per cell), best first" % (LABEL, LABEL, per_cell))
ws["A2"] = ("Red loses, green wins. Bold = an edge at 2 sigma; grey = inside noise; italic grey = fewer than %d "
            "decided fights. Black box = an UPSET, 3+ sigma from what overall strength predicts. Right margin: "
            "the row's mean win rate. Bottom margin: everyone's mean win rate AGAINST that column." % THIN_SAMPLE)
for i, a in enumerate(order):
    for j, b in enumerate(order):
        r = n_by_cell[(a, b)]
        c = ws.cell(row=i + 4, column=j + 2)
        c.alignment = CENTER
        c.border = GRID
        if r.mirror:
            c.value = round(r.win_rate * 100) if r.decided else None
            c.fill = MIRROR
            continue
        if not r.decided:
            c.value = "-"
            continue
        c.value = round(r.win_rate * 100)
        c.number_format = "0"
        c.font = LOUD if r.edge else QUIET
        if r.decided < THIN_SAMPLE:
            c.font = Font(italic=True, color="9A9A9A")
        if r.upset:
            c.border = BOXED
red_green(ws, grid_ref())
margins(ws, list(rank["mean_cell"]), list(against["mean_cell"]), "ROW AGGREGATE", "COLUMN AGGREGATE")
for ref in margin_refs():
    red_green(ws, ref)

# Stalemate
ws = wb.create_sheet("Stalemate")
header(ws, "Share of fights that ended on the clock, row %s against column %s" % (LABEL, LABEL))
ws["A2"] = ("Win rates exclude these fights. Where this is high the Win rate cell rests on few decided "
            "fights. Margins: the row's and the column's overall stalemate share.")
for i, a in enumerate(order):
    for j, b in enumerate(order):
        r = n_by_cell[(a, b)]
        total = r.wins + r.losses + r.timeouts
        c = ws.cell(row=i + 4, column=j + 2)
        c.alignment = CENTER
        c.border = GRID
        c.value = round(100 * r.timeouts / total) if total else None
        c.number_format = "0"
        if r.mirror:
            c.fill = MIRROR
purple = ColorScaleRule(start_type="num", start_value=0, start_color="FFFFFF",
                        end_type="num", end_value=100, end_color="8E7CC3")
ws.conditional_formatting.add(grid_ref(), purple)
margins(ws, list(rank["stalemate"]), list(against["stalemate"]), "ROW STALEMATE", "COLUMN STALEMATE")

# Upsets
ws = wb.create_sheet("Upsets")
header(ws, "Upset z: how far each cell sits from the Bradley-Terry expectation")
ws["A2"] = ("Orange = the row does better against this column than its overall strength says; "
            "blue = worse. Boxed = |z| >= %.0f. Margins: the row's and column's Bradley-Terry strength (log)." % UPSET_Z)
for i, a in enumerate(order):
    for j, b in enumerate(order):
        r = n_by_cell[(a, b)]
        c = ws.cell(row=i + 4, column=j + 2)
        c.alignment = CENTER
        c.border = GRID
        if r.mirror:
            c.fill = MIRROR
            continue
        if r.upset_z is None or (isinstance(r.upset_z, float) and math.isnan(r.upset_z)):
            c.value = "-"
            continue
        c.value = r.upset_z
        c.number_format = "0.0"
        if r.upset:
            c.border = BOXED
            c.font = LOUD
ws.conditional_formatting.add(grid_ref(), ColorScaleRule(
    start_type="num", start_value=-4, start_color="5B8FD6",
    mid_type="num", mid_value=0, mid_color="FFFFFF",
    end_type="num", end_value=4, end_color="F0A040"))
margins(ws, list(rank["strength"]), list(rank["strength"]), "STRENGTH", "STRENGTH", fmt="0.00", scale=1)

# W-L-T
ws = wb.create_sheet("W-L-T")
header(ws, "Wins-losses-timeouts, from the row's side", cell_width=8)
for i, a in enumerate(order):
    for j, b in enumerate(order):
        r = n_by_cell[(a, b)]
        c = ws.cell(row=i + 4, column=j + 2, value="%d-%d-%d" % (r.wins, r.losses, r.timeouts))
        c.alignment = CENTER
        c.border = GRID
        c.font = Font(size=8)
        if r.mirror:
            c.fill = MIRROR
c = ws.cell(row=3, column=AGG_COL, value="ROW TOTAL")
c.font = HEAD
c.alignment = Alignment(text_rotation=90, horizontal="center", vertical="bottom")
ws.column_dimensions[get_column_letter(AGG_COL)].width = 11
ws.cell(row=AGG_ROW, column=1, value="AGAINST COLUMN").font = HEAD
for i, w in enumerate(order):
    r = rank.loc[w]
    c = ws.cell(row=i + 4, column=AGG_COL, value="%d-%d-%d" % (r["wins"], r["losses"], r["timeouts"]))
    c.font = Font(size=8, bold=True)
    c.fill = MARGIN
    g = against.loc[w]
    c = ws.cell(row=AGG_ROW, column=i + 2, value="%d-%d-%d" % (g["wins"], g["losses"], g["timeouts"]))
    c.font = Font(size=8, bold=True)
    c.fill = MARGIN
    c.alignment = Alignment(text_rotation=90)

# Outliers
ws = wb.create_sheet("Outliers")
ws["A1"] = "Every upset, strongest first"
ws["A1"].font = Font(bold=True, size=13)
pairs = len(cross) // 2
ws["A2"] = ("An upset is a matchup that does not follow from overall strength -- a counter. About %.1f of "
            "these are expected by chance across %d pairings at |z| >= %.0f." % (0.0027 * pairs, pairs, UPSET_Z))
cols = ["row", "col", "wins", "losses", "timeouts", "win_rate", "expected", "upset_z", "upset"]
for j, h in enumerate(cols):
    ws.cell(row=4, column=j + 1, value=h).font = HEAD
ups = cross[cross["upset"] != ""].copy()
ups["abs"] = ups["upset_z"].abs()
ups = ups.sort_values("abs", ascending=False)
seen = set()
row = 5
for r in ups.itertuples():
    key = frozenset((r.row, r.col))
    if key in seen:
        continue
    seen.add(key)
    # Always print the pairing from the side that did better than predicted.
    if r.upset_z < 0:
        r = n_by_cell[(r.col, r.row)]
    for j, h in enumerate(cols):
        c = ws.cell(row=row, column=j + 1, value=getattr(r, h))
        if h in ("win_rate", "expected"):
            c.number_format = "0%"
    row += 1
if row == 5:
    ws.cell(row=5, column=1, value="(none at this threshold)")
for j, wdt in enumerate([18, 18, 7, 7, 9, 9, 9, 9, 8]):
    ws.column_dimensions[get_column_letter(j + 1)].width = wdt

ws.cell(row=row + 2, column=1, value="Strongest edges").font = Font(bold=True, size=13)
row += 3
for j, h in enumerate(["row", "col", "wins", "losses", "timeouts", "win_rate", "edge_z"]):
    ws.cell(row=row, column=j + 1, value=h).font = HEAD
row += 1
edges = cross[cross["edge"] == "high"].sort_values(["edge_z", "win_rate"], ascending=False)
for r in edges.head(40).itertuples():
    for j, v in enumerate([r.row, r.col, r.wins, r.losses, r.timeouts, r.win_rate, r.edge_z]):
        c = ws.cell(row=row, column=j + 1, value=v)
        if j == 5:
            c.number_format = "0%"
    row += 1

# Ranking
ws = wb.create_sheet("Ranking")
ws["A1"] = "Strongest first"
ws["A1"].font = Font(bold=True, size=13)
heads = ["rank", LABEL]
if kind == "weapon":
    heads += ["skill", "hands", "speed", "damage"]
heads += ["mean win rate", "win rate against it", "pooled win rate", "BT strength (log)", "stalemate", "W", "L", "T"]
for j, h in enumerate(heads):
    ws.cell(row=3, column=j + 1, value=h).font = HEAD
for i, w in enumerate(order):
    r = rank.loc[w]
    vals = [i + 1, w]
    if kind == "weapon":
        skill, hands, spd, mn, mx = SPEC[w]
        vals += [skill, hands, spd, "%d-%d" % (mn, mx)]
    vals += [r["mean_cell"], against.loc[w]["mean_cell"], r["pooled"], round(r["strength"], 2),
             r["stalemate"], int(r["wins"]), int(r["losses"]), int(r["timeouts"])]
    for j, v in enumerate(vals):
        c = ws.cell(row=i + 4, column=j + 1, value=v)
        if heads[j] in ("mean win rate", "win rate against it", "pooled win rate", "stalemate"):
            c.number_format = "0.0%"
mw = get_column_letter(heads.index("mean win rate") + 1)
ws.conditional_formatting.add("%s4:%s%d" % (mw, mw, K + 3), ColorScaleRule(
    start_type="min", start_color="E8615A", mid_type="num", mid_value=0.5, mid_color="FFFFFF",
    end_type="max", end_color="4FAE6A"))
for j in range(len(heads)):
    ws.column_dimensions[get_column_letter(j + 1)].width = 18 if j == 1 else 12
ws.freeze_panes = "C4"

# Method
ws = wb.create_sheet("Method")
notes = [
    "Source: " + os.path.basename(src),
    "%d fights per cell; the upper triangle was run and reflected, so row X column Y is the same fights as "
    "row Y column X seen from the other side." % per_cell,
    "Win rate = wins / (wins + losses). Timeouts are counted but excluded from every rate.",
    "Sort order on every sheet: row aggregate (mean cell win rate), best first.",
    "Row aggregate: the row's mean win rate across every other column. Column aggregate: every other row's "
    "mean win rate against that column -- low means hard to beat.",
    "Calibration: %d mirror cells with %d+ decided fights, mean %.3f against a true 0.5, max deviation %.3f."
    % (len(mirrors), THIN_SAMPLE, mirrors["win_rate"].mean(), (mirrors["win_rate"] - 0.5).abs().max()),
    "Edge: |binomial z against 0.5| >= %.0f. Bold on the Win rate sheet." % EDGE_Z,
    "Upset: |z| >= %.0f against a Bradley-Terry expectation fitted to every decided fight, prior %.1f win and "
    "%.1f loss per pairing. Boxed on the matrix sheets." % (UPSET_Z, PRIOR, PRIOR),
]
for i, line in enumerate(notes):
    ws.cell(row=i + 1, column=1, value=line)
ws.column_dimensions["A"].width = 140

xlsx = os.path.join(out_dir, stem + ".xlsx")
wb.save(xlsx)

print("wrote", xlsx)
print("%d %ss, %d calibration mirrors (mean %.3f), %d upsets at |z| >= %.0f, %d high edges at 2 sigma"
      % (k, LABEL, len(mirrors), mirrors["win_rate"].mean(), len(seen), UPSET_Z, len(edges)))
for key in seen:
    a, b = tuple(key) if len(key) == 2 else (next(iter(key)),) * 2
    r = n_by_cell[(a, b)]
    if r.upset_z < 0:
        r = n_by_cell[(b, a)]
    print("  %-16s beats %-16s %3.0f%%, strength predicts %3.0f%%  (z %+.1f)"
          % (r.row, r.col, r.win_rate * 100, r.expected * 100, r.upset_z))
