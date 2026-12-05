using System.Numerics;
using OpenWinter.Game.Objects;
using OpenWinter.Game.Rules;
using OpenWinter.Game.Scripting;

namespace OpenWinter.Game.Combat;

/// <summary>
/// Combat rounds. Every creature with an attack target fights in rounds: at the start of a round it plans
/// its attacks (<see cref="ICombatRules.PlanRound"/>) and makes them at the original's times in the round
/// (<see cref="AttackTimes"/>), closing to weapon range first. As in the original, a round of attacks lasts
/// 5 seconds with one attack and 5.5 with more for an NPC attacking a passive target; a player in melee
/// adds half a second. A creature that is only defending has six-second rounds. Each attack is resolved by <see cref="Resolve"/> (attack roll,
/// concealment, parry, deflection, critical confirmation, damage through <see cref="HitPoints.Damage"/>,
/// special attack side effects, on-hit properties, cleave). Attacks of opportunity, special attacks
/// (ActionUseFeat), whirlwind attacks and touch attacks are here too. Raises OnPhysicalAttacked
/// (every attack), OnEndCombatRound and, via the hit point rules, OnDamaged and OnDeath,
/// and sends clients an <c>attack</c> notify per swing (docs/notify/combat.md).
/// </summary>
public sealed partial class CombatSystem : IWorldSystem
{
    public const float RoundSeconds = 6f;
    // Native ordinary ranged attacks begin without closing at 40 m, but approach at 40.3 m.
    // The ranges.2da weapon rows and baseitems MaxRange do not control this boundary.
    const float RangedReach = 40f;
    readonly World _world;
    /// <summary>Weapon rules changed at run time (NWNX_Weapon); they outlive a change of <see cref="Rules"/>.</summary>
    public readonly WeaponRuleOverrides WeaponOverrides = new();
    readonly Dictionary<uint, CombatState> _states = new();
    public ICombatRules Rules;
    /// <summary>Dice for every combat roll; tests inject <see cref="ScriptedDice"/>.</summary>
    public IDice Dice = new RandomDice();
    /// <summary>Independent presentation rolls: voice selection must not consume scripted combat dice.</summary>
    public IDice VoiceDice = new RandomDice(new Random());

    /// <summary>Raised after every resolved attack (normal, opportunity, cleave, whirlwind, riposte).</summary>
    public event Action<AttackOutcome>? AttackResolved;

    /// <summary>
    /// A creature went into combat (GetIsInCombat turned true), and against what when that is known: its attack
    /// target, the one that attacked it, or the other side of a harmful spell or of scripted damage. Not raised
    /// again for a creature already in combat that takes on another foe (see <see cref="AttackResolved"/> for those).
    /// </summary>
    public event Action<Creature, GameObject?>? CombatEntered;
    /// <summary>A creature left combat (hostility ran out, it died, or its combat state was cleared).</summary>
    public event Action<Creature>? CombatLeft;

    /// <summary>
    /// The creatures whose round boundaries are driven from outside (a fork addition for turn-based combat; null or
    /// false: the six-second clock, as ever). For those the clock neither ends nor restarts a round, the per-round
    /// allowances and <see cref="TurnEconomy.NewRound"/> are renewed only by <see cref="BeginRound"/>, and
    /// OnEndCombatRound runs only from <see cref="EndRound"/>. An attack order still plans one round of attacks when
    /// the creature is in reach, and swings it; no second one starts before the next <see cref="BeginRound"/>.
    /// </summary>
    public Func<Creature, bool>? RoundDriver;

    bool Driven(Creature c) => RoundDriver?.Invoke(c) == true;

    /// <summary>
    /// Asked before each swing of a driven creature's round of attacks (a fork addition for the turn budget), with the
    /// swing's number in the round from 1. False: no more swings this round, and the attack order stays. While it is
    /// set, starting the round of attacks does not note the standard action for a driven creature: whoever answers
    /// does. Attacks of opportunity and other swings outside the round's own do not come here. Not saved.
    /// </summary>
    public Func<Creature, int, bool>? SwingGate;

    /// <summary>A driven creature's round begins: its actions and per-round allowances are renewed and it may start a round of attacks.</summary>
    public void BeginRound(Creature c)
    {
        var s = State(c);
        s.RoundOpen = true;
        s.RoundStart = -1;
        s.DefenceStart = _world.Time;
        s.CounterStart = _world.Time;
        s.AttacksOfOpportunity = s.Parries = s.Deflections = s.Cleaves = s.CircleKicks = 0;
        s.EpicDodgeUsed = false;
        TurnEconomy.NewRound(c);
        if (c.HasPlayer) OpenWinter.Game.Rules.PrcManeuvers.OnRoundStart(_world, c);
    }

    /// <summary>A driven creature's round ends: attacks it has not made are lost, a cast's round is over, and its OnEndCombatRound runs.</summary>
    public void EndRound(Creature c)
    {
        var s = State(c);
        s.RoundOpen = false;
        s.RoundStart = -1;
        s.NextAttack = s.Plan.Count;
        s.DefenceStart = _world.Time;
        s.SpellRoundEnd = Math.Min(s.SpellRoundEnd, _world.Time);
        if (s.SpellEorDue >= 0)
        {
            s.SpellEorDue = -1;
            if (!c.HasPlayer && c.ActionModes.Contains(CombatK.ModeDefensiveCast))
                Requests.AbilityRequests.ApplyCombatMode(_world, c, CombatK.ModeDefensiveCast, false);
        }
        DropScriptedModes(c);
        if (!c.IsDead) RunEndRound(c);
    }

    /// <summary>
    /// A gate held the creature for <paramref name="seconds"/> (<see cref="ActGates"/>): everything of its own that
    /// is timed moves along, so that none of it comes due at once when it is let go.
    /// </summary>
    internal void Held(Creature c, double seconds)
    {
        if (!_states.TryGetValue(c.Id, out var s)) return;
        if (s.RoundStart >= 0) s.RoundStart += seconds;
        if (s.DefenceStart >= 0) s.DefenceStart += seconds;
        if (s.SpellEorDue >= 0) s.SpellEorDue += seconds;
        s.SpellRoundEnd += seconds;
        s.CounterStart += seconds;
        s.LastSwingAt += seconds;
        s.LastHostile += seconds;
        s.ScriptHostilityUntil += seconds;
        for (int i = 0; i < s.StepTimes.Count; i++) s.StepTimes[i] += seconds;
        for (int i = 0; i < s.ExtraOpportunities.Count; i++) s.ExtraOpportunities[i] = (s.ExtraOpportunities[i].Due + seconds, s.ExtraOpportunities[i].Target);
    }

    /// <summary>Puts a creature in combat without an attack order of its own; false when it already was.</summary>
    bool Engage(Creature c, GameObject? foe)
    {
        if (c.InCombat) return false;
        c.InCombat = true;
        _world.MarkChanged(c);
        OpenWinter.Game.Rules.PrcManeuvers.RefreshOnEncounterStart(_world, c);
        CombatEntered?.Invoke(c, foe);
        return true;
    }

    /// <summary>For the one place that takes a creature out of combat past this system (ClearAllActions(TRUE)).</summary>
    internal void TellLeft(Creature c) => CombatLeft?.Invoke(c);

    /// <summary>
    /// How long a creature stays in combat (GetIsInCombat) after its last attack or the last attack on it, with or
    /// without an attack order: about eight seconds on nwserver (ai_queries "cs"), as for script hostility.
    /// </summary>
    public const double HostilitySeconds = 8;

