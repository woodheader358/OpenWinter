using OpenWinter.Client.Preferences;
using OpenWinter.Client.UI.Kit;
using Godot;

namespace OpenWinter.Client.UI.FrontEnd;

/// <summary>
/// The options screen: a category rail (Graphics, Audio, Controls, Interface, Gameplay, Credits) and a
/// page of rows. Changes apply at once as a preview; Apply saves them, leaving without applying offers
/// to keep or discard; Reset restores the defaults of the page shown. Embedded in the main menu and
/// in the in-game <see cref="OptionsWindow"/>.
/// </summary>
public partial class OptionsView : VBoxContainer
{
    public enum Page { Graphics, Audio, Controls, Interface, Gameplay, Updates, Credits }

    /// <summary>Called when the view wants to be closed (after keep / discard was settled).</summary>
    public Action? Done;

    GameSettings _saved = null!, _work = null!;
    Page _page = Page.Graphics;
    readonly Dictionary<Page, Button> _tabs = new();
    VBoxContainer _content = null!;
    ScrollContainer _scroll = null!;
    Label _status = null!;
    Button _apply = null!, _reset = null!;
    Control _footer = null!;
    // Key capture: the action and slot waiting for a key, and its button.
    (string Action, int Slot, Button Button)? _capture;

    static readonly (Page Page, string Label, string Icon)[] Pages =
    {
        (Page.Graphics, "Graphics", "display"), (Page.Audio, "Audio", "sound"), (Page.Controls, "Controls", "keyboard"),
        (Page.Interface, "Interface", "eye"), (Page.Gameplay, "Gameplay", "dice"), (Page.Updates, "Updates", "levelup"), (Page.Credits, "Credits", "book"),
    };

    public override void _Ready()
    {
        _saved = Settings.Current.Clone();
        _work = Settings.Current.Clone();
        AddThemeConstantOverride("separation", 0);
        SizeFlagsVertical = SizeFlags.ExpandFill;

        var body = Ui.HBox(Palette.Space4);
        body.SizeFlagsVertical = SizeFlags.ExpandFill;
        AddChild(body);

        // Category rail.
        var rail = Ui.VBox(4);
        rail.CustomMinimumSize = new Vector2(160, 0);
        body.AddChild(rail);
        var group = new ButtonGroup();
        foreach (var (page, label, icon) in Pages)
        {
            var b = RailButton(label, icon, group);
            b.Pressed += () => Show(page);
            rail.AddChild(b);
            _tabs[page] = b;
        }
        body.AddChild(new VSeparator());

        _scroll = new ScrollContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        body.AddChild(_scroll);
        _content = Ui.VBox(Palette.Space2);
        _content.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        var pad = Ui.Pad(_content, 0, 0, 16, 16);
        pad.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _scroll.AddChild(pad);

        // Footer.
        AddChild(new Control { CustomMinimumSize = new Vector2(0, 12) });
        AddChild(new Divider { Color = Palette.LineStrong, Fade = Divider.FadeMode.None, CustomMinimumSize = new Vector2(0, 1) });
        AddChild(new Control { CustomMinimumSize = new Vector2(0, 12) });
        var footer = Ui.HBox(Palette.Space2);
        _footer = footer;
        AddChild(footer);
        _reset = Ui.Ghost("Reset page to defaults", ResetPage);
        _reset.Icon = Icons.Get("rest", 32);
        footer.AddChild(_reset);
        _status = Ui.Text("", Ui.TextStyle.Caption, Palette.TextMuted);
        _status.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _status.HorizontalAlignment = HorizontalAlignment.Right;
        _status.VerticalAlignment = VerticalAlignment.Center;
        footer.AddChild(_status);
        var revert = Ui.Button("Revert", Revert);
        revert.CustomMinimumSize = new Vector2(100, 38);
        Styles.NwnButtonFrame(revert, primary: false);
        footer.AddChild(revert);
        _apply = Ui.Primary("Apply", Apply);
        _apply.CustomMinimumSize = new Vector2(110, 38);
        Styles.NwnButtonFrame(_apply, primary: false);
        footer.AddChild(_apply);
        // 确定：应用后直接关闭选项界面
        var ok = Ui.Primary("OK", () => { Apply(); Done?.Invoke(); });
        ok.CustomMinimumSize = new Vector2(110, 38);
        Styles.NwnButtonFrame(ok, primary: true);
        footer.AddChild(ok);
        Show(Page.Graphics);
        UpdateDirty();
    }

    static Button RailButton(string label, string icon, ButtonGroup group)
    {
        var b = new Button
        {
            Text = label, ToggleMode = true, ButtonGroup = group, Alignment = HorizontalAlignment.Left, FocusMode = FocusModeEnum.All,
            Icon = Icons.Get(icon, 40), ExpandIcon = false, CustomMinimumSize = new Vector2(0, 44), ThemeTypeVariation = "GhostButton",
        };
        b.AddThemeConstantOverride("icon_max_width", 20);
        b.AddThemeConstantOverride("h_separation", 12);
        b.AddThemeFontSizeOverride("font_size", Palette.FontLarge);
        b.AddThemeFontOverride("font", Fonts.UiMedium);
        var normal = Styles.Box(Colors.Transparent, Palette.RadiusSmall, null, 0, 14, 8);
        var hover = Styles.Box(new Color(1, 1, 1, 0.05f), Palette.RadiusSmall, null, 0, 14, 8);
        var on = Styles.Box(Palette.Accent with { A = 0.12f }, Palette.RadiusSmall, null, 0, 14, 8);
        on.BorderColor = Palette.Accent;
        on.BorderWidthLeft = 3;
        b.AddThemeStyleboxOverride("normal", normal);
        b.AddThemeStyleboxOverride("hover", hover);
        b.AddThemeStyleboxOverride("pressed", on);
        b.AddThemeStyleboxOverride("hover_pressed", on);
        b.AddThemeStyleboxOverride("focus", hover);
        b.AddThemeColorOverride("font_color", Palette.TextSecondary);
        b.AddThemeColorOverride("font_pressed_color", Palette.AccentBright);
        b.AddThemeColorOverride("font_hover_pressed_color", Palette.AccentBright);
        b.AddThemeColorOverride("icon_normal_color", Palette.TextMuted);
        b.AddThemeColorOverride("icon_pressed_color", Palette.Accent);
        b.AddThemeColorOverride("icon_hover_pressed_color", Palette.Accent);
        return b;
    }

    public void Show(Page page)
    {
        _page = page;
        _capture = null;
        // 切换一级菜单（如界面/控制/游戏玩法）时必须回到一级页；
        // 旧实现保留 _sub，导致上一个二级页的内容跟着新一级页继续显示。
        _sub = null;
        _tabs[page].ButtonPressed = true;
        Rebuild();
    }

    public Page Current => _page;

    void Rebuild() => Rebuild(false);

    void Rebuild(bool keepScroll)
    {
        int scroll = _scroll.ScrollVertical;
        FrontEndUi.Clear(_content);
        // 二级页：返回按钮 + 子页内容（进子页时不重建整个页面）
        if (_sub != null)
        {
            var back = Ui.Ghost(UiLanguage.T("← Back"), () => { _sub = null; Rebuild(); });
            back.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
            _content.AddChild(back);
            _sub();
            if (keepScroll) Callable.From(() => _scroll.ScrollVertical = scroll).CallDeferred();
            else _scroll.ScrollVertical = 0;
            return;
        }
        _reset.Visible = _page is not (Page.Updates or Page.Credits);
        switch (_page)
        {
            case Page.Graphics: BuildGraphics(); break;
            case Page.Audio: BuildAudio(); break;
            case Page.Controls: BuildControls(); break;
            case Page.Interface: BuildInterface(); break;
            case Page.Gameplay: BuildGameplay(); break;
            case Page.Updates: BuildUpdates(); break;
            case Page.Credits: _content.AddChild(new CreditsView { CustomMinimumSize = new Vector2(0, 520) }); break;
        }
        if (keepScroll) Callable.From(() => _scroll.ScrollVertical = scroll).CallDeferred();
        else _scroll.ScrollVertical = 0;
    }

    // ------------------------------------------------------------------ changes

    void Changed(bool rebuild = false)
    {
        _work.Normalize();
        Settings.Preview(_work.Clone());
        UpdateDirty();
        if (rebuild) Callable.From(() => Rebuild(true)).CallDeferred();
    }

    bool Dirty => _work.ToJson() != _saved.ToJson();

    void UpdateDirty()
    {
        _apply.Disabled = !Dirty;
        if (_status.Text.StartsWith("Unapplied") || _status.Text.Length == 0 || _status.Text.StartsWith("Settings saved"))
            _status.Text = Dirty ? "Unapplied changes" : "";
        _status.AddThemeColorOverride("font_color", Dirty ? Palette.Warning : Palette.TextMuted);
    }

    void Status(string text, Color? color = null)
    {
        _status.Text = text;
        _status.AddThemeColorOverride("font_color", color ?? Palette.TextSecondary);
    }

    public void Apply()
    {
        Settings.Commit(_work.Clone());
        _saved = _work.Clone();
        UpdateDirty();
        Status("Settings saved", Palette.Success);
    }

    void Revert()
    {
        _work = _saved.Clone();
        Settings.Preview(_saved.Clone());
        Rebuild();
        UpdateDirty();
    }

    void ResetPage()
    {
        var d = new GameSettings();
        switch (_page)
        {
            case Page.Graphics: _work.Graphics = d.Graphics; break;
            case Page.Audio: _work.Audio = d.Audio; break;
            case Page.Controls: _work.Controls = d.Controls; break;
            case Page.Interface: _work.Interface = d.Interface; break;
            case Page.Gameplay: _work.Gameplay = d.Gameplay; break;
        }
        Changed(rebuild: true);
        Status($"{_page} reset to defaults");
    }

