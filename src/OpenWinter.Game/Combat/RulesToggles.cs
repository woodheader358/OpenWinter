// DND3R 规则集开关（客户端「选项 → 游戏玩法 → 难度 → DND3R 规则集」同步过来）。
using OpenWinter.Aurora.Formats;
using OpenWinter.Game.Objects;

namespace OpenWinter.Game.Combat;

/// <summary>
/// 房规开关：这些都是偏离原版 NWN、按 D&amp;D 3.5 规则重做的行为，全部可以单独关掉。
/// 由客户端在选项变化时通过 <c>turn-rules</c> 请求同步过来。
/// </summary>
public static class RulesToggles
{
    /// <summary>PNP 回合动作（一轮一个标准/迅捷/立即动作、全力攻击途中不能做标准动作、动作排队到下一轮）。</summary>
    public static bool PnpTurnRules;


    /// <summary>
    /// 清理旧存档里已经迁移到原生法术书的卷宗法术专长（默认开）。
    /// 专长表里几百条 Archivist_* 只会让遍历/存档变慢。
    /// </summary>

    /// <summary>放宽的军道恢复：不再要求「本轮做过近战攻击」，只要还有迅捷动作就能走迅捷恢复。</summary>
    public static bool LooseManeuverRecovery;

    /// <summary>调试：战斗日志里加一行伤害分项（选项 → 战斗 → Damage breakdown，默认关）。</summary>
    public static bool DamageBreakdown;

    /// <summary>PNP 护甲/盾牌加值：装备的基础 AC 与附魔合并成「一个」护甲（盾牌）加值，同类型只取最高。</summary>
    public static bool PnpArmorBonus;

    /// <summary>
    /// PNP 装备加值不叠加：装备上的属性、豁免、技能加值（腰带、护腕、披风……）同一项只取最高的一件；
    /// 关闭时同原版，各件相加再受上限。法术效果照旧（本来就同法术取最高）。
    /// </summary>
    public static bool PnpItemNoStack;

    /// <summary>PnP 魔宠：使用 PRC 的 prc_familiar（3.5 标准魔宠）而不是 NWN 的 hen_familiar（皮克精等）。</summary>

    /// <summary>
    /// PNP 重击范围：锐锋术 / 冲击武器（钝器版锐锋）/ 精通重击这类「范围翻倍」效果互不叠加，只算一次；
    /// 武器大师的 Ki Critical（+2 范围）属于加值，仍然叠加（3.5 规则如此）。
    /// </summary>
    public static bool PnpCritNoStack;

    /// <summary>PNP 猛力攻击：可选挡位（-N 命中 / +N 伤害，双手或两用手持 +2N，轻型武器无加成）。</summary>
    public static bool PnpPowerAttack;

    /// <summary>baseitems.2da 的 WeaponWield「单手」值（和 CreatureCombatRules 里的同名常量一致）。</summary>
    const int WieldOneHandedItem = 1;

    /// <summary>
    /// 猛力攻击的当前状态：挡位、实际伤害加成、是否双手持用。
    /// 双手 / 两用两手握 +2N，轻型武器 +0。
    /// </summary>
    public static (int Step, int Damage, bool TwoHanded) Info(World w, Creature c)
    {
        int step = PowerAttackStep(c);
        if (step <= 0) return (0, 0, false);
        var bi = w.Resources.TwoDA("baseitems");
        var main = c.Equipment.GetValueOrDefault(EquipSlot.RightHand);
        int wield = main != null ? bi.GetInt(main.BaseItem, "WeaponWield") : 0;
        bool light = wield == 2;
        // 与 CreatureCombatRules.UsesTwoHands 同一口径：双手 / 双头 / 比体型大的武器（含 PRC 表拍平的原版兜底），
        // 以及单手武器而另一手空着（两用武器两手握）。弓弩不算（猛力攻击本来就只对近战）。
        bool two = main != null && bi.Get(main.BaseItem, "RangedWeapon").Length == 0
            && TwoHandedWeapons.NeedsBothHands(w, main.BaseItem, c.WieldSize, TwoHandedWeapons.UsesMonkeyGrip(w, c));
        if (!two && wield == WieldOneHandedItem && OffHandFree(c, bi)) two = true;
        int dmg = light ? 0 : step * (two ? 2 : 1);
        return (step, dmg, two);
    }

    /// <summary>另一只手空着（没盾、没武器）→ 一手武器可以两手持用。</summary>
    static bool OffHandFree(Creature c, TwoDA bi)
    {
        var off = c.Equipment.GetValueOrDefault(EquipSlot.LeftHand);
        if (off == null) return true;
        if (bi.GetInt(off.BaseItem, "BaseAC") > 0) return false;   // 盾牌
        return bi.GetInt(off.BaseItem, "WeaponWield") == 0;        // 不是武器
    }

    /// <summary>PNP 寓守于攻：可选挡位（-N 命中 / +N AC，上限 5）。</summary>
    public static bool PnpExpertise;

    /// <summary>当前寓守于攻挡位（0 = 关闭）。</summary>
    public static int ExpertiseStep(Creature c) => c.Locals.Ints.GetValueOrDefault("OW_ExpertiseStep");

    public static void SetExpertiseStep(Creature c, int step)
    {
        if (step <= 0) c.Locals.Ints.Remove("OW_ExpertiseStep");
        else c.Locals.Ints["OW_ExpertiseStep"] = step;
    }

    /// <summary>当前猛力攻击挡位（0 = 关闭）。</summary>
    public static int PowerAttackStep(Creature c) => c.Locals.Ints.GetValueOrDefault("OW_PowerAttackStep");

    public static void SetPowerAttackStep(Creature c, int step)
    {
        if (step <= 0) c.Locals.Ints.Remove("OW_PowerAttackStep");
        else c.Locals.Ints["OW_PowerAttackStep"] = step;
    }
}
