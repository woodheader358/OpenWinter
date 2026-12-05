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

    /// <summary>换人后等镜头滑到当前行动者再动手（秒）。和客户端 `Main.GlideToView` 的速度大致对齐。</summary>
    public const float TurnSettle = 0.45f;

    /// <summary>遭遇里「暂时找不到互为敌人的两个」时的宽限（秒）：刷怪/换区域都会短暂出现这种情况。</summary>
    public const float UnopposedGrace = 2f;

    /// <summary>刚开打的这段时间里，即使还没建立敌对关系也不散伙（僵尸先是「在战斗」、之后才结仇）。</summary>
    public const float OpposedStartGrace = 2f;

    /// <summary>
    /// AI 回合在「这一轮的攻击都打完、也没别的动作」之后再等这么久就结束。
    /// 必须盖过最后一击的落地延迟（<c>CombatSystem.ImpactDelay = 0.55 s</c>），否则最后一击的伤害会被回合结束吞掉。
    /// </summary>
    public const float AiEndIdle = 0.7f;






    // What started the encounter that is to begin at the next step (the event comes in the middle of an attack order).
    uint _startA, _startB;
    // Of the turn under way: seconds spent acting, and seconds with nothing queued.
    double _acted, _idle;
    /// <summary>从什么时候起「没有互为敌人的人」（0 = 有）。</summary>
    double _unopposedSince;

    /// <summary>这一场什么时候开打的（刚开打的一两秒里不因「暂时不是敌人」散伙）。</summary>
    double _openedAt;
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
            // 同样要求「这名敌人真的在和我们打」（只有玩家自己在找目标不算）
            var foe = fighting.FirstOrDefault(o => o != first && Hostile(first, o) && Engaged(first, o));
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
            if (TakeUp()) { _takeUpUntil = 0; _startA = _startB = 0; _openedAt = _world.Time; return; }
        }
        if (_order == null)
        {
            if (_startA == 0) return;
            var (a, b) = (_world.Get<Creature>(_startA), _world.Get<Creature>(_startB));
            _startA = _startB = 0;
            // 开局条件（主人要求）：**至少有一名敌人真的在和玩家/同伴作战**才投先攻。
            // 只有玩家自己「在战斗中（找目标）」不算；敌人只是被标记在战斗、却不是冲着我们来的，也不算。
            // 我方发起突袭：我们这边在战斗中、对方与我们敌对（哪怕它还没发现我们）也可以开，
            // 这样突袭轮只有我们行动，之后进入第 1 轮。`Engaged` 只要求“有人在和我们打”，太严。
            // 开局还要满足 `Opposed()` 的同一条敌对判据（IsEnemy 任一方向），否则一开就会被 `!Opposed()` 结束 —— 这就是「假回合制」。
            // 主人要求：**对方没发现我方就不进回合制**。只认 `Engaged`（敌人在战斗中且攻击目标是玩家/同伴），
            // 不再接受「我方发起但对方还没察觉」的突袭开局。
            if (a != null && b != null && Enabled(_world) && Engaged(a, b) && Hostile(a, b)) Begin(a, b);
            else if (a != null && b != null && Enabled(_world)) Note($"hold: a={Fights(a)} b={Fights(b)} engaged={Engaged(a, b)}");
            if (_order == null) return;
            Hooked();
            _openedAt = _world.Time;
        }
        if (!Enabled(_world) || Barred(_world.Get(_area) as Areas.Area)) { Note($"close: enabled={Enabled(_world)} barred={Barred(_world.Get(_area) as Areas.Area)}"); Finish(combat); return; }
        if (!Opposed())
        {
            // 刚开打的一两秒里，敌对关系可能还没建立（僵尸是先被判定「在战斗」、之后才结仇的），
            // 这时不能立刻散伙，否则就是「闪一下的假回合制」。开打超过 OpposedStartGrace 之后，
            // 全员还在战斗却彼此不再是敌人（阵营被改友好了之类）就立刻结束。
            if (_world.Time - _openedAt < OpposedStartGrace) return;
            bool joining = _order!.Entries.Any(e => _world.Get<Creature>(e.Id) is { } cc && !cc.IsDead && cc.Area != null && !Fights(cc));
            if (!joining) { Note("unopposed: nobody joining → finish"); Finish(combat); return; }
            // 还有人在战斗、只是暂时凑不出一对敌人（刚刷出来的怪还没进战斗、对手在切区域）：
            // 给 2 秒宽限，免得「一开打就结束」的假回合制（主人反馈：点僵尸会闪一下回合制）。
            if (_unopposedSince == 0) { _unopposedSince = _world.Time; return; }
            if (_world.Time - _unopposedSince < UnopposedGrace) return;
            Finish(combat);
            return;
        }
        _unopposedSince = 0;
        if (_world.Get<Creature>(_order.Current) is not { } c0)
        {
            // Current == 0：没有人在行动（例如有人 Leave 时把 Current 清了）。推进一次；若推进后仍没人，
            // 就结束这场遭遇，避免每秒两次空转（日志里 `skip turn: no creature 0` 那一串）。
            Note($"skip turn: no creature {_order.Current}");
            Next(combat);
            if (_order != null && _order.Current == 0)
            {
                Note("no-turn: current still 0 after Next → finish");
                Finish(combat);
            }
            return;
        }
        if (!Fights(c0) || c0.Area!.Id != _area)
        {
            Note($"skip turn: current={_order.Current} fights={Fights(c0)}");
            Next(combat);
            return;
        }
        var c = c0;
        KeepInCombat(combat, c);
        Walked(c);
        // 这一轮的攻击打完了没有：看攻击计划（SwingsExhausted），不看动作队列——
        // AttackAction 只要目标还在就永远 InProgress（所以「队列非空」会一直为真 → 硬等 6 秒）。
        bool owingSwings = combat.TargetOf(c) != GameObject.InvalidId && !combat.SwingsExhausted(c);
        // 走位：AI 接近目标的 MoveAction 挂在战斗状态里（CombatState.Approach），不在动作队列；
        // 还有直接给方向/给目标点的走法。这些没走完之前不能结束回合（否则会把敌人停在半路）。
        bool moving = c.MoveDirection != System.Numerics.Vector3.Zero || c.MoveGoal != null
            || combat.State(c).Approach != null || c.Actions.Count > 0 && c.Actions[0] is MoveAction;
        bool otherWork = c.Actions.Count > 0 && c.Actions[0] is not Combat.AttackAction;
        bool waits = Awaited(c);
        if (owingSwings || otherWork || moving) { _acted += dt; _idle = 0; } else if (!waits) _idle += dt;
        // 玩家操控的角色**不自动结束回合**：由玩家按「结束回合」按钮。AI 仍按时间（6 秒）或闲置（0.5 秒）结束。
        // 没动作可用（这一轮的攻击都打完了、也没有别的排队动作）就结束回合；6 秒只作极端兜底。
        if (!waits && (!owingSwings && !otherWork && !moving && _idle >= AiEndIdle || _acted >= ForkTurnOrder.RoundSeconds)) Next(combat);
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

    /// <summary>
    /// 这一对里有没有「真的在和玩家/同伴作战的敌人」：敌方**在战斗中**、与我们敌对，
    /// 并且它的攻击目标是我们这边的生物（玩家本人或同伴）。只有玩家自己在战斗中不算。
    /// </summary>
    bool Engaged(Creature a, Creature b)
    {
        if (!Fights(a) || !Fights(b)) return false;
        var combat = _world.System<CombatSystem>();
        foreach (var (self, foe) in new[] { (a, b), (b, a) })
        {
            if (!IsOurs(self) || !_world.Factions.IsEnemyOf(foe, self)) continue;
            if (!Fights(foe)) continue;
            var target = _world.Get<Creature>(combat.TargetOf(foe));
            if (target != null && IsOurs(target)) return true;
        }
        return false;
    }


    /// <summary>和 `Opposed()` 完全一致的敌对判据：任一方向 `IsEnemy`（声望 ≤ 10）。</summary>
    bool Hostile(Creature a, Creature b) => _world.Factions.IsEnemy(a, b) || _world.Factions.IsEnemy(b, a);

    /// <summary>玩家这边的人：玩家操控的角色、PC（同伴）或玩家自己。</summary>
    bool IsOurs(Creature c) => c.HasPlayer || c.IsPC;

    /// <summary>回合制诊断：把遭遇的生命周期写进性能日志（排查「假回合制一闪而过」）。</summary>
    public static void Note(string what)
    {
        try { OpenWinter.Game.Diagnostics.PerfLog.Append($"[turn] {what}"); } catch { }
    }

    void Finish(CombatSystem combat)
    {
        Note($"Finish: order={(_order != null)} entries={_order?.Entries.Count ?? 0} current={_order?.Current ?? 0} round={_order?.Round ?? -1}");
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
