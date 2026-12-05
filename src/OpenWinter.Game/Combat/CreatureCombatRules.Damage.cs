using OpenWinter.Game.Objects;
using OpenWinter.Game.Rules;
using OpenWinter.Game.Scripting;

namespace OpenWinter.Game.Combat;

/// <summary>Damage of a hit.</summary>
public sealed partial class CreatureCombatRules
{
    /// <summary>
    /// Damage of a hit by DAMAGE_TYPE_*. The weapon's dice, Strength, enhancement, specialisation, Power Attack,
    /// favoured enemy, the weapon's (or ammunition's, or gloves') damage properties (under the tabletop rules only
    /// their fixed amounts; their dice once) and damage effects are rolled once per critical multiplier; sneak attack, massive criticals, overwhelming critical, Bane of Enemies and
    /// Dirty Fighting are not multiplied. Penalties come off last and a hit always deals at least 1.
    /// <summary>
    /// 调试用：这一击伤害的分项说明（力量/附魔/专精/猛力攻击/宿敌/破邪斩/其余）。
    /// 只在选项「Damage breakdown」打开时进战斗日志，默认不输出。
    /// </summary>
    public string Breakdown(AttackContext a, DamageRoll d)
    {
        // 只列真正生效的来源（零值的项根本不会进 Sources），按「名称 数值」相加
        if (d.Sources.Count == 0) return "";
        return string.Join(" + ", d.Sources.Where(x => x.Amount != 0).Select(x => $"{x.Label} {x.Amount}")) + $" = {d.Total}";
    }