    /// <summary>Leaving: with unapplied changes, ask whether to keep them.</summary>
    public void RequestClose()
    {
        if (_capture != null) { EndCapture(); return; }
        if (!Dirty) { Done?.Invoke(); return; }
        Dialogs.Confirm(GetTree().Root, "Apply changes?", "Some options were changed but not applied.", "Apply", () =>
        {
            Apply();
            Done?.Invoke();
        }, cancel: "Discard", onCancel: () =>
        {
            Revert();
            Done?.Invoke();
        });
    }

    // ------------------------------------------------------------------ rows

    Control Section(string title)
    {
        var s = Ui.Section(title);
        _content.AddChild(new Control { CustomMinimumSize = new Vector2(0, _content.GetChildCount() == 0 ? 0 : 14) });
        _content.AddChild(s);
        return s;
    }

    Control Row(string label, string? hint, Control control)
    {
        var row = new PanelContainer();
        var normal = Styles.Box(Colors.Transparent, Palette.RadiusSmall, null, 0, 12, 7);
        var hover = Styles.Box(new Color(1, 1, 1, 0.035f), Palette.RadiusSmall, null, 0, 12, 7);
        row.AddThemeStyleboxOverride("panel", normal);
        row.MouseEntered += () => row.AddThemeStyleboxOverride("panel", hover);
        row.MouseExited += () => row.AddThemeStyleboxOverride("panel", normal);
        var h = Ui.HBox(Palette.Space4);
        row.AddChild(h);
        var text = Ui.VBox(1);
        text.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        text.MouseFilter = MouseFilterEnum.Ignore;
        text.AddChild(Ui.Text(label, Ui.TextStyle.Body));
        if (hint != null)
        {
            var hl = Ui.Text(hint, Ui.TextStyle.Caption, Palette.TextMuted);
            hl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            text.AddChild(hl);
        }
        h.AddChild(text);
        control.CustomMinimumSize = new Vector2(Math.Max(control.CustomMinimumSize.X, 270), Math.Max(control.CustomMinimumSize.Y, 34));
        control.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        h.AddChild(control);
        _content.AddChild(row);
        return row;
    }

    Control Toggle(string label, string? hint, bool value, Action<bool> set)
    {
        var box = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        var t = new CheckButton { ButtonPressed = value, FocusMode = FocusModeEnum.All, Text = value ? "On" : "Off" };
        t.AddThemeColorOverride("font_color", Palette.TextSecondary);
        t.AddThemeColorOverride("font_pressed_color", Palette.AccentBright);
        t.Toggled += on => { t.Text = on ? "On" : "Off"; set(on); Changed(); };
        box.AddChild(t);
        return Row(label, hint, box);
    }

    Control Slider(string label, string? hint, float value, float min, float max, float step, Func<float, string> format, Action<float> set)
    {
        var box = Ui.HBox(Palette.Space3);
        var s = new HSlider { MinValue = min, MaxValue = max, Step = step, Value = value, SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ShrinkCenter, FocusMode = FocusModeEnum.All };
        var v = Ui.Text(format(value), Ui.TextStyle.Strong, Palette.Text, 14);
        v.CustomMinimumSize = new Vector2(56, 0);
        v.HorizontalAlignment = HorizontalAlignment.Right;
        s.ValueChanged += x => { v.Text = format((float)x); set((float)x); Changed(); };
        box.AddChild(s);
        box.AddChild(v);
        return Row(label, hint, box);
    }

    /// <summary>A ‹ value › stepper over a list of choices.</summary>
    Control Choice<T>(string label, string? hint, IReadOnlyList<(T Value, string Name)> options, T current, Action<T> set, bool rebuild = false, bool enabled = true)
    {
        int index = Math.Max(0, options.ToList().FindIndex(o => EqualityComparer<T>.Default.Equals(o.Value, current)));
        var box = Ui.HBox(4);
        var prev = IconButton.Create("arrows", "Previous", 34, 14);
        prev.Icon = GameTheme.Svg("<svg xmlns='http://www.w3.org/2000/svg' width='14' height='14'><path d='M9 2L4 7l5 5' stroke='#ffffff' stroke-width='2' fill='none' stroke-linecap='round' stroke-linejoin='round'/></svg>", 14);
        var next = IconButton.Create("arrows", "Next", 34, 14);
        next.Icon = GameTheme.Svg("<svg xmlns='http://www.w3.org/2000/svg' width='14' height='14'><path d='M5 2l5 5-5 5' stroke='#ffffff' stroke-width='2' fill='none' stroke-linecap='round' stroke-linejoin='round'/></svg>", 14);
        var valuePanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        valuePanel.AddThemeStyleboxOverride("panel", Styles.Box(new Color(0, 0, 0, 0.3f), Palette.RadiusSmall, Palette.Line, 1, 10, 6));
        var v = Ui.Text(options[index].Name, Ui.TextStyle.Strong, enabled ? Palette.Text : Palette.TextMuted, 14);
        v.HorizontalAlignment = HorizontalAlignment.Center;
        valuePanel.AddChild(v);
        // Position pips under the value.
        var pips = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
        pips.AddThemeConstantOverride("separation", 3);
        var stack = Ui.VBox(3);
        stack.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        stack.AddChild(valuePanel);
        if (options.Count <= 12)
        {
            for (int i = 0; i < options.Count; i++)
                pips.AddChild(new ColorRect { CustomMinimumSize = new Vector2(options.Count > 8 ? 8 : 14, 2), Color = i == index ? Palette.Accent : Palette.LineStrong, MouseFilter = MouseFilterEnum.Ignore });
            stack.AddChild(pips);
        }
        void Step(int d)
        {
            if (!enabled) return;
            index = (index + d + options.Count) % options.Count;
            v.Text = options[index].Name;
            for (int i = 0; i < pips.GetChildCount(); i++) ((ColorRect)pips.GetChild(i)).Color = i == index ? Palette.Accent : Palette.LineStrong;
            set(options[index].Value);
            Changed(rebuild);
        }
        prev.Pressed += () => Step(-1);
        next.Pressed += () => Step(1);
        prev.Disabled = next.Disabled = !enabled;
        // Clicking the value steps forward, right-click back; wheel scrolls.
        valuePanel.GuiInput += e =>
        {
            if (e is InputEventMouseButton { Pressed: true } mb)
            {
                if (mb.ButtonIndex == MouseButton.Left) Step(1);
                else if (mb.ButtonIndex == MouseButton.Right) Step(-1);
            }
        };
        valuePanel.MouseDefaultCursorShape = CursorShape.PointingHand;
        box.AddChild(prev);
        box.AddChild(stack);
        box.AddChild(next);
        return Row(label, hint, box);
    }

    static (T, string)[] Enum<T>(params (T, string)[] items) => items;

    // ------------------------------------------------------------------ pages

