using OpenWinter.Game.Objects;

namespace OpenWinter.Game.Combat;

/// <summary>
/// Turn-based combat (a fork addition, off unless the module variable <see cref="Switch"/> is 1; never under the classic rules).
/// It keeps one encounter's <see cref="ForkTurnOrder"/> and the combatants' budgets, saves them with the game, and holds the
/// rule clock to the turn under way (ForkTurnBased.Clock.cs). Nothing in the engine starts an encounter yet, so the world
/// runs as without it.
/// </summary>
public sealed partial class ForkTurnBased : IWorldSystem
{
    /// <summary>The module variable (docs/FORK_API.md); the host sets it on the character selection screen (<see cref="World.ChooseTurnBased"/>).</summary>
    public const string Switch = "OW_TURN_BASED";

    readonly World _world;
    ForkTurnOrder? _order;
    uint _area;

    public ForkTurnBased(World world)
    {
        _world = world;
    }

    public static bool Enabled(World w) => ForkClassRules.Pnp(w) && w.Module.Locals.Ints.GetValueOrDefault(Switch) == 1;

    /// <summary>The encounter under way, or null.</summary>
    public ForkTurnOrder? Order => _order;
    public bool InEncounter(Creature c) => _order?.Find(c.Id) != null;



    /// <summary>A creature's used actions, as <see cref="TurnEconomy"/> keeps them.</summary>
    sealed class Flags(World w, Creature c) : ITurnFlags
    {
        public bool Used(int cost) => TurnEconomy.Used(c, cost);
        public void Note(int cost) => TurnEconomy.Note(w, c, cost);
        public void Clear() => TurnEconomy.NewRound(c);
    }

    public ITurnFlags FlagsOf(Creature c) => new Flags(_world, c);

    /// <summary>Starts an encounter among creatures of one area. False when turn-based combat is off or one is under way.</summary>
    public bool Begin(IReadOnlyCollection<(Creature Creature, bool Aware)> combatants)
    {
        if (_order != null || !Enabled(_world)) return false;
        var fighters = combatants.Where(x => Fights(x.Creature)).DistinctBy(x => x.Creature.Id).ToList();
        if (fighters.Count < 2 || fighters.Any(x => x.Creature.Area != fighters[0].Creature.Area) || Barred(fighters[0].Creature.Area)) return false;
        var combat = _world.System<CombatSystem>();
        _area = fighters[0].Creature.Area!.Id;
        _order = new ForkTurnOrder();
        _order.Start(fighters.Select(x => (x.Creature.Id, combat.InitiativeModifier(x.Creature), x.Aware)), combat.Dice);
        // 先攻掷完：玩家角色的那一行打到聊天栏（"名字 : Initiative Roll : 总值 : (骰+加值)"），
        // 并且**每个参战者**头顶都飘一个先攻值（敌人也飘，玩家看得到场上的顺序）。
        foreach (var e in _order.Entries)
        {
            var c = _world.Get<Creature>(e.Id);
            if (c == null) continue;
            int roll = e.Total - e.Modifier;
            if (c.HasPlayer)
                _world.Output?.SendFeedback(c,
                    $"{c.DisplayName(_world.Resources.Talk)} : Initiative Roll : {e.Total} : ({roll} + {e.Modifier} = {e.Total})",
                    FeedbackKind.Initiative);
        }
        foreach (var (c, _) in fighters) TurnEconomy.ResetForEncounter(c);
        _ruleStart = _world.RuleTime;
        HoldRules(true);
        Raise(BeginScript, _area);
        return true;
    }

    static bool Fights(Creature c) => !c.IsDead && !c.IsDestroyed && c.Area != null;

    /// <summary>A creature comes into the fight under way.</summary>
    public bool Join(Creature c)
    {
        if (_order == null || InEncounter(c) || !Fights(c) || c.Area!.Id != _area) return false;
        var combat = _world.System<CombatSystem>();
        _order.Join(c.Id, combat.InitiativeModifier(c), combat.Dice);
        TurnEconomy.ResetForEncounter(c);
        return true;
    }

    /// <summary>Back to real time, whatever was going on (also the way out when anything goes wrong).</summary>
    public void End()
    {
        _takeUpUntil = 0;                    // 结束的遭遇不要被「接住进行中战斗」的窗口又拉起来
        if (_order == null) return;
        TurnOver();
        Raise(EndScript, _area);
        foreach (var e in _order.Entries)
            if (_world.Get<Creature>(e.Id) is { } c) TurnEconomy.NewRound(c);
        _order = null;
        _area = 0;
        HoldRules(false);
    }