    /// </summary>
    public DamageRoll Damage(AttackContext a, bool critical)
    {
        var c = a.Attacker;
        var s = ForkWeaponEnds.Of(a, Stats(a.Weapon));
        var d = new DamageRoll();
        if (a.Thrown && a.Weapon != null && NetWeapon.IsNet(_w, a.Weapon.BaseItem)) return d;   // a net only entangles
        if (KensaiRules.HarmsNothing(a)) return d;                // brilliant energy against undead, constructs, objects
        int mult = AlagharRules.Multiplier(a, (critical ? Math.Max(1, Critical(a).Multiplier) : 1) + ForkFlight.DiveExtra(a) + (a.ViciousStrike ? 1 : 0));
        int baseType = PhysicalType(a, s);
        var source = DamageSource(a);

        // A launcher's enhancement doesn't add damage (only damage power); melee and thrown weapons' does.
        int perRoll = StrengthDamage(a, s) + (a.Ranged && !a.Thrown ? 0 : Math.Max(0, Enhancement(a))) + SpecializationDamage(c, s)
            + ModeDamage(a) + FavoredEnemyDamage(a) + EnchantArrow(a) + SmiteDamage(a)
            + (IsCriticalImmune(a) ? 0 : ForkClassRules.FoeDamageBonus(_w, c, a.Target, a.Ranged, a.Distance)) + a.Insight + ForkBonuses.ToDamage(_w, c, a) + a.ExtraDamage + ForkClassRules.ConsecratedPenalty(_w, c)
            + DervishRules.DanceBonus(_w, a, s) + ForkRaceWords.DamageBonus(_w, this, a, s) + KensaiRules.LauncherDamage(a, Enhancement(a))
            + SoulbowRules.ArrowDamage(a, Enhancement(a), StrengthDamage(a, s))
            + HunterOfTheDeadRules.SmiteDamage(a) + Prc35Rules.SniperDamage(a) + AntiPaladinRules.Slaughter(a) + SavantForm.Mastery(a)
            + ManAtArmsRules.Prowess(a) + ManAtArmsRules.FocusedStrike(a, PowerAttackPenalty(a));
        if (a.Ranged && Has(c, CombatK.FeatPointBlankShot) && a.Distance <= RF("POINT_BLANK_SHOT_MAX_RANGE", 5f))
            perRoll += RI("POINT_BLANK_SHOT_DAMAGE_BONUS", 1);

        // 分项明细（调试用）：具名记录，零值不记
        void AddSource(string label, int amount) { if (amount != 0) d.Sources.Add((label, amount)); }
        int strPart = StrengthDamage(a, s);
        int enhPart = a.Ranged && !a.Thrown ? 0 : Math.Max(0, Enhancement(a));
        int specPart = SpecializationDamage(c, s);
        int modePart = ModeDamage(a);
        int favPart = FavoredEnemyDamage(a);
        int smitePart = SmiteDamage(a);
        AddSource("力量", strPart);
        AddSource("附魔", enhPart);
        AddSource("武器专精", specPart);
        AddSource("猛力攻击", modePart);
        AddSource("宿敌", favPart);
        AddSource("破邪斩", smitePart);
        AddSource("洞察", a.Insight);
        int namedFlat = strPart + enhPart + specPart + modePart + favPart + EnchantArrow(a) + smitePart + a.Insight + a.ExtraDamage;
        int itemSum = 0;
        int bonusTotal = 0;
        bool pnp = ForkClassRules.Pnp(_w);
        for (int m = 0; m < mult; m++)
        {
            d.Add(baseType, DifficultyDice(a, s) + perRoll);
            // Tabletop rules (DMG p.224): a property's extra dice (flaming's 1d6) are rolled once, not per multiplier;
            // its flat amounts still multiply. The classic rules roll them all again, as the original does.
            bool flatOnly = pnp && m > 0;
            foreach (var (type, amount) in ItemDamageBonuses(source, a, baseType, flatOnly)) { d.Add(type, amount); itemSum += amount; }
            if (KensaiRules.Launcher(a) is { } launcher)
                foreach (var (type, amount) in ItemDamageBonuses(launcher, a, baseType, flatOnly)) d.Add(type, amount);
            if (SoulbowRules.IsShot(a))
                foreach (var (type, amount) in ItemDamageBonuses(a.Weapon, a, baseType, flatOnly)) d.Add(type, amount);
            bonusTotal += EffectDamage(a, d, baseType, _w.Limits.DamageBonus - bonusTotal);
        }

        // Not multiplied.
        if (critical)
        {
            foreach (var p in Props(a, WeaponItem(a)))
                if (p.Type == CombatK.IpMassiveCriticals) d.Add(baseType, RollDamageCost(a.Dice, p.CostTableValue));
            SoulbowRules.BurstDamage(a, d);
            SoulknifeRules.BurstDamage(a, d);
            if (HasWeaponFeat(c, s, WeaponFeat.OverwhelmingCritical)) d.Add(baseType, a.Dice.Roll(Math.Max(1, mult - 1), 6));
        }
        ForkPsiSenses.AddStrike(a, d, critical, critical ? Critical(a).Multiplier : 1);   // 接口 175: an energized natural weapon
        if (Has(c, CombatK.FeatEpicBaneOfEnemies) && FavoredEnemy(c, a.Target))
            d.Add(baseType, a.Dice.Roll(RI("EPIC_BANE_OF_ENEMIES_DAMAGE_DICE", 2), RI("EPIC_BANE_OF_ENEMIES_DAMAGE_DIE", 6)));
        if (DirtyFightingActive(c)) d.Add(baseType, a.Dice.Roll(1, RI("DIRTY_FIGHTING_BONUS_DICE", 4)));
        SneakAttack(a, d, baseType);
        SoulknifeRules.StrikeDamage(a, d);
        if (a.Mighty > 0) d.Add(baseType, a.Dice.Roll(a.Mighty, 6));
        if (a.ExtraDice != null) foreach (var (count, die) in a.ExtraDice) d.Add(baseType, a.Dice.Roll(count, die));
        if (a.ExtraFlat > 0) d.Add(baseType, a.ExtraFlat);
        if (ForkRaceWords.ExtraDice(_w, this, a) is > 0 and var wordDice) d.Add(baseType, a.Dice.Roll(wordDice, 6));
        if (OccultSlayerRules.BondStrikes(_w, a)) d.Add(baseType, a.Dice.Roll(1, 6));
        KensaiRules.ExtraDamage(a, d, baseType, critical, critical ? Math.Max(1, Critical(a).Multiplier) : 1);

        // 分项：武器骰、装备伤害、效果伤害（都在上面的循环里累计），剩下的归「其它」
        int weaponDice = d.Total - namedFlat * mult - itemSum - bonusTotal;
        AddSource("武器骰", weaponDice);
        AddSource("装备伤害", itemSum);
        AddSource("效果伤害", bonusTotal);

        // Penalties.
        int penalty = 0;
        foreach (var p in Props(a, source)) if (p.Type == CombatK.IpDecreasedDamage) penalty += Math.Abs(Value(p));
        Reduce(d, baseType, penalty);
        foreach (var e in c.Effects)
            if (e.Type == CombatK.EffectDamageDecrease && EffectQueries.AppliesVersus(e, a.Target))
                Reduce(d, e.Ints[1] == CombatK.DamageBaseWeapon || e.Ints[1] == 0 ? baseType : e.Ints[1], Math.Max(0, e.Ints[0]));

        foreach (var k in d.ByType.Where(kv => kv.Value <= 0).Select(kv => kv.Key).ToList()) d.ByType.Remove(k);
        if (d.Total <= 0) { d.ByType.Clear(); d.ByType[baseType] = 1; }
        foreach (var k in d.Unresisted.Keys.ToList()) d.Unresisted[k] = Math.Min(d.Unresisted[k], d.ByType.GetValueOrDefault(k));
        d.Power = DamagePower(a, s);
        d.Traits = ForkReduction.Traits(_w, this, a, s);
        return d;
    }