    /// <summary>本 tick 里「仍是别人攻击目标」的生物 id（被追击时不脱战用）。</summary>
    readonly HashSet<uint> _engaged = new();

    public sealed class CombatState
    {
        public uint Target = GameObject.InvalidId;
        /// <summary>GetAttackTarget: the target of the creature's last swing, until its attack order is cleared or the
        /// target dies (nwserver ai_queries: invalid while it walks up and after ClearAllActions, set again at the next swing).</summary>
        public uint SwingTarget = GameObject.InvalidId;
        /// <summary>Start of the current round of attacks (-1 for none); it ends after <see cref="RoundLength"/>.</summary>
        public double RoundStart = -1;
        public float RoundLength = RoundSeconds;
        /// <summary>A creature whose rounds are driven from outside is between BeginRound and EndRound: it may start a round of attacks.</summary>
        public bool RoundOpen;
        public float PlayerMeleeExtra;
        // A cast's eligibility interval survives recovery and action-queue clearing.
        // It does not hold up movement, waits, or other noncombat actions.
        public double SpellRoundEnd;
        /// <summary>Defensive Casting turned on by script while this non-player creature's round was running: it takes
        /// effect when its next attack round starts (<see cref="SetDefensiveCasting"/>).</summary>
        public bool PendingDefensiveCast;
        /// <summary>When the current spell round's OnEndCombatRound falls (-1 for none).</summary>
        public double SpellEorDue = -1;
        /// <summary>Start of the current defending round (in combat without attacking), or -1.</summary>
        public double DefenceStart = -1;
        public List<PlannedAttack> Plan = new();
        public int NextAttack;
        /// <summary>Request 340: the round's natural claws that hit one foe (rend), null when none has.</summary>
        public RendState? Rend;
        /// <summary>What each hand has hit in this round of attacks.</summary>
        public HandHits Hands = new();
        /// <summary>Attacks of opportunity swung outside the plan this round (they take the first attack numbers).</summary>
        public int OpportunitySwings;
        public uint LastAttacker = GameObject.InvalidId;
        public AttackOutcome? LastAttack;
        public uint LastWeapon = GameObject.InvalidId;
        public int LastAttackType, LastAttackMode;
        /// <summary>Last time this object attacked or was attacked (InCombat lasts a round after).</summary>
        public double LastHostile = -100;
        /// <summary>Following its target into another area (AttackAction): no rounds meanwhile (measured: the original
        /// fires no OnEndCombatRound while a pursuer is on its way).</summary>
        public bool Pursuing;
        /// <summary>Separate lifetime for harmful script events and direct damage, without an attack target.</summary>
        public double ScriptHostilityUntil;
        /// <summary>Feat attack queued by ActionUseFeat for the next attack (FEAT_*), or -1.</summary>
        public int PendingFeat = -1;
        /// <summary>Smite Undead goes with the pending Smite Evil (Hunter of the Dead).</summary>
        public bool PendingUndead;
        public int PendingSubFeat;
        /// <summary>A readied Vicious Strike: the caster it waits for, until when (<see cref="World.RuleTime"/>) and where it was readied.</summary>
        public (uint Target, double Until, Vector3 From)? Ready;
        // Per-round allowances.
        public double CounterStart = -100;
        public int AttacksOfOpportunity, Parries, Deflections, Cleaves, CircleKicks;
        public bool EpicDodgeUsed;
        /// <summary>Hostile creatures in melee reach at the last step (for attacks of opportunity when they move away).</summary>
        public HashSet<uint> Threatened = new();
        /// <summary>A cast's attack of opportunity owed by a creature that wasn't fighting: the first swing of its next round.</summary>
        public uint OpportunityNextRound = GameObject.InvalidId;
        /// <summary>A cast's attack of opportunity owed by a creature already fighting: one extra swing, due at <c>Due</c>.</summary>
        public readonly List<(double Due, uint Target)> ExtraOpportunities = new();
        /// <summary>When its last swing of a round started.</summary>
        public double LastSwingAt = -100;
        /// <summary>
        /// The facing it had before fighting turned it toward its target where it stands, and where it stood (null once it
        /// moves): the original doesn't turn a creature attacking in place, so attacks of opportunity judge "facing away"
        /// by this (<see cref="OpportunityFacing"/>).
        /// </summary>
        public float? StandFacing;
        /// <summary>Where it was when it last stood still with <see cref="StandFacing"/> (combat steps move it from there).</summary>
        public Vector3 StandPos, StandOrigin;
        public MoveAction? Approach;
        /// <summary>The round a player was last told its reach weapon can't strike so close.</summary>
        public double ReachToldRound = -2;
        /// <summary>The shooter that has to be loaded again before its next shot (fork_weaponuse Reload), and the round a full-round loading took.</summary>
        public uint Unloaded = GameObject.InvalidId;
        public double ReloadRound = -2;
        // Sideways steps between rounds of melee (CombatSystem.Steps).
        public bool StepsPlanned;
        public readonly List<double> StepTimes = new();
        public int StepSign = 1, StepsTaken;
        /// <summary>This round's step is an archer's step back (<see cref="RangedBackStepRange"/>).</summary>
        public bool BackStep;
    }

    public CombatSystem(World world)
    {
        _world = world;
        Rules = new CreatureCombatRules(world);
    }

    public int Order => 10;

    public CombatState State(GameObject o)
    {
        if (!_states.TryGetValue(o.Id, out var s)) _states[o.Id] = s = new CombatState();
        return s;
    }

    public CombatState? TryState(GameObject o) => _states.GetValueOrDefault(o.Id);

    /// <summary>The object a creature is attacking (OBJECT_INVALID when none).</summary>
    public uint TargetOf(GameObject o) => _states.TryGetValue(o.Id, out var s) && _world.Get(s.Target) != null ? s.Target : GameObject.InvalidId;

    public bool IsInCombat(Creature c) => _states.TryGetValue(c.Id, out var s) && _world.Get(s.Target) != null;

    /// <summary>Earliest next ordinary cast, preserving the current attack round's measured length.</summary>
    public double NextCastTime(Creature c)
    {
        if (TryState(c) is not { } s) return 0;
        return Math.Max(s.SpellRoundEnd, s.RoundStart < 0 ? 0 : s.RoundStart + s.RoundLength);
    }

    /// <summary>
    /// A cast's round. Unless <paramref name="endRoundEvent"/> is false, OnEndCombatRound fires when it ends, in combat or
    /// not, and a creature still in combat without an attack has its next round end three seconds later, then every six
    /// (nwserver ai_cast_rounds: Mage Armor out of combat ends a round 6 s after the cast began; Magic Missile at an
    /// enemy, 6 and 9 s; two spells in a row, 6, 12 and 15 s).
    /// </summary>
    public void BeginSpellRound(Creature c, float seconds, bool endRoundEvent = true)
    {
        var s = State(c);
        s.SpellRoundEnd = _world.Time + seconds;
        if (endRoundEvent) s.SpellEorDue = s.SpellRoundEnd;
    }

    /// <summary>Whether the creature's own combat round (an attack round or a cast's or item use's round) is running.</summary>
    public bool RoundRunning(Creature c) => TryState(c) is { } s
        && (_world.Time < s.SpellRoundEnd || s.RoundStart >= 0 && _world.Time - s.RoundStart < s.RoundLength);

