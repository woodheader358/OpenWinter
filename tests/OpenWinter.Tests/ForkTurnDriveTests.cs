using System.Numerics;
using OpenWinter.Aurora.Formats;
using OpenWinter.Aurora.Resources;
using OpenWinter.Game;
using OpenWinter.Game.Areas;
using OpenWinter.Game.Combat;
using OpenWinter.Game.Objects;
using OpenWinter.Game.Rules;
using Xunit;

namespace OpenWinter.Tests;

/// <summary>Turn-based combat, stage 3: the encounter joined to the fight (who swings when, how a turn ends, how it all ends).</summary>
public class ForkTurnDriveTests
{
    const int Fighter = 4, Longsword = 1;

    sealed class Quiet : IWorldOutput
    {
        public readonly List<uint> Swings = new();
        public void Speak(GameObject speaker, string text, int volume) { }
        public void PlayAnimation(GameObject o, int animation, float speed, float duration) { }
        public void SendMessage(Creature pc, string text) { }
        public void FloatingText(Creature over, string text, bool toFaction) { }
        public void Notify(string kind, GameObject? subject, object data, Creature? player = null)
        {
            if (kind == "attack") Swings.Add((uint)data.GetType().GetProperty("attacker")!.GetValue(data)!);
        }
        public int By(Creature c) => Swings.Count(id => id == c.Id);
    }

    static (World W, CombatSystem Combat, ForkTurnBased Turns, Quiet Output, Creature A, Creature T) Fight(bool on = true, bool scripts = false)
    {
        var rm = new ResMan(TestData.Paths);
        rm.AddBaseGame();
        var w = new World(rm);
        var output = new Quiet();
        w.Output = output;
        if (scripts) w.EnableScripts();
        w.Register(w.Module);
        var area = new Area { ResRef = "turn_area", Tag = "turn_area" };
        w.Register(area);
        w.Areas.Add(area);
        w.Factions.SetFactionReputation(FactionTable.Hostile, FactionTable.Defender, 0);
        w.Factions.SetFactionReputation(FactionTable.Defender, FactionTable.Hostile, 0);
        if (on) w.Module.Locals.Ints[ForkTurnBased.Switch] = 1;
        Creature Make(int level, Vector3 pos, int faction)
        {
            var c = w.Creatures.FromTemplate(new GffStruct());
            c.Classes.Add(new CreatureClass { Class = Fighter, Level = level });
            c.Race = 6;
            c.MaxHitPoints = c.CurrentHitPoints = 5000;
            c.Faction = faction;
            c.Feats.AddRange([44, 45, 46]);
            w.Register(c);
            CreatureRules.EnsureInit(w, c);
            c.Size = 3;
            w.AddToArea(c, area, pos, 0);
            var sword = new Item { BaseItem = Longsword, StackSize = 1, ResRef = "turn_sword", Tag = "turn_sword" };
            w.Register(sword);
            c.Equipment[EquipSlot.RightHand] = sword;
            sword.Possessor = c.Id;
            return c;
        }
        var a = Make(11, new Vector3(10, 10, 0), FactionTable.Defender);
        var t = Make(1, new Vector3(11, 10, 0), FactionTable.Hostile);
        return (w, w.System<CombatSystem>(), w.System<ForkTurnBased>(), output, a, t);
    }

    static void Run(World w, double seconds) { for (int i = 0; i < (int)Math.Round(seconds * 10); i++) w.Step(0.1f); }

