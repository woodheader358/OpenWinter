using System.Text;
using System.Text.Json;
using OpenWinter.Aurora.Resources;
using OpenWinter.Game;
using OpenWinter.Game.Combat;
using OpenWinter.Game.Objects;
using OpenWinter.Game.Persistence;
using OpenWinter.Game.Requests;
using OpenWinter.Game.Rules;
using Xunit;

namespace OpenWinter.Tests;

/// <summary>
/// 先攻条的数据（<c>abilities</c> 里的 <c>turn.initiative</c>）：没有遭遇时 <c>active=false</c>；
/// 有遭遇时按先攻顺序给出 id / 名字 / 头像 / 先攻值 / 是否当前，并给出「我这个回合还能走多远」（英尺）。
/// </summary>
public class InitiativePayloadTests
{
    const int Wizard = 10;

    static World Make()
    {
        var rm = new ResMan(new GamePaths("", ""));
        var src = new MemorySource("initiative payload");
        src.Set(ResKey.Of("classes", ResType.TwoDA), Encoding.UTF8.GetBytes("""
2DA V2.0

    Name Label AttackBonusTable SpellCaster Arcane MemorizesSpells SpellGainTable SpellcastingAbil SpellTableColumn SpellKnownTable CanCastSpontaneously ArcCastProg
0   -1 0 **** **** **** **** **** **** **** **** **** ****
10  -1 Wizard cls_atk_wiz 1 1 1 cls_spgn_wiz INT Wiz_Sorc **** 0 1111
"""));
        var bab = new StringBuilder("2DA V2.0\n\n    BAB\n");
        for (int level = 1; level <= 20; level++) bab.Append(level - 1).Append("   ").Append(level).Append('\n');
        src.Set(ResKey.Of("cls_atk_wiz", ResType.TwoDA), Encoding.UTF8.GetBytes(bab.ToString()));
        src.Set(ResKey.Of("cls_spgn_wiz", ResType.TwoDA), Encoding.UTF8.GetBytes("2DA V2.0\n\n    SpellLevel0 SpellLevel1\n0   3 1\n"));
        src.Set(ResKey.Of("spells", ResType.TwoDA), Encoding.UTF8.GetBytes("2DA V2.0\n\n    Label Innate\n0   **** 0\n"));
        src.Set(ResKey.Of("feat", ResType.TwoDA), Encoding.UTF8.GetBytes("2DA V2.0\n\n    LABEL\n0   x\n"));
        rm.Add(src);
        return new World(rm);
    }

    static Creature Make(World w)
    {
        var c = new Creature();
        c.Classes.Add(new CreatureClass { Class = Wizard, Level = 3 });
        CreatureRules.EnsureInit(w, c);
        w.Register(c);
        return c;
    }

    [Fact]
    public void NoEncounterMeansNoBar()
    {
        var w = Make();
        var pc = Make(w);
        var abilities = JsonSerializer.SerializeToElement(AbilityRequests.Describe(w, pc, null));
        var init = abilities.GetProperty("turn").GetProperty("initiative");
        Assert.False(init.GetProperty("active").GetBoolean());
    }

    /// <summary>真实数据下的遭遇：两条参战者按先攻顺序进条，当前回合与 myTurn 对得上。</summary>
    [DataFact]
    public void AnEncounterFillsTheInitiativeBarInOrder()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var a = f.Join("One").Session.Creature!;
        var b = f.Join("Two").Session.Creature!;
        var w = f.Server.World;
        w.Module.Locals.Ints[ForkTurnBased.Switch] = 1;
        w.Factions.SetPersonal(a, b, 0);
        w.Factions.SetPersonal(b, a, 0);
        w.System<CombatSystem>().Dice = new ScriptedDice(1, 20, 1);
        var turns = w.System<ForkTurnBased>();
        Assert.True(turns.Begin([(a, true), (b, true)]));
        var order = turns.Order!;

        var init = JsonSerializer.SerializeToElement(AbilityRequests.Describe(w, a, null))
            .GetProperty("turn").GetProperty("initiative");
        Assert.True(init.GetProperty("active").GetBoolean());
        Assert.Equal(order.Current, init.GetProperty("current").GetUInt32());
        var entries = init.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(order.Entries.Count, entries.Count);
        // 顺序 = ForkTurnOrder 的顺序
        for (int i = 0; i < entries.Count; i++)
            Assert.Equal(order.Entries[i].Id, entries[i].GetProperty("id").GetUInt32());
        // 自己那条标了 mine
        Assert.Single(entries, e => e.GetProperty("mine").GetBoolean());
        Assert.Equal(order.Current == a.Id, init.GetProperty("myTurn").GetBoolean());
        Assert.True(init.GetProperty("reach").GetSingle() >= 0f);
        turns.End();
    }
}