    /// <summary>
    /// SetActionMode(ACTION_MODE_DEFENSIVE_CAST) on a non-player creature. Turned on while its round is running, the
    /// mode only takes effect when its next attack round starts (a cast's round doesn't apply it); until then
    /// GetActionMode reads FALSE and casts provoke (nwserver cast_provoke defmid).
    /// Returns false when the mode was deferred.
    /// </summary>
    public bool SetDefensiveCasting(Creature c, bool on)
    {
        var s = State(c);
        if (!on) { s.PendingDefensiveCast = false; return true; }
        if (c.HasPlayer || c.ActionModes.Contains(CombatK.ModeDefensiveCast) || !RoundRunning(c)) return true;
        s.PendingDefensiveCast = true;
        return false;
    }

    CreatureCombatRules? Creature => Rules as CreatureCombatRules;

    /// <summary>Starts (or retargets) attacks against a target. Retargeting keeps the current round's timing.</summary>
    public void Attack(Creature attacker, GameObject target)
    {
        // The dead and the absent can't be fought: taking them as a target would end the round at once, every tick.
        if (attacker == target || attacker.IsDead || target.IsDestroyed || HitPoints.IsDead(target) || target.Area != attacker.Area) return;
        if (!_world.PvpAllows(attacker, target)) return; // the server's PvP setting forbids it
        // 回合制：一接战就掷先攻、开遭遇，别等第一下打出去（原版 NWN 也是在战斗开始时投先攻）。
        if (target is Creature foe && foe != attacker && ForkTurnBased.Enabled(_world)
            && _world.System<ForkTurnBased>() is { Order: null } tb)
            tb.Begin([(attacker, true), (foe, true)]);
        var s = State(attacker);
        if (s.Target != target.Id && TargetChange(attacker, s.Target, target, automatic: false) is { } chosen) target = chosen;
        s.Target = target.Id;
        s.DefenceStart = -1;
        // The first round starts when the attacker is in reach (Step), not at the order: on nwserver the round clock
        // of an attacker that walks up starts at its arrival (ai_queries "act").
        EnterCombat(attacker, target);
    }

    /// <summary>Puts a creature in combat (a player sees her initiative roll) if it isn't already.</summary>
    public void EnterCombat(Creature attacker, GameObject? foe = null)
    {
        if (attacker.InCombat) return;
        State(attacker).LastHostile = _world.Time;
        // 一进战斗（投完先攻）就开始 6 秒的轮时钟：即使这个生物只施法、从不平砍，
        // 回合进度条也要在走，动作也要每 6 秒刷新（DefenderRound 用这个起点）。
        State(attacker).DefenceStart = _world.Time;
        // A player going into combat: NWNX_ON_COMBAT_ENTER (players only).
        var ev = attacker.IsPC ? Nwnx.NwnxEvent.Begin(_world, "NWNX_ON_COMBAT_ENTER", attacker) : null;
        ev?.Before();
        using var after = new Nwnx.NwnxEvent.AfterScope(ev);
        attacker.InCombat = true;
        _world.MarkChanged(attacker);
        // 遭遇开始：动作记录清零（时间戳式过期，这里只需要清一次）
        TurnEconomy.ResetForEncounter(attacker);
        // 九剑：一场遭遇开始时，所有已准备的招式都是未消耗的
        OpenWinter.Game.Rules.PrcManeuvers.RefreshOnEncounterStart(_world, attacker);
        // 回合制里「进战斗」的那条先攻行不打了：真正决定顺序的是遭遇掷的那一次（ForkTurnBased.Begin），
        // 两条一起打会看到两个不一样的先攻值。
        if (attacker.HasPlayer && !ForkTurnBased.Enabled(_world)) TellInitiative(attacker);
        CombatEntered?.Invoke(attacker, foe);
    }

    /// <summary>A player going into combat sees an initiative roll, as in the original: d20 + Dexterity + initiative feats.</summary>
    void TellInitiative(Creature c)
    {
        int bonus = Initiative(c) + InitiativeOnce(c);
        int roll = Dice.Roll(20);
        _world.Output?.SendFeedback(c, $"{Name(c)} : Initiative Roll : {roll + bonus} : ({roll} + {bonus} = {roll + bonus})", FeedbackKind.Initiative);
    }

    readonly Dictionary<uint, (int Bonus, double At)> _initiativeOnce = new();

    /// <summary>
    /// The one-time bonus armed for initiative (ForkOnceBonus), spent by the first roll that asks; another roll made
    /// for the same entry into combat (the line the player reads, the turn order) gets the same number.
    /// </summary>
    public int InitiativeOnce(Creature c)
    {
        int n = ForkOnceBonus.TakeInitiative(_world, c);
        if (n > 0) { _initiativeOnce[c.Id] = (n, _world.GameTime); return n; }
        if (_initiativeOnce.TryGetValue(c.Id, out var had))
        {
            if (_world.GameTime - had.At < 1) return had.Bonus;
            _initiativeOnce.Remove(c.Id);
        }
        return 0;
    }

    /// <summary>What a creature adds to its initiative roll: Dexterity, the initiative feats, and what scripts and the fork's rules add.</summary>
    public int Initiative(Creature c)
    {
        int bonus = CreatureRules.AbilityModifier(_world, c, NwRules.AbilityDex);
        if (HasFeat(c, FeatImprovedInitiative)) bonus += RI("IMPROVED_INITIATIVE_BONUS", 4);
        if (HasFeat(c, FeatEpicSuperiorInitiative)) bonus += RI("EPIC_SUPERIOR_INITIATIVE_BONUS", 8);
        if (HasFeat(c, FeatBlooded)) bonus += RI("BLOODED_INITIATIVE_BONUS", 2);
        if (HasFeat(c, FeatThug)) bonus += RI("THUG_INITIATIVE_BONUS", 2);
        bonus += c.Overrides?.InitiativeModifier ?? 0;
        bonus += ForkInitiative.Bonus(_world, c);   // 接口 202: initiative bonus effects
        bonus += OpenWinter.Game.Rules.ForkBonuses.ToInitiative(_world, c);   // request 345
        bonus += OpenWinter.Game.Rules.ForkLanguageExtras.InitiativeBonus(_world, c);   // request 349 X1
        if (ForkClassRules.Pnp(_world)) bonus += ForkClassRules.AbilityCheck(_world, c, NwRules.AbilityDex);   // initiative is a Dexterity check
        return bonus + DervishRules.InitiativeBonus(_world, c) + ForkRogueClassRules.InitiativeBonus(_world, c);
    }

    const int FeatImprovedInitiative = 377, FeatBlooded = 379, FeatThug = 402, FeatEpicSuperiorInitiative = 753;

    /// <summary>
    /// Ends every attack on <paramref name="victim"/> now (nwserver: a dead or raised player is nobody's attack
    /// target any more; a monster that was fighting her does not follow her to the death temple or the respawn
    /// area). Attack actions aimed at her are cancelled, pursuit included, and their owners leave combat.
    /// </summary>
    public void StopAttacksOn(GameObject victim)
    {
        foreach (var (id, s) in _states.ToList())
        {
            if (s.Target != victim.Id && s.SwingTarget != victim.Id) continue;
            if (_world.Get(id) is not Creature attacker) continue;
            foreach (var action in attacker.Actions.ToList())
                if (action is AttackAction attack && attack.Target == victim.Id)
                {
                    attack.Cancel(_world, attacker);
                    attacker.Actions.Remove(action);
                }
            Stop(attacker);
        }
    }

    /// <summary>The two stop attacking each other (a parley made, request 349); other fights go on.</summary>
    public void StopBetween(Creature a, Creature b)
    {
        foreach (var (attacker, victim) in new[] { (a, b), (b, a) })
        {
            bool aimed = _states.TryGetValue(attacker.Id, out var s) && (s.Target == victim.Id || s.SwingTarget == victim.Id);
            foreach (var action in attacker.Actions.ToList())
                if (action is AttackAction attack && attack.Target == victim.Id)
                {
                    attack.Cancel(_world, attacker);
                    attacker.Actions.Remove(action);
                    aimed = true;
                }
            if (aimed) Stop(attacker);
        }
    }

