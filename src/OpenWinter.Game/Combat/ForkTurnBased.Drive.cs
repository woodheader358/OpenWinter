using OpenWinter.Game.Objects;
using OpenWinter.Game.Players;
using OpenWinter.Game.Scripting;

namespace OpenWinter.Game.Combat;

/// <summary>
/// Turn-based combat joined to the fight itself (a fork addition): a creature going into combat starts an encounter
/// (<see cref="CombatSystem.CombatEntered"/>, <see cref="Gather"/>), everyone in it but the one whose turn it is stands
/// still (<see cref="ActGates"/>), and that one's round of attacks begins and ends with its turn
/// (<see cref="CombatSystem.RoundDriver"/>). A turn lasts as long as six seconds of acting: time spent with nothing
/// queued does not count, so a player may think. A player ends the turn with <see cref="EndTurn"/>; a creature no
/// player gives orders to (<see cref="Awaited"/>) ends it when it has nothing left to do. When no two enemies are left the world goes back to real time.
/// </summary>
public sealed partial class ForkTurnBased
{
    /// <summary>How long a creature without a player may stand with nothing queued before its turn is passed.</summary>
    public const float IdleSeconds = 0.5f;




    // What started the encounter that is to begin at the next step (the event comes in the middle of an attack order).
    uint _startA, _startB;
    // Of the turn under way: seconds spent acting, and seconds with nothing queued.
    double _acted, _idle;
    // 玩家重新下令移动：允许把标准动作换成一次移动（点击地面 / 重新开始拖动）。每回合清一次。
    readonly HashSet<uint> _standardMove = new();
    /// <summary>这一回合被「移动额度用完」停下的生物：它下一次重新下令时允许花标准动作再走一次。</summary>
    readonly HashSet<uint> _exhausted = new();

    /// <summary>取走「刚才被移动额度挡住」的标记（有就说明这是一次重新下令，允许花标准动作换移动）。</summary>
    public bool TakeExhausted(Creature c) => _exhausted.Remove(c.Id);

    /// <summary>玩家给了新的移动指令：这一回合允许用标准动作再换一次移动（自动走完移动动作就停，只有重新下令才继续）。</summary>
    public void AllowStandardMove(Creature c) { if (_order?.Find(c.Id) != null) _standardMove.Add(c.Id); }

    // 打开回合制后的「接住进行中战斗」窗口：_takeUpUntil 之前每半秒试一次（见 Drive）。
    double _takeUpAt, _takeUpUntil;

    /// <summary>Seconds of acting left in the turn under way.</summary>
    public double TurnSecondsLeft => _order == null ? 0 : Math.Max(0, ForkTurnOrder.RoundSeconds - _acted);

    bool Driver(Creature c) => _order?.Find(c.Id) != null;

    ActHold Gate(GameObject o) =>
        _order != null && o is Creature c && _order.Current != c.Id && _order.Find(c.Id) != null ? ActHold.Hold : ActHold.None;

    // Which combat system this one listens to: kept outside the instance, so that a saved game does not bring it along.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CombatSystem, ForkTurnBased> Listening = new();

    // Listens for creatures going into combat always (that costs nothing); drives the rounds and holds the others only
    // while an encounter is on, so that nothing is different without one.
    CombatSystem Hooked()
    {
        var combat = _world.System<CombatSystem>();
        HoldRules(_order != null);      // after loading a game saved in an encounter
        if (!Listening.TryGetValue(combat, out var who) || !ReferenceEquals(who, this))
        {
            Listening.AddOrUpdate(combat, this);
            combat.CombatEntered += OnEntered;
            // A fight that began before this first step was not heard of: taken up from two enemies already in combat.
            if (_order == null && _startA == 0 && Enabled(_world))
                foreach (var area in _world.Areas)
                {
                    if (Barred(area)) continue;
                    var fighting = area.Objects.OfType<Creature>().Where(c => c.InCombat && Fights(c)).ToList();
                    var first = fighting.FirstOrDefault(c => fighting.Any(o => o != c && _world.Factions.IsEnemy(c, o)));
                    if (first == null) continue;
                    (_startA, _startB) = (first.Id, fighting.First(o => o != first && _world.Factions.IsEnemy(first, o)).Id);
                    break;
                }
        }
        bool mine = ReferenceEquals(combat.RoundDriver?.Target, this);
        if (_order != null && !mine)
        {
            combat.RoundDriver = Driver;
            combat.SwingGate = Swing;
            combat.FullAttackGate = FullAttackNow;
            _world.ActGates.Remove(Gate);
            _world.ActGates.Add(Gate);
        }
        else if (_order == null && mine)
        {
            combat.RoundDriver = null;
            if (ReferenceEquals(combat.SwingGate?.Target, this)) combat.SwingGate = null;
            if (ReferenceEquals(combat.FullAttackGate?.Target, this)) combat.FullAttackGate = null;
            _world.ActGates.Remove(Gate);
        }
        return combat;
    }

