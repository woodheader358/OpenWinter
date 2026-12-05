namespace OpenWinter.Game.Combat;

/// <summary>
/// The turn order of one turn-based encounter (a fork addition, d20 SRD 3.5 "Initiative", "How Combat Works" and "Special
/// Initiative Actions"): initiative, the surprise round, rounds, delaying and readying, joining and leaving. It knows nothing
/// of the world: creatures are ids, and <see cref="ForkTurnBased"/> connects it. All of it is plain data, so a saved game keeps it.
/// </summary>
/// <remarks>
/// A combatant's place in the order is a <see cref="Entry.Slot"/> between 0 and 1. A round takes six seconds of game time and a
/// turn falls at round start + 6 x slot (<see cref="Elapsed"/>), so a combatant's own turns are exactly six seconds apart
/// however many others come and go: an effect that lasts a number of rounds ends at the initiative count it began on.
/// </remarks>
public sealed class ForkTurnOrder
{
    public const int RoundSeconds = 6;

    public enum Waiting { None, Delaying, Readied }

    public sealed class Entry
    {
        public uint Id;
        /// <summary>The initiative result and, for ties, the modifier in it. Delaying and readying change the result.</summary>
        public int Total, Modifier;
        public double Slot;
        /// <summary>Aware of its enemies when the fight started: acts in the surprise round.</summary>
        public bool Aware = true;
        /// <summary>Has had a turn in this fight: no longer flat-footed.</summary>
        public bool Acted;
        /// <summary>The last round it had a turn in; nobody has two in one round.</summary>
        public int TurnRound = -1;
        public Waiting Waiting;
        /// <summary>The kind of action readied (<see cref="TurnEconomy"/>.Standard, Move or Free) and what it waits for.</summary>
        public int ReadiedCost;
        public string ReadiedTrigger = "";
        public ForkTurnBudget Budget = new();
    }

    /// <summary>In initiative order.</summary>
    public readonly List<Entry> Entries = new();
    /// <summary>0 is the surprise round, 1 the first regular one.</summary>
    public int Round;
    public int FirstRound;
    /// <summary>Whose turn it is; 0 between turns. While <see cref="Interrupted"/> is set, the one carrying out a readied action.</summary>
    public uint Current;
    /// <summary>Whose turn a readied action interrupted; it goes on afterwards. 0 for none.</summary>
    public uint Interrupted;
    /// <summary>The slot of the turn under way, or of the last one.</summary>
    public double Cursor;

    public Entry? Find(uint id) => Entries.Find(e => e.Id == id);
    public bool SurpriseRound => Round == 0;
    /// <summary>Game seconds since the encounter began, at the turn under way.</summary>
    public double Elapsed => (Round - FirstRound + Cursor) * RoundSeconds;
    /// <summary>Not acted yet in the fight: no Dexterity bonus to AC, no attacks of opportunity, no immediate actions.</summary>
    public bool FlatFooted(uint id) => Find(id) is { Acted: false };

    /// <summary>Rolls everyone's initiative. A surprise round comes first if some, but not all, were aware.</summary>
    public void Start(IEnumerable<(uint Id, int Modifier, bool Aware)> combatants, IDice dice)
    {
        Entries.Clear();
        Current = Interrupted = 0;
        Cursor = 0;
        foreach (var (id, modifier, aware) in combatants)
            if (id != 0 && Find(id) == null)
                Entries.Add(new Entry { Id = id, Modifier = modifier, Total = dice.Roll(20) + modifier, Aware = aware });
        var sorted = Entries.GroupBy(e => (e.Total, e.Modifier)).OrderByDescending(g => g.Key.Total).ThenByDescending(g => g.Key.Modifier)
            .SelectMany(g => BreakTie(g.ToList(), dice)).ToList();
        Entries.Clear();
        Entries.AddRange(sorted);
        Space();
        FirstRound = Round = Entries.Any(e => e.Aware) && Entries.Any(e => !e.Aware) ? 0 : 1;
    }

    /// <summary>Equal results with equal modifiers roll again between themselves (dice that never differ leave them as they are).</summary>
    static List<Entry> BreakTie(List<Entry> tied, IDice dice, int depth = 0)
    {
        if (tied.Count < 2 || depth > 50) return tied;
        var rolls = tied.Select(e => (Entry: e, Roll: dice.Roll(20))).ToList();
        return rolls.GroupBy(r => r.Roll).OrderByDescending(g => g.Key)
            .SelectMany(g => BreakTie(g.Select(r => r.Entry).ToList(), dice, depth + 1)).ToList();
    }

    /// <summary>A newcomer rolls and takes its place; it acts this round if its count hasn't come yet.</summary>
    public Entry Join(uint id, int modifier, IDice dice)
    {
        if (Find(id) is { } already) return already;
        var e = new Entry { Id = id, Modifier = modifier, Total = dice.Roll(20) + modifier };
        int at = 0;
        for (; at < Entries.Count; at++)
        {
            var o = Entries[at];
            if (e.Total > o.Total || e.Total == o.Total && e.Modifier > o.Modifier) break;
            if (e.Total == o.Total && e.Modifier == o.Modifier && dice.Roll(20) > dice.Roll(20)) break;
        }
        Place(e, at);
        return e;
    }

    /// <summary>Out of the fight (dead, gone, fled). On its own turn, the turn is over; an interrupted turn goes on.</summary>
    public void Leave(uint id)
    {
        if (Find(id) is not { } e) return;
        Entries.Remove(e);
        if (Interrupted == id) Interrupted = 0;
        if (Current == id) EndTurn();
    }

