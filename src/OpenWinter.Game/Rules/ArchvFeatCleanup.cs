using OpenWinter.Game.Objects;

namespace OpenWinter.Game.Rules;

/// <summary>
/// 清理旧存档里的「卷宗法术专长」。
///
/// PRC 实现卷宗时把每个已知法术都做成一个**专长**
/// （feat.2da 里那批 <c>Archivist_*</c>，SPELLID 指向 PRC 的派发法术），
/// 所以旧存档角色的专长表里堆了好几百条。
///
/// OW 现在把卷宗已知法术放在 <see cref="CreatureClass.KnownSpells"/>，
/// 这些专长只会让专长页 / 存档 / 遍历变慢。本类只删「对应法术已经在原生法术书里」的那些，
/// 没迁移过去的不动。开关默认开，每个角色只跑一次。
/// </summary>
public static class ArchvFeatCleanup
{
    const string DoneKey = "ArchvFeatCleanupDone2";

    public static int Run(World w, Creature c)
    {
        if (c.Locals.Ints.GetValueOrDefault(DoneKey) != 0) return 0;
        int ci = c.Classes.FindIndex(x => x.Class == ArchvSpellbook.ClassArchivist);
        if (ci < 0) return 0;
        c.Locals.Ints[DoneKey] = 1;

        var cc = c.Classes[ci];
        var known = new HashSet<int>();
        for (int lvl = 0; lvl < 10; lvl++) foreach (var sp in cc.KnownSpells[lvl]) known.Add(sp);
        if (known.Count == 0) return 0;

        // 派发法术 id → 真实法术 id（cls_spell_archv 的 SpellID / RealSpellID 两列）
        string table = PrcSpellLists.TableName(w, ArchvSpellbook.ClassArchivist);
        if (table.Length == 0) return 0;
        var t = w.Resources.TwoDA(table);
        var realOf = new Dictionary<int, int>();
        for (int row = 0; row < t.RowCount; row++)
        {
            int disp = t.GetInt(row, "SpellID", -1);
            int real = t.GetInt(row, "RealSpellID", -1);
            if (disp > 0 && real >= 0) realOf.TryAdd(disp, real);
        }
        if (realOf.Count == 0) return 0;

        var feats = w.Resources.TwoDA("feat");
        int removed = 0;
        for (int i = c.Feats.Count - 1; i >= 0; i--)
        {
            int feat = c.Feats[i];
            if (!feats.Get(feat, "LABEL").StartsWith("Archivist_", StringComparison.OrdinalIgnoreCase)) continue;
            int spell = feats.GetInt(feat, "SPELLID", -1);
            if (spell < 0 || !realOf.TryGetValue(spell, out int realSpell)) continue;
            if (!known.Contains(realSpell)) continue;      // 还没迁移过去：不动
            c.Feats.RemoveAt(i);
            removed++;
        }
        // 诊断：剩下的 Archivist_* 专长在哪里（角色专长表 / 物品奖励专长）
        int leftInFeats = 0, leftInItems = 0;
        foreach (int feat in c.Feats)
            if (feats.Get(feat, "LABEL").StartsWith("Archivist_", StringComparison.OrdinalIgnoreCase)) leftInFeats++;
        foreach (int feat in CreatureRules.BonusFeats(w, c))
            if (feats.Get(feat, "LABEL").StartsWith("Archivist_", StringComparison.OrdinalIgnoreCase)) leftInItems++;
        if (removed > 0 || leftInFeats > 0 || leftInItems > 0)
            Diagnostics.PerfLog.Append($"[archv] cleaned up {removed} migrated Archivist spell feats ({c.Name}); left: character feat list {leftInFeats}, item bonuses {leftInItems}");
        return removed;
    }
}
