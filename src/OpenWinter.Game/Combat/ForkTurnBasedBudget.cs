namespace OpenWinter.Game.Combat;

/// <summary>Where the used actions of a round are written down: <see cref="TurnEconomy"/> for a creature, memory in tests.</summary>
public interface ITurnFlags
{
    bool Used(int cost);
    void Note(int cost);
    void Clear();
}

/// <summary>Why an action can't be taken; the texts come with the interface.</summary>
public enum TurnRefusal { None, NotYourTurn, Used, NeedsWholeRound, OneActionOnly, AlreadyMoved, AlreadyStepped, TooFar, FlatFooted, NotReadied }

/// <summary>
/// What one combatant may still do (d20 SRD 3.5 "Action Types"): a standard and a move action, or a full-round action; a move
/// action in place of the standard; one swift action a turn; immediate actions off turn; one 5-foot step in a round without
/// movement; one action only in the surprise round. Which of the actions are used is kept by <see cref="TurnEconomy"/>
/// alone, through <see cref="ITurnFlags"/>; this keeps what it has no flag for.
/// </summary>
public sealed class ForkTurnBudget
{
    public enum Limits { Closed, Full, OneAction, Readied }

    /// <summary>What the turn allows; Closed off turn.</summary>
    public Limits Limit;
    /// <summary>Feet moved this round, and feet left of the move action under way.</summary>
    public float Moved, MoveLeft;
    /// <summary>5-foot steps taken this round.</summary>
    public int Steps;
    /// <summary>The standard action went on an attack, so the rest of a full attack can still follow.</summary>
    public bool Attacking;
    /// <summary>The readied action's kind while it is carried out (0 once used).</summary>
    public int Readied;

    const float Slack = 0.01f;

    bool OwnTurn => Limit is Limits.Full or Limits.OneAction;

    /// <summary>A turn of its own begins. An immediate action since the last one was this turn's swift action.</summary>
    public void Begin(ITurnFlags f, bool oneAction = false)
    {
        bool owed = f.Used(TurnEconomy.Immediate);
        f.Clear();
        if (owed) f.Note(TurnEconomy.Swift);
        Limit = oneAction ? Limits.OneAction : Limits.Full;
        Moved = MoveLeft = 0;
        Steps = 0;
        Attacking = false;
        Readied = 0;
    }

    /// <summary>A readied action is carried out: that one action, the round's movement as it was.</summary>
    public void BeginReadied(int cost)
    {
        Limit = Limits.Readied;
        Readied = cost;
        MoveLeft = 0;
        Attacking = false;
    }

    public void End()
    {
        Limit = Limits.Closed;
        MoveLeft = 0;
        Attacking = false;
        Readied = 0;
    }

    /// <summary>Nothing done yet this turn (one can still delay). A swift action owed from before doesn't count.</summary>
    public bool Untouched(ITurnFlags f) => OwnTurn && Moved == 0 && Steps == 0
        && !f.Used(TurnEconomy.Standard) && !f.Used(TurnEconomy.Move) && !f.Used(TurnEconomy.FullRound);

    /// <summary>Whether the standard or the move action is there to be used, in a surprise round neither of them yet.</summary>
    bool Spare(ITurnFlags f, int cost) => !f.Used(cost)
        && (Limit != Limits.OneAction || !f.Used(cost == TurnEconomy.Standard ? TurnEconomy.Move : TurnEconomy.Standard));

    public TurnRefusal Check(ITurnFlags f, int cost, bool flatFooted = false)
    {
        if (cost == TurnEconomy.None) return TurnRefusal.None;
        if (cost == TurnEconomy.Immediate && !OwnTurn)
            return flatFooted ? TurnRefusal.FlatFooted : f.Used(TurnEconomy.Immediate) ? TurnRefusal.Used : TurnRefusal.None;
        if (Limit == Limits.Closed) return TurnRefusal.NotYourTurn;
        if (cost == TurnEconomy.Free) return TurnRefusal.None;
        if (Limit == Limits.Readied) return cost == Readied ? TurnRefusal.None : TurnRefusal.NotReadied;
        // On one's own turn an immediate action is the swift action of that turn.
        if (cost is TurnEconomy.Swift or TurnEconomy.Immediate) return f.Used(TurnEconomy.Swift) ? TurnRefusal.Used : TurnRefusal.None;
        if (cost == TurnEconomy.FullRound)
            return Limit == Limits.OneAction ? TurnRefusal.OneActionOnly
                : f.Used(TurnEconomy.FullRound) ? TurnRefusal.Used
                : f.Used(TurnEconomy.Standard) || f.Used(TurnEconomy.Move) ? TurnRefusal.NeedsWholeRound : TurnRefusal.None;
        // A move action may take the standard action's place, not the other way round.
        if (Spare(f, cost) || cost == TurnEconomy.Move && Spare(f, TurnEconomy.Standard)) return TurnRefusal.None;
        return Limit == Limits.OneAction && !f.Used(cost) ? TurnRefusal.OneActionOnly : TurnRefusal.Used;
    }

