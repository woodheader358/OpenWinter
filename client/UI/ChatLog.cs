using OpenWinter.Client.Gameplay;
using OpenWinter.Client.UI.Kit;
using OpenWinter.Net;
using Godot;

namespace OpenWinter.Client.UI;

/// <summary>
/// The chat and message log (bottom left): tabs for everything, conversation, combat rolls and
/// system messages. The panel fades back when idle so the world shows through, and comes forward
/// on new messages or when the mouse is over it.
/// </summary>
public partial class ChatLog : PanelContainer
{
    public enum Category { Chat, Combat, System }

    public ClientSession? Session;
    RichTextLabel _log = null!;
    readonly List<(Category Cat, string Bbcode)> _lines = new();
    Category? _filter;
    readonly List<Button> _tabs = new();
    double _lastActivity = -100;
    bool _hover;

    public override void _Ready()
    {
        AnchorTop = 1; AnchorBottom = 1;
        OffsetLeft = 16; OffsetRight = 424; OffsetTop = -300; OffsetBottom = -56; // the chat entry line sits below
        Ui.Glass(this, Styles.Hud(8, Palette.Radius), 0.8f);
        MouseFilter = MouseFilterEnum.Pass;
        // 聊天栏是允许穿透的界面之一：点它不触发地面走位。
        UiPointer.MarkPassThrough(this);

        var col = Ui.VBox(4);
        col.MouseFilter = MouseFilterEnum.Pass;
        AddChild(col);
        var tabs = Ui.HBox(2);
        tabs.MouseFilter = MouseFilterEnum.Pass;
        col.AddChild(tabs);
        foreach (var (name, cat) in new (string, Category?)[] { ("All", null), ("Chat", Category.Chat), ("Combat", Category.Combat), ("System", Category.System) })
        {
            var b = Ui.Ghost(name);
            b.ToggleMode = true;
            b.ButtonPressed = cat == null;
            b.AddThemeFontSizeOverride("font_size", Palette.Scaled(12));
            b.AddThemeColorOverride("font_pressed_color", Palette.AccentBright);
            var c = cat;
            b.Pressed += () => SetFilter(c);
            tabs.AddChild(b);
            _tabs.Add(b);
        }
        col.AddChild(new Divider { Color = Palette.LineStrong, Fade = Divider.FadeMode.End, CustomMinimumSize = new Vector2(0, 1) });

        _log = new RichTextLabel { BbcodeEnabled = true, ScrollFollowing = true, SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Pass };
        _log.AddThemeFontSizeOverride("normal_font_size", Palette.Scaled(14));
        _log.AddThemeFontSizeOverride("bold_font_size", Palette.Scaled(14));
        _log.AddThemeConstantOverride("line_separation", 3);
        // 伤害行的 tooltip：RichTextLabel 的 meta 悬停（行被包成 [url=owdmg:N]）
        _log.MetaHoverStarted += meta =>
        {
            string s = meta.AsString();
            if (s.StartsWith("owdmg:") && int.TryParse(s[6..], out int idx)) ShowDamageTip(idx);
        };
        _log.MetaHoverEnded += _ => HideDamageTip();
        _log.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.6f));
        _log.AddThemeConstantOverride("outline_size", 3);
        col.AddChild(_log);
        UiLayout.Register("chat", "Chat and messages", this);
    }

    void SetFilter(Category? cat)
    {
        _filter = cat;
        for (int i = 0; i < _tabs.Count; i++) _tabs[i].SetPressedNoSignal(i == (cat == null ? 0 : (int)cat + 1));
        _log.Clear();
        foreach (var (c, line) in _lines)
            if (_filter == null || c == _filter) _log.AppendText(line + "\n");
    }

    void Append(Category cat, string bbcode)
    {
        // 伤害行：如果紧邻的攻击通知带来了「伤害分项」，就把这一行包成 url，
        // 鼠标停上去显示分项明细（RichTextLabel 的 meta，不额外占聊天栏一行）。
        if (PendingDamageTip is { Length: > 0 } tip && cat == Category.Combat && IsDamageLine(bbcode))
        {
            PendingDamageTip = null;
            _tips[_tips.Count] = tip;
            bbcode = $"[url=owdmg:{_tips.Count - 1}]{bbcode}[/url]";
        }
        _lines.Add((cat, bbcode));
        if (_lines.Count > 400) { _lines.RemoveRange(0, 100); SetFilter(_filter); }
        else if (_filter == null || _filter == cat) _log.AppendText(bbcode + "\n");
        _lastActivity = Time.GetTicksMsec() / 1000.0;
    }

    /// <summary>这一行是不是「伤害」行（不是攻击/命中行）。</summary>
    static bool IsDamageLine(string bbcode) =>
        System.Text.RegularExpressions.Regex.IsMatch(bbcode, @"( damages |damages |造成 .* 点伤害|點傷害)");

    /// <summary>下一条战斗行要用作 tooltip 的伤害分项（由 CombatText 从 attack 通知里填）。</summary>
    public static string? PendingDamageTip;

    /// <summary>每条带 tooltip 的战斗行的分项（下标就是 url 里的数字）。</summary>
    readonly Dictionary<int, string> _tips = new();

    Control? _tipCard;

    /// <summary>tooltip 的覆盖层（挂在根视图上，不参与 ChatLog 的容器布局）。</summary>
    Control? _tipLayer;

    void ShowDamageTip(int index)
    {
        if (!_tips.TryGetValue(index, out var text) || text.Length == 0) return;
        HideDamageTip();
        _tipCard = Tip.Card(UiLanguage.T("Damage breakdown"), text, width: 320);
        _tipCard.MouseFilter = MouseFilterEnum.Ignore;      // 不抢鼠标：移开就收、不挡点击
        // 放到**根视图**上的独立覆盖层：ChatLog 自己是容器，直接把卡片塞进去会被拉伸成整面
        // 单独一层、层号 120：比 HUD/聊天框所在的一切 CanvasLayer 都高，卡片会画在聊天栏**上面**
        if (_tipLayer == null)
        {
            var layer = new CanvasLayer { Layer = 120 };
            GetTree().Root.AddChild(layer);
            _tipLayer = new Control { MouseFilter = MouseFilterEnum.Ignore };
            layer.AddChild(_tipLayer);
            _tipLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }
        _tipLayer.AddChild(_tipCard);
        // 位置：贴在**聊天框右侧**、纵向跟鼠标对齐 —— 既不会压住聊天框，也仍然「就在那条播报旁边」
        // 位置：贴着鼠标**上方**，直接盖在聊天栏上（层号更高，不会被打字框/聊天面板压住）
        var mouse = GetViewport().GetMousePosition();
        float cardH = Math.Max(48f, _tipCard.Size.Y > 0 ? _tipCard.Size.Y : 96f);
        float cardW = Math.Max(200f, _tipCard.Size.X > 0 ? _tipCard.Size.X : 320f);
        var want = new Vector2(mouse.X + 16, mouse.Y - cardH - 10);
        var screen = _tipLayer.Size;
        if (want.X + cardW > screen.X) want.X = mouse.X - cardW - 16;
        if (want.Y < 4) want.Y = mouse.Y + 18;
        want.X = Math.Clamp(want.X, 4, Math.Max(4, screen.X - cardW - 4));
        want.Y = Math.Clamp(want.Y, 4, Math.Max(4, screen.Y - cardH - 4));
        _tipCard.Position = want;
    }

    void HideDamageTip()
    {
        if (_tipCard != null && GodotObject.IsInstanceValid(_tipCard)) _tipCard.QueueFree();
        _tipCard = null;
    }

    /// <summary>The latest messages and feedback lines as they arrived (an interface switched to in play shows them too).</summary>
    public readonly List<(ChatMessage? Message, string Text, string Color)> Recent = new();

    void Remember(ChatMessage? m, string text, string color)
    {
        Recent.Add((m, text, color));
        if (Recent.Count > 200) Recent.RemoveRange(0, 50);
    }

    public void Add(ChatMessage m)
    {
        Remember(m, "", "");
        var color = m.Channel switch
        {
            ChatChannel.Shout => Palette.ChatShout,
            ChatChannel.Whisper => Palette.ChatWhisper,
            ChatChannel.Server => Palette.ChatServer,
            ChatChannel.Party => Palette.ChatParty,
            ChatChannel.Dm => Palette.ChatDm,
            ChatChannel.Tell => Palette.ChatTell,
            _ => Palette.ChatTalk,
        };
        string tag = m.Channel switch
        {
            ChatChannel.Dm => Tag("DM", Palette.ChatDm),
            ChatChannel.Party => Tag("Party", Palette.ChatParty),
            ChatChannel.Shout => Tag("Shout", Palette.ChatShout),
            ChatChannel.Whisper => Tag("Whisper", Palette.ChatWhisper),
            ChatChannel.Tell => Tag("Tell", Palette.ChatTell),
            _ => "",
        };
        string who = m.SpeakerName.Length > 0 ? $"[b][color={Palette.Hex(Palette.AccentBright)}]{Escape(NwnText.Strip(m.SpeakerName))}[/color][/b]: " : "";
        if (m.Channel == ChatChannel.Server && m.SpeakerName.Length == 0 && CombatLine.IsMatch(NwnText.Strip(m.Text))) { Append(Category.Combat, Combat(ChatPhrases.Line(m.Text, UiLanguage.T))); return; }
        var cat = m.Channel == ChatChannel.Server && m.SpeakerName.Length == 0 ? Category.System : Category.Chat;
        string text = cat == Category.System ? ChatPhrases.Line(m.Text, UiLanguage.T) : m.Text; // what a person said stays as said
        Append(cat, $"{tag}{who}{NwnText.ToBbcode(text, Palette.Hex(color))}");
    }

    static string Tag(string name, Color c) => $"[color={Palette.Hex(c)}][lb]{name}][/color] ";

    /// <summary>Engine feedback (journal updates, skill rolls, saves) in its own colour.</summary>
    public void Feedback(string text, string color = "#e8d080", Category category = Category.System)
    {
        text = ChatPhrases.Line(text, UiLanguage.T);
        Append(category, NwnText.ToBbcode(text, color));
        Remember(null, text, color);
        FeedbackAdded?.Invoke(text, color);
    }

    /// <summary>Fires with each feedback line and its colour (the classic interface's chat window shows them too).</summary>
    public event Action<string, string>? FeedbackAdded;

    /// <summary>The line is the engine's combat or roll feedback (see <see cref="CombatLine"/>).</summary>
    public static bool IsCombatLine(string text) => CombatLine.IsMatch(text) || KillLine.IsMatch(text);

    /// <summary>The kill line, dialog.tlk 10474 "&lt;CUSTOM0&gt; killed &lt;CUSTOM1&gt;" (killmsg): no colon, no closing full stop.</summary>
    public static readonly System.Text.RegularExpressions.Regex KillLine = new(@"^[^:]+ killed [^:]*[^:.!?]$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The engine's combat and roll feedback ("X attacks Y : *hit* : (13 + 5 = 18)", saves, damage, spell resistance).</summary>
    static readonly System.Text.RegularExpressions.Regex CombatLine = new(
        @"( attacks | damages |\*hit\*|\*miss\*|\*critical hit\*|\*parried\*|Saving Throw|Spell Resistance|Spell Immunity| casts | : Immune|\*success\*|\*failure\*|\*resisted\*)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Colours the result tokens of a combat line.</summary>
    static string Combat(string text)
    {
        var t = NwnText.ToBbcode(text);
        t = t.Replace("*critical hit*", $"[color={Palette.Hex(new Color("ff9a3c"))}]{UiLanguage.T("*critical hit*")}[/color]")
            .Replace("*hit*", $"[color={Palette.Hex(Palette.Success)}]{UiLanguage.T("*hit*")}[/color]")
            .Replace("*miss*", $"[color={Palette.Hex(Palette.TextMuted)}]{UiLanguage.T("*miss*")}[/color]")
            .Replace("*success*", $"[color={Palette.Hex(Palette.Success)}]{UiLanguage.T("*success*")}[/color]")
            .Replace("*failure*", $"[color={Palette.Hex(Palette.Danger)}]{UiLanguage.T("*failure*")}[/color]")
            .Replace("*resisted*", $"[color={Palette.Hex(Palette.Info)}]{UiLanguage.T("*resisted*")}[/color]");
        return $"[color={Palette.Hex(Palette.TextSecondary)}]{t}[/color]";
    }

    public override void _Process(double delta)
    {
        // Fade the panel back when nothing is happening.
        double idle = Time.GetTicksMsec() / 1000.0 - _lastActivity;
        _hover = GetGlobalRect().HasPoint(GetGlobalMousePosition());
        bool active = _hover || UI.DM.ChatInput.Typing || idle < 8;
        float a = Mathf.MoveToward(SelfModulate.A, active ? 1f : 0.3f, (float)delta * 2.5f);
        if (Math.Abs(a - SelfModulate.A) > 0.001f) SelfModulate = SelfModulate with { A = a };
        _log.Modulate = _log.Modulate with { A = Mathf.MoveToward(_log.Modulate.A, active ? 1f : 0.75f, (float)delta * 2f) };
    }

    static string Escape(string s) => s.Replace("[", "[lb]");
}
