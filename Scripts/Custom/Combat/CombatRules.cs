namespace Server.Custom.Combat
{
    /// <summary>
    /// Combat rules the game reads at the point of damage, from Config/Combat.cfg.
    /// Every default is stock; a key exists so a rule can be measured off and on
    /// without an edit.
    /// </summary>
    public static class CombatRules
    {
        /// <summary>
        /// Before AoS, stock halves a weapon hit whenever the defender is a player or
        /// the attacker is not one (BaseWeapon.ComputeDamage), which is the publish
        /// notes' rule for the era's PvP. The shard the combat policy was trained on
        /// runs without it, and under it a grandmaster melee duel in a crafted suit
        /// does not resolve inside the lab's clock: 399 of 400 scripted halberd duels
        /// timed out on this branch with the rule on. Off reproduces that shard's
        /// bars; on is the era.
        /// </summary>
        public static bool PreAosPlayerDamageHalved { get; set; }

        /// <summary>
        /// The anatomy damage bonus (1% per 5 points before AoS, +10% at grandmaster
        /// from UOTD) and the lumberjacking bonus on axes (1% per 4 points before
        /// UOTD, per 5 from it, +10% at grandmaster). Both are the era's; the shard
        /// the policy was trained on removed them (additive bonuses on an uncapped
        /// roll), so its bars assume them off.
        /// </summary>
        public static bool AnatomyDamageBonus { get; set; }
        public static bool LumberjackDamageBonus { get; set; }

        public static void Configure()
        {
            PreAosPlayerDamageHalved = Config.Get("Combat.PreAosPlayerDamageHalved", true);
            AnatomyDamageBonus = Config.Get("Combat.AnatomyDamageBonus", true);
            LumberjackDamageBonus = Config.Get("Combat.LumberjackDamageBonus", true);
        }
    }
}
