using System.Text.Json;
using Godot;
using OpenWinter.Client.Gameplay;
using OpenWinter.Client.UI.CharGen;
using OpenWinter.Client.UI.Kit;
using OpenWinter.Client.Views;
using OpenWinter.Client.UI.HudParts;
using OpenWinter.Net;

namespace OpenWinter.Client.UI;

/// <summary>
/// 回合制先攻条：一排**只有头像**的格子，按先攻顺序排，最多 8 个；参战者不足 8 个就把后面几轮的顺序接着排满
/// （先攻顺序每轮重复，所以第 2、3 轮就是同一个序列再走一遍）。
/// 当前行动者的头像放大并加金边；名字只在悬浮提示里出现。
/// 数据来自 <c>abilities</c> 通知的 <c>turn.initiative</c>（服务端 ForkTurnOrder）。
/// </summary>
public partial class InitiativeBar : Control
{
    public required ClientSession Session;
    /// <summary>轮到某个生物时让镜头看它（0 = 遭遇结束/无）。</summary>
    public Action<uint>? FocusOn;
    /// <summary>右键头像：等同于右键那个生物（打开径向菜单）。</summary>
    public Action<uint>? OpenRadial;

    /// <summary>换人/新回合：让「还没轮到」的生物停手（参数＝全部参战者 id、当前行动者 id）。</summary>
    public Action<IEnumerable<uint>, uint>? SettleOthers;
    /// <summary>当前行动者要一直高亮（交给 Interaction/ObjFx 的回合高亮通道）。</summary>
    public Action<ObjectView?>? SetTurnHighlight;
    /// <summary>鼠标停在上面的头像对应的生物（悬停高亮通道）。</summary>
    public Action<ObjectView?>? SetHoverHighlight;

    HBoxContainer _row = null!;
    Label? _round;
    uint _shownCurrent;
    bool _active;
    /// <summary>上一次真正建出来的内容签名（内容不变就不重建）。</summary>
    string _builtKey = "";
    /// <summary>现在是玩家的回合：显示「结束回合」按钮。</summary>
    bool _myTurn;
    Button? _endTurn;

    /// <summary>当前行动者左、右各排几个。</summary>
    const int SideSlots = 5;
    /// <summary>当前行动者的头像边长，其余小一圈。</summary>
    const int CurrentSize = 60, OtherSize = 44;

    public InitiativeBar()
    {
        CustomMinimumSize = new Vector2(0, CurrentSize + 22);
        // 不可穿透：条上（含头像之间的空隙）点一下不该让角色走位
        MouseFilter = MouseFilterEnum.Stop;
        // 铺满 HUD 给的插槽：下面用 CenterContainer 把头像排居中，按钮锚在右端
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    public override void _Ready()
    {
        Session.NotifyReceived += OnNotify;
        var box = Ui.VBox(3);
        box.MouseFilter = MouseFilterEnum.Stop;
        box.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(box);
        _round = Ui.Text("", Ui.TextStyle.Caption, Palette.TextMuted);
        _round.HorizontalAlignment = HorizontalAlignment.Center;
        _round.MouseFilter = MouseFilterEnum.Ignore;
        box.AddChild(_round);
        // 一排头像放在 CenterContainer 里：整排**居中**，和右边的按钮互不影响
        var center = new CenterContainer { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Stop };
        box.AddChild(center);
        _row = Ui.HBox(6);
        _row.MouseFilter = MouseFilterEnum.Stop;
        _row.Alignment = BoxContainer.AlignmentMode.Center;
        center.AddChild(_row);
        // 玩家的回合：自己按按钮结束（不做自动结束）；按钮挂在本控件上、靠右，不挤占居中的那一排
        _endTurn = Ui.Button(UiLanguage.T("End turn"), () => Session.Request("end-turn"), "PrimaryButton");
        _endTurn.FocusMode = FocusModeEnum.None;
        _endTurn.TooltipText = UiLanguage.T("End your turn now: the next one in the initiative order acts.");
        _endTurn.Visible = false;
        // 放在头像行正下方、居中（不挤占居中的那一排）
        var buttonRow = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsVertical = SizeFlags.ShrinkBegin };
        buttonRow.AddChild(_endTurn);
        box.AddChild(buttonRow);
        Visible = false;
    }

