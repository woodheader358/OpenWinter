using System.Numerics;
using OpenWinter.Game;
using OpenWinter.Game.Combat;
using OpenWinter.Game.Objects;
using Xunit;

namespace OpenWinter.Tests;

/// <summary>
/// 借机攻击在回合制下的口径：只要从「敌人威胁着的格子」里走出去就挨一下（3.5 规则），
/// 不必像原版实时战斗那样要求「你正在打它」。实时模式下保持原版测量口径不变。
/// </summary>
public class TurnBasedOpportunityTests
{
    static void Run(World w, double seconds) { for (int i = 0; i < (int)Math.Round(seconds / 0.05); i++) w.Step(0.05f); }

    /// <summary>两个互为敌人的生物，都拿着近战武器，站在同一区域里。</summary>
    static (World World, Creature A, Creature B) Two()
    {
        var f = new ModuleTransitionTests.Fixture();
        var a = f.Join("One").Session.Creature!;
        var b = f.Join("Two").Session.Creature!;
        var w = f.Server.World;
        w.Factions.SetPersonal(a, b, 0);
        w.Factions.SetPersonal(b, a, 0);
        w.System<CombatSystem>().Dice = new ScriptedDice(1, 20, 1);
        return (w, a, b);
    }

    [DataFact]
    public void LeavingAThreatenedSquareProvokesInTurnBasedMode()
    {
        var f = new ModuleTransitionTests.Fixture();
        var a = f.Join("One").Session.Creature!;
        var b = f.Join("Two").Session.Creature!;
        var w = f.Server.World;
        w.Module.Locals.Ints[ForkTurnBased.Switch] = 1;
        w.Factions.SetPersonal(a, b, 0);
        w.Factions.SetPersonal(b, a, 0);
        w.System<CombatSystem>().Dice = new ScriptedDice(1, 20, 1);
        var turns = w.System<ForkTurnBased>();
        Assert.True(turns.Begin([(a, true), (b, true)]));
        Run(w, 0.2);
        var mover = w.Get<Creature>(turns.Order!.Current)!;
        var foe = mover == a ? b : a;

        // 先把「站在威胁范围内」这一步记下来
        mover.Position = foe.Position + new Vector3(0.8f, 0, 0);
        w.Step(0.1f);
        int before = w.System<CombatSystem>().State(foe).AttacksOfOpportunity;

        // 走出去（离开威胁范围），mover 并没有在攻击 foe
        mover.MoveDirection = new Vector3(1, 0, 0);
        mover.Position = foe.Position + new Vector3(3.5f, 0, 0);
        w.Step(0.1f);

        Assert.True(w.System<CombatSystem>().State(foe).AttacksOfOpportunity > before,
            "回合制里走出被威胁的格子应当让敌人得到一次借机攻击");
    }
}