    void BuildGraphics()
    {
        var g = _work.Graphics;
        Section("Display");
        Choice("Window mode", "Borderless fills the screen and switches instantly; fullscreen takes the display exclusively.",
            Enum((WindowMode.Windowed, "Windowed"), (WindowMode.Borderless, "Borderless"), (WindowMode.Fullscreen, "Fullscreen")),
            g.WindowMode, v => g.WindowMode = v, rebuild: true);
        var sizes = GraphicsApply.Resolutions().Select(r => ((r.X, r.Y), $"{r.X} × {r.Y}")).ToList();
        sizes.Insert(0, ((0, 0), "Default (1600 × 900)"));
        Choice("Window size", g.WindowMode == WindowMode.Windowed ? null : "Only used in windowed mode; borderless and fullscreen use the screen's resolution.",
            sizes, (g.Width, g.Height), v => { g.Width = v.Item1; g.Height = v.Item2; }, enabled: g.WindowMode == WindowMode.Windowed);
        Toggle("Vertical sync", "Waits for the display's refresh: no tearing, slightly more input latency.", g.VSync, v => g.VSync = v);
        Choice("Frame rate limit", null, GraphicsSettings.FrameCaps.Select(c => (c, c == 0 ? "Unlimited" : $"{c} fps")).ToList(), g.FrameCap, v => g.FrameCap = v);

        Section("Quality");
        int preset = PresetOf(g);
        Choice("Quality preset", "Sets the options below; change any of them afterwards.",
            Enum((-1, "Custom"), (0, "Low"), (1, "Medium"), (2, "High"), (3, "Ultra")), preset, v => { if (v >= 0) g.ApplyPreset(v); }, rebuild: true);
        Slider("Render scale", "3D resolution relative to the window. Below 100% is faster; above sharpens (supersampling).",
            g.RenderScale, 0.5f, 2f, 0.05f, v => $"{v * 100:0}%", v => g.RenderScale = v);
        Choice("Upscaling", "How a reduced render scale is brought back up to the window.",
            Enum((Upscaler.Bilinear, "Bilinear"), (Upscaler.Fsr1, "AMD FSR 1"), (Upscaler.Fsr2, "AMD FSR 2")), g.Upscaler, v => g.Upscaler = v);
        Slider("Sharpening", "For FSR upscaling (0 is sharpest).", g.Sharpness, 0f, 2f, 0.1f, v => v.ToString("0.0"), v => g.Sharpness = v);
        Choice("Multisample antialiasing", "Smooths geometry edges (MSAA).",
            Enum((Msaa.Off, "Off"), (Msaa.X2, "2×"), (Msaa.X4, "4×"), (Msaa.X8, "8×")), g.Msaa, v => g.Msaa = v);
        Choice("Post-process antialiasing", "Also smooths texture edges (foliage, fences). TAA is temporal.",
            Enum((PostAntiAlias.Off, "Off"), (PostAntiAlias.Fxaa, "FXAA"), (PostAntiAlias.Smaa, "SMAA"), (PostAntiAlias.Taa, "TAA")), g.PostAntiAlias, v => g.PostAntiAlias = v);
        Choice("Shadows", null,
            Enum((ShadowQuality.Off, "Off"), (ShadowQuality.Low, "Low"), (ShadowQuality.Medium, "Medium"), (ShadowQuality.High, "High"), (ShadowQuality.Ultra, "Ultra")), g.Shadows, v => g.Shadows = v);
        Choice("Texture filtering", "Keeps ground textures sharp at shallow angles.",
            Enum((TextureFiltering.Bilinear, "Bilinear"), (TextureFiltering.Aniso2, "Anisotropic 2×"), (TextureFiltering.Aniso4, "Anisotropic 4×"), (TextureFiltering.Aniso8, "Anisotropic 8×"), (TextureFiltering.Aniso16, "Anisotropic 16×")),
            g.TextureFiltering, v => g.TextureFiltering = v);
        Toggle("Ambient occlusion", "Soft contact shadows in corners and under objects (SSAO).", g.Ssao, v => g.Ssao = v);
        Toggle("Bloom", "A soft glow around bright lights and spell effects.", g.Glow, v => g.Glow = v);
        Toggle("See-through walls", "Cut a hole through walls and roofs that hide you from the camera (the original's keyholing).", g.Keyholing, v => g.Keyholing = v);

        Section("Enhanced look");
        Choice("Visual style", "Original keeps the original game's look. Enhanced adds softer shadows, stronger contact shading and bloom, and the options below.",
            Enum((VisualStyle.Original, "Original look"), (VisualStyle.Enhanced, "Enhanced look")), g.Style, v => g.Style = v, rebuild: true);
        Choice("Water surface", "Simple: moving ripples and glints. Full: also depth and foam at the shore. Reflections: also mirrors what is on screen; costs the most.",
            Enum((WaterQuality.Original, "Original look"), (WaterQuality.Simple, "Simple water"), (WaterQuality.Full, "Full water"), (WaterQuality.Reflections, "Water with reflections")), g.Water, v => g.Water = v, enabled: g.Style == VisualStyle.Enhanced);
        Choice("Torch and lamp shadows", "How many lights near you cast shadows of creatures and objects (2, 4 or 8). Needs Shadows on.",
            Enum((LightShadowQuality.Off, "Off"), (LightShadowQuality.Low, "Low"), (LightShadowQuality.Medium, "Medium"), (LightShadowQuality.High, "High")), g.LightShadows, v => g.LightShadows = v, enabled: g.Style == VisualStyle.Enhanced);
        Choice("Light in the air", "Sunbeams, moonlight and a glow round fires in misty air (volumetric fog). Costly on slower graphics cards.",
            Enum((AirQuality.Off, "Off"), (AirQuality.Low, "Low"), (AirQuality.High, "High")), g.Air, v => g.Air = v, enabled: g.Style == VisualStyle.Enhanced);
        Choice("Grass", "Low: darker roots, light through the blades, and grass that bends away from creatures. Medium and High: also thicker grass, seen from further away.",
            Enum((GrassQuality.Original, "Original look"), (GrassQuality.Low, "Low"), (GrassQuality.Medium, "Medium"), (GrassQuality.High, "High")), g.Grass, v => g.Grass = v, enabled: g.Style == VisualStyle.Enhanced);
        Choice("Colour grade", "A little more contrast, warmer highlights and darker corners.",
            Enum((false, "Off"), (true, "On")), g.ColourGrade, v => g.ColourGrade = v, enabled: g.Style == VisualStyle.Enhanced);
        Choice("Weather detail", "Rain splashes on the ground and rings on water, snow that lands softly, lightning that casts shadows.",
            Enum((false, "Off"), (true, "On")), g.WeatherDetail, v => g.WeatherDetail = v, enabled: g.Style == VisualStyle.Enhanced);
        Choice("Sky", "The sky changes gradually at dawn and dusk, and stars come out on clear nights.",
            Enum((false, "Off"), (true, "On")), g.SkyDetail, v => g.SkyDetail = v, enabled: g.Style == VisualStyle.Enhanced);
        Choice("Soft particles", "Smoke, fire and mist fade out where they meet the ground and walls instead of ending in a hard line.",
            Enum((false, "Off"), (true, "On")), g.SoftParticles, v => g.SoftParticles = v, enabled: g.Style == VisualStyle.Enhanced);

        Section("Picture");
        Slider("Brightness", null, g.Brightness, 0.5f, 1.5f, 0.05f, v => $"{v * 100:0}%", v => g.Brightness = v);
        Slider("Gamma", "Raise it if dark areas look black; 2.2 is neutral.", g.Gamma, 1.6f, 2.8f, 0.05f, v => v.ToString("0.00"), v => g.Gamma = v);
    }

    static int PresetOf(GraphicsSettings g)
    {
        for (int level = 0; level <= 3; level++)
        {
            var p = new GraphicsSettings();
            p.ApplyPreset(level);
            if (p.Shadows == g.Shadows && p.Msaa == g.Msaa && p.PostAntiAlias == g.PostAntiAlias && p.Ssao == g.Ssao && p.Glow == g.Glow
                && p.TextureFiltering == g.TextureFiltering && Math.Abs(p.RenderScale - g.RenderScale) < 0.01f) return level;
        }
        return -1;
    }

    void BuildAudio()
    {
        var a = _work.Audio;
        Section("Volume");
        foreach (var (bus, label) in AudioSettings.Buses)
        {
            string b = bus;
            Slider(label, bus switch
            {
                "Ambient" => "Area ambience, placed sounds and weather.",
                "Effects" => "Combat, spells and the world's sound effects.",
                "Voice" => "Spoken dialogue.",
                "Interface" => "Clicks and interface cues.",
                _ => null,
            }, a.Get(b), 0, 1, 0.01f, v => $"{v * 100:0}%", v => a.Set(b, v));
        }
        Section("Behaviour");
        Slider("2D/3D bias", "Left favours interface and regional sounds; right favours sounds positioned in the world. Music is unchanged.",
            a.SpatialBias, 0.1f, 1.9f, 0.1f, v => $"{v:0.0}", v => a.SpatialBias = v);
        Toggle("Mute in the background", "Silences the game while another window has focus.", a.MuteWhenUnfocused, v => a.MuteWhenUnfocused = v);
    }

    void BuildInterface()
    {
        var i = _work.Interface;        Section("Layout");
        Choice("Interface style", "Classic is the original game's interface, drawn from its own art; Modern is OpenWinter's redesigned one. Takes effect from the next menu or game.",
            new List<(string, string)> { ("classic", "Classic"), ("modern", "Modern") }, i.Style, v => i.Style = v);
        Choice("Right-click wheel", "Classic is the right-click menu of NWN:EE (its own art, 8 directions, a 56 px disc); Modern is OpenWinter's own wheel (sectors with text labels). Nothing else changes either way; it takes effect at once.",
            new List<(bool, string)> { (true, "Classic"), (false, "Modern") }, i.ClassicRadial, v => i.ClassicRadial = v);
        int auto = (int)MathF.Round(InterfaceSettings.AutoScale((int)GetTree().Root.Size.Y) * 100);
        Choice("Interface scale", "Automatic follows the window height (100% up to 1080 lines).",
            new[] { 0f, 0.75f, 0.85f, 1f, 1.1f, 1.25f, 1.5f, 1.75f, 2f }.Select(s => (s, s == 0 ? UiLanguage.F("Automatic ({0}%)", auto) : $"{s * 100:0}%")).ToList(),
            i.UiScale, v => i.UiScale = v);
        Slider("Font size", "Scales the text only, not the layout. Windows that are already open take it when they are next drawn.",
            i.FontScale, 0.8f, 1.5f, 0.05f, v => $"{v * 100:0}%", v => i.FontScale = v);
        Toggle("Frosted glass", "Panels blur what is behind them. Turn off on slower graphics cards.", i.Glass, v => i.Glass = v);
        var scenes = new List<(string, string)> { ("", "Default") };
        scenes.AddRange(MainMenu.Scenes.Select(s => (s.Id, s.Name)));
        scenes.Add(("module", "Your configured module"));
        scenes.Add(("none", "None (smoke and embers)"));
        Choice("Main menu scene", "The area seen behind the main menu (from the official campaign when installed).", scenes, i.MenuScene, v => i.MenuScene = v);
        Section("Information");
        Toggle("Show frame rate", "Frames per second and frame time in the top-right corner.", i.ShowFps, v => i.ShowFps = v);
        Toggle("Floating combat text", "Damage numbers and misses over creatures.", i.CombatText, v => i.CombatText = v);
        Toggle(UiLanguage.T("Damage breakdown"), UiLanguage.T("A debug line after every hit: Strength, enhancement, specialisation, Power Attack, favoured enemy, smite, and the dice and everything else. Off by default."),
            _work.Gameplay.DamageBreakdown, v => _work.Gameplay.DamageBreakdown = v);
        Choice("Text bubble mode", "Nameplates over creatures and hovered objects.",
            new List<(int, string)> { (0, "Off"), (1, "Text only"), (2, "Full (text, portrait, and bubble)") }, i.TextBubbleMode, v => i.TextBubbleMode = v);
        Toggle("Original cursors", "The classic gauntlet cursors (and any a module's haks provide); off uses the modern set.", i.OriginalCursors,
            v => { i.OriginalCursors = v; HudParts.Cursors.InstallPointer(); });
        Toggle("Quickbar key labels", "Show each classic quickbar slot's key (F1 ...) over what it holds too; the original shows it only on empty slots.",
            i.QuickbarKeyLabels, v => i.QuickbarKeyLabels = v);
        Toggle("Colour icons", "Status and template icons in colour; off shows the single-colour silhouettes. A colour icon that is missing shows its silhouette.",
            i.ColourIcons, v => i.ColourIcons = v);
        Toggle("Quickbar row 2", "Show the Shift bar above the quickbar (modern interface). Its key is set under Controls (2 by default); drag it in the arrange mode.",
            i.QuickbarRow2, v => i.QuickbarRow2 = v);
        Toggle("Quickbar row 3", "Show the Ctrl bar above the quickbar (modern interface). Its key is set under Controls (3 by default); drag it in the arrange mode.",
            i.QuickbarRow3, v => i.QuickbarRow3 = v);
        Slider("Chat text size", null, i.ChatFontSize, 11, 24, 1, v => $"{v:0} px", v => i.ChatFontSize = (int)v);
        Toggle("High-resolution font", "Use the original serif face for classic chat, conversations and creature labels. Takes effect in the next game.", i.HighResolutionFont, v => i.HighResolutionFont = v);
        Slider("Overhead text size", "What creatures say and floating text over them.", i.OverheadTextSize, 11, 30, 1, v => $"{v:0} px", v => i.OverheadTextSize = (int)v);
        Row("Quick cast", "Spell names, tooltips, background opacity and window size",
            Ui.Ghost("Open settings…", () => SubPage("Quick cast", BuildQuickCast)));
    }

