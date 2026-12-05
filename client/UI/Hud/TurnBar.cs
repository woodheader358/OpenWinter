using System.Text.Json;
using Godot;
using OpenWinter.Client.Gameplay;
using OpenWinter.Client.UI.Kit;
using OpenWinter.Net;

namespace OpenWinter.Client.UI;

/// <summary>
/// 回合进度条：一条 6 秒（= 一轮）的时间条，上面标出这一轮已经用掉的动作。
/// D&amp;D 3.5 / 九剑的动作类型：标准、移动、整轮、迅捷（每轮 1 次）、立即（每轮 1 次，可在别人回合用）、
/// 自由（不限）；另外「借机攻击」和「五尺快步」不算动作但每轮各 1 次。
/// 这里显示四格：标准 / 迅捷 / 反应 / 借机，用掉就变暗。非战斗时整条变暗。
/// </summary>
public partial class TurnBar : Control
{
    public required ClientSession Session;

    static readonly (string Key, string Label)[] Pips =
    {
        ("standard", UiLanguage.T("Standard")), ("swift", UiLanguage.T("Swift")), ("immediate", UiLanguage.T("Reaction")), ("aoo", UiLanguage.T("Opportunity")), ("move", UiLanguage.T("Move action")),
    };

    bool _haveData;
    bool _inCombat;
    bool _roundRunning;
    /// <summary>回合制遭遇进行中：动作标记照常显示，但「6 秒一轮」的时间条不再画（回合由先攻条驱动）。</summary>
    bool _turnBased;
    bool _standard, _swift, _immediate;
    /// <summary>现在是不是自己的回合（回合制里决定哪些资源格可用）。</summary>
    bool _myTurn;
    /// <summary>回合制的「移动」资源：本回合还能走多少英尺（只用移动动作，不含标准动作）。</summary>
    float _moveLeft, _moveMax;
    bool _moveSpent, _moveActive, _moveUsed;
    int _aooUsed, _aooMax = 1;
    double _lastRoundStart = -1;
    double _elapsed, _length = 6;

    // 格子和间距：宽度按格数算（加了「移动」之后 176 就不够了，会画出框外、整条也不居中）
    const int PipWidth = 40, PipGap = 4, PipHeight = 16;

    public TurnBar()
    {
        CustomMinimumSize = new Vector2(Pips.Length * (PipWidth + PipGap) - PipGap, 28);
        MouseFilter = MouseFilterEnum.Ignore;
    }

    bool _sentRules;
    bool _sentPnp;

    public override void _Ready()
    {
        Session.NotifyReceived += OnNotify;
        SyncRules();
        // 一开始就显示（非战斗是暗淡状态）
        Visible = true;
    }