    [DataFact]
    public void AnAttackStartsAnEncounterAndOnlyTheOneWhoseTurnItIsSwings()
    {
        var (w, combat, turns, output, a, t) = Fight();
        combat.Attack(a, t);
        combat.Attack(t, a);
        Run(w, 0.3);
        Assert.NotNull(turns.Order);
        Assert.True(turns.InEncounter(a) && turns.InEncounter(t));

        int changes = 0;
        for (int i = 0; i < 400 && turns.Order != null; i++)
        {
            uint current = turns.Order.Current;
            int byA = output.By(a), byT = output.By(t);
            w.Step(0.1f);
            if (current != a.Id) Assert.Equal(byA, output.By(a));
            if (current != t.Id) Assert.Equal(byT, output.By(t));
            if (turns.Order != null && turns.Order.Current != current) changes++;
        }
        Assert.NotNull(turns.Order);
        // Forty seconds of acting. A turn now ends as soon as its attacks are spent (no fixed six seconds), so there are
        // more turns than there used to be: roughly ten to twenty, three attacks a round for the level 11 one.
        Assert.InRange(changes, 8, 40);
        Assert.InRange(output.By(a), 6, 40);
        Assert.InRange(output.By(t), 2, 20);
        Assert.True(turns.Order.Round >= 2);
        Assert.True(a.InCombat && t.InCombat);
    }

    [DataFact]
    public void WithoutEnemiesLeftTheWorldGoesBackToRealTime()
    {
        var (w, combat, turns, output, a, t) = Fight();
        combat.Attack(a, t);
        combat.Attack(t, a);
        Run(w, 3);
        Assert.NotNull(turns.Order);
        w.Factions.SetFactionReputation(FactionTable.Hostile, FactionTable.Defender, 100);
        w.Factions.SetFactionReputation(FactionTable.Defender, FactionTable.Hostile, 100);
        Run(w, 0.2);
        Assert.Null(turns.Order);
        Assert.False(w.ActGates.Holds(a) || w.ActGates.Holds(t));
        double rule = w.RuleTime;
        Run(w, 2);
        Assert.Equal(rule + 2, w.RuleTime, 3);
    }

    [DataFact]
    public void SwitchedOffNothingStarts()
    {
        var (w, combat, turns, output, a, t) = Fight(on: false);
        combat.Attack(a, t);
        combat.Attack(t, a);
        Run(w, 13);
        Assert.Null(turns.Order);
        Assert.Equal(0, w.ActGates.Held(a) + w.ActGates.Held(t));
        Assert.True(output.By(a) >= 6 && output.By(t) >= 2);      // both on the six-second clock at once, as ever
    }

    [DataFact]
    public void APlayersTurnWaitsForThePlayerUntilTheEndTurnButton()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var a = f.Join("One").Session.Creature!;
        var b = f.Join("Two").Session.Creature!;
        var w = f.Server.World;
        w.Module.Locals.Ints[ForkTurnBased.Switch] = 1;
        w.Factions.SetPersonal(a, b, 0); w.Factions.SetPersonal(b, a, 0);
        var turns = w.System<ForkTurnBased>();
        Assert.True(turns.Begin([(a, true), (b, true)]));
        Run(w, 0.2);
        var first = w.Get<Creature>(turns.Order!.Current)!;
        var other = first == a ? b : a;

        Run(w, 30);                                       // thinking costs nothing
        Assert.Equal(first.Id, turns.Order!.Current);
        Assert.True(w.ActGates.Holds(other));
        Assert.False(w.ActGates.Holds(first));
        Assert.True(first.InCombat);                      // the eight seconds of hostility do not run out meanwhile
        Assert.Equal(6, turns.TurnSecondsLeft, 3);

        Assert.False(turns.EndTurn(other));
        Assert.True(turns.EndTurn(first));
        Assert.Equal(other.Id, turns.Order!.Current);

