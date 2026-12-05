using System.Numerics;
using OpenWinter.Game;
using OpenWinter.Game.Combat;
using OpenWinter.Game.Objects;
using OpenWinter.Game.SaveGames;
using Xunit;

namespace OpenWinter.Tests;

/// <summary>Turn-based combat, stage 3: the rule clock during an encounter and who is in one.</summary>
public class ForkTurnEncounterTests
{
    static (Creature A, Creature B, ForkTurnBased Turns) Two(ModuleTransitionTests.Fixture f)
    {
        var a = f.Join("One").Session.Creature!;
        var b = f.Join("Two").Session.Creature!;
        var w = f.Server.World;
        w.Module.Locals.Ints[ForkTurnBased.Switch] = 1;
        w.Factions.SetPersonal(a, b, 0); w.Factions.SetPersonal(b, a, 0);      // enemies: otherwise there is nothing to take turns over
        w.System<CombatSystem>().Dice = new ScriptedDice(1, 20, 1);
        return (a, b, w.System<ForkTurnBased>());
    }

    static void Run(World w, double seconds) { for (int i = 0; i < (int)Math.Round(seconds / 0.05); i++) w.Step(0.05f); }

    [DataFact]
    public void WithoutAnEncounterTheRuleClockRunsWithTime()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var (_, _, turns) = Two(f);
        var w = f.Server.World;
        double t = w.Time, r = w.RuleTime;
        Run(w, 2);
        Assert.Equal(w.Time - t, w.RuleTime - r, 5);
        Assert.Equal(w.RuleTime, turns.RuleTarget);
    }

    [DataFact]
    public void TheRuleClockStandsAtTheTurnUnderWayAndARoundIsSixSeconds()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var (a, b, turns) = Two(f);
        var w = f.Server.World;
        bool fired = false;
        Assert.True(turns.Begin([(a, true), (b, true)]));
        double start = w.RuleTime, time = w.Time;
        w.After(6.0, () => fired = true);
        Run(w, 3);                                   // the first turn opens by itself; the rules stand at its moment
        Assert.Equal(start + turns.Order!.Elapsed, w.RuleTime, 4);
        Assert.True(w.RuleTime < start + 3 && w.Time > time + 2.9);

        var first = w.Get<Creature>(turns.Order.Current)!;
        Run(w, 10);                                  // however long a player's turn takes
        double at = w.RuleTime;
        Assert.Equal(start + turns.Order!.Elapsed, at, 4);
        Assert.False(fired);
        var second = turns.Advance()!;
        Assert.NotSame(first, second);
        Run(w, 1);
        Assert.True(w.RuleTime > at && w.RuleTime < at + 6);
        Assert.Same(first, turns.Advance());         // the same one again: exactly a round later
        Run(w, 1);
        Assert.Equal(at + ForkTurnOrder.RoundSeconds, w.RuleTime, 4);
        Assert.True(fired);                          // a six-second timer set at the start is due within the second round

        turns.End();
        double r = w.RuleTime;
        Run(w, 1);
        Assert.Equal(r + 1, w.RuleTime, 4);          // real time again, from where the rules stood
    }

    [DataFact]
    public void ASavedEncounterKeepsItsClock()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var (a, b, turns) = Two(f);
        var w = f.Server.World;
        Run(w, 1);
        Assert.True(turns.Begin([(a, true), (b, true)]));
        turns.Advance(); turns.Advance();
        Run(w, 1);
        var snapshot = WorldSnapshot.Capture(w, out _);

        using var g = new ModuleTransitionTests.Fixture();
        WorldSnapshot.Apply(g.Server.World, snapshot);
        var restored = g.Server.World.System<ForkTurnBased>();
        Assert.Equal(turns.RuleTarget, restored.RuleTarget, 4);
        // The rule clock is held again from the first step after loading (that one step may still run with time).
        Run(g.Server.World, 0.05);
        double r = g.Server.World.RuleTime;
        // Nobody plays the loaded creatures here, so their turns pass on their own: the AI rule ends a turn as soon as
        // it has nothing left to do, so within 0.4 s the order may already have moved on (the clock only has to move
        // forwards, never back). The turn gate is still installed.
        Run(g.Server.World, 0.4);
        Assert.True(g.Server.World.RuleTime >= r - 1e-3, "the rule clock must not go backwards after loading");
        Assert.Equal(1, g.Server.World.ActGates.Count);   // the gate is back by itself
    }

    [DataFact]
    public void WhoIsInTheFight()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var (a, b, turns) = Two(f);
        var w = f.Server.World;
        var ally = f.Join("Three").Session.Creature!;       // b's friend, near b
        var far = f.Join("Four").Session.Creature!;         // b's friend, too far
        var lurker = f.Join("Five").Session.Creature!;      // a's enemy that a doesn't perceive but that sees a
        var hidden = f.Join("Six").Session.Creature!;       // a's enemy, nobody perceives anybody
        var bystander = f.Join("Seven").Session.Creature!;  // neutral
        var all = new[] { a, b, ally, far, lurker, hidden, bystander };
        foreach (var x in all) foreach (var y in all) if (x != y) w.Factions.SetPersonal(x, y, 50);
        foreach (var x in all) { x.Society.Seen.Clear(); x.Society.Heard.Clear(); }
        void Enemies(Creature x, Creature y) { w.Factions.SetPersonal(x, y, 0); w.Factions.SetPersonal(y, x, 0); }
        void Friends(Creature x, Creature y) { w.Factions.SetPersonal(x, y, 100); w.Factions.SetPersonal(y, x, 100); }
        Enemies(a, b); Enemies(a, lurker); Enemies(a, hidden);
        Friends(b, ally); Friends(b, far);
        a.Position = b.Position = bystander.Position = new Vector3(10, 10, 0);
        ally.Position = b.Position + new Vector3(20, 0, 0);
        far.Position = b.Position + new Vector3(0, ForkTurnBased.AllyRange + 25, 0);
        a.Society.Seen.Add(b.Id);
        lurker.Society.Heard.Add(a.Id);

        var found = turns.Gather(a, b);
        Assert.Equal(new[] { a.Id, b.Id, ally.Id, lurker.Id }.Order(), found.Select(x => x.Creature.Id).Order());
        Assert.True(found.Single(x => x.Creature == a).Aware);
        Assert.False(found.Single(x => x.Creature == b).Aware);        // b perceives no enemy: surprised
        Assert.True(found.Single(x => x.Creature == lurker).Aware);
        Assert.False(found.Single(x => x.Creature == ally).Aware);     // it has no enemy among them that it perceives

        Assert.True(turns.Begin(a, b));
        Assert.True(turns.Order!.SurpriseRound);
        Assert.Equal(4, turns.Order.Entries.Count);
    }

    static TurnRefusal Why(ForkTurnBased t, Creature c, TurnActionKind k) => t.Options(c).Single(o => o.Kind == k).Refusal;

    [DataFact]
    public void OptionsFollowTheBudgetOfTheTurn()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var (a, b, turns) = Two(f);
        Assert.True(turns.Begin([(a, true), (b, true)]));
        var first = turns.Advance()!;
        var other = first == a ? b : a;
        Assert.All(turns.Options(other), o => Assert.Equal(TurnRefusal.NotYourTurn, o.Refusal));
        Assert.All(turns.Options(first), o => Assert.True(o.Allowed, o.Kind.ToString()));
        float speed = turns.Options(first).Single(o => o.Kind == TurnActionKind.Move).Feet;
        Assert.True(speed >= 5);

        Assert.Equal(TurnRefusal.None, turns.Try(first, TurnActionKind.Attack));
        Assert.Equal(TurnRefusal.Used, Why(turns, first, TurnActionKind.Attack));
        Assert.Equal(TurnRefusal.Used, Why(turns, first, TurnActionKind.Spell));
        Assert.Equal(TurnRefusal.Used, Why(turns, first, TurnActionKind.Delay));
        Assert.Equal(TurnRefusal.None, Why(turns, first, TurnActionKind.FullAttack));       // the rest of the attacks may follow
        Assert.Equal(TurnRefusal.None, Why(turns, first, TurnActionKind.FiveFootStep));
        Assert.Equal(speed, turns.Options(first).Single(o => o.Kind == TurnActionKind.Move).Feet);
        Assert.Equal(TurnRefusal.TooFar, turns.Can(first, TurnActionKind.Move, feet: speed + 5));
        Assert.Equal(TurnRefusal.None, turns.Try(first, TurnActionKind.Move, feet: speed));
        Assert.Equal(TurnRefusal.AlreadyMoved, Why(turns, first, TurnActionKind.FullAttack));
        Assert.Equal(TurnRefusal.AlreadyMoved, Why(turns, first, TurnActionKind.FiveFootStep));
        Assert.Equal(TurnRefusal.Used, Why(turns, first, TurnActionKind.Move));
        Assert.Equal(TurnRefusal.None, turns.Try(first, TurnActionKind.Feat, TurnEconomy.Swift));
        Assert.Equal(TurnRefusal.Used, turns.Can(first, TurnActionKind.Feat, TurnEconomy.Swift));
        Assert.Equal(TurnRefusal.None, turns.Try(first, TurnActionKind.EndTurn));

        // Off turn: the one that hasn't acted yet is flat-footed (no immediate action, no attack of opportunity); the other isn't.
        Assert.All(turns.Reactions(other), o => Assert.Equal(TurnRefusal.FlatFooted, o.Refusal));
        Assert.Same(other, turns.Advance());
        Assert.All(turns.Reactions(first), o => Assert.True(o.Allowed));
        Assert.Equal(TurnRefusal.None, turns.Try(other, TurnActionKind.FullAttack));        // the whole round at once
        Assert.Equal(TurnRefusal.Used, Why(turns, other, TurnActionKind.Attack));
        Assert.Equal(TurnRefusal.Used, Why(turns, other, TurnActionKind.Move));
        Assert.Equal(TurnRefusal.None, Why(turns, other, TurnActionKind.FiveFootStep));
    }

    [DataFact]
    public void WithoutAnEncounterTheOptionsAreThoseOfRealTime()
    {
        using var f = new ModuleTransitionTests.Fixture();
        var (a, _, turns) = Two(f);
        var w = f.Server.World;
        Assert.All(turns.Options(a), o => Assert.True(o.Allowed, o.Kind.ToString()));
        Assert.Equal(TurnRefusal.None, turns.Try(a, TurnActionKind.Spell));
        Assert.False(TurnEconomy.Used(a, TurnEconomy.Standard));                            // nothing is written in real time
        w.Module.Locals.Ints["OW_RULES_CLASSIC"] = 1;
        Assert.All(turns.Options(a), o => Assert.True(o.Allowed));
    }
}