    /// <summary>
    /// 立刻把「正在打的架」接进回合制：扫一遍各区域里已经在战斗的生物，找一对互为敌人的开遭遇。
    /// 用于游戏内把回合制开关打开的那一刻——先攻当场掷、第一个回合当场开，不用等下一场架。
    /// 口径和 <see cref="Hooked"/> 里「载入存档时补救」的那段一致。
    /// </summary>
    /// <summary>刚打开回合制：接下来三秒里每半秒试着接住正在进行的战斗（见 Drive）。</summary>
    public void RequestTakeUp()
    {
        _takeUpUntil = _world.Time + 3;
        _takeUpAt = 0;
    }

    public bool TakeUp()
    {
        if (_order != null || !Enabled(_world)) return false;
        foreach (var area in _world.Areas)
        {
            if (Barred(area)) continue;
            var fighting = area.Objects.OfType<Creature>().Where(c => c.InCombat && Fights(c)).ToList();
            var first = fighting.FirstOrDefault(c => fighting.Any(o => o != c && _world.Factions.IsEnemy(c, o)));
            if (first == null) continue;
            var foe = fighting.FirstOrDefault(o => o != first && _world.Factions.IsEnemy(first, o));
            if (foe == null) continue;
            if (!Begin([(first, true), (foe, true)])) continue;
            Next(_world.System<CombatSystem>());        // 先攻刚掷完，立刻把第一个回合开起来
            return true;
        }
        return false;
    }

    void OnEntered(Creature c, GameObject? foe)
    {
        if (!Enabled(_world) || Barred(c.Area)) return;
        if (_order != null)
        {
            // It turns on one that is in the fight, or one in the fight turns on it: both are in.
            if (foe is Creature other && (InEncounter(c) || InEncounter(other))) { Join(c); Join(other); }
            return;
        }
        // CombatEntered 是在「目标刚被打」时触发的，那一刻目标往往还没进 InCombat，
        // 所以这里不能要求 Fights(f)（否则开不了局）。防卡死交给 AI 回合硬上限。
        if (_startA == 0 && foe is Creature f && f != c && c.Area != null && c.Area == f.Area) (_startA, _startB) = (c.Id, f.Id);
    }

    public void Step(float dt)
    {
        Drive(dt);
        Flush();
    }

    void Drive(float dt)
    {
        var combat = Hooked();
        OfferEndTurn();
        // 刚把回合制打开：三秒内每半秒试着把「已经打起来的架」接进来（CombatEntered 的时机由战斗系统决定，
        // 事件里直接开遭遇有重入风险，所以在这里补）。只在打开后的窗口里试，不会把已经结束的遭遇又拉起来。
        if (_order == null && _takeUpUntil > 0 && _world.Time <= _takeUpUntil && _world.Time >= _takeUpAt && Enabled(_world))
        {
            _takeUpAt = _world.Time + 0.5;
            if (TakeUp()) { _takeUpUntil = 0; _startA = _startB = 0; return; }
        }
        if (_order == null)
        {
            if (_startA == 0) return;
            var (a, b) = (_world.Get<Creature>(_startA), _world.Get<Creature>(_startB));
            _startA = _startB = 0;
            if (a != null && b != null && Enabled(_world)) Begin(a, b);
            if (_order == null) return;
            Hooked();
        }
        if (!Enabled(_world) || Barred(_world.Get(_area) as Areas.Area) || !Opposed()) { Finish(combat); return; }
        if (_world.Get<Creature>(_order.Current) is not { } c || !Fights(c) || c.Area!.Id != _area) { Next(combat); return; }

        KeepInCombat(combat, c);
        Walked(c);
        // Something queued, or an attack order the turn still has attacks for.
        bool busy = c.Actions.Count > 0 || !_swingsDone && combat.TargetOf(c) != GameObject.InvalidId;
        bool waits = Awaited(c);
        if (busy) { _acted += dt; _idle = 0; } else if (!waits) _idle += dt;      // a player may think as long as it likes
        // 玩家操控的角色**不自动结束回合**：由玩家按「结束回合」按钮（主人要求）。AI 仍然按时间和闲置结束。
        // AI：没事做就立刻结束，不再等满 6 秒或 0.5 秒闲置——敌人打完最后一击后马上轮到下一个。
        // 不需要在这里等它全打完——不然近战多段攻击的怪每回合都要挂满 6 秒（主人反馈「有的怪卡」）。
        // AI 的挥击照样要落地；但下面每步都会把它的攻击轮「快进」，所以 busy 很快就会变 false。
        // 也不会把整场卡死——时间到就换人。
        // 原规则：AI 按时间（6 秒）或闲置（0.5 秒）结束；玩家操控的角色不自动结束，由按钮决定。
        if (!waits && (_acted >= ForkTurnOrder.RoundSeconds || !busy && _idle >= IdleSeconds)) Next(combat);
            // 硬上限只针对「没有攻击目标却还 busy」的怪（那才是真卡住）；有目标的攻击轮由快进负责收尾
    }

