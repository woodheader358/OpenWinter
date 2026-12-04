using OpenWinter.Game.Objects;
using OpenWinter.Game.Rules;

namespace OpenWinter.Game.Combat;

/// <summary>What a combatant can do, as the options layer names it.</summary>
public enum TurnActionKind { Move, FiveFootStep, Attack, FullAttack, Spell, Feat, Item, Skill, TotalDefense, Delay, Ready, EndTurn }

/// <summary>
/// One thing a creature could do now: its kind, the action it costs (<see cref="TurnEconomy"/>), why not if it can't, and for
/// movement how many feet are left.
/// </summary>
public readonly record struct TurnOption(TurnActionKind Kind, int Cost, TurnRefusal Refusal, float Feet = 0)
{
    public bool Allowed => Refusal == TurnRefusal.None;
}

/// <summary>
/// "What can it do now" (a fork addition): the one place the player interface, a companion AI and a creature fallback ask,
/// so that none of them judges the rules by itself (d20 SRD 3.5 "Action Types", "Actions in Combat"). <see cref="Options"/>
/// lists, <see cref="Can"/> answers for one, <see cref="Try"/> alone spends. Without an encounter the answers are those of
/// real time (<see cref="TurnEconomy.Check"/>), so both modes are asked the same way. Which option to take is not decided
/// here, and nothing is put into the action queue: the caller does that once <see cref="Try"/> allowed it.
/// </summary>
public sealed partial class ForkTurnBased
{
    static readonly TurnActionKind[] Kinds = Enum.GetValues<TurnActionKind>();

    /// <summary>The action a kind costs unless the caller knows better (a quickened spell, a swift feat).</summary>
    public static int DefaultCost(TurnActionKind kind) => kind switch
    {
        TurnActionKind.Move => TurnEconomy.Move,
        TurnActionKind.FullAttack => TurnEconomy.FullRound,
        TurnActionKind.FiveFootStep or TurnActionKind.Delay or TurnActionKind.EndTurn => TurnEconomy.None,
        _ => TurnEconomy.Standard,
    };

    /// <summary>Everything of <see cref="TurnActionKind"/>, each allowed or with the reason why not.</summary>
    public List<TurnOption> Options(Creature c) => Kinds.Select(k => Option(c, k, DefaultCost(k), 0)).ToList();

    /// <summary>Whether one action could be taken: <paramref name="cost"/> 0 for the usual one of the kind, <paramref name="feet"/> for a move of that length.</summary>
    public TurnRefusal Can(Creature c, TurnActionKind kind, int cost = 0, float feet = 0) =>
        Option(c, kind, cost == 0 ? DefaultCost(kind) : cost, feet).Refusal;

    /// <summary>Off turn: an immediate action, a readied action waiting, an attack of opportunity.</summary>
    public List<TurnOption> Reactions(Creature c)
    {
        var list = new List<TurnOption>();
        if (_order?.Find(c.Id) is not { } e)
        {
            list.Add(new(TurnActionKind.Feat, TurnEconomy.Immediate, RealTime(c, TurnEconomy.Immediate)));
            list.Add(new(TurnActionKind.Attack, TurnEconomy.Free, TurnRefusal.None));
            return list;
        }
        bool flat = _order.FlatFooted(c.Id);
        list.Add(new(TurnActionKind.Feat, TurnEconomy.Immediate, e.Budget.Check(FlagsOf(c), TurnEconomy.Immediate, flat)));
        // Flat-footed: no attacks of opportunity (SRD "Flat-Footed"; Combat Reflexes is for the caller to know).
        list.Add(new(TurnActionKind.Attack, TurnEconomy.Free, flat ? TurnRefusal.FlatFooted : TurnRefusal.None));
        if (e.Waiting == ForkTurnOrder.Waiting.Readied) list.Add(new(TurnActionKind.Ready, e.ReadiedCost, TurnRefusal.None));
        return list;
    }