    /// <summary>current sub-page builder while inside one (null on the normal pages).</summary>
    Action? _sub;

    /// <summary>Shows a sub-page of the current options page, with a back button.</summary>
    void SubPage(string title, Action build)
    {
        _sub = () => { Section(title); build(); };
        Rebuild();
    }

    /// <summary>The way into the PnP sub-rules, from the gameplay page and the character selection screen.</summary>
    void PnpRulesRow() =>
        Row(UiLanguage.T("PnP sub-rules"), UiLanguage.T("Each part of the tabletop (PnP) rules can be left out by itself; that part is then played as in the classic game."),
            Ui.Ghost(UiLanguage.T("Open settings…"), OpenPnpSubPage));

    void OpenPnpSubPage() => SubPage(UiLanguage.T("PnP sub-rules"), BuildPnpRules);

    /// <summary>Goes straight to the PnP sub-rules, from the character selection screen.</summary>
    public void ShowPnpRules()
    {
        Show(Page.Gameplay);
        OpenPnpSubPage();
    }

    /// <summary>The parts of the tabletop rules that can be left out: what is played with it on, then off.</summary>
    static readonly (Game.PnpRule Rule, string Name, string Text)[] PnpRules =
    [
        (Game.PnpRule.Tumble, "Tumble", "On: Tumble gives no AC. Off: +1 AC per 5 base ranks."),
        (Game.PnpRule.Spellcraft, "Spellcraft", "On: Spellcraft gives no bonus on saves against spells. Off: +1 per 5 base ranks."),
        (Game.PnpRule.Vision, "Darkvision distances", "On: darkvision and blindsight reach as far as the race says, and some races see twice as far by torchlight. Off: without limit."),
        (Game.PnpRule.FiveFootStep, "5-foot step", "On: one step of five feet a round that draws no attacks, if you don't move otherwise. Off: only those with Capricious Step have one."),
        (Game.PnpRule.Swimming, "Swimming", "On: anyone can swim, by Swim checks. Off: only races with a swim speed go into deep water."),
        (Game.PnpRule.WaterDependency, "Water dependency", "On: water races suffer when they stay out of the water too long. Off: they don't."),
        (Game.PnpRule.Languages, "Languages", "On: languages are learnt, and some prestige classes ask for them. Off: neither."),
        (Game.PnpRule.Grapple, "Grapple and rope use", "On: grapples are held round after round with their choices, and a held creature can be tied up. Off: a hold lasts one round."),
        (Game.PnpRule.Metamagic, "Quickened and spontaneous metamagic", "On: one quickened spell a round, none cast spontaneously; metamagic on a spontaneous spell takes the full round; bards can't use Silent Spell; Haste doesn't speed up casting. Off: as the game casts."),
        (Game.PnpRule.RaceSpeed, "Race speed", "On: each race moves at its own speed (a dwarf 20 feet a round, a human 30). Off: all races move alike."),
        (Game.PnpRule.ClassSpeed, "Class speed", "On: a barbarian moves 10 feet more, a monk 10 more per three levels, to 60. Off: 10% more, and 10% per three levels to 60%."),
        (Game.PnpRule.ArmourSpeed, "Armour speed", "On: medium and heavy armour slow everyone but dwarves to two thirds. Off: armour doesn't slow."),
        (Game.PnpRule.DomainSlot, "Domain slot", "On: a cleric keeps one slot of each level for a domain spell. Off: domain spells take any of the level's slots."),
        (Game.PnpRule.Conversion, "Spontaneous conversion", "On: good clerics convert into cures, evil ones into inflict spells, druids into summons, from that level or higher. Off: clerics into both, from the same level only, and druids not at all."),
        (Game.PnpRule.AdamantineFists, "Adamantine fists", "On: a 16th-level monk's fists count as adamantine against golems. Off: as +3 weapons."),
        (Game.PnpRule.DamageReduction, "Damage reduction", "On: damage reduction is overcome by what the blow is (magic, epic, silver, cold iron, adamantine, alignment, damage type), and a spell's damage ignores it. Off: by the weapon's +N, as in the original."),
        (Game.PnpRule.Maneuvers, "Combat maneuvers", "On: sunder, trip, disarm, bull rush, overrun, charge, total defense, aid another and shield bash follow the tabletop rules, with what races, feats and monsters add to them. Off: the ones PRC8 has are its own, and the others are not there."),
        (Game.PnpRule.Familiars, "Familiars", "On: new familiars are the 3.5 ones (bat, cat, hawk, owl, rat, raven, snake, weasel) where the module has them. Off: the game's own (panther, imp, fire mephit and so on). A character's familiar stays what it is."),
        (Game.PnpRule.SpellRange, "Spell ranges", "On: close, medium and long spells reach as far as the caster's level says (25 feet + 5 per two levels, 100 + 10 per level, 400 + 40 per level). Off: as far as the game's table says, whatever the level."),
        (Game.PnpRule.ComponentPouch, "Spell component pouch", "On: players and their henchmen need a spell component pouch to cast spells with unpriced material components or focuses, and divine casters their divine focus (a holy symbol, an unholy symbol for the evil, holly and mistletoe for druids and rangers); without them the spell isn't cast and the slot is kept. Monsters and other creatures are not limited. Off: unpriced components are assumed to be at hand."),
        (Game.PnpRule.SpellSwap, "Spell exchange", "On: sorcerers, bards, favored souls and the like exchange one known spell only at the levels their class gives (a sorcerer at 4th and every even level), for one of the same level at least two levels below the highest they can cast. Off: one exchange of the same level at any level that brings new spells."),
        (Game.PnpRule.RestHours, "Rest takes eight hours", "On: when every player has finished resting, eight hours pass on the calendar. Off: a rest takes only the moment it lasts."),
        (Game.PnpRule.CampaignTime, "Campaign calendar", "On: the calendar goes on from one module of a campaign to the next. Off: each module starts on its own date."),
        (Game.PnpRule.Flight, "Flight", "On: races and abilities with wings fly by the book: fly speed, maneuverability, tiring, gliding, falling and diving. Off: winged races leap instead, as under the classic rules. Spells and abilities that only lift you off the ground stay either way."),
        (Game.PnpRule.PlaneTraits, "Plane traits", "On: the planes have their traits: gravity, time, elemental and energy dominance, alignment, and spells enhanced or impeded. Off: every plane plays like the Material Plane. Which plane you are on, and travel between planes, stay either way."),
        (Game.PnpRule.Aging, "Aging", "On: characters feel their age: at middle age, old age and venerable age the body loses 1, 2 and 3 points of Strength, Dexterity and Constitution and the mind gains 1 of Intelligence, Wisdom and Charisma each time. Off: age is only a number."),
        (Game.PnpRule.Environment, "Terrain and weather", "On: difficult ground slows you, gravity can be heavy or light, and cold, heat, sun, icy water, dust storms and thin air harm those not protected. Off: none of these."),
        (Game.PnpRule.Survival, "Hunger, thirst and fatigue", "On: characters must eat and drink, and hardship tires and exhausts them until they rest. Off: neither."),
        (Game.PnpRule.CraftXp, "Item creation costs XP", "On: making a magic item costs experience, 1/25 of its market price. Off: no experience."),
        (Game.PnpRule.CraftCasterLevel, "Item creation needs caster level", "On: each creation feat asks a caster level (potions 3rd, wands 5th, staves and rings 12th), and the item's caster level must let you cast the spell. Off: no caster level asked."),
        (Game.PnpRule.CraftFeat, "Item creation needs the feat", "On: Brew Potion, Scribe Scroll, Craft Wand and the others are needed. Off: anyone can make items."),
        (Game.PnpRule.CraftGold, "Item creation gold at half price", "On: the raw materials cost half the market price. Off: the whole price."),
        (Game.PnpRule.CraftTime, "Item creation takes time", "On: a day of work for each 1000 gp of market price. Off: done at once."),
        // single pieces of Environment, Survival, PlaneTraits and Maneuvers, shown under them
        (Game.PnpRule.DifficultTerrain, "Difficult ground", "On: rubble, mud, snow, ice and the like cost extra movement and can stop a charge or a 5-foot step. Off: all ground is alike."),
        (Game.PnpRule.Gravity, "Heavy and light gravity", "On: places marked with heavy or light gravity change movement, rolls, carrying and falls. Off: gravity is normal everywhere."),
        (Game.PnpRule.ColdAndHeat, "Cold and heat", "On: very cold or hot weather does nonlethal damage to those not protected, up to hypothermia and frostbite. Off: weather temperature harms nobody."),
        (Game.PnpRule.Sunlight, "Sun, sunburn and glare", "On: the sun can burn the skin, dazzle on snow or sand, and trouble light-sensitive creatures. Off: sunlight does nothing of this."),
        (Game.PnpRule.ColdWater, "Icy water", "On: swimming in cold weather soaks and chills. Off: cold water is like any other."),
        (Game.PnpRule.DustStorms, "Dust and sand storms", "On: dust and sand storms hinder breathing and wear down those caught in them. Off: they are only scenery."),
        (Game.PnpRule.Altitude, "Thin mountain air", "On: high altitude tires those not used to it. Off: height makes no difference."),
        (Game.PnpRule.HungerAndThirst, "Hunger and thirst", "On: characters must eat and drink, and suffer when they go without. Off: nobody needs food or water."),
        (Game.PnpRule.Fatigue, "Fatigue and exhaustion", "On: forced exertion and hardship leave characters fatigued or exhausted until they rest. Off: nobody tires."),
        (Game.PnpRule.PlaneAlignment, "Planar alignment", "On: on aligned planes those of the opposed alignment suffer on Charisma-based dealings. Off: alignment of a plane has no effect on people."),
        (Game.PnpRule.PlaneEnergy, "Positive and negative dominance", "On: positive-dominant planes heal and overfill, negative-dominant ones drain. Off: neither."),
        (Game.PnpRule.PlaneMagic, "Magic on the planes", "On: planes can enhance, impede or limit magic. Off: magic works as on the Material Plane."),
        (Game.PnpRule.PlaneHazards, "Planar hazards", "On: winds, astral hazards, distances of the Spire and other dangers of the planes. Off: none of them."),
        (Game.PnpRule.PlaneEncounters, "Planar encounters", "On: travellers on the planes can run into what lives there. Off: no such encounters."),
        (Game.PnpRule.LanguageExtras, "Extra language effects", "On: foes cry out in their own tongue and who understands is forewarned, hostile creatures can be talked down, countrymen get better prices, and secret choices can be guessed. Off: none of this."),
        (Game.PnpRule.Climb, "Climbing rock faces", "On: anyone may climb rock faces and ledges by the Climb skill, and falls on a failed check. Off: only climbers (spiders, creatures with a climb speed) go there."),
        (Game.PnpRule.Sunder, "Sunder", "On: strike a weapon or shield to break it, and repair it later. Off: as PRC8 has it, or not there."),
        (Game.PnpRule.Trip, "Trip", "On: trip follows the tabletop rules. Off: PRC8's own trip."),
        (Game.PnpRule.Disarm, "Disarm", "On: disarm follows the tabletop rules. Off: PRC8's own disarm."),
        (Game.PnpRule.BullRushAndOverrun, "Bull rush and overrun", "On: both follow the tabletop rules. Off: PRC8's own."),
        (Game.PnpRule.Charge, "Charge", "On: charging follows the tabletop rules, and others charge you. Off: PRC8's own."),
        (Game.PnpRule.FightingDefensively, "Fighting defensively and total defense", "On: trade attacks or accuracy for Armor Class. Off: these actions are not there."),
        (Game.PnpRule.AidAnother, "Aid another", "On: give an ally +2 on attack or Armor Class. Off: the action is not there."),
        (Game.PnpRule.ShieldBash, "Shield bash", "On: attack with the shield by the tabletop rules. Off: as PRC8 has it, or not there."),
        (Game.PnpRule.Feint, "Feint", "On: feint in combat by Bluff, so that the foe loses Dexterity to AC. Off: as PRC8 has it, or not there."),
    ];