    void OnNotify(NotifyMessage m)
    {
        if (m.Kind is not ("abilities" or "abilities-turn") || m.Subject != Session.ControlledId) return;
        using var doc = JsonDocument.Parse(m.Json);
        if (!doc.RootElement.TryGetProperty("turn", out var turn) || turn.ValueKind != JsonValueKind.Object) return;
        if (!turn.TryGetProperty("initiative", out var init) || init.ValueKind != JsonValueKind.Object) return;
        bool active = init.TryGetProperty("active", out var act) && act.ValueKind == JsonValueKind.True;
        if (!active)
        {
            if (_active) { _active = false; Visible = false; _shownCurrent = 0; Clear(); HighlightTurn(0); FocusOn?.Invoke(0); }
            return;
        }
        uint current = init.TryGetProperty("current", out var cur) && cur.TryGetUInt32(out uint cid) ? cid : 0;
        int round = init.TryGetProperty("round", out var rd) && rd.TryGetInt32(out int r) ? r : 1;
        // 界面用的轮次序号：突袭轮单独算一轮（服务端 rounds = Round - FirstRound + 1）
        int shown = init.TryGetProperty("rounds", out var rn) && rn.TryGetInt32(out int rv) && rv > 0 ? rv : Math.Max(1, round);
        var entries = init.TryGetProperty("entries", out var en) && en.ValueKind == JsonValueKind.Array
            ? en.EnumerateArray().ToList() : new List<JsonElement>();
        bool wasActive = _active;
        _active = true;
        Visible = true;
        // 刚开打：每个参战者头顶飘一行「先攻：x」（文案走 cn.tsv，客户端渲染）
        if (!wasActive)
            foreach (var e in entries)
                if (e.TryGetProperty("id", out var fid) && fid.TryGetUInt32(out uint who) && who != 0
                    && e.TryGetProperty("total", out var tot) && tot.TryGetInt32(out int value))
                    CombatText.Instance?.Float(who, UiLanguage.F("Initiative: {0}", value));
        bool myTurn = init.TryGetProperty("myTurn", out var mt) && mt.ValueKind == JsonValueKind.True;
        if (_endTurn != null) _endTurn.Visible = myTurn;
        bool surprise = init.TryGetProperty("surprise", out var sp) && sp.ValueKind == JsonValueKind.True;
        if (_round != null)
            _round.Text = surprise
                ? UiLanguage.F("Initiative  ·  surprise round ({0})", shown)
                : UiLanguage.F("Initiative  ·  round {0}", shown);
        // 推送每 0.2 秒一次：内容没变就**不要**重建，否则鼠标下的格子每 0.2 秒被销毁重建，
        // 悬停高亮和 tooltip 就会一闪即逝。
        string key = shown + ":" + surprise + ":" + current + ":" + string.Join("|", entries.Select(e => e.GetRawText()));
        if (key != _builtKey) { _builtKey = key; Build(entries, current, shown, surprise); }
        if (current != _shownCurrent)
        {
            _shownCurrent = current;
            FocusOn?.Invoke(current);
            HighlightTurn(current);
            SettleOthers?.Invoke(entries.Select(e => e.TryGetProperty("id", out var xi) && xi.TryGetUInt32(out uint xid) ? xid : 0u).Where(x => x != 0).ToList(), current);
        }
    }

    // 当前行动者的身体高亮（和按住 Tab / 鼠标悬停同一套 Hilite）；换人时把上一个撤掉
    uint _hilited;

    void HighlightTurn(uint id)
    {
        _hilited = id;
        SetTurnHighlight?.Invoke(id != 0 && Session.Objects.TryGetValue(id, out var view) && IsInstanceValid(view) ? view : null);
    }

    void Clear()
    {
        foreach (var child in _row.GetChildren()) { _row.RemoveChild(child); child.QueueFree(); }
    }

    enum CellState { Acted, Current, Upcoming }