    static void Reduce(DamageRoll d, int type, int amount)
    {
        if (amount <= 0) return;
        if (d.ByType.TryGetValue(type, out int have)) { int take = Math.Min(have, amount); d.ByType[type] = have - take; amount -= take; }
        // Whatever is left comes off the physical damage.
        foreach (var k in d.ByType.Keys.Where(k => (k & CombatK.PhysicalDamage) != 0).ToList())
        {
            if (amount <= 0) break;
            int take = Math.Min(d.ByType[k], amount);
            d.ByType[k] -= take;
            amount -= take;
        }
    }

    /// <summary>
    /// The physical type a hit deals. Weapons with two types (WeaponType 4 and 5) and Extra Melee/Ranged Damage
    /// Type properties use whichever the target resists least.
    /// </summary>
    public int PhysicalType(AttackContext a, WeaponStats s)
    {
        int bits = WeaponDamageBits(s);
        foreach (var p in Props(a, a.Weapon))
            if ((p.Type == CombatK.IpExtraMeleeDamageType && !a.Ranged) || (p.Type == CombatK.IpExtraRangedDamageType && a.Ranged))
                bits |= p.SubType switch { 0 => CombatK.DamageBludgeoning, 1 => CombatK.DamagePiercing, 2 => CombatK.DamageSlashing, _ => 0 };
        int best = 0, bestScore = int.MaxValue;
        foreach (int t in new[] { CombatK.DamageBludgeoning, CombatK.DamagePiercing, CombatK.DamageSlashing })
        {
            if ((bits & t) == 0) continue;
            int score = Resistance(a.Target, t, a.Attacker);
            if (score < bestScore) { best = t; bestScore = score; }
        }
        return best == 0 ? CombatK.DamageBludgeoning : best;
    }

    /// <summary>How much a target resists a damage type (immunity percent, then resistance), to pick between a weapon's types.</summary>
    int Resistance(GameObject target, int type, GameObject attacker)
    {
        var k = EffectConstants.Of(_w);
        int pct = ItemPropertyRules.ItemDamageImmunity(_w, target, type);
        foreach (var e in EffectQueries.Active(target, k.DamageImmunityIncrease, attacker)) if ((e.Ints[0] & type) != 0) pct += e.Ints[1];
        foreach (var e in EffectQueries.Active(target, k.DamageImmunityDecrease, attacker)) if ((e.Ints[0] & type) != 0) pct -= e.Ints[1];
        int resist = ItemPropertyRules.ItemDamageResistance(_w, target, type);
        foreach (var e in EffectQueries.Active(target, k.DamageResistance, attacker)) if ((e.Ints[0] & type) != 0) resist = Math.Max(resist, e.Ints[1]);
        return pct * 1000 + resist;
    }

    /// <summary>The item whose damage properties a hit uses: the ammunition for launchers, else the weapon (gloves when unarmed).</summary>
    public Item? DamageSource(AttackContext a) => a.Ranged && !a.Thrown ? a.Ammo : WeaponItem(a);

    /// <summary>
    /// The weapon's dice as the game difficulty has them (<see cref="Difficulty.ScaleWeaponDice"/>): rolled, then topped
    /// up when a player hits a creature that isn't one, or cut or raised when such a creature hits a player, by the
    /// diffsettings.2da percentages; nothing else of the hit changes (visual scene diffscale, docs/DIFFICULTY.md).
    /// </summary>
    int DifficultyDice(AttackContext a, WeaponStats s)
    {
        var (count, die) = WeaponDiceOf(a, s);
        int roll = a.Dice.Roll(count, die);
        return Difficulty.ScaleWeaponDice(_w, a.Attacker, a.Target, roll, count * die, a.Dice);
    }