    /// <summary>
    /// Ends an attack order. Unless <paramref name="leaveCombat"/>, the creature stays in combat until the hostility
    /// times out (nwserver ai_queries: ClearAllActions keeps GetIsInCombat true, ClearAllActions(TRUE) ends it).
    /// </summary>
    public void Stop(Creature attacker, bool leaveCombat = true)
    {
        if (_states.TryGetValue(attacker.Id, out var s))
        {
            s.Target = GameObject.InvalidId;
            s.SwingTarget = GameObject.InvalidId;
            s.PendingFeat = -1;
            if (s.Approach != null) { s.Approach.Cancel(_world, attacker); s.Approach = null; }
        }
        if (leaveCombat && attacker.InCombat) LeaveCombat(attacker);
    }

    /// <summary>
    /// GetAttemptedAttackTarget: the target of the current attack order, except while walking up to it (nwserver
    /// <summary>
    /// 把这一轮的攻击计划整体往前挪 `seconds` 秒：回合制里 AI 的回合开始时用它「快进」，
    /// 让排好的挥击在零点几秒内全部落地，之后这一回合就能立刻结束（不用挂满 6 秒）。
    /// </summary>
    public void FastForwardRound(Creature c, double toAtLeast)
    {
        if (_states.TryGetValue(c.Id, out var s) && s.RoundStart >= 0 && s.RoundStart > toAtLeast) s.RoundStart = toAtLeast;
    }


    /// <summary>
    /// 这一轮的攻击计划是不是已经全部打出去了：回合制判断「还有没有事要做」用它，
    /// 而不是「动作队列里有没有攻击动作」——攻击动作只要目标还在就永远 InProgress。
    /// </summary>
    public bool SwingsExhausted(Creature c) =>
        _states.TryGetValue(c.Id, out var s) == false || s.Plan.Count == 0 || s.NextAttack >= s.Plan.Count;
    /// ai_queries: valid as the order starts, invalid during the walk, valid again on arrival).
    /// </summary>
    public uint AttemptedTarget(GameObject o)
    {
        var s = TryState(o);
        if (s?.Approach != null) return GameObject.InvalidId;
        if (o.Actions.Count > 0 && o.Actions[0] is AttackAction order && _world.Get(order.Target) != null) return order.Target;
        return s != null && _world.Get(s.Target) != null ? s.Target : GameObject.InvalidId;
    }

    /// <summary>
    /// GetAttackTarget (see <see cref="CombatState.SwingTarget"/>); also none for a creature that can't move whose target
    /// is out of its reach (<see cref="ReportedTarget"/>).
    /// </summary>
    public uint SwingTargetOf(GameObject o)
    {
        if (!_states.TryGetValue(o.Id, out var s) || _world.Get(s.SwingTarget) == null) return GameObject.InvalidId;
        return o is Creature c && s.SwingTarget == s.Target && ReportedTarget(c) == GameObject.InvalidId ? GameObject.InvalidId : s.SwingTarget;
    }

    void StartRound(Creature c, CombatState s)
    {
        // NWNX_ON_START_COMBAT_ROUND around planning the round (nwnx_events_combat).
        var ev = Nwnx.NwnxEvent.Begin(_world, "NWNX_ON_START_COMBAT_ROUND", c)?.AddObject("TARGET_OBJECT_ID", s.Target);
        ev?.Before();
        StartRoundNow(c, s);
        ev?.After();
    }

    void StartRoundNow(Creature c, CombatState s)
    {
        s.RoundStart = _world.Time;
        // A driven creature's round began at BeginRound: this only plans its attacks.
        if (!Driven(c))
        {
            // 一轮开始 = 动作刷新（标准/迅捷/立即，以及 PRC 的迅捷/移动标记）
            TurnEconomy.NewRound(c);
            // 十字军：每轮开始再授予 1 个扣着的招式（原生，替代 PRC 的 tob_cru_*）
            if (c.HasPlayer) OpenWinter.Game.Rules.PrcManeuvers.OnRoundStart(_world, c);
            // PnP：借机攻击次数在「自己的一轮开始」时刷新（引擎原本是固定 6 秒一拍）
            if (TurnEconomy.PnpMode) s.AttacksOfOpportunity = 0;
        }
        // 开启一轮攻击 = 这次攻击消耗本轮的标准动作（记住，别让「标」永远点不亮）
        if (c.HasPlayer && !(SwingGate != null && Driven(c))) TurnEconomy.Note(_world, c, TurnEconomy.Standard);
        TwoHandedWeapons.FreeOffHand(_world, c);
        OpenWinter.Game.Rules.ForkRun.Stop(_world, c);                 // a run ends with an attack
        s.Plan = DervishRules.StartRound(_world, c, Rules.PlanRound(c).ToList());
        s.Hands = new HandHits();
        s.Rend = null;
        // An attack of opportunity owed from a cast is this round's first swing, on top of its own attacks.
        if (_world.Get(s.OpportunityNextRound) is Creature owed && owed.Area == c.Area && !owed.IsDead)
            s.Plan.Insert(0, new PlannedAttack { Weapon = Creature is { } rules ? OpportunityWeapon(rules, c) : null, OpportunityTarget = owed.Id });
        s.OpportunityNextRound = GameObject.InvalidId;
        s.NextAttack = 0;
        s.OpportunitySwings = 0;
        s.StepsPlanned = false;
        s.StepTimes.Clear();
        s.StepsTaken = 0;
        s.RoundLength = MutualRoundLength(c, s);
        if (s.PendingDefensiveCast)
        {
            s.PendingDefensiveCast = false;
            Requests.AbilityRequests.ApplyCombatMode(_world, c, CombatK.ModeDefensiveCast, true);
        }
    }

    /// <summary>
    /// Two creatures attacking each other slow each other down in the original (their swings and reactions take
    /// turns) and fall into step: measured on nwserver, a round lasts about 0.4 seconds longer against a foe making
    /// one attack a round (0.15 when both make one), and a second longer against one making more; both take the
    /// longer of the two.
    /// </summary>
    float MutualRoundLength(Creature c, CombatState s)
    {
        int mine = s.Plan.Count;
        s.PlayerMeleeExtra = 0;
        if (_world.Get(s.Target) is not Creature foe || !_states.TryGetValue(foe.Id, out var fs) || fs.Target != c.Id)
        {
            // The same native character as a PC takes half a second longer than
            // its copied NPC in passive-target melee (one, two and six attacks).
            // Ranged and mutually attacking pairs retain their measured timing.
            bool melee = s.Plan.All(a => a.Weapon == null || !(Creature?.Stats(a.Weapon).Ranged ?? false));
            s.PlayerMeleeExtra = c.IsPC && mine > 0 && melee ? 0.5f : 0f;
            return RoundLength(mine) + s.PlayerMeleeExtra;
        }
        int theirs = fs.RoundStart >= 0 ? fs.Plan.Count : Rules.PlanRound(foe).Count;
        if (mine <= 0 || theirs <= 0) return RoundLength(mine);
        static float Slowed(int self, int foe) => RoundLength(self) + (foe >= 2 ? 1f : self <= 1 ? 0.15f : 0.4f);
        return Math.Max(Slowed(mine, theirs), Slowed(theirs, mine));
    }

    /// <summary>How much earlier in its round a hasted creature swings (<see cref="Step"/>).</summary>
    public const float HasteSwingLead = 0.2f;