    /// <summary>正数取模：C# 里负数取模仍然是负数，直接用会拿到负下标（两人小队时必崩）。</summary>
    static int Mod(int i, int n) => ((i % n) + n) % n;

    /// <summary>
    /// 当前行动者放正中：左边最多 5 个是**这一轮已经行动过的**（灰掉），右边最多 5 个是接下来要行动的；
    /// 死掉的（down）从条上去掉。参战者少于 11 个时两侧各按实际人数截断，同一个生物不会重复出现。
    /// </summary>
    void Build(List<JsonElement> entries, uint current, int round, bool surprise = false)
    {
        // 先把格子都建好再替换：中途出异常也不会把已有的条清空（之前就是这样，第二轮后整条消失）
        var made = new List<Control>();
        try { Fill(made, entries, current, round, surprise); }
        catch (Exception ex)
        {
            Log($"build failed: {ex.GetType().Name}: {ex.Message}");
            made.Clear();
            try { Fill(made, entries, current, round, surprise, plain: true); }
            catch (Exception again) { Log($"plain build failed: {again.GetType().Name}: {again.Message}"); }
        }
        if (made.Count < 3)
        {
            // 建出来的东西不成条（正常情况下应该 ≥ 11）：说明某一步一直在抛异常，直接用最小路径重建
            Log($"too few cells ({made.Count}), falling back to minimal row: entries={entries.Count} current={current} round={round}");
            made.Clear();
            MinimalFill(made, entries, current, round, surprise);
        }
        if (made.Count == 0) { Log($"nothing made: entries={entries.Count} current={current} round={round}"); return; }
        Clear();
        foreach (var c in made) _row.AddChild(c);
        Log($"built {made.Count} cells (entries={entries.Count} current={current} round={round} ci={CurrentIndexForLog} left={LeftCountForLog} n={LivingCountForLog}) " +
            string.Join(", ", entries.Select(x => $"{x.GetRawText()}")));
    }