    void OnNotify(NotifyMessage m)
    {
        if (m.Kind is not ("abilities" or "abilities-turn") || m.Subject != Session.ControlledId) return;
        using var doc = JsonDocument.Parse(m.Json);
        if (!doc.RootElement.TryGetProperty("turn", out var t) || t.ValueKind != JsonValueKind.Object) return;
        _haveData = true;
        _inCombat = t.TryGetProperty("inCombat", out var ic) && ic.ValueKind == JsonValueKind.True;
        // 回合制遭遇：6 秒一轮的钟由先攻条接管，这里只留动作标记
        _turnBased = t.TryGetProperty("initiative", out var init) && init.ValueKind == JsonValueKind.Object
            && init.TryGetProperty("active", out var act) && act.ValueKind == JsonValueKind.True;
        // 是不是自己的回合：回合制里「反应/借机」只在自己回合之外可用，标记得按这个分
        _myTurn = init.ValueKind == JsonValueKind.Object
            && init.TryGetProperty("myTurn", out var mtNow) && mtNow.ValueKind == JsonValueKind.True;
        double roundStart = t.TryGetProperty("roundStart", out var rs) && rs.TryGetDouble(out double v) ? v : -1;
        _length = t.TryGetProperty("roundLength", out var rl) && rl.TryGetDouble(out double len) && len > 0 ? len : 6;
        double now = t.TryGetProperty("now", out var nw) && nw.TryGetDouble(out double nowV) ? nowV : 0;
        // roundStart < 0 = 这一轮还没开始（没在攻击），这时不该让条自己往前走
        bool wasRunning = _roundRunning;
        _roundRunning = roundStart >= 0;
        double serverElapsed = _roundRunning ? Math.Clamp(now - roundStart, 0, _length) : 0;
        // 平滑：只有「新一轮开始」或者和服务器差得比较多（>0.35 秒）才对齐，
        // 否则沿用本地累加，避免每次推送（1 秒一次）都把条子拽一下。
        bool newRound = !wasRunning ? _roundRunning : roundStart > _lastRoundStart + 1e-3;
        if (newRound || Math.Abs(_elapsed - serverElapsed) > 0.35) _elapsed = serverElapsed;
        _lastRoundStart = roundStart;
        _standard = Flag(t, "standard");
        _swift = Flag(t, "swift");
        _immediate = Flag(t, "immediate");
        _aooUsed = I(t, "aooUsed");
        _aooMax = Math.Max(1, I(t, "aooMax"));
        // 回合制的移动资源：left = 只剩移动动作还能走多少英尺；spent = 本回合走不动了
        if (t.TryGetProperty("move", out var mv) && mv.ValueKind == JsonValueKind.Object)
        {
            _moveActive = mv.TryGetProperty("active", out var ma) && ma.ValueKind == JsonValueKind.True;
            _moveLeft = mv.TryGetProperty("left", out var ml) && ml.TryGetSingle(out float left) ? left : 0f;
            _moveMax = mv.TryGetProperty("max", out var mm) && mm.TryGetSingle(out float max) ? max : 0f;
            _moveSpent = mv.TryGetProperty("spent", out var ms) && ms.ValueKind == JsonValueKind.True;
            _moveUsed = mv.TryGetProperty("used", out var mu) && mu.ValueKind == JsonValueKind.True;
        }
        else _moveActive = false;
        // 常显：非战斗时整条压暗（进战斗才亮起来）
        // 诊断：把最近一次 turn 数据写到 user://turn-debug.txt（进度条不显示时直接看这个文件）
        try
        {
            using var dbg = Godot.FileAccess.Open("user://turn-debug.txt", Godot.FileAccess.ModeFlags.Write);
            dbg?.StoreLine($"{Time.GetDatetimeStringFromSystem()} inCombat={_inCombat} roundStart={roundStart} len={_length} now={now} elapsed={_elapsed:0.00} std={_standard} swift={_swift} imm={_immediate}");
            dbg?.StoreLine(t.GetRawText());
        }
        catch { }
        QueueRedraw();
    }

    static int I(JsonElement t, string name) => t.TryGetProperty(name, out var v) && v.TryGetInt32(out int n) ? n : 0;

    static bool Flag(JsonElement t, string name) =>
        t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>把「回合动作规则」同步给服务端（服务端按 PnP 模式决定轮边界重置借机攻击）。</summary>
    bool _sentArmor, _sentPa, _sentEa, _sentCrit, _sentItemNoStack, _sentTurnBased;
    /// <summary>上一次真正发给服务端的「回合制」开关（只在这一个变了的时候发请求）。</summary>
    bool _lastTurnBasedSent;
    /// <summary>伤害分项开关上一次发的值（变了才重发请求）。</summary>
    bool? _sentBreakdown;

    void SyncRules()
    {
        if (Session.ControlledId == 0) return;
        var iface = Settings.Current.Interface;
        var game = Settings.Current.Gameplay;
        bool pnp = iface.TurnRules == 1;
        bool armor = game.PnpArmorBonus;
        bool itemNoStack = game.PnpItemNoStack;
        bool pa = game.PnpPowerAttack;
        bool ea = game.PnpExpertise;
        bool crit = game.PnpCritNoStack;
        bool turnBased = game.TurnBased;

        bool breakdown = game.DamageBreakdown;
        if (_sentRules && pnp == _sentPnp && armor == _sentArmor && pa == _sentPa && ea == _sentEa && crit == _sentCrit
            && itemNoStack == _sentItemNoStack && turnBased == _sentTurnBased && breakdown == _sentBreakdown) return;
        _sentBreakdown = breakdown;
        _sentRules = true;
        _sentPnp = pnp;
        _sentArmor = armor;
        _sentPa = pa;
        _sentEa = ea;
        _sentCrit = crit;
        _sentItemNoStack = itemNoStack;
        _sentTurnBased = turnBased;
        // 回合制开关在游戏内也能改（选项 → 战斗）：打开时服务端会立刻把正在打的架接进回合制
        if (turnBased != _lastTurnBasedSent)
        {
            _lastTurnBasedSent = turnBased;
            Session.Request("turn-based", new { on = turnBased });
        }
        Session.Request("turn-rules", new { pnp, armor, itemNoStack, powerAttack = pa, expertise = ea, critNoStack = crit, looseManeuverRecovery = iface.LooseManeuverRecovery });
    }