    /// <summary>
    /// Starts the next turn in order. Null while one is under way, or with nobody left. When a new round begins, those
    /// <paramref name="goesFirst"/> picks (接口 256) move to the head of the order (<see cref="MoveToFront"/>).
    /// </summary>
    public Entry? NextTurn(Func<uint, bool>? goesFirst = null)
    {
        if (Current != 0 || Entries.Count == 0) return null;
        for (int guard = 0; guard < 3; guard++)
        {
            if (Entries.Find(e => e.Slot > Cursor && e.TurnRound < Round && (!SurpriseRound || e.Aware)) is { } next)
            {
                Cursor = next.Slot;
                return Take(next);
            }
            Round++;
            Cursor = 0;
            if (goesFirst != null)
                foreach (var e in Entries.Where(e => goesFirst(e.Id)).Reverse().ToList()) MoveToFront(e.Id);
        }
        // 诊断：为什么没人能行动（排查「假回合制」里 round=0 直接 Finish）
        ForkTurnBased.Note($"NextTurn null: round={Round} cursor={Cursor:F2} entries=" +
            string.Join(",", Entries.Select(e => $"{e.Id}(slot={e.Slot:F2},turn={e.TurnRound},aware={e.Aware})")));
        return null;
    }

    /// <summary>
    /// 接口 256: between rounds, a combatant's initiative becomes the highest (one above the head's), so it acts first in
    /// the coming round; that stays its place, as after delaying.
    /// </summary>
    public bool MoveToFront(uint id)
    {
        if (Current != 0 || Find(id) is not { } e) return false;
        Entries.Remove(e);
        if (Entries.Count > 0) (e.Total, e.Modifier) = (Math.Max(e.Total, Entries[0].Total + 1), Entries[0].Modifier);
        Place(e, 0);
        return true;
    }

    Entry Take(Entry e)
    {
        e.TurnRound = Round;
        e.Waiting = Waiting.None;
        e.Acted = true;
        Current = e.Id;
        return e;
    }

    /// <summary>The turn (or readied action) under way is over. An interrupted turn goes on at once.</summary>
    public void EndTurn()
    {
        Current = Interrupted;
        Interrupted = 0;
    }

    /// <summary>Delay: the one whose turn it is takes no action now and may act later (<see cref="ActDelayed"/>).</summary>
    public bool Delay()
    {
        if (Interrupted != 0 || Find(Current) is not { } e) return false;
        e.Waiting = Waiting.Delaying;
        EndTurn();
        return true;
    }

    /// <summary>
    /// Between two turns, one that delayed acts: that is its place from now on, and its regular turn this round, if it hadn't
    /// come, is gone. Nobody else's turn is interrupted.
    /// </summary>
    public Entry? ActDelayed(uint id)
    {
        if (Current != 0 || Find(id) is not { Waiting: Waiting.Delaying } e) return null;
        Entries.Remove(e);
        int at = Entries.FindLastIndex(o => o.Slot <= Cursor) + 1;
        // The count it acts on: that of the last one to act.
        if (at > 0) (e.Total, e.Modifier) = (Entries[at - 1].Total, Entries[at - 1].Modifier);
        Place(e, at, after: Cursor);
        Cursor = e.Slot;
        return Take(e);
    }

    /// <summary>Ready: the action waits for what triggers it. The turn itself isn't over (there may be a move left).</summary>
    public bool Ready(int cost, string trigger)
    {
        if (Interrupted != 0 || cost is not (TurnEconomy.Standard or TurnEconomy.Move or TurnEconomy.Free) || Find(Current) is not { } e) return false;
        e.Waiting = Waiting.Readied;
        e.ReadiedCost = cost;
        e.ReadiedTrigger = trigger;
        return true;
    }

    /// <summary>
    /// <paramref name="triggerer"/> does what a readied action waits for: the action comes first, interrupting the turn under
    /// way, and its owner's place is immediately ahead of the triggerer's from now on. If its regular turn this round hadn't
    /// come, it is gone. One readied action doesn't interrupt another.
    /// </summary>
    public Entry? Trigger(uint id, uint triggerer)
    {
        if (id == triggerer || id == Current || Interrupted != 0 || Find(id) is not { Waiting: Waiting.Readied } e || Find(triggerer) is not { } other) return null;
        Entries.Remove(e);
        (e.Total, e.Modifier) = (other.Total, other.Modifier);
        Place(e, Entries.IndexOf(other));
        Interrupted = Current;
        return Take(e);
    }

    /// <summary>Puts an entry in the list at <paramref name="at"/>, its slot halfway between its neighbours' (but after <paramref name="after"/>).</summary>
    void Place(Entry e, int at, double after = 0)
    {
        double low = Math.Max(after, at > 0 ? Entries[at - 1].Slot : 0), high = at < Entries.Count ? Entries[at].Slot : 1;
        e.Slot = (low + high) / 2;
        Entries.Insert(at, e);
        if (high - low < 1e-6) Space();
    }

    /// <summary>Spreads the slots evenly, keeping the order and where in it the cursor is.</summary>
    void Space()
    {
        int passed = Entries.Count(e => e.Slot <= Cursor);
        bool started = Cursor > 0;
        for (int i = 0; i < Entries.Count; i++) Entries[i].Slot = (i + 1.0) / (Entries.Count + 1);
        if (started) Cursor = passed > 0 ? Entries[passed - 1].Slot : Entries.Count > 0 ? Entries[0].Slot / 2 : 0;
    }
}