    /// <summary>The one whose turn it is ends it (the player's button). False when it is not that creature's turn.</summary>
    public bool EndTurn(Creature c)
    {
        if (_order == null || _order.Current != c.Id) return false;
        Next(Hooked());
        Flush();
        return true;
    }

    // The turn under way ends, its round of attacks with it, and the next begins.
    void Next(CombatSystem combat)
    {
        if (_order == null) return;
        if (_world.Get<Creature>(_order.Current) is { } done && Fights(done)) combat.EndRound(done);
        _acted = _idle = 0;
        _standardMove.Clear();          // 新回合：要重新下令才允许把标准动作换成移动
        _exhausted.Clear();
        _walker = 0;
        _stepFeet = 0;
        _full = _swingsDone = false;
        if (_order == null) return;                      // a script of the round's end may have ended it
        if (Advance() is not { } c) { if (_order != null) Finish(combat); return; }
        // 玩家的新轮次开始：先把上一条命令队列清空——不许带着上一轮的移动/法术/用物跨轮
        if (Awaited(c) && c.Actions.Count > 0) Game.ActionQueues.Clear(_world, c);
        // Under party control its player goes over to it first (what its AI had queued is dropped).
        _world.System<ForkPartyControl>().TurnStart(c);
        combat.BeginRound(c);
        TellTurn();
        // A creature without a player that has nothing queued decides now, as it would at the end of a round.
        if (!Awaited(c) && c.Actions.Count == 0) _world.RunEvent(c, "ScriptEndRound", new EventContext());
    }

    void Finish(CombatSystem combat)
    {
        if (_order == null) return;
        // The round of the one acting is open; the clock takes it over from here.
        if (_world.Get<Creature>(_order.Current) is { } c && Fights(c)) combat.EndRound(c);
        _acted = _idle = 0;
        End();
        Hooked();
    }

    const float MetresPerFoot = 0.3048f, StepFeet = 5, Slack = 0.05f;
    // The one whose steps are being counted this turn, and where it stood when they last were.
    uint _walker;
    System.Numerics.Vector3 _stood;
    // Feet walked so far that may yet be the turn's 5-foot step (nothing paid for them until it is clear which).
    float _stepFeet;