    /// <summary>
    /// Ends the turn under way and starts the next one in order, dropping combatants that died, vanished or left the area. The
    /// one to act, or null when the encounter is over (fewer than two left, or the mode was turned off).
    /// </summary>
    public Creature? Advance()
    {
        if (_order == null) return null;
        TurnOver();
        _order.Find(_order.Current)?.Budget.End();
        _order.EndTurn();
        foreach (var e in _order.Entries.ToList())
        {
            var c = _world.Get<Creature>(e.Id);
            // 只要还活着、还在这个区域，就留在先攻顺序里 —— **不再要求 `InCombat`**：
            // 突袭轮里被打的一方常常还没进战斗，若把它踢掉，顺序就只剩我们自己 → 遭遇直接结束（主人反馈的那个 bug）。
            if (c != null && !c.IsDead && c.Area != null && c.Area.Id == _area) continue;
            _order.Leave(e.Id);
            if (c != null) TurnEconomy.NewRound(c);
        }
        if (!Enabled(_world) || _order.Entries.Count < 2) { End(); return null; }
        if (_world.Get<Creature>(_order.Current) is { } resumed) return resumed;   // the turn a readied action interrupted
        return Open(_order.NextTurn(TakeActNext));
    }

    /// <summary>
    /// 接口 256: the creature acts first in the next round (its initiative becomes the highest, and stays so). Kept as the
    /// local <see cref="ActNextLocal"/> until a new round of a turn-based encounter begins; in real time, where the
    /// initiative only shows, it does nothing else.
    /// </summary>
    public const string ActNextLocal = "OW_ACT_NEXT";

    public static bool ActNext(World w, Creature c, bool on = true)
    {
        if (c.IsDestroyed) return false;
        if (on) c.Locals.Ints[ActNextLocal] = 1; else c.Locals.Ints.Remove(ActNextLocal);
        return true;
    }

    bool TakeActNext(uint id) =>
        _world.Get<Creature>(id) is { } c && c.Locals.Ints.Remove(ActNextLocal, out int v) && v != 0;

    /// <summary>Between turns (after <see cref="Delay"/>, before <see cref="Advance"/>): one that delayed acts now.</summary>
    public Creature? ActDelayed(Creature c) => Open(_order?.ActDelayed(c.Id));

    /// <summary>The turn is over, the next not begun: those that delayed may act.</summary>
    public void Pass()
    {
        if (_order == null) return;
        TurnOver();
        _order.Find(_order.Current)?.Budget.End();
        _order.EndTurn();
    }

    /// <summary>The one whose turn it is delays; only before acting.</summary>
    public bool Delay()
    {
        if (_order?.Find(_order.Current) is not { } e || _world.Get<Creature>(e.Id) is not { } c
            || !e.Budget.Untouched(FlagsOf(c)) || !_order.Delay()) return false;
        e.Budget.End();
        Raise(TurnEndScript, e.Id);
        return true;
    }

    /// <summary>The one whose turn it is readies an action, with its standard action.</summary>
    public TurnRefusal Ready(int cost, string trigger)
    {
        if (_order?.Find(_order.Current) is not { } e || _world.Get<Creature>(e.Id) is not { } c || _order.Interrupted != 0) return TurnRefusal.NotYourTurn;
        if (cost is not (TurnEconomy.Standard or TurnEconomy.Move or TurnEconomy.Free)) return TurnRefusal.NotReadied;
        var why = e.Budget.Spend(FlagsOf(c), TurnEconomy.Standard);
        if (why == TurnRefusal.None) _order.Ready(cost, trigger);
        return why;
    }

    /// <summary>A readied action goes off, ahead of what <paramref name="triggerer"/> is doing; <see cref="Advance"/> goes back to it.</summary>
    public bool Trigger(Creature c, Creature triggerer)
    {
        if (_order?.Trigger(c.Id, triggerer.Id) is not { } e) return false;
        e.Budget.BeginReadied(e.ReadiedCost);
        return true;
    }

    Creature? Open(ForkTurnOrder.Entry? e)
    {
        if (e == null || _world.Get<Creature>(e.Id) is not { } c) return null;

        e.Budget.Begin(FlagsOf(c), oneAction: _order.SurpriseRound);
        Raise(TurnBeginScript, c.Id);
        return c;
    }

    /// <summary>让一个生物停手：清掉排队动作、停止移动与挥击，回到常规战斗站姿。</summary>
    static void Settle(World w, Creature c)
    {
        if (c.Actions.Count > 0) Game.ActionQueues.Clear(w, c);
        Movement.Stop(c);
        c.MoveGoal = null;
        // 退出这一轮的攻击计划：目标/挥击清掉（leaveCombat: false 保持仍在战斗中），客户端动画随之回到站姿
        w.System<CombatSystem>().Stop(c, leaveCombat: false);
    }
}