        other.Actions.Add(new WaitAction { Remaining = 20 });
        Run(w, 3);
        Assert.Equal(other.Id, turns.Order!.Current);
        Assert.Equal(3, turns.TurnSecondsLeft, 1);
        // 玩家操控的角色不自动结束回合：六秒行动时间用完也还是它的回合，得按「结束回合」。
        Run(w, 3.2);
        Assert.Equal(other.Id, turns.Order!.Current);
        Assert.True(turns.EndTurn(other));
        Assert.Equal(first.Id, turns.Order!.Current);
    }

    [DataFact]
    public void WalkingComesOffTheTurnsMovementAndStopsWhenItIsSpent()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var a = f.Join("One").Session.Creature!;
        var b = f.Join("Two").Session.Creature!;
        var w = f.Server.World;
        w.Module.Locals.Ints[ForkTurnBased.Switch] = 1;
        w.Factions.SetPersonal(a, b, 0); w.Factions.SetPersonal(b, a, 0);
        var turns = w.System<ForkTurnBased>();
        Assert.True(turns.Begin([(a, true), (b, true)]));
        Run(w, 0.2);
        var first = w.Get<Creature>(turns.Order!.Current)!;
        float speed = CreatureRules.LandSpeedFeet(w, first);
        var from = first.Position;
        TurnOption Option(TurnActionKind k) => turns.Options(first).Single(o => o.Kind == k);
        // 走路的额度 = 一个移动动作（走完之后标准动作还能换一次，那是「外圈」）
        Assert.Equal(speed, Option(TurnActionKind.Move).Feet, 1);

        void Walk(float feet) { first.Position += new Vector3(feet * 0.3048f, 0, 0); w.Step(0.1f); }
        Walk(5);                                                              // may yet be the 5-foot step: nothing paid
        Assert.Equal(speed, Option(TurnActionKind.Move).Feet, 1);
        Assert.True(Option(TurnActionKind.FullAttack).Allowed);
        Walk(5);                                                              // farther: all ten feet are a move action
        Assert.Equal(speed - 10, Option(TurnActionKind.Move).Feet, 1);
        Assert.True(Option(TurnActionKind.Spell).Allowed);                   // one move action: the standard one is still there
        Assert.Equal(TurnRefusal.AlreadyMoved, Option(TurnActionKind.FullAttack).Refusal);
        for (int i = 0; i < 40; i++) Walk(5);                                // far more than one move action
        float walked = Vector3.Distance(first.Position, from) / 0.3048f;
        // 走完移动动作就停：不会再自动把标准动作换成移动继续走
        Assert.InRange(walked, 2 * speed - 5, 2 * speed + 0.1f);   // 移动动作 + 标准动作换来的那一次
        Assert.False(Option(TurnActionKind.Spell).Allowed);                  // 标准动作被换成了移动
        Assert.Equal(first.Id, turns.Order!.Current);

        Assert.True(turns.EndTurn(first));                                    // and a new turn has its movement again
        Assert.True(turns.EndTurn(w.Get<Creature>(turns.Order!.Current)!));
        Assert.Equal(first.Id, turns.Order!.Current);
        Assert.Equal(speed, Option(TurnActionKind.Move).Feet, 1);
    }

    // Waits for the start of the fighter's next turn (and runs its first step, which only notes where it stands).
    static void ToTurnOf(World w, ForkTurnBased turns, Creature who)
    {
        for (int i = 0; i < 400 && turns.Order!.Current == who.Id; i++) w.Step(0.1f);
        for (int i = 0; i < 400 && turns.Order!.Current != who.Id; i++) w.Step(0.1f);
        Assert.Equal(who.Id, turns.Order!.Current);
        w.Step(0.1f);
    }

    // Round the target in two hops of 1.4 m, staying in reach (the bare area has no walkmesh to walk on): nine feet, a move.
    static void Hop(World w, Creature a, Creature t)
    {
        a.Position = t.Position + new Vector3(0, 1, 0);
        w.Step(0.1f);
        a.Position = t.Position + new Vector3(1, 0, 0);
    }

    static int SwingsInTurn(World w, ForkTurnBased turns, Quiet output, Creature who, Action? first = null)
    {
        int before = output.By(who);
        first?.Invoke();
        for (int i = 0; i < 400 && turns.Order!.Current == who.Id; i++) w.Step(0.1f);
        return output.By(who) - before;
    }

    [DataFact]
    public void AFullAttackOnlyWithoutMovingAndAfterMovingOneAttack()
    {
        var (w, combat, turns, output, a, t) = Fight();
        combat.Attack(a, t);
        combat.Attack(t, a);
        Run(w, 0.3);
        ToTurnOf(w, turns, a);
        Assert.Equal(3, SwingsInTurn(w, turns, output, a));                                  // level 11: +11/+6/+1
        ToTurnOf(w, turns, a);
        Assert.Equal(3, SwingsInTurn(w, turns, output, a, () => a.Position += new Vector3(0, 0.5f, 0)));   // a step aside, still in reach: the 5-foot step
        ToTurnOf(w, turns, a);
        Assert.Equal(1, SwingsInTurn(w, turns, output, a, () => Hop(w, a, t)));   // a move: the standard action only
        Assert.True(a.InCombat && t.InCombat);
        Assert.Equal(t.Id, combat.TargetOf(a));                                             // the attack order stays for the next turn
    }

    [DataFact]
    public void AfterItsAttacksACreatureWithoutAPlayerEndsItsTurnAtOnce()
    {
        var (w, combat, turns, output, a, t) = Fight();
        combat.Attack(a, t);
        combat.Attack(t, a);
        Run(w, 0.3);
        ToTurnOf(w, turns, a);
        double start = w.Time;
        Hop(w, a, t);
        for (int i = 0; i < 400 && turns.Order!.Current == a.Id; i++) w.Step(0.1f);
        Assert.True(w.Time - start < 4, $"{w.Time - start:0.0} s");                         // not the whole six seconds
    }

    [DataFact]
    public void BlowsLandInTheTurnTheyAreStruck()
    {
        var (w, combat, turns, output, a, t) = Fight();
        combat.Attack(a, t);
        combat.Attack(t, a);
        Run(w, 0.3);
        ToTurnOf(w, turns, a);
        int swung = output.By(a), resolved = 0;
        double rule = w.RuleTime;
        combat.AttackResolved += o => { if (o.Context.Attacker == a && turns.Order?.Current == a.Id) resolved++; };
        for (int i = 0; i < 400 && turns.Order!.Current == a.Id; i++)
        {
            w.Step(0.1f);
            if (turns.Order!.Current == a.Id) Assert.Equal(rule, w.RuleTime, 3);     // the rules stand meanwhile
        }
        Assert.Equal(3, output.By(a) - swung);
        Assert.Equal(3, resolved);                    // each blow came down in the turn it was struck, not when the rules moved on
    }

    static void Script(World world, string name, string source)
    {
        var bytes = OpenWinter.Game.Scripting.Compiler.NssCompiler.Compile(source, name, world.Scripts!.Definitions, _ => null, out var error);
        Assert.True(bytes != null, error);
        world.Scripts.Register(name, new OpenWinter.Game.Scripting.NcsProgram(name, bytes!));
    }

    [DataFact]
    public void AShortDelayCommandInATurnRunsInThatTurnALongOneWaitsForTheRules()
    {
        var (w, combat, turns, output, a, t) = Fight(scripts: true);
        Script(w, "turn_delays", """
            void main()
            {
                DelayCommand(1.0, SetLocalInt(OBJECT_SELF, "short", 1));
                DelayCommand(7.0, SetLocalInt(OBJECT_SELF, "long", 1));
            }
            """);
        Assert.True(turns.Begin([(a, true), (t, true)]));
        Run(w, 0.2);
        var c = w.Get<Creature>(turns.Order!.Current)!;
        c.Actions.Add(new WaitAction { Remaining = 30 });     // busy acting: the turn lasts six seconds of action time
        double rule = w.RuleTime;
        w.Scripts!.Run("turn_delays", c.Id);
        Run(w, 1.5);
        Assert.Equal(c.Id, turns.Order!.Current);
        Assert.Equal(rule, w.RuleTime, 3);                      // the rules have stood still all along
        Assert.Equal(1, c.Locals.Ints.GetValueOrDefault("short"));   // what is seen comes in the turn
        Assert.Equal(0, c.Locals.Ints.GetValueOrDefault("long"));    // seven seconds of rule time have not gone by
    }
}