    // What the one acting walked since the last step comes off its movement (SRD "Move Actions": its speed for a move
    // action, twice that when the standard action goes to a second move). Up to five feet with no other movement may
    // still be the 5-foot step ("5-Foot Step"): it becomes one if a full attack follows, a move once it goes farther.
    // Past what the turn allows it is put back where it stood.
    void Walked(Creature c)
    {
        if (_walker != c.Id) { _walker = c.Id; _stood = c.Position; return; }
        float feet = System.Numerics.Vector3.Distance(c.Position, _stood) / MetresPerFoot;
        if (feet < 0.01f) return;
        var budget = _order!.Find(c.Id)!.Budget;
        if (budget.Moved == 0 && budget.Steps == 0 && budget.Limit != ForkTurnBudget.Limits.Closed && _stepFeet + feet <= StepFeet + Slack)
        {
            _stepFeet += feet;
            _stood = c.Position;
            return;
        }
        // 自动行走只花移动动作；玩家重新下令过（点了地面 / 重新拖动）才允许把标准动作也换成移动
        // 移动动作先用；用完之后还能把标准动作换成一次移动（脚下外圈亮起来的那部分）
        bool maySpendStandard = true;
        if (budget.Move(FlagsOf(c), _stepFeet + feet, Rules.CreatureRules.LandSpeedFeet(_world, c), standardAsMove: maySpendStandard) == TurnRefusal.None)
        {
            // 这次许可只能用一次：标准动作真被换成移动之后就不再允许，免得一直把它吃光
            if (maySpendStandard && TurnEconomy.Used(c, TurnEconomy.Standard)) _standardMove.Remove(c.Id);
            _stepFeet = 0;
            _stood = c.Position;
            return;
        }
        _exhausted.Add(c.Id);
        // 走不动了（移动动作花光 / 这一步超出额度）：停下、退回原位，并且**取消目标点**，
        // 否则点了一个超出范围的地方，角色会贴着边缘原地踏步。
        Movement.Stop(c);
        c.MoveGoal = null;
        c.Position = _stood;
        _world.MarkChanged(c);
        // 走不动了就停在这里；提示由客户端按 turn.move.spent 弹（文案走 cn.tsv）
    }

    // Of the turn under way: the attacks have become a full attack; no more attacks this turn.
    bool _full, _swingsDone;

    // Each attack of the round of the one acting (CombatSystem.SwingGate; n from 1): the first is the standard action
    // (SRD "Attack"), the second turns it into a full attack ("Full Attack": the move action too, and no movement but a
    // 5-foot step), the rest come with it. Refused, the attack order stays and the turn has no more attacks.
    bool Swing(Creature c, int n)
    {
        if (_order == null || _order.Current != c.Id || _swingsDone) return false;
        bool may;
        if (n == 1) may = Try(c, TurnActionKind.Attack) == TurnRefusal.None;
        else if (_full) may = true;
        else
        {
            may = n == 2 && Can(c, TurnActionKind.FullAttack) == TurnRefusal.None;
            if (may && _stepFeet > 0) _order.Find(c.Id)!.Budget.Step();
            _full = may = may && Try(c, TurnActionKind.FullAttack) == TurnRefusal.None;
        }
        if (!may) _swingsDone = true;
        return may;
    }

    // A swing of the one acting asks whether its attacks are a full attack (request 322): they are once the second swing
    // made them one; before that, the first swing declares it now when the move action is still there for it.
    bool FullAttackNow(Creature c)
    {
        if (_order == null || _order.Current != c.Id || _swingsDone) return false;
        if (_full) return true;
        if (Can(c, TurnActionKind.FullAttack) != TurnRefusal.None) return false;
        if (_stepFeet > 0) _order.Find(c.Id)!.Budget.Step();
        return _full = Try(c, TurnActionKind.FullAttack) == TurnRefusal.None;
    }

    // Two of them that are enemies and can still fight: otherwise there is nothing to take turns over.
    bool Opposed()
    {
        var alive = _order!.Entries.Select(e => _world.Get<Creature>(e.Id)).Where(c => c != null && Fights(c) && c.Area!.Id == _area).ToList();
        var factions = _world.Factions;
        for (int i = 0; i < alive.Count; i++)
            for (int j = i + 1; j < alive.Count; j++)
                if (factions.IsEnemy(alive[i]!, alive[j]!) || factions.IsEnemy(alive[j]!, alive[i]!)) return true;
        return false;
    }

    // The one acting is not held, so its eight seconds of hostility would run out while a player thinks: kept alive
    // against an enemy in the fight (the held ones' own timers are moved along by the gate).
    void KeepInCombat(CombatSystem combat, Creature c)
    {
        var factions = _world.Factions;
        foreach (var e in _order!.Entries)
            if (e.Id != c.Id && _world.Get<Creature>(e.Id) is { } foe && Fights(foe) && (factions.IsEnemy(c, foe) || factions.IsEnemy(foe, c)))
            {
                combat.RecordScriptHostility(c, foe, _world.Time, damage: true);
                return;
            }
    }
}