    /// <summary>The headings of the sub-rule page and the parts under each, in order; single pieces follow the part they belong to.</summary>
    static readonly (string Title, Game.PnpRule[] Rules)[] PnpGroups =
    [
        ("Characters and growth", [Game.PnpRule.Languages, Game.PnpRule.Familiars, Game.PnpRule.Aging]),
        ("Combat", [Game.PnpRule.Tumble, Game.PnpRule.FiveFootStep, Game.PnpRule.Maneuvers, Game.PnpRule.Grapple, Game.PnpRule.DamageReduction, Game.PnpRule.AdamantineFists]),
        ("Magic", [Game.PnpRule.Spellcraft, Game.PnpRule.Metamagic, Game.PnpRule.DomainSlot, Game.PnpRule.Conversion, Game.PnpRule.SpellSwap, Game.PnpRule.SpellRange]),
        ("Movement", [Game.PnpRule.RaceSpeed, Game.PnpRule.ClassSpeed, Game.PnpRule.ArmourSpeed, Game.PnpRule.Swimming, Game.PnpRule.Flight]),
        ("Senses and surroundings", [Game.PnpRule.Vision, Game.PnpRule.WaterDependency, Game.PnpRule.Environment]),
        ("Survival and time", [Game.PnpRule.Survival, Game.PnpRule.RestHours, Game.PnpRule.CampaignTime]),
        ("Planes", [Game.PnpRule.PlaneTraits]),
        ("Item creation", [Game.PnpRule.CraftXp, Game.PnpRule.CraftCasterLevel, Game.PnpRule.CraftFeat, Game.PnpRule.CraftGold, Game.PnpRule.CraftTime]),
    ];

    void BuildPnpRules()
    {
        var g = _work.Gameplay;
        var i = _work.Interface;
        var note = Ui.Text(UiLanguage.T("These apply while the rules on the character selection screen are PnP; under the classic rules all of them are off. In multiplayer the host's settings decide."), Ui.TextStyle.Small);
        note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _content.AddChild(note);
        foreach (var (title, rules) in PnpGroups)
        {
            Section(UiLanguage.T(title));
            foreach (var rule in rules)
            {
                var pieces = PnpRules.Where(x => Game.World.PnpParent(x.Rule) == rule).ToList();
                PnpToggle(rule, "", pieces.Count > 0);
                // the single pieces mean nothing while the whole is off, so they are hidden then (their choices are kept)
                if (!Game.World.PnpLeftOut(g.PnpOff, g.PnpOff2, rule))
                    foreach (var piece in pieces) PnpToggle(piece.Rule, "　└ ", false);
            }
            switch (title)
            {
                case "Characters and growth":
                    // 「掷骰开卡」在便利性调整里：打开后这里多出「掷骰」一项，两处联动。
                    if (!Mods.MayRoll(_work) && g.PnpCharGenRule == 1) g.PnpCharGenRule = 0;
                    if (Mods.MayRoll(_work))
                        Choice(UiLanguage.T("Ability score rule"), UiLanguage.T("Classic NWN is 30-point buy; 28 and 32 points are the buy levels tabletop groups use; rolling is 3.5's 4d6 drop the lowest, six rolls placed as you like, racial bonuses on top."),
                            new List<(int, string)> { (0, UiLanguage.T("NWN classic (30-point buy)")), (1, UiLanguage.T("Roll (4d6, drop the lowest)")), (2, UiLanguage.T("28-point buy")), (3, UiLanguage.T("32-point buy")) },
                            g.PnpCharGenRule, v => g.PnpCharGenRule = v);
                    else
                        Choice(UiLanguage.T("Ability score rule"), UiLanguage.T("Classic NWN is 30-point buy; 28 and 32 points are the buy levels tabletop groups use. Rolling (4d6, drop the lowest) is offered once it is turned on among the convenience rules."),
                            new List<(int, string)> { (0, UiLanguage.T("NWN classic (30-point buy)")), (2, UiLanguage.T("28-point buy")), (3, UiLanguage.T("32-point buy")) },
                            g.PnpCharGenRule == 1 ? 0 : g.PnpCharGenRule, v => g.PnpCharGenRule = v);
                    break;
                case "Combat":
                    Choice(UiLanguage.T("Turn action rules"), UiLanguage.T("NWN classic: you may interrupt attacks to cast at will; the bar only advises. PnP (experimental): D&D 3.5 limits apply: one standard, swift and immediate action per round, and no standard action after starting a full attack."),
                        new List<(int, string)> { (0, UiLanguage.T("NWN classic (advise only)")), (1, UiLanguage.T("PnP (experimental)")) }, i.TurnRules, v => i.TurnRules = v);
                    Toggle(UiLanguage.T("Loose warblade recovery"), UiLanguage.T("On: a swift action is enough to recover maneuvers (no melee attack needed first this round). Off follows PnP: you must have attacked this round to use the swift action, otherwise it costs a standard action."), i.LooseManeuverRecovery, v => i.LooseManeuverRecovery = v);
                    Toggle(UiLanguage.T("Armour and shield bonus fix"), UiLanguage.T("Base AC and the enchantment count as one armour (shield) bonus, and only the highest of a type counts. For example +1 full plate = armour bonus 9, and Mage Armour (+4) no longer stacks on top. Classic rules ignore it."),
                        g.PnpArmorBonus, v => g.PnpArmorBonus = v);
                    Toggle(UiLanguage.T("Item bonuses do not stack"), UiLanguage.T("3.5: ability, saving throw and skill bonuses on items only count the highest item for each score. For example a +6 Dexterity belt and +6 Dexterity bracers give +6, not +12; two +3 resistance cloaks give +3. Spells are unchanged. Off follows the original: they add up to the cap."),
                        g.PnpItemNoStack, v => g.PnpItemNoStack = v);
                    Toggle(UiLanguage.T("Critical threat ranges do not stack"), UiLanguage.T("3.5: Keen Edge, impact weapons (the blunt Keen Edge) and Improved Critical all \"double the range\" and count once; a weapon master's Ki Critical (+2 range) is a bonus and still stacks with them. Off follows the original."),
                        g.PnpCritNoStack, v => g.PnpCritNoStack = v);
                    Toggle(UiLanguage.T("Expertise (chosen steps)"), UiLanguage.T("3.5 rule: each -1 to hit buys +1 AC, up to 5. Off uses the original's fixed -5/+5 (Improved: -10/+10)."),
                        g.PnpExpertise, v => g.PnpExpertise = v);
                    Toggle(UiLanguage.T("Power Attack (chosen steps)"), UiLanguage.T("3.5 rule: each -1 to hit buys +1 damage, up to your BAB; +2 with a two-handed grip (including two hands on a double weapon), no damage bonus for light weapons. Off uses the original's fixed -5/+5 (Improved: -10/+10)."),
                        g.PnpPowerAttack, v => g.PnpPowerAttack = v);
                    break;
                case "Magic":
                    Toggle(UiLanguage.T("Neutral clerics convert to inflict spells"), UiLanguage.T("PnP rules: good clerics give up prepared spells for cures and evil ones for inflict spells; a neutral cleric does one or the other. On: inflict. Off: cures. Classic rules ignore it. In multiplayer the host's setting decides."),
                        g.NeutralClericsInflict, v => g.NeutralClericsInflict = v);
                    Row(UiLanguage.T("Replaced systems"), UiLanguage.T("Where a new system replaces one of PRC8's, choose which of the two a new game plays."),
                        Ui.Ghost(UiLanguage.T("Open settings…"), () => SubPage(UiLanguage.T("Replaced systems"), BuildSystems)));
                    break;
            }
        }
        var presets = Ui.HBox(Palette.Space3);
        presets.AddChild(Ui.Button("Copy these rules", CopyRules));
        presets.AddChild(Ui.Button("Paste rules", PasteRules));
        _content.AddChild(presets);
    }