    public override void _Process(double delta)
    {
        SyncRules();
        // The NWN classic turn rules have no actions to count: the bar is for the PnP ones.
        Visible = Settings.Current.Interface.TurnRules == 1;
        if (!Visible) return;
        // 暂停（ESC 菜单/切后台/服务器暂停）时世界不走，轮次条也必须停住；
        // 另外只有「这一轮真的在跑」（roundStart >= 0）时才推进，否则一直停在 0
        bool paused = Session.GamePaused || Session.LocalPause || Session.PresentationLoading;
        if (!paused && !_turnBased && _inCombat && _roundRunning && _elapsed < _length)
            _elapsed = Math.Min(_length, _elapsed + delta);
        QueueRedraw();
    }

    public override void _Draw()
    {
        var font = GetThemeDefaultFont();
        const int pipW = PipWidth, gap = PipGap, pipH = PipHeight;
        float size2 = Size.X;
        bool dim = !_inCombat || !_haveData;

        // 动作标记：用掉 = 亮金底深字，没用 = 暗底浅字，非战斗整条再压暗
        float x = 0;
        foreach (var (key, label) in Pips)
        {
            // 「移动」格和其它格一样宽（标签只写「移动」，剩余距离看脚下的白圈）
            bool isMove = key == "move";
            float w = pipW;
            bool moveShown = isMove && _turnBased && _inCombat;
            bool used = _inCombat && key switch
            {
                "standard" => _standard,
                // 移动格：一迈步就算用掉（变暗），不必等走完
                "move" => moveShown && (_moveUsed || _moveSpent),
                "swift" => _swift,
                "immediate" => _immediate,
                "aoo" => _aooUsed >= _aooMax,   // 和其它三格同一语义：亮 = 本轮已经用掉
                _ => false,
            };
            // PnP：标准/迅捷/移动只在自己回合用；反应/借机只在自己回合之外用。
            // 回合制里按「现在是不是自己的回合」决定这格可不可用，不可用的压得更暗。
            bool usableNow = !_turnBased || _myTurn switch
            {
                true => key is "standard" or "swift" or "move",
                false => key is "immediate" or "aoo",
            };
            // 语义：**亮 = 还有这个资源**，暗 = 已经用掉（主人要求的直觉）
            bool available = _inCombat && usableNow && !used;
            var bg = available
                ? new Color(0.83f, 0.65f, 0.34f, dim ? 0.35f : 0.85f)
                : new Color(0, 0, 0, dim ? 0.3f : 0.45f);
            var fg = available
                ? new Color(0.12f, 0.10f, 0.06f, dim ? 0.5f : 1f)
                : usableNow ? new Color(0.62f, 0.58f, 0.50f, dim ? 0.35f : 0.6f)
                : new Color(0.55f, 0.52f, 0.48f, dim ? 0.22f : 0.34f);   // 本回合用不到：更暗
            DrawRect(new Rect2(x, 0, w, pipH), bg);
            // 移动格只写「移动」：剩余距离看脚下的白圈，不往标签里塞数字
            string shown = label;
            var ts = font.GetStringSize(shown, HorizontalAlignment.Left, -1, 12);
            DrawString(font, new Vector2(x + (w - ts.X) / 2, pipH - 3), shown, HorizontalAlignment.Left, -1, 12, fg);
            x += w + gap;
        }

        // 一轮的时间条：回合制下不画（那一轮的钟由先攻条表示）
        if (_turnBased) return;
        float barY = pipH + 3;
        float barH = 6;
        var track = new Rect2(0, barY, Math.Max(size2, x - gap), barH);
        DrawRect(track, new Color(0, 0, 0, dim ? 0.35f : 0.55f));
        float filled = (float)(_elapsed / _length) * track.Size.X;
        if (filled > 0)
            DrawRect(new Rect2(track.Position, new Vector2(filled, barH)),
                new Color(0.85f, 0.70f, 0.38f, dim ? 0.45f : 0.95f));
    }

    static string ActionName(string key) => key switch
    {
        "standard" => UiLanguage.T("Std"),
        "move" => UiLanguage.T("Mov"),
        "swift" => UiLanguage.T("Swf"),
        "immediate" => UiLanguage.T("Imm"),
        _ => UiLanguage.T("Free"),
    };
}