    /// <summary>Base dice: the weapon's (baseitems NumDice/DieToRoll), Monster Damage on creature weapons, monk or plain unarmed damage.</summary>
    public int WeaponDice(AttackContext a, WeaponStats s)
    {
        var (count, die) = WeaponDiceOf(a, s);
        return a.Dice.Roll(count, die);
    }

    /// <summary>How many dice of what size a hit rolls for the weapon.</summary>
    public (int Count, int Die) WeaponDiceOf(AttackContext a, WeaponStats s)
    {
        var (count, die) = OwnWeaponDiceOf(a, s);
        return a.Attacker.SizeShift == 0 ? (count, die) : ForkSizeChange.Dice(count, die, a.Attacker.SizeShift);
    }

    /// <summary>Creature local string such as 1d8: the dice of its unarmed strike, in place of the usual or the monk's (a size change still moves them).</summary>
    public const string UnarmedDiceLocal = "OW_UNARMED_DICE";

    (int Count, int Die) OwnWeaponDiceOf(AttackContext a, WeaponStats s)
    {
        var c = a.Attacker;
        if (s.Unarmed)
        {
            if (c.Locals.Strings.GetValueOrDefault(UnarmedDiceLocal) is { Length: > 0 } cell && ForkAging.Dice(cell) is { } given) return (given.Count, given.Faces);
            bool small = c.WieldSize <= 2;
            int monk = CreatureRules.ClassLevel(c, NwRules.ClassMonk);
            if (monk > 0)
            {
                string[] tiers = { "ZERO", "ONE", "TWO", "THREE", "FOUR" };
                int tier = 0;
                if (monk >= RI("MONK_DAMAGE_TIER_FOUR_THRESHHOLD", 16)) tier = 4;
                else if (monk >= RI("MONK_DAMAGE_TIER_THREE_THRESHHOLD", 12)) tier = 3;
                else if (monk >= RI("MONK_DAMAGE_TIER_TWO_THRESHHOLD", 8)) tier = 2;
                else if (monk >= RI("MONK_DAMAGE_TIER_ONE_THRESHHOLD", 4)) tier = 1;
                int[] dieDefault = small ? new[] { 4, 6, 8, 10, 6 } : new[] { 6, 8, 10, 12, 20 };
                int[] diceDefault = small ? new[] { 1, 1, 1, 1, 2 } : new[] { 1, 1, 1, 1, 1 };
                int die = RI($"MONK_DAMAGE_TIER_{tiers[tier]}_{(small ? "S" : "")}DAMAGE_DIE", dieDefault[tier]);
                int dice = small ? RI($"MONK_DAMAGE_TIER_{tiers[tier]}_SDAMAGE_DICE", diceDefault[tier]) : RI("MONK_DAMAGE_TIER_DICE", 1);
                return BrawlerRules.Better(_w, c, (dice, die));
            }
            return BrawlerRules.Better(_w, c, (RI("UNARMED_DAMAGE_DICE", 1), small ? RI("UNARMED_SDAMAGE_DIE", 2) : RI("UNARMED_DAMAGE_DIE", 3)));
        }
        if (s.Creature)
        {
            int best = 0;
            ItemProperty? pick = null;
            foreach (var p in Props(a.Weapon))
            {
                if (p.Type != CombatK.IpMonsterDamage) continue;
                var t = _w.Resources.TwoDA("iprp_monstcost");
                int avg = t.GetInt(p.CostTableValue, "NumDice") * (t.GetInt(p.CostTableValue, "Die") + 1);
                if (avg > best) { best = avg; pick = p; }
            }
            if (pick != null)
            {
                var t = _w.Resources.TwoDA("iprp_monstcost");
                return (t.GetInt(pick.CostTableValue, "NumDice"), t.GetInt(pick.CostTableValue, "Die"));
            }
        }
        if (s.Wield == ForkShieldBash.WieldShield && s.NumDice == 1) return ForkShieldBash.Dice(s.Die, c.Size);
        return (s.NumDice, s.Die);
    }