    /// <summary>Base NPC/passive-target round: 5 seconds for one attack, 5.5 for more, 6 for none.</summary>
    public static float RoundLength(int attacks) => attacks <= 0 ? RoundSeconds : attacks == 1 ? 5f : 5.5f;

    /// <summary>
    /// When each of <paramref name="count"/> attacks falls in the round, in seconds, as measured on the original:
    /// up to three swings about 1.9 seconds apart, each with one or two attacks (the second 0.35 seconds later). Two
    /// attacks (or one, hasted) come 2.25 s apart: nwserver round_idle, 48 gaps each, 2.236 s (two attacks) and 2.27 /
    /// 2.30 s (hasted) on average, range 1.5-2.8.
    /// </summary>
    public static float[] AttackTimes(int count) => count switch
    {
        <= 0 => Array.Empty<float>(),
        1 => new[] { 0.2f },
        2 => new[] { 0.3f, 2.55f },
        3 => new[] { 0.15f, 1.95f, 3.8f },
        4 => new[] { 0.25f, 0.6f, 2.4f, 4.15f },
        5 => new[] { 0.2f, 0.55f, 2.15f, 2.5f, 4.2f },
        6 => new[] { 0.2f, 0.5f, 2.05f, 2.4f, 3.9f, 4.25f },
        _ => Enumerable.Range(0, count).Select(i => 0.2f + i % 3 * 1.9f + i / 3 * 0.35f).OrderBy(t => t).ToArray(),
    };

    /// <summary>
    /// Length of a round whose target died after <paramref name="made"/> of its <paramref name="planned"/> attacks, as
    /// measured on nwserver. It goes by swing (attacks less than half a second apart share one): a kill in the last
    /// swing leaves the round as it was; otherwise the round ends 4.5 s in with two swings, and 3.65 s (first swing)
    /// or 4.65 s (second) with three.
    /// </summary>
    public static float CutShortRound(int planned, int made)
    {
        var times = AttackTimes(planned);
        if (made <= 0 || made > times.Length) return RoundLength(planned);
        int swings = 0, swing = 0;
        for (int i = 0; i < times.Length; i++)
        {
            if (i == 0 || times[i] - times[i - 1] > 0.5f) swings++;
            if (i == made - 1) swing = swings;
        }
        if (swing >= swings) return RoundLength(planned);
        if (swings == 2) return 4.5f;
        return swing == 1 ? 3.65f : 4.65f;
    }

    /// <summary>A round of attacks ends: OnEndCombatRound.</summary>
    /// <summary>
    /// 强制结束这个人当前这一轮攻击（动作队列里插了别的动作时用）。
    /// 结束之后如果它再次拿到攻击指令，会**重新开一轮**：攻击序列从第一击（最高 BAB）重新算，
    /// 而不是接着旧轮的剩余攻击继续打。
    /// </summary>
    public void EndAttackRound(Creature c)
    {
        if (_states.TryGetValue(c.Id, out var s) && s.RoundStart >= 0) FinishRound(c, s);
    }

    void FinishRound(Creature c, CombatState s)
    {
        s.RoundStart = -1;
        // 攻击轮结束后，防御轮的 6 秒时钟从这一刻重新开始。
        // 否则 DefenceStart 可能还停在很久以前（比如进战斗那一刻），
        // 客户端算 now - DefenceStart 会瞬间超过一轮，进度条一跳就满。
        s.DefenceStart = _world.Time;
        // 一轮结束同样刷新动作（不攻击的防御方没有 StartRoundNow，靠这里）
        TurnEconomy.NewRound(c);
        if (c.HasPlayer) OpenWinter.Game.Rules.PrcManeuvers.OnRoundStart(_world, c);
        if (TurnEconomy.PnpMode) s.AttacksOfOpportunity = 0;
        DropScriptedModes(c);
        RunEndRound(c);
    }

    /// <summary>
    /// A creature in combat that isn't attacking gets OnEndCombatRound every six seconds, counted from when its attack
    /// order went (or from when it came into combat), independently of a round of attacks still running out. Measured
    /// on nwserver (parity suite round_idle): an attacker cleared with ClearAllActions() 0.2 s after a swing and given
    /// nothing new gets the round's own event 4.1-4.6 s after the clear and one more 5.8-5.95 s after it; cleared with
    /// ClearAllActions(TRUE) (out of combat until its blow lands) one more 5.85-5.97 s after the blow, and none if the
    /// blow missed; a passive creature being attacked gets one every 6.0 s (combat_round defender.round).
    /// </summary>
    void DefenderRound(Creature c, CombatState s, double now)
    {
        if (!c.InCombat || c.IsDead) { s.DefenceStart = -1; return; }
        if (s.DefenceStart < 0) { s.DefenceStart = now; return; }
        // No defending rounds during a spell round (its own end fires instead).
        if (now < s.SpellRoundEnd) return;
        if (now - s.DefenceStart < RoundSeconds) return;
        s.DefenceStart += RoundSeconds;
        TurnEconomy.NewRound(c);
        if (c.HasPlayer) OpenWinter.Game.Rules.PrcManeuvers.OnRoundStart(_world, c);
        if (TurnEconomy.PnpMode) s.AttacksOfOpportunity = 0;
        RunEndRound(c);
    }

    /// <summary>Resets a creature's per-round allowances (attacks of opportunity, parries, cleaves...) every six seconds.</summary>
    void Counters(CombatState s)
    {
        if (_world.Time - s.CounterStart < RoundSeconds) return;
        s.CounterStart = _world.Time;
        s.AttacksOfOpportunity = s.Parries = s.Deflections = s.Cleaves = s.CircleKicks = 0;
        s.EpicDodgeUsed = false;
    }

