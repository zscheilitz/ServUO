"""The weapon catalogue as the live shard resolves it.

Transcribed from the `weapons` control-channel command, not derived from the
class files. Two of the five columns are not in those files at all: a weapon's
layer comes from tiledata for most of the catalogue, and its skill from an
era-dependent property on a base class. Reading the sources reports spears,
staves and every axe as one-handed and the War Axe as a sword, and all of that
is wrong on this shard.

Refresh this whenever the ruleset remaps a weapon's skill or hands.
"""

# weapon: (skill, hands, speed, min damage, max damage)
SPEC = {
    "Katana": ("Swords", 1, 58, 5, 26), "Dagger": ("Swords", 1, 55, 3, 15),
    "Kryss": ("Swords", 1, 53, 3, 28), "Broadsword": ("Swords", 1, 45, 5, 29),
    "Cutlass": ("Swords", 1, 45, 6, 28), "Scimitar": ("Swords", 1, 43, 4, 30),
    "Longsword": ("Swords", 1, 35, 5, 33), "VikingSword": ("Swords", 1, 30, 6, 34),
    "Axe": ("Swords", 2, 37, 6, 33), "ExecutionersAxe": ("Swords", 2, 37, 6, 33),
    "DoubleAxe": ("Swords", 2, 37, 5, 35), "TwoHandedAxe": ("Swords", 2, 30, 5, 39),
    "LargeBattleAxe": ("Swords", 2, 30, 6, 38), "BattleAxe": ("Swords", 2, 30, 6, 38),
    "WarAxe": ("Macing", 1, 40, 9, 27), "WarMace": ("Macing", 1, 32, 10, 30),
    "Maul": ("Macing", 1, 30, 10, 30), "Mace": ("Macing", 1, 30, 8, 32),
    "HammerPick": ("Macing", 1, 30, 6, 33), "WarHammer": ("Macing", 2, 31, 8, 36),
    "QuarterStaff": ("Macing", 2, 48, 8, 28), "BlackStaff": ("Macing", 2, 35, 8, 33),
    "GnarledStaff": ("Macing", 2, 33, 10, 30),
    "ShortSpear": ("Fencing", 2, 50, 4, 32), "Spear": ("Fencing", 2, 46, 2, 36),
    "WarFork": ("Fencing", 1, 45, 4, 32), "Pitchfork": ("Fencing", 2, 45, 4, 16),
    "Bardiche": ("Fencing", 2, 26, 5, 43), "Halberd": ("Fencing", 2, 25, 5, 49),
    "Bow": ("Archery", 2, 20, 9, 41), "Crossbow": ("Archery", 2, 18, 8, 43),
    "HeavyCrossbow": ("Archery", 2, 10, 11, 56),
}