    /// <summary>
    /// Strength to damage: full, 1.5x two-handed, half off-hand; thrown weapons full; launchers only up to their Mighty
    /// rating, though bows and slings take a Strength penalty in full (crossbows don't). A melee weapon given
    /// one-and-a-half Strength adds half the bonus again, two-handed too (parity suite nwnx_weapon).
    /// </summary>
    public int StrengthDamage(AttackContext a, WeaponStats s)
    {
        int str = BaseStrengthDamage(a, s);
        if (!a.Ranged && !a.OffHand && a.Weapon != null && OneHalfStrength(a.Weapon))
        {
            int mod = Mod(a.Attacker, NwRules.AbilityStr);
            if (mod > 0) str += mod / 2;
        }
        return str;
    }

    /// <summary>The item has the one-and-a-half Strength flag (kept with the object, or saved with the item).</summary>
    public bool OneHalfStrength(Item item) => Overrides.OneHalfStrength.Contains(item.Id) || item.Template.GetInt(OneHalfStrengthField) != 0;

    /// <summary>The item field that carries a saved one-and-a-half Strength flag.</summary>
    public const string OneHalfStrengthField = "NWNX_WEAPON_ONEHALFSTR";

    int BaseStrengthDamage(AttackContext a, WeaponStats s)
    {
        var c = a.Attacker;
        int str = StrMod(a);
        if (a.Ranged)
        {
            if (a.Thrown) return str;
            if (str < 0) return s.IsCrossbow ? 0 : str;
            int mighty = 0;
            foreach (var p in Props(a, a.Weapon)) if (p.Type == CombatK.IpMighty) mighty = Math.Max(mighty, Value(p));
            return Math.Min(str, mighty + Prc35Rules.BloodBow(a));
        }
        if (NaturalWeapons.Strength(a.Weapon, str) is { } natural) return natural;
        if (str <= 0) return str;
        if (a.OffHand) return str / 2;
        if (!s.Unarmed && !s.Creature && a.Weapon != null && Weapons(c) is var (_, offHand, _) && ForkClassRules.UncannyBlow(_w, c, a.Weapon, offHand)) return str * 2;
        if (SoulknifeRules.TwoHanded(_w, c, a.Weapon) is { } blade) return blade ? str * 3 / 2 : str;   // a mind blade is its wielder's size
        if (!s.Unarmed && !s.Creature && !s.IsDouble && TwoHandedWeapons.NeedsBothHands(_w, s.BaseItem, c.WieldSize, TwoHandedWeapons.UsesMonkeyGrip(_w, c))) return str * 3 / 2;
        return str;
    }

    int SpecializationDamage(Creature c, WeaponStats s)
    {
        int b = 0;
        if (HasWeaponFeat(c, s, WeaponFeat.Specialization)) b += RI("WEAPON_SPECIALIZATION_BONUS", 2);
        if (HasWeaponFeat(c, s, WeaponFeat.EpicSpecialization)) b += RI("EPIC_WEAPON_SPECIALIZATION_BONUS", 4);
        if (HasWeaponFeat(c, s, WeaponFeat.GreaterSpecialization)) b += Overrides.GreaterSpecializationDamageBonus;
        return b;
    }

    /// <summary>baseitems.2da WeaponWield：1 = 单手，2 = 轻型。</summary>
    const int WieldOneHandedItem = 1, WieldLightItem = 2;

    /// <summary>轻型武器：D&amp;D 3.5 的猛力攻击对它不加伤害。</summary>
    bool IsLightWeapon(WeaponStats s) =>
        !s.Unarmed && !s.Creature && s.Wield == WieldLightItem;

    /// <summary>
    /// 是否「双手持用」：双手武器 / 双头武器 / 比体型大的武器，
    /// 或者单手武器而另一手空着（两用武器两手握，-1 也换 +2）。
    /// </summary>
    bool UsesTwoHands(Creature c, WeaponStats s)
    {
        if (s.Unarmed || s.Creature) return false;
        if (TwoHandedWeapons.NeedsBothHands(_w, s.BaseItem, c.WieldSize, TwoHandedWeapons.UsesMonkeyGrip(_w, c))) return true;
        if (s.Wield != WieldOneHandedItem) return false;
        var off = c.Equipment.GetValueOrDefault(EquipSlot.LeftHand);
        if (off == null) return true;
        // 另一手拿盾（baseitems BaseAC > 0）→ 不算双手持用
        if (off.BaseItem >= 0 && _w.Resources.TwoDA("baseitems").GetInt(off.BaseItem, "BaseAC") > 0) return false;
        var leftStats = off != null ? Stats(off) : null;
        return leftStats == null || leftStats.Unarmed || leftStats.Type == 0;
    }