    public void Step(float dt)
    {
        double now = _world.Time;
        // 谁还以别人为攻击目标（含跨区域追击）：被盯上的人在「目标失去你」之前不脱战。
        // 一次扫描，避免每个生物都去遍历全场。
        _engaged.Clear();
        foreach (var (sid, st) in _states)
            if (st.Target != GameObject.InvalidId && _world.Get(sid) is Creature { InCombat: true, IsDead: false })
                _engaged.Add(st.Target);
        foreach (var (id, s) in _states.ToList())
        {
            var o = _world.Get(id);
            if (o == null || o.IsDestroyed) { _states.Remove(id); continue; }
            if (o is not Creature c) continue;
            // Held by a gate (World.ActGates): its round stands still and it does not swing; dying still takes it out.
            if (!c.IsDead && _world.ActGates.Holds(c)) continue;
            using var acting = _world.Acting(c);
            bool driven = Driven(c);
            if (!driven) Counters(s);
            if (!driven && s.SpellEorDue >= 0 && now >= s.SpellEorDue && !c.IsDead)
            {
                s.SpellEorDue = -1;
                // A non-player creature's Defensive Casting ends with a cast's round too (cast_provoke defidle: set
                // before a cast, it reads off once that cast's round is over, and the next cast provokes).
                if (!c.HasPlayer && c.ActionModes.Contains(CombatK.ModeDefensiveCast))
                    Requests.AbilityRequests.ApplyCombatMode(_world, c, CombatK.ModeDefensiveCast, false);
                RunEndRound(c);
                if (_world.Get(s.Target) == null && c.InCombat) s.DefenceStart = now - RoundSeconds / 2;
            }
            if (c.IsDead)
            {
                s.Target = GameObject.InvalidId;
                s.SwingTarget = GameObject.InvalidId;
                if (c.InCombat) LeaveCombat(c);
                continue;
            }
            var target = _world.Get(s.Target);
            if (target == null || target.Area != c.Area || target.IsDestroyed || HitPoints.IsDead(target))
            {
                if (s.Approach != null) { s.Approach.Cancel(_world, c); s.Approach = null; }
                s.Target = GameObject.InvalidId;
                // A dead target is no attack target any more (nwserver combat_kill); one gone to another area still is,
                // so the stock AI's next round keeps after it (interarea_pursuit).
                if (target == null || target.IsDestroyed || HitPoints.IsDead(target)) s.SwingTarget = GameObject.InvalidId;
                // Weapon hostility lasts a round; script hostility has its independently measured lifetime.
                if (c.InCombat && now - s.LastHostile >= HostilitySeconds && now >= s.ScriptHostilityUntil)
                {
                    // 还有生物在追/以你为目标 → 维持战斗（隐身、隐形术之类让它失去目标后才会真的脱战）
                    if (_engaged.Contains(c.Id)) s.LastHostile = now;
                    else LeaveCombat(c);
                }
                // A round of attacks in progress still ends on time (sooner when the target died with attacks left);
                // then the creature defends while in combat.
                if (s.Pursuing) { s.RoundStart = -1; continue; }
                if (driven) continue;
                if (s.RoundStart >= 0)
                {
                    if (s.NextAttack < s.Plan.Count) s.RoundLength = Math.Min(s.RoundLength, CutShortRound(s.Plan.Count, s.NextAttack) + s.PlayerMeleeExtra);
                    if (now - s.RoundStart >= s.RoundLength) FinishRound(c, s);
                }
                DefenderRound(c, s, now);
                continue;
            }
            // While it has an attack order the idle six seconds are held (DefenderRound).
            s.DefenceStart = now;
            if (now < s.SpellRoundEnd) continue;
            if (!driven && s.RoundStart >= 0 && now - s.RoundStart >= s.RoundLength)
            {
                DropScriptedModes(c);
                RunEndRound(c);
                if (_world.Get(s.Target) is not { } still || still.Area != c.Area || HitPoints.IsDead(still)) { s.RoundStart = -1; continue; }
                target = still;
                StartRound(c, s);
            }
            if (!CanAttack(c)) continue;

            var main = Creature?.Weapons(c).Main;
            bool ranged = main != null && (Creature?.Stats(main).Ranged ?? false);
            float reach = ranged ? RangedReachOf(c, main) : MeleeReach(c, target);
            float stand = ranged ? RangedDistance(c, target) : MeleeDistance(c, target);
            float dist = Distance2(c, target);
            // Rounds then follow one another while the fight lasts, wherever the target goes.
            if (s.RoundStart < 0 && dist <= reach && s.Approach == null && (!driven || s.RoundOpen)) StartRound(c, s);
            // Out of reach, close in; once closing in, go all the way to where it fights from (unless blocked).
            if (dist > reach || (s.Approach != null && dist > stand + 0.05f))
            {
                // Out of reach upwards: walking up to the target does not help (a flier overhead).
                if (ForkClassRules.VerticalGap(_world, c, target) > reach) continue;
                // Close in, unless the creature is busy with something other than fighting.
                if (c.Actions.Count == 0 || c.Actions[0].ActionType == 3)
                {
                    // Attackers come up to the two creatures' personal spaces (not the 0.3 m more of a plain move).
                    s.Approach ??= new MoveAction
                    {
                        // Reach is measured to a door's origin too: approaching its use point instead could stop out of
                        // reach of a door faced head-on (door_bashed BA), and the attacker would stand there for good.
                        TargetObject = target.Id, TargetOrigin = target is Placeable or Door, Range = stand, Run = true, Timeout = ranged ? 30 : 6,
                        MinRange = target is Creature tc && !ranged ? MoveAction.PersonalSpace(_world, c) + MoveAction.PersonalSpace(_world, tc) : null,
                    };
                    if (s.Approach.Step(_world, c, dt) != ActionStatus.InProgress) s.Approach = null;
                }
                continue;
            }
            if (s.Approach != null) { s.Approach.Cancel(_world, c); s.Approach = null; }
            var times = AttackTimes(s.Plan.Count);
            // Hasted, every swing comes 0.2 s earlier in the round: the first 0.13 s after the round's start, not 0.3
            // (nwserver round_clear re.2.haste, a one-attack bandit hasted: swings 0.0-0.2 s and 2.2-2.3 s into each
            // round).
            if (Rules is CreatureCombatRules && CreatureRules.IsHasted(c))
                times = times.Select(t => Math.Max(0.05f, t - HasteSwingLead)).ToArray();
            bool attackDue = s.NextAttack < s.Plan.Count && now >= s.RoundStart + times[s.NextAttack];
            // Between rounds the attacker steps round its target, facing it all the while.
            if (!attackDue) StepAround(c, s, target, now);
            var face = new Vector2(target.Position.X - c.Position.X, target.Position.Y - c.Position.Y);
            if (s.StandFacing != null && Vector3.DistanceSquared(c.Position, s.StandPos) > 1e-4f) s.StandFacing = null;
            if (face.LengthSquared() > 1e-4f)
            {
                // Players see the turn back to the target (after a step, or as the target moves) only if it is sent.
                float facing = MathF.Atan2(face.Y, face.X);
                bool turned = MathF.Abs(MathF.IEEERemainder(facing - c.Facing, 2 * MathF.PI)) > 0.01f;
                if (turned && s.StandFacing == null) { s.StandFacing = c.Facing; s.StandPos = s.StandOrigin = c.Position; }
                c.Facing = facing;
                if (turned) _world.MarkChanged(c);
            }

            float swing = s.RoundLength / Math.Max(1, s.Plan.Count);
            ExtraOpportunity(c, s, now, swing);
            while (s.NextAttack < s.Plan.Count && now >= s.RoundStart + times[s.NextAttack])
            {
                var planned = s.Plan[s.NextAttack];
                if (driven && SwingGate != null && planned.OpportunityTarget == GameObject.InvalidId
                    && !SwingGate(c, 1 + s.Plan.Take(s.NextAttack).Count(p => p.OpportunityTarget == GameObject.InvalidId)))
                {
                    s.NextAttack = s.Plan.Count;
                    break;
                }
                s.NextAttack++;
                PerformPlanned(c, target, planned, swing);
                if (HitPoints.IsDead(target) || _world.Get(s.Target) != target || c.IsDead) break;
            }
            if (!driven && !s.StepsPlanned && s.NextAttack >= s.Plan.Count && s.Plan.Count > 0 && !c.IsDead && _world.Get(s.Target) == target)
                PlanSteps(c, s, target, ranged);
        }
        StepThreats();
    }

    /// <summary>
    /// Creatures that are helpless, dazed, frightened, turned or knocked down don't attack; nor does a calmed or pacified one
    /// (接口 156, 221, 294), unless only <paramref name="defending"/> itself (parrying, deflecting arrows).
    /// </summary>
    public static bool CanAttack(Creature c, bool defending = false)
    {
        if (!defending && (OpenWinter.Game.Rules.ForkConditions.Pacified(c) || ForkPacified.Is(c) || ForkPacified.NoPhysical(c))) return false;
        if (c.IsDead || c.Player?.IsAreaLoading == true || CombatVision.Helpless(c) || OpenWinter.Game.Rules.CreatureRules.IsBurrowing(c) && !OpenWinter.Game.Rules.ForkBurrow.FightingBelow(c)) return false;
        foreach (var e in c.Effects)
            if (e.Type is CombatK.EffectDazed or CombatK.EffectFrightened or CombatK.EffectTurned or CombatK.EffectKnockdown) return false;
        return true;
    }