    /// <summary>最小路径：只放字母格，绝不依赖头像、提示卡或事件回调。</summary>
    void MinimalFill(List<Control> made, List<JsonElement> entries, uint current, int round, bool surprise = false)
    {
        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        static uint Id(JsonElement e) => e.TryGetProperty("id", out var i) && i.TryGetUInt32(out uint v) ? v : 0;
        // 突袭轮里被突袭的一方还没察觉：条上不显示它（主人要求）
        var living = entries.Where(e => !Flag(e, "down") && !(surprise && e.TryGetProperty("aware", out var aw) && aw.ValueKind == JsonValueKind.False)).ToList();
        if (living.Count == 0) living = entries;
        if (living.Count == 0) return;
        var acted = living.Where(e => Flag(e, "acted")).ToList();
        var upcoming = living.Where(e => !Flag(e, "acted") && Id(e) != current).ToList();
        var left = acted.Count > SideSlots ? acted.Skip(acted.Count - SideSlots).ToList() : acted;
        for (int i = left.Count; i < SideSlots; i++) made.Add(Spacer());
        foreach (var e in left) made.Add(LetterCell(e, CellState.Acted));
        var me = living.FirstOrDefault(e => Id(e) == current);
        if (me.ValueKind == JsonValueKind.Object) made.Add(LetterCell(me, CellState.Current));
        else if (upcoming.Count > 0) { made.Add(LetterCell(upcoming[0], CellState.Current)); upcoming.RemoveAt(0); }
        int right = 0;
        foreach (var e in upcoming.Take(SideSlots)) { made.Add(LetterCell(e, CellState.Upcoming)); right++; }
        for (int i = right; i < SideSlots; i++) made.Add(Spacer());
    }
    static void Log(string line)
    {
        try
        {
            using var f = Godot.FileAccess.Open("user://initiative-debug.txt", Godot.FileAccess.ModeFlags.ReadWrite);
            if (f == null) return;
            f.SeekEnd();
            f.StoreLine($"{Time.GetDatetimeStringFromSystem()} {line}");
        }
        catch { }
    }
    // b 版布局（主人 2026-12-05 要求；a 版＝本轮已行动/居中/未行动，见 _进度\24-先攻条布局b.md）：
    //   左 5 个 = 按先攻顺序排在当前行动者**之前**的（也就是上一轮已经发生的那些，最近的贴着中间）；
    //   中间 1 个 = 当前行动者（大格子）；
    //   右 5 个 = 按先攻顺序排在**之后**的（下一轮还没发生的），离中间越远越晚。
    // 固定 11 格，不插空位也不再区分「本轮已行动」，所以居中是天然的。
    // a 版布局（主人指定回退到这一版）：本轮**已经行动过**的靠左（灰），当前行动者居中，本轮**还没行动**的靠右。
    // 两侧用透明占位补齐到 5 + 1 + 5，所以当前行动者永远在正中；不绕轮、不重复、不造人。
    void Fill(List<Control> made, List<JsonElement> entries, uint current, int round, bool surprise, bool plain = false)
    {
        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        static uint Id(JsonElement e) => e.TryGetProperty("id", out var i) && i.TryGetUInt32(out uint v) ? v : 0;
        // 突袭轮里被突袭的一方还没察觉：条上不显示它（主人要求）
        var living = entries.Where(e => !Flag(e, "down") && !(surprise && e.TryGetProperty("aware", out var aw) && aw.ValueKind == JsonValueKind.False)).ToList();
        if (living.Count == 0) living = entries;
        if (living.Count == 0) return;
        var acted = living.Where(e => Flag(e, "acted")).ToList();
        var upcoming = living.Where(e => !Flag(e, "acted") && Id(e) != current).ToList();
        var left = acted.Count > SideSlots ? acted.Skip(acted.Count - SideSlots).ToList() : acted;
        for (int i = left.Count; i < SideSlots; i++) made.Add(Spacer());
        foreach (var e in left) made.Add(Cell(e, CellState.Acted, round, plain));
        var me = living.FirstOrDefault(e => Id(e) == current);
        if (me.ValueKind == JsonValueKind.Object) made.Add(Cell(me, CellState.Current, round, plain));
        else if (upcoming.Count > 0) { made.Add(Cell(upcoming[0], CellState.Current, round, plain)); upcoming.RemoveAt(0); }
        int right = 0;
        foreach (var e in upcoming.Take(SideSlots)) { made.Add(Cell(e, CellState.Upcoming, round, plain)); right++; }
        for (int i = right; i < SideSlots; i++) made.Add(Spacer());
        LeftCountForLog = left.Count; LivingCountForLog = living.Count;
    }

    /// <summary>鼠标停在上面的头像：让那个生物高亮（走 Interaction/ObjFx 的悬停通道，别直接改 Hilite）。</summary>
    void HoverLook(uint id, bool on)
    {
        if (id == 0 || !Session.Objects.TryGetValue(id, out var view) || !IsInstanceValid(view)) return;
        SetHoverHighlight?.Invoke(on ? view : null);
    }

    /// <summary>空位：占住和普通头像一样的宽度/高度，让当前行动者始终居中。</summary>
    static Control Spacer() => new Control
    {
        CustomMinimumSize = new Vector2(OtherSize + 8, OtherSize + 8),
        MouseFilter = MouseFilterEnum.Ignore,
    };