    /// <summary>What Power Attack takes off this melee attack roll (0 when it isn't on); Focused Strike reads it.</summary>
    int PowerAttackPenalty(AttackContext a)
    {
        var c = a.Attacker;
        if (a.Ranged || !c.HasPlayer) return 0;
        int paStep = RulesToggles.PnpPowerAttack ? RulesToggles.PowerAttackStep(c) : 0;
        if (paStep > 0) return paStep;
        if (InMode(c, CombatK.ModeImprovedPowerAttack) && Has(c, CombatK.FeatImprovedPowerAttack)) return -RI("IMPROVED_POWER_ATTACK_TO_HIT_MODIFIER", -10);
        if (InMode(c, CombatK.ModePowerAttack) && Has(c, CombatK.FeatPowerAttack)) return -RI("POWER_ATTACK_TO_HIT_MODIFIER", -5);
        return 0;
    }

    int ModeDamage(AttackContext a)
    {
        var c = a.Attacker;
        if (a.Ranged || !c.HasPlayer) return 0;
        // DND3R：猛力攻击挡位 → 伤害 +N（双手 / 两用双手 +2N，轻型武器 +0）
        int paStep = RulesToggles.PnpPowerAttack ? RulesToggles.PowerAttackStep(c) : 0;
        if (paStep > 0)
        {
            var st = Stats(a.Weapon);
            if (IsLightWeapon(st) || DervishRules.LightScimitar(_w, c, st)) return 0;
            return paStep * (UsesTwoHands(c, st) ? 2 : 1);
        }
        if (InMode(c, CombatK.ModeImprovedPowerAttack) && Has(c, CombatK.FeatImprovedPowerAttack)) return RI("IMPROVED_POWER_ATTACK_DAMAGE_MODIFIER", 10);
        if (InMode(c, CombatK.ModePowerAttack) && Has(c, CombatK.FeatPowerAttack)) return RI("POWER_ATTACK_DAMAGE_MODIFIER", 5);
        return 0;
    }

    /// <summary>Favoured enemy: +1, and +1 more per five ranger levels; by the book each enemy has its own.</summary>
    public int FavoredEnemyBonus(Creature attacker, GameObject target)
    {
        int ranger = ForkClassRules.Pnp(_w) ? ForkFavoredEnemy.Bonus(_w, attacker, target)
            : FavoredEnemy(attacker, target) ? 1 + CreatureRules.ClassLevel(attacker, NwRules.ClassRanger) / 5 : 0;
        // the Ultimate Ranger's own bonus, the same under both rules, where it is the better one
        return ranger > 0 ? Math.Max(ranger, UltimateRangerRules.FoeBonus(_w, attacker)) : 0;
    }

    /// <summary>The favoured enemy bonus on a weapon hit, with Improved Favored Enemy and Favored Power Attack.</summary>
    int FavoredEnemyDamage(AttackContext a) =>
        FavoredEnemyBonus(a.Attacker, a.Target) is > 0 and var bonus ? UltimateRangerRules.FoeDamage(a, bonus, PowerAttackPenalty(a)) : 0;

    /// <summary>classes.2da row of the Champion of Bane (PRC 3.5 port), whose levels add to a blackguard's against the good.</summary>
    const int ClassChampionBane = 523;

    /// <summary>Smite: paladin (evil) or blackguard and champion of Bane (good) levels, multiplied by Epic Great Smiting.</summary>
    int SmiteDamage(AttackContext a)
    {
        if (!SmiteApplies(a)) return 0;
        var c = a.Attacker;
        int level = a.SpecialFeat == AntiPaladinRules.FeatSmite ? AntiPaladinRules.SmiteLevel(a)
            : Math.Max(1, a.SpecialFeat == NwRules.FeatSmiteEvil ? CreatureRules.ClassLevel(c, NwRules.ClassPaladin)
                : CreatureRules.ClassLevel(c, NwRules.ClassBlackguard) + CreatureRules.ClassLevel(c, ClassChampionBane));
        for (int f = CombatK.FeatEpicGreatSmiting10; f >= CombatK.FeatEpicGreatSmiting1; f--)
            if (Has(c, f)) return level * RI($"EPIC_GREAT_SMITING_{f - CombatK.FeatEpicGreatSmiting1 + 1}", f - CombatK.FeatEpicGreatSmiting1 + 2);
        return level;
    }