    void PnpToggle(Game.PnpRule rule, string indent, bool whole)
    {
        var g = _work.Gameplay;
        var (_, name, text) = PnpRules.First(x => x.Rule == rule);
        Toggle(indent + UiLanguage.T(name), UiLanguage.T(text), !Game.World.PnpLeftOut(g.PnpOff, g.PnpOff2, rule), on =>
        {
            (g.PnpOff, g.PnpOff2) = Game.World.PnpWith(g.PnpOff, g.PnpOff2, rule, !on);
            if (whole) Changed(rebuild: true);
        });
    }

    void BuildSystems()
    {
        var g = _work.Gameplay;
        var note = Ui.Text(UiLanguage.T("These apply to a new game while the rules on the character selection screen are PnP; the classic rules always play PRC8's. A saved game keeps its own. In multiplayer the host's settings decide."), Ui.TextStyle.Small);
        note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _content.AddChild(note);
        var chosen = g.SystemChoices();
        foreach (var s in Game.Rules.ForkSystems.BuiltIn)
        {
            string code = s.Code;
            Toggle(UiLanguage.T(s.Name), UiLanguage.T(s.Description), chosen.TryGetValue(code, out bool on) ? on : s.DefaultNew, v => g.ChooseSystem(code, v));
        }
    }

    const string RulesFormat = "openwinter-ruleset";