    /// <summary>两轮之间的分隔标志（竖线，悬浮提示写出是第几轮）。</summary>
    Control RoundMark(int round)
    {
        var line = new ColorRect
        {
            Color = Palette.AccentDim,
            CustomMinimumSize = new Vector2(2, CurrentSize + 8),
            SizeFlagsVertical = SizeFlags.Fill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        line.TooltipText = UiLanguage.F("Round {0}", round);
        return line;
    }

    // 只给日志用
    int CurrentIndexForLog, LeftCountForLog, LivingCountForLog;

    /// <summary>单个格子：任何一格的构建失败都不许拖垮整条（失败就退化成字母格）。</summary>
    Control Cell(JsonElement e, CellState state, int round, bool plain = false)
    {
        try { return CellCore(e, state, round, plain); }
        catch (Exception ex)
        {
            Log($"cell failed ({state}): {ex.GetType().Name}: {ex.Message} | {e.GetRawText()}");
            return LetterCell(e, state);
        }
    }

    /// <summary>最简格子：只有名字首字，绝不抛异常。</summary>
    Control LetterCell(JsonElement e, CellState state)
    {
        bool here = state == CellState.Current;
        int size = here ? CurrentSize : OtherSize;
        var cell = new PanelContainer { CustomMinimumSize = new Vector2(size + 8, size + 8), MouseFilter = MouseFilterEnum.Stop };
        string name = e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
        var letter = new Label { Text = name.Length > 0 ? name[..1] : "?", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        cell.AddChild(letter);
        return cell;
    }

    Control CellCore(JsonElement e, CellState state, int round, bool plain = false)
    {
        uint id = e.TryGetProperty("id", out var i) && i.TryGetUInt32(out uint vid) ? vid : 0;
        string name = NwnText.Strip(e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "");
        string portrait = e.TryGetProperty("portrait", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
        int total = e.TryGetProperty("total", out var t) && t.TryGetInt32(out int tv) ? tv : 0;
        bool mine = e.TryGetProperty("mine", out var mi) && mi.ValueKind == JsonValueKind.True;

        bool here = state == CellState.Current;
        int size = here ? CurrentSize : OtherSize;
        // 边框贴着头像；宽和高都要跟着当前行动者一起变大，所以显式给两个方向的最小尺寸和填充标志。
        // 用 TipPanel：悬浮时出的是项目的提示卡（普通 TooltipText 在这套主题里不出）
        var cell = new TipPanel
        {
            CustomMinimumSize = new Vector2(size + 8, size + 8),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Stop,
        };
        cell.AddThemeStyleboxOverride("panel", Styles.Box(
            here ? new Color(0.24f, 0.19f, 0.10f) : Palette.Bg2,
            Palette.RadiusSmall,
            here ? Palette.AccentBright : mine ? Palette.AccentDim : Palette.Line,
            here ? 2 : 1, 2, 2));

        if (state == CellState.Acted) cell.Modulate = new Color(1f, 1f, 1f, 0.4f);   // 这一轮已经行动过：灰掉
        Texture2D? texture = null;
        if (!plain && portrait.Length > 0)
            try { texture = ChargenModel.Portrait(Session.Content, portrait, "m"); } catch (Exception ex) { Log($"portrait {portrait}: {ex.GetType().Name}"); }
        if (texture != null)
        {
            cell.AddChild(new TextureRect
            {
                Texture = texture,
                CustomMinimumSize = new Vector2(size, size),
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ExpandFill,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                MouseFilter = MouseFilterEnum.Ignore,
            });
        }
        else
        {
            // 没有头像（怪物模板常常没有）：名字首字占位，别留空块
            var letter = Ui.Text(name is { Length: > 0 } s ? s[..1] : "?", Ui.TextStyle.Strong, Palette.Text, here ? 22 : 16);
            letter.HorizontalAlignment = HorizontalAlignment.Center;
            letter.VerticalAlignment = VerticalAlignment.Center;
            letter.CustomMinimumSize = new Vector2(size, size);
            letter.MouseFilter = MouseFilterEnum.Ignore;
            cell.AddChild(letter);
        }

        // 名字只在悬浮提示里；后几轮的格子标出轮次
        string sub = UiLanguage.F("Initiative {0}", total)
            + (state == CellState.Acted ? "  ·  " + UiLanguage.T("Already acted") : "");
        cell.Tooltip = () => Tip.Card(name.Length > 0 ? name : "?", sub, icon: texture, width: 260);
        // 悬浮：身体高亮（和 Tab / 鼠标悬停同一套）
        cell.MouseEntered += () => HoverLook(id, true);
        cell.MouseExited += () => HoverLook(id, false);
        cell.GuiInput += ev =>
        {
            if (ev is not InputEventMouseButton { Pressed: true } mb) return;
            if (mb.ButtonIndex == MouseButton.Left) FocusOn?.Invoke(id);
            else if (mb.ButtonIndex == MouseButton.Right) OpenRadial?.Invoke(id);
        };
        return cell;
    }
}