    /// <summary>Rolls an iprp_damagecost.2da row (DAMAGE_BONUS_*): dice, or a flat amount when NumDice is 0.</summary>
    public int RollDamageCost(IDice dice, int row)
    {
        var t = _w.Resources.TwoDA("iprp_damagecost");
        int n = t.GetInt(row, "NumDice", 0), die = t.GetInt(row, "Die", 0);
        return n <= 0 ? die : dice.Roll(n, die);
    }

    /// <summary>
    /// Damage bonus properties of an item that apply against the target, by type (the best of each type). With
    /// <paramref name="flatOnly"/>, only those of a fixed amount (iprp_damagecost NumDice 0).
    /// </summary>
    public Dictionary<int, int> ItemDamageBonuses(Item? item, AttackContext a, int baseType, bool flatOnly = false)
    {
        var result = new Dictionary<int, int>();
        void Take(int typeRow, int costRow)
        {
            int bits = ItemPropertyRules.DamageTypeBits(typeRow);
            if (bits == 0) return;
            if (flatOnly && _w.Resources.TwoDA("iprp_damagecost").GetInt(costRow, "NumDice", 0) > 0) return;
            if ((bits & CombatK.PhysicalDamage) == CombatK.PhysicalDamage) bits = baseType; // "physical"
            int amount = RollDamageCost(a.Dice, costRow);
            result[bits] = Math.Max(result.GetValueOrDefault(bits), amount);
        }
        foreach (var p in Props(a, item))
        {
            int typeRow;
            switch (p.Type)
            {
                case CombatK.IpDamageBonus: typeRow = p.SubType; break;
                case CombatK.IpDamageVsAlignGroup or CombatK.IpDamageVsRace or CombatK.IpDamageVsAlign:
                    if (!ItemPropertyVersus.Applies(_w, p, a.Target)) continue;
                    typeRow = p.Param1Value;
                    break;
                default: continue;
            }
            Take(typeRow, p.CostTableValue);
        }
        return result;
    }

    /// <summary>
    /// EffectDamageIncrease (DAMAGE_BONUS_* amounts, by type, versus the target) up to <paramref name="limit"/>; returns
    /// what was added. As in the original, physical bonuses join the weapon's own damage, and other types get past
    /// immunity and resistance.
    /// </summary>
    int EffectDamage(AttackContext a, DamageRoll d, int baseType, int limit)
    {
        int added = 0;
        foreach (var e in a.Attacker.Effects)
        {
            if (e.Type != CombatK.EffectDamageIncrease || !EffectQueries.AppliesVersus(e, a.Target) || !ForkNextAttack.Fits(e, a.Target)) continue;
            if (added >= limit) break;
            int type = e.Ints[1];
            bool physical = type == CombatK.DamageBaseWeapon || type == 0 || (type & CombatK.PhysicalDamage) != 0;
            int amount = Math.Min(RollDamageCost(a.Dice, e.Ints[0]), limit - added);
            if (physical) d.Add(baseType, amount);
            else
            {
                d.Add(type, amount);
                d.Unresisted[type] = d.Unresisted.GetValueOrDefault(type) + amount;
            }
            added += amount;
        }
        return added;
    }

    /// <summary>Sneak attack dice the attacker has (the best feat of each chain), and death attack dice.</summary>
    public (int Sneak, int Death) SneakDice(Creature c, Item? weapon = null)
    {
        // Feats owned outright: feat.2da chains them by SUCCESSOR, and Death Attack 20's successor is Sneak Attack 10,
        // so following successors would give every rogue with Sneak Attack 10 twenty death attack dice.
        var owned = c.Feats.Concat(CreatureRules.BonusFeats(_w, c)).ToHashSet();
        int sneak = 0;
        foreach (var chain in CombatK.SneakAttackChains)
        {
            int dice = 0;
            for (int i = chain.Length - 1; i >= 0 && dice == 0; i--)
                if (owned.Contains(chain[i])) dice = i + 1;
            if (dice > 0 && chain == CombatK.SneakAttackChains[0]) dice = Rules.ForkSpellthief.SneakDice(_w, c, dice);   // stacks with the other classes'
            sneak += dice;
        }
        sneak += ForkClassRules.DaggerSneakDice(_w, c, weapon) + Prc35Rules.SneakDice(_w, c, weapon);
        int death = 0;
        for (int i = CombatK.DeathAttackChain.Length - 1; i >= 0; i--)
            if (owned.Contains(CombatK.DeathAttackChain[i])) { death = i + 1; break; }
        return (sneak, death);
    }