    /// <summary>Puts this page's choices on the clipboard, for another player.</summary>
    void CopyRules()
    {
        var g = _work.Gameplay;
        DisplayServer.ClipboardSet(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["format"] = RulesFormat, ["version"] = 1,
            ["chargen"] = g.PnpCharGenRule, ["turnRules"] = _work.Interface.TurnRules, ["looseRecovery"] = _work.Interface.LooseManeuverRecovery,
            ["armorBonus"] = g.PnpArmorBonus, ["critNoStack"] = g.PnpCritNoStack, ["neutralCleric"] = g.NeutralClericsInflict, ["pnpOff"] = g.PnpOff, ["pnpOff2"] = g.PnpOff2, ["systems"] = g.Systems,
            ["expertise"] = g.PnpExpertise, ["powerAttack"] = g.PnpPowerAttack,
        }));
        _status.Text = "The rules are on the clipboard.";
    }

    /// <summary>Takes the choices from the clipboard; what it doesn't name, or names wrongly, stays as it is.</summary>
    void PasteRules()
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(DisplayServer.ClipboardGet());
            var r = doc.RootElement;
            if (r.ValueKind != System.Text.Json.JsonValueKind.Object || !r.TryGetProperty("format", out var format)
                || format.ValueKind != System.Text.Json.JsonValueKind.String || format.GetString() != RulesFormat) throw new FormatException();
            bool Is(string key, bool now) => r.TryGetProperty(key, out var v) && v.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False ? v.GetBoolean() : now;
            int Of(string key, int now, int max) =>
                r.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out int n) && (n >= 0 && n <= max || max == int.MaxValue) ? n : now;
            var g = _work.Gameplay;
            g.PnpCharGenRule = Of("chargen", g.PnpCharGenRule, 3);
            _work.Interface.TurnRules = Of("turnRules", _work.Interface.TurnRules, 1);
            _work.Interface.LooseManeuverRecovery = Is("looseRecovery", _work.Interface.LooseManeuverRecovery);
            g.PnpArmorBonus = Is("armorBonus", g.PnpArmorBonus);
            g.PnpCritNoStack = Is("critNoStack", g.PnpCritNoStack);
            g.NeutralClericsInflict = Is("neutralCleric", g.NeutralClericsInflict);
            int Bits(string key, int now, int mask) =>   // a mask may use bit 31 (PlaneTraits), so no n >= 0 test
                r.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out int n) && (n & ~mask) == 0 ? n : now;
            g.PnpOff = Bits("pnpOff", g.PnpOff, PnpRules.Where(x => (int)x.Rule < 32).Aggregate(0, (m, x) => m | 1 << (int)x.Rule));   // the bits in use, not the first Length
            g.PnpOff2 = Bits("pnpOff2", g.PnpOff2, PnpRules.Where(x => (int)x.Rule >= 32).Aggregate(0, (m, x) => m | 1 << ((int)x.Rule - 32)));
            if (r.TryGetProperty("systems", out var systems) && systems.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var pasted = new Preferences.GameplaySettings { Systems = systems.GetString() ?? "" };
                g.Systems = "";
                foreach (var (code, on) in pasted.SystemChoices()) g.ChooseSystem(code, on);
            }
            g.PnpExpertise = Is("expertise", g.PnpExpertise);
            g.PnpPowerAttack = Is("powerAttack", g.PnpPowerAttack);
            Changed(rebuild: true);
            _status.Text = "The rules were taken from the clipboard.";
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or FormatException)
        {
            _status.Text = "The clipboard has no OpenWinter rules.";
        }
    }

    /// <summary>便捷调整（选装 mod）：默认全关，逐项开关。</summary>
    void BuildConvenience()
    {
        var c = _work.Convenience;
        Toggle(UiLanguage.T("Cantrips (level 0) unlimited"),
            UiLanguage.T("Level 0 slots only limit how many kinds can be prepared or learned, not how often they are cast. Only for player characters, using this fork's casting system.")
            + UiLanguage.T("Metamagic cantrips still take a higher slot and are spent as usual; prepared casters must still memorize them; a level 0 row cannot hold two of the same cantrip;")
            + UiLanguage.T("a spontaneous caster's level 0 pool no longer drops, and the count shows ∞."),
            c.UnlimitedCantrips, v => c.UnlimitedCantrips = v);
        Toggle(UiLanguage.T("Epic attack count (NWN2)"),
            UiLanguage.T("BAB from epic levels counts towards the number of attacks: every +5 total BAB adds an attack, no longer stopping at 4.")
            + UiLanguage.T("For example a level 40 pure fighter with BAB 30 gets 6 attacks (+30/+25/+20/+15/+10/+5).")
            + UiLanguage.T("Monks lose the NWN1 3-point fast progression and iterate in 5-point steps like everyone else.")
            + UiLanguage.T("Extra attacks from feats, spells, haste and so on are not included; the crossbow cap stays as it was."),
            c.EpicAttacks, v => c.EpicAttacks = v);
        Toggle(UiLanguage.T("Archivist: choose from the whole table"),
            UiLanguage.T("An Archivist levelling up chooses from every entry of cls_spell_archv (including Advanced Learning and pure arcane),")
            + UiLanguage.T("not just the AL=0 cleric/normal table. Only level-up choices change; scribing scrolls still follows the divine-only rule.")
            + UiLanguage.T("Off by default; turning it on does not clear non-catalog spells an old save already learned."),
            c.ArchvAllSpells, v => c.ArchvAllSpells = v);
        Toggle(UiLanguage.T("5th edition style preparation"),
            UiLanguage.T("Prepared casters (wizard, cleric, druid, paladin, ranger, archivist and so on) prepare spell kinds only; a level cannot hold the same spell twice;")
            + UiLanguage.T("casting any prepared spell spends one slot of the level that spell actually takes,")
            + UiLanguage.T("not a specific prepared copy. Metamagic spends the slot level it takes when cast; while preparing you can still filter spells by metamagic."),
            c.FiveESpellPrep, v => c.FiveESpellPrep = v);
        Toggle(UiLanguage.T("Quick buff: instant casting"),
            UiLanguage.T("On: the spells of a quick-buff plan land at once instead of being cast one by one (no casting time or animation). They still spend real slots, with that slot's caster level and metamagic. In multiplayer the host's setting decides. Off by default."),
            c.BuffInstant, v => c.BuffInstant = v);
        Toggle(UiLanguage.T("Roll for ability scores"),
            UiLanguage.T("On: the ability score rule of the D&D 3.5 rule set also offers rolling (4d6, drop the lowest), six rolls placed as you like, racial bonuses on top. Off by default. In multiplayer the host's setting decides."),
            c.CharGenRoll, v => { c.CharGenRoll = v; Changed(rebuild: true); });
    }

    /// <summary>快捷施法窗口的四项设置（从「界面」页 → 快捷施法进入）。</summary>
    void BuildQuickCast()
    {
        var i = _work.Interface;
        Toggle("Show spell names under icons", "Off shows icons only, so more levels fit on screen; hovering still shows the name and description.",
            i.QuickCastNames, v => i.QuickCastNames = v);
        Toggle("Close quick cast after casting", "The window closes by itself after you cast a spell or a quick buff. Maneuvers and stances keep it open; F or Esc also close it.",
            i.QuickCastAutoClose, v => i.QuickCastAutoClose = v);
        Choice("Tooltips", "What appears when the mouse rests on a spell icon.",
            new List<(int, string)> { (0, "Full spell card"), (1, "Name only"), (2, "Off") }, i.QuickCastTip, v => i.QuickCastTip = v);
        Slider("Background opacity", "How dark the quick cast window is; at 0 it is fully transparent and only spell icons remain.",
            i.QuickCastOpacity, 0f, 1f, 0.05f, v => $"{v * 100:0}%",
            v => { i.QuickCastOpacity = (float)v; UI.QuickCastPanel.Instance?.ApplyOpacity((float)v); });
        Slider("Window size", "Scales everything evenly (icons and text); the handle at the bottom right adjusts the layout size further.",
            i.QuickCastScale, 0.6f, 1.6f, 0.05f, v => $"{v * 100:0}%",
            v => { i.QuickCastScale = (float)v; UI.QuickCastPanel.Instance?.ApplyScale((float)v); });
    }

    /// <summary>
    /// Asks GitHub for this fork's latest release, only when the button is pressed. A newer one can be installed
    /// beside this copy (<see cref="OpenWinter.Content.ForkUpdate"/>), after the player agrees to the download.
    /// </summary>
    void BuildUpdates()
    {
        Section("Updates");
        var row = Ui.HBox(12);
        bool dev = _work.Interface.UpdateChannel == OpenWinter.Content.ForkRelease.DevChannel;
        var status = Ui.Text(UiLanguage.F(dev ? "Current version: {0} (dev channel)" : "Current version: {0}", OpenWinter.Content.ForkRelease.Current), Ui.TextStyle.Secondary);
        status.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        status.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        status.CustomMinimumSize = new Vector2(240, 0);
        row.AddChild(status);
        var open = Ui.Button("Open download page", () => OS.ShellOpen(OpenWinter.Content.ForkRelease.DownloadPage));
        open.Visible = false;
        row.AddChild(open);
        OpenWinter.Content.ForkUpdate.Asset? found = null;
        Button install = null!, check = null!;
        install = Ui.Primary("Download and install", () =>
        {
            if (found is not { } asset) return;
            string target = OpenWinter.Content.ForkUpdate.TargetFolder(ProgramFolder(), asset.Tag);
            Dialogs.Confirm(ScreenLayer(), "Update now?",
                UiLanguage.F("Download {0:0} MB from GitHub and install {1} to:\n{2}\n\nSaves and settings are copied there, then the new version starts. This version is kept. Progress you haven't saved is lost.",
                    asset.Size / 1048576.0, asset.Tag, target),
                "Download and install", () => DownloadAndInstall(asset, status, check, install, open));
        });
        install.Visible = false;
        row.AddChild(install);
        check = Ui.Button("Check for updates", async () =>
        {
            check.Disabled = true;
            open.Visible = install.Visible = false;
            status.Text = "Checking…";
            string? reply = await UpdateInstaller.FetchLatest(dev);
            if (!IsInstanceValid(status)) return; // the page was rebuilt while we waited
            check.Disabled = false;
            string? latest = reply == null ? null : OpenWinter.Content.ForkRelease.TagOf(reply, allowDev: dev);
            bool newer = latest != null && OpenWinter.Content.ForkRelease.IsNewer(latest, OpenWinter.Content.ForkRelease.Current);
            found = newer ? OpenWinter.Content.ForkUpdate.AssetOf(reply!, allowDev: dev) : null;
            open.Visible = newer;
            // Installing needs the packaged Windows program; anywhere else the download page is the way.
            install.Visible = found != null && UpdateInstaller.CanInstall;
            status.Text = latest == null ? "Could not check for updates. Try again later."
                : newer ? UiLanguage.F("New version available: {0}.", latest)
                : UiLanguage.F("You have the latest version ({0}).", OpenWinter.Content.ForkRelease.Current);
        });
        row.AddChild(check);
        _content.AddChild(row);
        Toggle("Check for updates at start-up", "Looks for a newer release when the main menu opens (one request to GitHub) and asks whether to install it. Nothing is downloaded without your answer.",
            _work.Interface.AutoCheckUpdates, v => _work.Interface.AutoCheckUpdates = v);
        AddChannelRow(dev);
        GameFolderSection();
        ProblemReportSection();
    }

    /// <summary>
    /// The update channel: a code switches the check to the dev builds (the maintainers' main update line), and a button goes back.
    /// Saved at once, apart from any other pending change.
    /// </summary>
    void AddChannelRow(bool dev)
    {
        void SetChannel(string channel)
        {
            var saved = _saved.Clone();
            saved.Interface.UpdateChannel = channel;
            Settings.Commit(saved.Clone());
            _saved = saved;
            _work.Interface.UpdateChannel = channel;
            Callable.From(() => Rebuild(true)).CallDeferred();
        }
        if (dev)
        {
            _content.AddChild(Row("Update channel: dev", "Pre-release builds of the next version: newer, less tested. Settings and saves are copied as in a normal update.",
                Ui.Ghost("Back to stable", () => SetChannel(""))));
            return;
        }
        var box = Ui.HBox(8);
        var code = new LineEdit { PlaceholderText = UiLanguage.T("Update code"), CustomMinimumSize = new Vector2(180, 0), Secret = false };
        var note = Ui.Text("", Ui.TextStyle.Caption, Palette.TextMuted);
        void Submit()
        {
            if (OpenWinter.Content.ForkRelease.IsDevCode(code.Text)) SetChannel(OpenWinter.Content.ForkRelease.DevChannel);
            else note.Text = UiLanguage.T("Unknown code.");
        }
        code.TextSubmitted += _ => Submit();
        box.AddChild(code);
        box.AddChild(Ui.Ghost("Use code", Submit));
        box.AddChild(note);
        _content.AddChild(Row("Update code", "For maintainers and testers: a code switches the update check to the dev builds.", box));
    }

    /// <summary>Where a dialog fills the screen and draws over this view: its canvas layer, else the window.</summary>
    Node ScreenLayer()
    {
        for (Node? n = GetParent(); n != null; n = n.GetParent())
            if (n is CanvasLayer layer) return layer;
        return GetTree().Root;
    }

    static string ProgramFolder() => UpdateInstaller.ProgramFolder();

    async void DownloadAndInstall(OpenWinter.Content.ForkUpdate.Asset asset, Label status, Button check, Button install, Button open)
    {
        check.Disabled = install.Disabled = true;
        bool ok = await UpdateInstaller.DownloadAndInstall(asset, t => { if (IsInstanceValid(status)) status.Text = t; }, () => IsInstanceValid(status), GetTree());
        if (ok || !IsInstanceValid(status)) return;
        check.Disabled = install.Disabled = false;
        open.Visible = true;
    }

    /// <summary>What each difficulty changes (measured on the original: docs/DIFFICULTY.md).</summary>
    const string DifficultyNote = "Single player. Easy: enemies' weapons hit you for less, yours hit harder, no critical hits on you. "
        + "Normal: no critical hits on you. Hardcore: full rules; your area spells can hurt your companions. Very Difficult: enemies' weapons hit harder.";

    void BuildGameplay()
    {
        var g = _work.Gameplay;
        // The original's game difficulty (settings.tml ruleset.difficulty, labels from dialog.tlk 66786-66792).
        Section("Difficulty");
        Choice("Game difficulty", DifficultyNote,
            new List<(int, string)> { (1, "Easy"), (2, "Normal"), (3, "D&D Hardcore Rules"), (4, "Very Difficult") }, g.Difficulty, v => g.Difficulty = v);
        PnpRulesRow();
        // 回合制战斗：放在难度栏位里（和游戏难度、规则模式在一起）
        Choice(UiLanguage.T("Turn-based combat"), UiLanguage.T("On: initiative is rolled the moment a fight starts, the game waits for each creature's turn, and one may walk only so far per turn (the range ring shows how far). Off: the classic real-time rounds. Takes effect at once, also in the middle of a fight; a module that sets the switch itself keeps its own choice."),
            new List<(int, string)> { (0, UiLanguage.T("Off (classic real time)")), (1, UiLanguage.T("On (turn-based, experimental)")) },
            g.TurnBased ? 1 : 0, v => g.TurnBased = v == 1);
        // 便利性调整（选装 mod 包）：装了 mods/convenience.txt 才出现这一行，包里的开关默认全关
        if (OpenWinter.Client.Mods.Enabled(OpenWinter.Client.Mods.Convenience))
            Row(UiLanguage.T("Convenience"), UiLanguage.T("A group of convenience rules (mods) bundled with this fork; the switches are on the sub page, all off by default"),
                Ui.Ghost(UiLanguage.T("Open settings…"), () => SubPage(UiLanguage.T("Convenience"), BuildConvenience)));
        Section("Added content");
        Toggle("Steam Workshop", "Reads the Workshop items you subscribe to: their override folders, and their haks for modules that need them. Takes effect with the next module.", g.Workshop, v => g.Workshop = v);
        Toggle("Patch haks (userpatch.ini)", "Loads the haks listed in your Neverwinter Nights folder's userpatch.ini over every module's own. Takes effect with the next module.", g.PatchHaks, v => g.PatchHaks = v);
        Section("Camera");
        var modeKey = InputBindings.KeyText(ActionCatalog.CameraMode);
        Choice("Camera mode", "Top down stays where you turn it; chase swings round behind you as you move; driving stays right behind you."
            + (modeKey.Length > 0 ? $" {modeKey} switches between them." : ""),
            new[] { Gameplay.CameraMode.TopDown, Gameplay.CameraMode.Chase, Gameplay.CameraMode.Driving }.Select(m => ((int)m, Gameplay.CameraModes.Name(m))).ToList(),
            g.CameraMode, v => g.CameraMode = v);
        Slider("Mouse sensitivity", "Turning the camera with the middle mouse button.", g.CameraSensitivity, 0.25f, 3f, 0.05f, v => $"{v:0.00}×", v => g.CameraSensitivity = v);
        Toggle("Invert vertical", "Moving the mouse up tilts the camera down.", g.InvertY, v => g.InvertY = v);
        Slider("Keyboard turn speed", null, g.CameraKeySpeed, 0.25f, 3f, 0.05f, v => $"{v:0.00}×", v => g.CameraKeySpeed = v);
        Section("Movement");
        Choice("Movement keys", "Auto uses WASD with the Modern interface and the original's keys with the Classic one. WASD: W, A, S, D walk relative to the camera. Original: W / S move, A / D turn, Q / E sidestep. The keys can be changed in Controls.",
            new List<(int, string)> { (0, "Auto"), (1, "Original keys"), (2, "WASD (camera relative)") }, g.MoveStyle, v => g.MoveStyle = v);
        Toggle("True third-person mode", "WASD relative to the camera, the camera stays behind you and the mouse turns it. The pointer is hidden and a click acts on the screen centre; hold Alt or open a window to get the pointer back.", g.ThirdPerson, v => g.ThirdPerson = v);
        Toggle("Always walk", "Walk by default; hold the walk key to run.", g.AlwaysWalk, v => g.AlwaysWalk = v);
        Toggle("Camera collision", "Pull the camera in front of walls (only with see-through walls off; off in the original).", g.CameraCollision, v => g.CameraCollision = v);
        Section("Single player");
        Toggle("Pause in menus", "The game stops while the game menu or options are open.", g.PauseInMenus, v => g.PauseInMenus = v);
        Toggle("Pause in the background", "The game stops while another window has focus.", g.PauseOnFocusLoss, v => g.PauseOnFocusLoss = v);
        Section("Loading screens");
        Toggle("Show hints", "Gameplay hints while areas load.", g.LoadingHints, v => g.LoadingHints = v);
    }

    // ------------------------------------------------------------------ controls

    void BuildControls()
    {
        var set = new BindingSet(_work.Controls);
        var top = Ui.HBox(Palette.Space3);
        var note = Ui.Text("Click a key to change it, then press the new key. Esc cancels, Backspace clears. A key taken from another action is moved here.", Ui.TextStyle.Caption, Palette.TextMuted);
        note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        note.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        top.AddChild(note);
        _content.AddChild(top);
        var conflicts = set.Conflicts();
        foreach (var category in ActionCatalog.Categories)
        {
            Section(category);
            var head = Ui.HBox(Palette.Space2);
            head.AddChild(Ui.Spacer());
            foreach (var t in new[] { "Primary", "Alternate" })
            {
                var l = Ui.Text(t.ToUpperInvariant(), Ui.TextStyle.Caption, Palette.TextMuted);
                l.HorizontalAlignment = HorizontalAlignment.Center;
                l.CustomMinimumSize = new Vector2(108, 0);
                head.AddChild(l);
            }
            head.AddChild(new Control { CustomMinimumSize = new Vector2(34, 0) });
            _content.AddChild(Ui.Pad(head, 12, 0, 12, 0));
            foreach (var action in ActionCatalog.All.Where(a => a.Category == category))
            {
                var keys = Ui.HBox(Palette.Space2);
                for (int slot = 0; slot < ActionCatalog.SlotsPerAction; slot++)
                    keys.AddChild(KeyButton(set, action, slot, conflicts.Any(c => (c.A == action.Id || c.B == action.Id) && set.Get(action.Id, slot) == c.Bind)));
                var reset = IconButton.Create("rest", "Restore the default keys", 30, 14, () =>
                {
                    set.Reset(action.Id);
                    Changed(rebuild: true);
                });
                reset.Modulate = set.IsCustom(action.Id) ? Colors.White : Colors.Transparent;
                reset.Disabled = !set.IsCustom(action.Id);
                keys.AddChild(reset);
                keys.CustomMinimumSize = new Vector2(262, 0);
                var row = Row(action.Label, null, keys);
                if (!action.Rebindable) row.TooltipText = "This key is fixed.";
            }
        }
    }

    Button KeyButton(BindingSet set, ActionDef action, int slot, bool conflict)
    {
        var bind = set.Get(action.Id, slot);
        var b = new Button
        {
            Text = bind?.Display(InputBindings.KeyName) ?? "—", CustomMinimumSize = new Vector2(108, 32), FocusMode = FocusModeEnum.All,
            Disabled = !action.Rebindable, ClipText = true,
        };
        var color = conflict ? Palette.Danger : bind == null ? Palette.TextMuted : Palette.Text;
        b.AddThemeColorOverride("font_color", color);
        b.AddThemeFontOverride("font", Fonts.UiBold);
        b.AddThemeFontSizeOverride("font_size", Palette.FontSmall);
        var normal = Styles.Box(new Color(0, 0, 0, 0.35f), Palette.RadiusSmall, conflict ? Palette.Danger : Palette.LineStrong, 1, 8, 4);
        normal.BorderWidthBottom = 2;
        b.AddThemeStyleboxOverride("normal", normal);
        b.AddThemeStyleboxOverride("disabled", Styles.Box(new Color(0, 0, 0, 0.18f), Palette.RadiusSmall, Palette.Line, 1, 8, 4));
        b.TooltipText = action.Rebindable ? $"{action.Label} ({(slot == 0 ? "primary" : "alternate")} key)" : "This key is fixed.";
        b.Pressed += () => BeginCapture(action.Id, slot, b);
        return b;
    }

    void BeginCapture(string action, int slot, Button b)
    {
        if (_capture is { } old) old.Button.Text = new BindingSet(_work.Controls).Get(old.Action, old.Slot)?.Display(InputBindings.KeyName) ?? "—";
        _capture = (action, slot, b);
        b.Text = "Press a key…";
        b.AddThemeColorOverride("font_color", Palette.AccentBright);
        b.AddThemeStyleboxOverride("normal", Styles.Box(Palette.Accent with { A = 0.15f }, Palette.RadiusSmall, Palette.Accent, 1, 8, 4));
        b.AddThemeStyleboxOverride("hover", Styles.Box(Palette.Accent with { A = 0.15f }, Palette.RadiusSmall, Palette.Accent, 1, 8, 4));
        Status($"Press a key for \"{ActionCatalog.Find(action)?.Label}\" (Esc cancels, Backspace clears)", Palette.AccentBright);
    }

    void EndCapture()
    {
        _capture = null;
        Status("");
        UpdateDirty();
        Rebuild(true);
    }

    public override void _Input(InputEvent e)
    {
        if (_capture is not { } cap || !IsVisibleInTree()) return;
        if (e is InputEventKey { Pressed: true, Echo: false } k && k.Keycode == Key.Escape && !k.CtrlPressed && !k.ShiftPressed)
        {
            GetViewport().SetInputAsHandled();
            EndCapture();
            return;
        }
        if (e is InputEventKey { Pressed: true, Echo: false } del && del.Keycode is Key.Backspace or Key.Delete && !del.CtrlPressed && !del.ShiftPressed && !del.AltPressed)
        {
            GetViewport().SetInputAsHandled();
            new BindingSet(_work.Controls).Assign(cap.Action, cap.Slot, null);
            _capture = null;
            Changed(rebuild: true);
            Status("Key cleared");
            return;
        }
        if (e is InputEventKey { Echo: true }) { GetViewport().SetInputAsHandled(); return; }
        // The click that started the capture (and plain left / right clicks) don't count.
        if (InputBindings.FromEvent(e) is not { } bind)
        {
            if (e is InputEventKey) GetViewport().SetInputAsHandled();
            return;
        }
        GetViewport().SetInputAsHandled();
        var set = new BindingSet(_work.Controls);
        var displaced = set.Assign(cap.Action, cap.Slot, bind);
        _capture = null;
        if (displaced == null)
        {
            Changed(rebuild: true);
            Status($"{bind.Display(InputBindings.KeyName)} is reserved and can't be bound.", Palette.Warning);
            return;
        }
        Changed(rebuild: true);
        var label = ActionCatalog.Find(cap.Action)?.Label;
        Status(displaced.Count == 0
            ? $"{label}: {bind.Display(InputBindings.KeyName)}"
            : $"{bind.Display(InputBindings.KeyName)} moved from {string.Join(", ", displaced.Select(d => ActionCatalog.Find(d)?.Label))} to {label}",
            displaced.Count == 0 ? Palette.Success : Palette.Warning);
    }

    /// <summary>True while waiting for a key (Esc must not close the window then).</summary>
    public bool Capturing => _capture != null;
}