    /// <summary>
    /// Takes the action: checked again, then written off the budget. In real time nothing is written (the action notes its own
    /// cost when it starts, as before). Delay and Ready go through <see cref="Delay"/> and <see cref="Ready"/>; EndTurn only
    /// answers whether it is this creature that has a turn to end (the caller then calls <see cref="Advance"/>).
    /// </summary>
    public TurnRefusal Try(Creature c, TurnActionKind kind, int cost = 0, float feet = 0)
    {
        if (cost == 0) cost = DefaultCost(kind);
        var why = Option(c, kind, cost, feet).Refusal;
        if (why != TurnRefusal.None || _order?.Find(c.Id) is not { } e) return why;
        var f = FlagsOf(c);
        var b = e.Budget;
        return kind switch
        {
            TurnActionKind.Move => b.Move(f, feet, CreatureRules.LandSpeedFeet(_world, c), standardAsMove: false),
            TurnActionKind.FiveFootStep => b.Step(),
            TurnActionKind.Attack => b.Attack(f),
            TurnActionKind.FullAttack => b.Attacking ? b.FullAttack(f) : b.Spend(f, TurnEconomy.FullRound),
            TurnActionKind.Delay => Delay() ? TurnRefusal.None : TurnRefusal.Used,
            TurnActionKind.Ready => Ready(TurnEconomy.Standard, ""),
            TurnActionKind.EndTurn => TurnRefusal.None,
            _ => b.Spend(f, cost, _order.FlatFooted(c.Id)),
        };
    }

    TurnOption Option(Creature c, TurnActionKind kind, int cost, float feet)
    {
        if (_order?.Find(c.Id) is not { } e) return new(kind, cost, RealTime(c, cost));
        var f = FlagsOf(c);
        var b = e.Budget;
        bool closed = b.Limit == ForkTurnBudget.Limits.Closed;
        bool mine = _order.Current == c.Id;
        switch (kind)
        {
            case TurnActionKind.Move:
            {
                // 只用移动动作能走多远（不把标准动作垫进来）：和「走完就停」的驱动口径一致
                float reach = b.WalkReach(f, CreatureRules.LandSpeedFeet(_world, c));
                var why = closed ? TurnRefusal.NotYourTurn : b.Steps > 0 ? TurnRefusal.AlreadyStepped
                    : reach <= 0 ? TurnRefusal.Used : feet > reach + 0.01f ? TurnRefusal.TooFar : TurnRefusal.None;
                return new(kind, cost, why, reach);
            }
            case TurnActionKind.FiveFootStep:
                return new(kind, cost, closed ? TurnRefusal.NotYourTurn : b.Moved > 0 ? TurnRefusal.AlreadyMoved
                    : b.Steps >= 1 ? TurnRefusal.AlreadyStepped : TurnRefusal.None, 5);
            case TurnActionKind.FullAttack:
                // After the first attack of the turn the rest follow for the move action; otherwise it takes the whole round.
                if (closed) return new(kind, cost, TurnRefusal.NotYourTurn);
                if (b.Moved > 0) return new(kind, cost, TurnRefusal.AlreadyMoved);
                if (b.Attacking)
                    return new(kind, cost, b.Limit != ForkTurnBudget.Limits.Full ? TurnRefusal.OneActionOnly
                        : f.Used(TurnEconomy.Move) ? TurnRefusal.NeedsWholeRound : TurnRefusal.None);
                return new(kind, cost, b.Check(f, TurnEconomy.FullRound));
            case TurnActionKind.Delay:
                return new(kind, cost, !mine || _order.Interrupted != 0 ? TurnRefusal.NotYourTurn : b.Untouched(f) ? TurnRefusal.None : TurnRefusal.Used);
            case TurnActionKind.Ready:
                return new(kind, cost, !mine || _order.Interrupted != 0 ? TurnRefusal.NotYourTurn : b.Check(f, TurnEconomy.Standard));
            case TurnActionKind.EndTurn:
                return new(kind, cost, mine ? TurnRefusal.None : TurnRefusal.NotYourTurn);
            default:
                return new(kind, cost, b.Check(f, cost, _order.FlatFooted(c.Id)));
        }
    }

    /// <summary>Real time: what <see cref="TurnEconomy.Check"/> says under the tabletop rules, nothing barred under the classic ones.</summary>
    TurnRefusal RealTime(Creature c, int cost)
    {
        if (cost is TurnEconomy.None or TurnEconomy.Free || !ForkClassRules.Pnp(_world)) return TurnRefusal.None;
        string? why = TurnEconomy.Check(_world, c, cost, true);
        return why == null ? TurnRefusal.None
            : cost == TurnEconomy.FullRound && !TurnEconomy.Used(c, TurnEconomy.FullRound) ? TurnRefusal.NeedsWholeRound : TurnRefusal.Used;
    }
}