    /// <summary>
    /// Sneak attack against a flat-footed or flanked target, or one denied its Dexterity bonus (ranged only up to
    /// MAX_RANGED_SNEAK_ATTACK_DISTANCE); death attack dice only against flat-footed targets or ones denied Dexterity.
    /// </summary>
    void SneakAttack(AttackContext a, DamageRoll d, int baseType)
    {
        if (!SneakAttackApplies(a, out int sneak, out int death)) return;
        // Bleeding Wound: one die less sneak damage, a wound that bleeds after the blow.
        if (sneak + death > 1 && ForkClassRules.BleedingChosen(_w, a.Attacker, a.Weapon)) { sneak--; d.Bleed = true; }
        // Spellthief: sneak dice given up to steal from the target when the blow lands.
        var (steal, cost) = Rules.ForkSpellthief.Armed(_w, a.Attacker, a.Target, sneak);
        if (steal != 0) { sneak -= cost; d.Steal = steal; }
        int amount = a.Dice.Roll(sneak + death, 6);
        d.Add(baseType, amount);
        d.Sneak = amount;
        d.DeathAttack = death > 0;
    }

    /// <summary>Whether this attack would be a sneak (or death) attack, and with how many dice of each.</summary>
    public bool SneakAttackApplies(AttackContext a, out int sneak, out int death) =>
        SneakSituation(a, out sneak, out death) && !IsSneakImmune(a);

    /// <summary>The attack would be a sneak attack but the target is immune to it.</summary>
    public bool SneakAttackBlocked(AttackContext a) => SneakSituation(a, out _, out _) && IsSneakImmune(a);

    bool SneakSituation(AttackContext a, out int sneak, out int death)
    {
        sneak = death = 0;
        if (a.NoPrecision) return false;
        if (!(a.TargetDeniedDex || a.FlatFooted || a.Flanked) || a.Target is not Creature) return false;
        if (a.Ranged && a.Distance > RF("MAX_RANGED_SNEAK_ATTACK_DISTANCE", 10f)) return false;
        (sneak, death) = SneakDice(a.Attacker, a.Weapon);
        if (!(a.TargetDeniedDex || a.FlatFooted)) death = 0;
        return sneak + death > 0;
    }

    /// <summary>DAMAGE_POWER_* of a hit: the weapon's (or launcher's) enhancement, Ki Strike for monks, Enchant Arrow.</summary>
    public int DamagePower(AttackContext a, WeaponStats s)
    {
        int e = Math.Max(Math.Max(Enhancement(a), EnchantArrow(a)), AntiPaladinRules.ProfanePower(a));
        if (s.Unarmed || KensaiRules.KiFocused(a))
        {
            var c = a.Attacker;
            int ki = Has(c, CombatK.FeatEpicKiStrike5) ? 5 : Has(c, CombatK.FeatEpicKiStrike4) ? 4 : Has(c, CombatK.FeatKiStrike3) ? 3
                : Has(c, CombatK.FeatKiStrike2) ? 2 : Has(c, CombatK.FeatKiStrike) ? 1 : 0;
            e = Math.Max(e, ki);
            if (s.Unarmed) e = Math.Max(e, BrawlerRules.FistPower(_w, c));
            // By the book a 16th-level monk's fists are adamantine: a golem's damage reduction (its hide is +5 to +7) doesn't stop them.
            if (_w.Pnp(PnpRule.AdamantineFists) && Has(c, CombatK.FeatKiStrike3) && a.Target is Creature { Race: CombatK.RaceConstruct }) e = Math.Max(e, 7);
        }
        e = SoulknifeRules.DamagePower(a, SoulbowRules.DamagePower(a, e));
        return e <= 0 ? 0 : e <= 5 ? e : e + 1;
    }
}