/// <summary>Options in game: the <see cref="OptionsView"/> in a window.</summary>
public partial class OptionsWindow : UiTheme.Window
{
    protected override bool CanZoom => false;   // the Esc menu's own screen, where the whole interface's size is set
    public OptionsView View = null!;

    public static OptionsWindow Create()
    {
        var w = Create<OptionsWindow>("Options", new Vector2(1060, 700), "options");
        w.Theme = GameTheme.Theme;
        w.AnchorLeft = w.AnchorRight = w.AnchorTop = w.AnchorBottom = 0.5f;
        w.OffsetLeft = -530; w.OffsetRight = 530; w.OffsetTop = -350; w.OffsetBottom = 350;
        return w;
    }

    public override void _Ready()
    {
        Body.AddThemeConstantOverride("separation", 0);
        VisibilityChanged += () =>
        {
            if (!Visible) return;
            View?.QueueFree();
            View = new OptionsView { Done = () => base.Close() };
            Body.AddChild(View);
        };
    }

    /// <summary>Closing (Esc, the close button) asks about unapplied changes first.</summary>
    public override void Close()
    {
        if (View != null && IsInstanceValid(View) && Visible) View.RequestClose();
        else base.Close();
    }

    public void Open(OptionsView.Page page = OptionsView.Page.Graphics)
    {
        Visible = true;
        Callable.From(() => View?.Show(page)).CallDeferred();
    }

    /// <summary>Opens the window on the PnP sub-rules.</summary>
    public void OpenPnpRules()
    {
        Visible = true;
        Callable.From(() => View?.ShowPnpRules()).CallDeferred();
    }
}