    public TurnRefusal Spend(ITurnFlags f, int cost, bool flatFooted = false)
    {
        var why = Check(f, cost, flatFooted);
        if (why != TurnRefusal.None || cost == TurnEconomy.None) return why;
        if (cost == TurnEconomy.Immediate) { f.Note(OwnTurn ? TurnEconomy.Swift : TurnEconomy.Immediate); return why; }
        if (Limit == Limits.Readied)
        {
            if (cost == Readied) Readied = 0;
            return why;
        }
        if (cost is TurnEconomy.Free) return why;
        if (cost != TurnEconomy.Swift) Attacking = false;
        f.Note(cost == TurnEconomy.Move && !Spare(f, TurnEconomy.Move) ? TurnEconomy.Standard : cost);
        return why;
    }

    /// <summary>The first attack of the turn: a standard action, which may yet become a full attack (<see cref="FullAttack"/>).</summary>
    public TurnRefusal Attack(ITurnFlags f)
    {
        var why = Spend(f, TurnEconomy.Standard);
        Attacking = why == TurnRefusal.None && Limit == Limits.Full;
        return why;
    }

    /// <summary>Goes on to the rest of a full attack after its first: needs the move action, and no movement but a 5-foot step.</summary>
    public TurnRefusal FullAttack(ITurnFlags f)
    {
        if (Limit == Limits.Closed) return TurnRefusal.NotYourTurn;
        if (Limit != Limits.Full) return TurnRefusal.OneActionOnly;
        if (Moved > 0) return TurnRefusal.AlreadyMoved;
        if (!Attacking || f.Used(TurnEconomy.Move)) return TurnRefusal.NeedsWholeRound;
        f.Note(TurnEconomy.FullRound);
        Attacking = false;
        return TurnRefusal.None;
    }

    /// <summary>A full-round action that is itself movement (charge, run, withdraw): no 5-foot step with it.</summary>
    public TurnRefusal MovingRound(ITurnFlags f, float feet)
    {
        if (Steps > 0) return TurnRefusal.AlreadyStepped;
        var why = Spend(f, TurnEconomy.FullRound);
        if (why == TurnRefusal.None) Moved += Math.Max(feet, Slack);
        return why;
    }

    /// <summary>
    /// 只用**移动动作**还能走多远（英尺）：不把标准动作垫进移动里。
    /// 界面的「移动」资源格和脚下的范围圈都按这个口径；走完就停，不会自动把标准动作也花在走路上。
    /// </summary>
    public float WalkReach(ITurnFlags f, float speed)
    {
        if (Limit == Limits.Closed || Steps > 0) return 0;
        if (Limit == Limits.Readied) return MoveLeft + (Readied == TurnEconomy.Move ? speed : 0);
        return MoveLeft + (f.Used(TurnEconomy.Move) ? 0 : speed);
    }

    /// <summary>Feet a creature of this speed could still move, spending move actions as needed.</summary>
    public float Reach(ITurnFlags f, float speed)
    {
        if (Limit == Limits.Closed || Steps > 0) return 0;
        if (Limit == Limits.Readied) return MoveLeft + (Readied == TurnEconomy.Move ? speed : 0);
        if (Limit == Limits.OneAction) return MoveLeft + (Spare(f, TurnEconomy.Move) && Spare(f, TurnEconomy.Standard) ? speed : 0);
        return MoveLeft + (f.Used(TurnEconomy.Move) ? 0 : speed) + (f.Used(TurnEconomy.Standard) ? 0 : speed);
    }

    /// <summary>
    /// Moves so many feet, using up the move action under way, then new ones.
    /// <paramref name="standardAsMove"/> = false 时只花移动动作：走不动就返回 <see cref="TurnRefusal.TooFar"/>，
    /// 不会把标准动作偷偷换成移动（主人要求「移动动作用完就停」）。
    /// </summary>
    public TurnRefusal Move(ITurnFlags f, float feet, float speed, bool standardAsMove = true)
    {
        if (Limit == Limits.Closed) return TurnRefusal.NotYourTurn;
        if (Steps > 0) return TurnRefusal.AlreadyStepped;
        float reach = standardAsMove ? Reach(f, speed) : WalkReach(f, speed);
        if (feet > reach + Slack) return TurnRefusal.TooFar;
        if (standardAsMove)
        {
            while (feet > MoveLeft + Slack && Spend(f, TurnEconomy.Move) == TurnRefusal.None) MoveLeft += speed;
        }
        else if (feet > MoveLeft + Slack && !f.Used(TurnEconomy.Move))
        {
            // 只花移动动作：够不着才把它用掉，绝不把标准动作折算成移动
            f.Note(TurnEconomy.Move);
            MoveLeft += speed;
        }
        if (feet > MoveLeft + Slack) return TurnRefusal.TooFar;
        MoveLeft = Math.Max(0, MoveLeft - feet);
        Moved += feet;
        return TurnRefusal.None;
    }

    /// <summary>The 5-foot step: one a round (a feat may allow more), without other movement, before, during or after anything else.</summary>
    public TurnRefusal Step(int allowed = 1)
    {
        if (Limit == Limits.Closed) return TurnRefusal.NotYourTurn;
        if (Moved > 0) return TurnRefusal.AlreadyMoved;
        if (Steps >= allowed) return TurnRefusal.AlreadyStepped;
        Steps++;
        return TurnRefusal.None;
    }
}