    /// <summary>Distance between two objects for reach: along the ground, and (tabletop rules) up in the air for fliers; out of any reach through the ground.</summary>
    float Distance2(GameObject a, GameObject b)
    {
        if (OpenWinter.Game.Rules.ForkBurrow.Apart(a, b)) return float.MaxValue;
        float flat = Vector2.Distance(new(a.Position.X, a.Position.Y), new(b.Position.X, b.Position.Y));
        float up = ForkClassRules.VerticalGap(_world, a, b);
        return up == 0 ? flat : MathF.Sqrt(flat * flat + up * up);
    }

    /// <summary>Rough personal-space radius from the creature size.</summary>
    static float Radius(GameObject o) => o is Creature c ? 0.15f * Math.Max(1, c.Size) : 0.5f;

    /// <summary>
    /// Where a creature stands to hit in melee, as measured on nwserver: its weapon's baseitems PrefAttackDist (four
    /// fifths of it for small creatures) or, unarmed, its appearance's PREFATCKDIST, plus the target's HITDIST.
    /// </summary>
    public float MeleeDistance(Creature c, GameObject target)
    {
        float pref = PreferredAttackDistance(c);
        // The weapon it strikes with: beside a shooter held in one hand, the off hand's (tabletop rules); a reach weapon
        // is used from farther away (fork_weaponuse ReachFeet).
        if (Creature is { } r && ForkWeapons.MeleeInHand(_world, r, c, out _) is { } w && !r.Stats(w).Ranged)
            pref = r.Stats(w).PreferredDistance * (c.Size <= 2 ? 0.8f : 1f) + ForkWeapons.ExtraReach(_world, c, w);
        // Placeables have no creature HITDIST: native combat_placeables stops at the weapon's preferred distance.
        float hit = target is Creature t ? HitDistance(t) : target is Placeable ? 0f : 0.5f;
        return pref + hit;
    }

    /// <summary>appearance.2da HITDIST, or the creature's own (NWNX_Creature_SetHitDistance).</summary>
    public float HitDistance(Creature c) =>
        c.Overrides?.HitDistance ?? _world.Resources.TwoDA("appearance").GetFloat(c.AppearanceType, "HITDIST", 0.3f);

    /// <summary>appearance.2da PREFATCKDIST, or the creature's own (NWNX_Creature_SetPreferredAttackDistance).</summary>
    public float PreferredAttackDistance(Creature c) =>
        c.Overrides?.PreferredAttackDistance ?? _world.Resources.TwoDA("appearance").GetFloat(c.AppearanceType, "PREFATCKDIST", 1.0f);

    /// <summary>
    /// How far away a creature can attack a target (NWNX_Creature_GetMaxAttackRange): the ranged reach with a ranged
    /// weapon, else where it stands to fight plus 1.5 m (nwserver nwnx_creature_misc: a bandit with a longsword
    /// 3.3 m from a goblin, 4.1 m from a red dragon).
    /// </summary>
    public float MaxAttackRange(Creature c, GameObject target) =>
        Creature is { } r && r.Weapons(c).Main is { } w && r.Stats(w).Ranged ? (NetWeapon.IsPnpNet(_world, w) ? NetWeapon.RangeMetres : TableReach(c, w)) : MeleeDistance(c, target) + 1.5f;

    /// <summary>Measured ranged closing distance: authored PrefAttackDist plus target HITDIST, kept inside the ranged reach.</summary>
    public float RangedDistance(Creature c, GameObject target)
    {
        var main = Creature?.Weapons(c).Main;
        float pref = main != null && WeaponOverrides.RangedDistance.TryGetValue(main.BaseItem, out var over) ? over.Preferred
            : Creature?.Stats(main).PreferredDistance ?? 30f;
        if (!float.IsFinite(pref) || pref < 0) pref = 30f;
        float hit = target is Creature t ? HitDistance(t) : 0f;
        // Stand inside the ranged reach, or an authored PrefAttackDist beyond it would stall the attacker.
        return Math.Min(pref + hit, RangedReachOf(c, main) - 0.5f);
    }

    /// <summary>How far a ranged weapon reaches: 40 m, or what a module set for its base item (NWNX_Weapon, parity suite nwnx_weapon).</summary>
    float RangedReachOf(Creature c, Item? weapon) =>
        NetWeapon.IsPnpNet(_world, weapon) ? NetWeapon.RangeMetres :
        weapon != null && WeaponOverrides.RangedDistance.TryGetValue(weapon.BaseItem, out var over) ? over.Max : TableReach(c, weapon);

    /// <summary>
    /// The ranged reach, or the weapon's own (fork_weaponrange: Increments, default 10 or 5 thrown, of the increment as
    /// Far Shot and Distance multiply it; request 233).
    /// </summary>
    float TableReach(Creature c, Item? weapon)
    {
        if (weapon == null || Creature is not { } r) return RangedReach;
        bool thrown = r.Stats(weapon).Thrown;
        return ForkWeaponRange.MaxRange(_world, c, weapon, thrown ? null : r.AmmoFor(c, weapon), thrown) is > 0 and var metres ? metres : RangedReach;
    }

    /// <summary>How far a creature can be and still hit in melee: a little beyond where it stands to fight.</summary>
    public float MeleeReach(Creature c, GameObject target) => MeleeDistance(c, target) + 0.5f + OpenWinter.Game.Rules.CreatureRules.ExtraReach(_world, c);

    /// <summary>
    /// Inside the reach of a weapon that only strikes at a distance (a longspear: fork_weaponuse ReachFeet without
    /// Adjacent): nearer than the creature would reach without it. Such a target is neither attacked nor threatened.
    /// </summary>
    public bool InsideReach(Creature c, GameObject target, Item? weapon = null)
    {
        if (Creature is not { } r) return false;
        weapon ??= ForkWeapons.MeleeInHand(_world, r, c, out _);
        return ForkWeapons.ReachOnly(_world, weapon) && Distance2(c, target) <= MeleeReach(c, target) - ForkWeapons.ExtraReach(_world, c, weapon);
    }

    /// <summary>The weapon of an attack of opportunity or riposte: the melee weapon to hand (<see cref="ForkWeapons.MeleeInHand"/>), else as before.</summary>
    Item? OpportunityWeapon(CreatureCombatRules r, Creature c) =>
        ForkWeapons.MeleeInHand(_world, r, c, out bool armed) is { } w && armed ? w : NaturalWeapons.Single(_world, r, c);

    /// <summary>
    /// A reach-only weapon and a target too close: no attack. A creature that isn't a player takes its 5-foot step back
    /// (once a round, as the step allows); a player is told, and steps back herself.
    /// </summary>
    bool TooCloseToStrike(Creature c, GameObject target, Item? weapon)
    {
        if (weapon == null || !InsideReach(c, target, weapon)) return false;
        var s = State(c);
        if (c.IsPC)
        {
            if (s.ReachToldRound != s.RoundStart) ForkManeuvers.Tell(_world, c, "Your weapon can't reach an enemy this close.");
            s.ReachToldRound = s.RoundStart;
            return true;
        }
        var away = new Vector2(c.Position.X - target.Position.X, c.Position.Y - target.Position.Y);
        if (away.LengthSquared() < 1e-4f) away = new Vector2(MathF.Cos(c.Facing + MathF.PI), MathF.Sin(c.Facing + MathF.PI));
        away = Vector2.Normalize(away) * FiveFootStep.Reach;
        FiveFootStep.Take(_world, c, c.Position + new Vector3(away, 0));
        return InsideReach(c, target, weapon);
    }

    /// <summary>
    /// The target GetAttackTarget reports. A creature that can't move (cutscene immobilised, held, ...) and whose target
    /// is out of its reach keeps its attack action but has no attack target (nwserver, cond_misc cutimm.far).
    /// </summary>
    public uint ReportedTarget(Creature c)
    {
        var s = State(c);
        if (_world.Get(s.Target) is not { } t) return GameObject.InvalidId;
        if (CreatureRules.MovementSpeedFactor(_world, c) > 0) return s.Target;
        var main = Creature?.Weapons(c).Main;
        bool ranged = main != null && (Creature?.Stats(main).Ranged ?? false);
        return Distance2(c, t) <= (ranged ? RangedReachOf(c, main) : MeleeReach(c, t)) ? s.Target : GameObject.InvalidId;
    }

    void RunEndRound(Creature c) => _world.RunEvent(c, "ScriptEndRound", new EventContext());

    /// <summary>
    /// A creature that isn't a player loses the combat modes a script gave it (SetActionMode: Power Attack, Improved
    /// Power Attack, Expertise, Improved Expertise, Parry) when a round of its attacks ends; meanwhile Power Attack does
    /// nothing for it (<see cref="CreatureCombatRules.ModeAttackModifier"/>). Measured on nwserver (parity suite
    /// combat_modes): the modes read on through the first round and off after it; a defender that isn't attacking
    /// keeps Expertise, and its AC bonus works.
    /// </summary>
    void DropScriptedModes(Creature c)
    {
        if (c.HasPlayer || c.ActionModes.Count == 0) return;
        bool changed = false;
        foreach (int m in AttackRoundModes) changed |= c.ActionModes.Remove(m);
        if (changed) _world.MarkChanged(c);
    }

    static readonly int[] AttackRoundModes =
        { CombatK.ModePowerAttack, CombatK.ModeImprovedPowerAttack, CombatK.ModeExpertise, CombatK.ModeImprovedExpertise, CombatK.ModeParry,
          CombatK.ModeDefensiveCast };

    /// <summary>Makes one planned attack of the round, applying a queued special attack to the first main-hand attack.</summary>
    void PerformPlanned(Creature c, GameObject target, PlannedAttack planned, float swing)
    {
        if (OpenWinter.Game.Rules.ForkTimeStop.HeldFrom(target, c)) return;
        var s = State(c);
        var weapon = planned.Weapon;
        if (weapon != null && !NaturalWeapons.Is(weapon) && (weapon.IsDestroyed || !c.Equipment.Values.Contains(weapon)) && Creature is { } r)
        {
            // The weapon was thrown away, used up or disarmed since the round was planned.
            var (main, off, creature) = r.Weapons(c);
            weapon = planned.OffHand ? off : main ?? creature.FirstOrDefault();
            if (planned.OffHand && weapon == null) return;
        }
        if (planned.OpportunityTarget != GameObject.InvalidId)
        {
            // The owed attack of opportunity: at the caster, if it is still there and in reach.
            if (_world.Get(planned.OpportunityTarget) is not Creature caster || caster.IsDead || caster.Area != c.Area
                || Distance2(c, caster) > MeleeReach(c, caster)) return;
            target = caster;
        }
        if (TakeGrapple(c, planned, swing)) return;   // grappling: its choice in place of this attack
        // A blade beside a hand-held shooter: no swing at what only the shooter reaches.
        if (planned.OffHand && weapon != null && Creature is { } hands && !hands.Stats(weapon).Ranged
            && hands.Weapons(c).Main is { } shooter && hands.Stats(shooter).Ranged && Distance2(c, target) > MeleeReach(c, target)) return;
        if (TakeStrike(c, target, planned, swing)) return;   // a maneuver in place of this attack
        if (TooCloseToStrike(c, target, weapon)) return;
        if (!DervishRules.StepToStrike(_world, c, target, planned, s.Plan.Skip(s.NextAttack - 1).Count(p => !p.NoStep))) return;   // no room to dance: no attack
        var a = Rules.Context(c, target, weapon, planned.OffHand, Dice);
        a.Penalty = planned.Penalty;
        // A feint (Invisible Blade) lasts for one attack: the context above already took its effect.
        if (target is Creature feinted && ForkClassRules.Feinted(c, feinted)) feinted.Locals.Objects.Remove(ForkClassRules.FeintByLocal);
        if (!planned.OffHand && !planned.Extra && planned.OpportunityTarget == GameObject.InvalidId && s.Plan.Count > 0 && ReferenceEquals(s.Plan[0], planned) && target is Creature victim)
            a.Insight = ForkClassRules.OpportunisticBonus(_world, c, victim, s.RoundStart - s.RoundLength);
        if (!planned.OffHand && !planned.Extra && planned.OpportunityTarget == GameObject.InvalidId && s.Plan.Count > 0 && ReferenceEquals(s.Plan[0], planned))
            a.Mighty = ForkClassRules.TakeMighty(c);
        ForkFlight.DiveSwing(_world, c, target, a);
        if (Nwnx.Plugins.DamagePlugin.HasAttackEvent(_world, c.Id)) (a.AttackNumber, a.ExtraAttack) = AttackNumber(s.Plan, planned, s.OpportunitySwings);
        if (planned.OpportunityTarget != GameObject.InvalidId) a.Kind = AttackKind.Opportunity;
        else
        {
            a.Hands = s.Hands;
            a.FullAttack = RoundSwingIsFullAttack(a);
        }
        if (s.PendingFeat >= 0 && !planned.OffHand)
        {
            ApplyPendingFeat(a, s.PendingFeat, s.PendingSubFeat);
            if (s.PendingUndead && s.PendingFeat == NwRules.FeatSmiteEvil) a.SmiteUndead = true;
            s.PendingFeat = -1;
        }
        ProvokeUnarmed(a);
        // Every attack broadcasts an attack of opportunity to its target (NWNX_ON_BROADCAST_ATTACK_OF_OPPORTUNITY,
        // nwnx_events_combat); a skip draws none. A shot provokes those threatening the shooter, judged before the
        // shot itself puts its target in combat.
        var broadcast = Nwnx.NwnxEvent.Begin(_world, "NWNX_ON_BROADCAST_ATTACK_OF_OPPORTUNITY", c)?.Add("TARGET_OBJECT_ID", target).Add("MOVEMENT", false);
        bool provoke = broadcast?.Before() != true;
        if (!a.Ranged) OpenWinter.Game.Rules.ForkContingency.Attacked(_world, target);
        if (provoke && (a.Ranged || ForkWeapons.ProvokesLikeAShot(_world, a.Weapon)) && a.Kind == AttackKind.Normal) ProvokeShot(c);
        broadcast?.After();
        if (c.IsDead) return;
        if (a.Ranged && a.Weapon is { } bow && !ReloadBeforeShot(c, s, bow)) return;
        s.SwingTarget = target.Id;
        s.LastSwingAt = _world.Time;
        Resolve(a, swing, a.Ranged ? RangedImpactDelay(a.Distance) : ImpactDelay);
        if (a.Ranged && a.Weapon is { } shot && ForkWeapons.ReloadCost(_world, c, shot) != ForkWeapons.ReloadNone) s.Unloaded = shot.Id;
    }
}

/// <summary>Death from combat: delegates to the hit point rules (dying, OnDeath, module death events, effect cleanup).</summary>
public static class Death
{
    public static void Kill(World world, Creature c, GameObject? killer)
    {
        HitPoints.Kill(world, c, killer?.Id ?? GameObject.InvalidId);
        if (c.IsDead) world.System<CombatSystem>().Stop(c);
    }
}
