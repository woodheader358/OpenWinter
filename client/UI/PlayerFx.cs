using System.Text.Json;
using OpenWinter.Client.Gameplay;
using OpenWinter.Client.UI.HudParts;
using OpenWinter.Client.UI.Kit;
using OpenWinter.Net;
using Godot;

namespace OpenWinter.Client.UI;

/// <summary>
/// What scripts do to the player's own screen: fades, the death panel, cutscene mode, camera
/// moves, PostString text, effect icons, the party list, XP feedback, pause, boot, and targeting
/// mode. One node listening to the server's player notifies.
/// </summary>
public partial class PlayerFx : CanvasLayer
{
    public ClientSession Session = null!;
    public OrbitCamera Camera = null!;
    public CanvasLayer Hud = null!;
    /// <summary>Told about cutscene mode (scripts own the camera then).</summary>
    public DialogPanel? Dialog;
    public ChatLog Chat = null!;
    public PlayerInput Input_ = null!;
    public Interaction Interaction = null!;
    /// <summary>Where effect icons go (the HUD's player frame); a row at the top right otherwise.</summary>
    public Container? EffectsHost;
    /// <summary>Shows the death panel instead of this one when set (the classic interface's).</summary>
    public Action<bool, bool, string>? DeathPanel;

    /// <summary>Shared rest presentation clock; server notifications own start/end and pause freezes interpolation.</summary>
    public bool RestActive { get; private set; }
    public float RestDuration { get; private set; }
    public float RestElapsed { get; private set; }
    public float RestProgress => RestDuration > 0 ? Math.Clamp(RestElapsed / RestDuration, 0, 1) : 0;
    public bool RestPaused => _paused;
    bool _paused, _playerPaused, _classicRest;
    public void UseClassicRest(bool enabled)
    {
        _classicRest = enabled;
        if (RestActive && !_paused && _banner != null) _banner.Text = enabled ? "" : UiLanguage.T("Resting\u2026");
    }

    ColorRect _fade = null!;
    float _fadeAlpha, _fadeTarget, _fadeStep;
    Control _death = null!;
    bool _sawDead, _choosingSave;
    Label _deathText = null!;
    Button _respawn = null!, _wait = null!, _load = null!, _exit = null!;
    Control _strings = null!;
    readonly Dictionary<int, (Label Label, double Until)> _posted = new();
    Container _effects = null!;
    readonly Dictionary<int, Control> _effectIcons = new();
    readonly HashSet<int> _flashingIcons = new();
    Label _banner = null!;
    (float Yaw, float Pitch, float Distance)? _stored;
    bool _cutscene;
    int _lastXp = -1;

    public override void _Ready()
    {
        Layer = 5;
        _strings = new Control { MouseFilter = Control.MouseFilterEnum.Ignore, AnchorRight = 1, AnchorBottom = 1 };
        AddChild(_strings);

        _effects = EffectsHost ?? new HFlowContainer { AnchorLeft = 1, AnchorRight = 1, OffsetLeft = -520, OffsetRight = -16, OffsetTop = 48, Alignment = FlowContainer.AlignmentMode.End };
        WrapSpacing(_effects, 4);
        if (EffectsHost == null) AddChild(_effects);

        _banner = Ui.Overlay("", 30, Palette.AccentBright, Fonts.DisplayBold);
        _banner.AnchorLeft = _banner.AnchorRight = 0.5f;
        _banner.OffsetLeft = -300; _banner.OffsetRight = 300; _banner.OffsetTop = 200;
        _banner.HorizontalAlignment = HorizontalAlignment.Center;

        // 小地图左侧：两排状态图标（上＝自身施放，下＝其他来源）
        _buffStrip = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _buffStrip.AddThemeConstantOverride("separation", 2);
        _buffStrip.AnchorLeft = _buffStrip.AnchorRight = 1;
        _buffStrip.AnchorTop = 0;
        _buffStrip.OffsetLeft = -520; _buffStrip.OffsetRight = -246; _buffStrip.OffsetTop = 10; _buffStrip.OffsetBottom = 96;
        _buffStrip.Alignment = BoxContainer.AlignmentMode.End;
        AddChild(_buffStrip);
        // 增益太多时在这一栏里换行向下排，单行容器会一直向右伸出屏幕
        _buffSelf = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Alignment = FlowContainer.AlignmentMode.End };
        WrapSpacing(_buffSelf, 4);
        _buffStrip.AddChild(_buffSelf);
        _buffOther = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Alignment = FlowContainer.AlignmentMode.End };
        WrapSpacing(_buffOther, 4);
        _buffStrip.AddChild(_buffOther);

        // 休息进度：HUD 图标排上方的细条（休息时才出现）
        _restBar = new Bar
        {
            CustomMinimumSize = new Vector2(240, 8), Size = new Vector2(240, 8),
            ShowText = false, ShowTrail = false, Radius = 3,
            Fill = Palette.AccentBright, FillTop = Palette.AccentBright,
            Track = new Color(0f, 0f, 0f, 0.65f),
            MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false,
        };
        // 放在「休息中…」提示的正下方（屏幕水平居中）
        _restBar.AnchorLeft = _restBar.AnchorRight = 0.5f;
        _restBar.AnchorTop = _restBar.AnchorBottom = 0;
        _restBar.OffsetLeft = -120; _restBar.OffsetRight = 120;
        _restBar.OffsetTop = 246; _restBar.OffsetBottom = 254;
        AddChild(_restBar);
        AddChild(_banner);

        BuildDeath();

        // Drawn last so a fade covers everything, windows included.
        _fade = new ColorRect { Color = new Color(0, 0, 0, 0), MouseFilter = Control.MouseFilterEnum.Ignore, AnchorRight = 1, AnchorBottom = 1 };
        AddChild(_fade);

        Session.NotifyReceived += OnNotify;
        Session.ModuleCleared += ClearModule;
        Session.AreaLoading += OnAreaLoading;
        AddChild(new CutsceneAbortInput
        {
            Session = Session,
            // Esc in cutscene mode cancels the cutscene, a conversation shown or
            // not; the conversation stays open (visual scene cutsceneconvo).
            CanRequest = () => _cutscene,
        });
    }

    public override void _ExitTree()
    {
        Session.NotifyReceived -= OnNotify;
        Session.ModuleCleared -= ClearModule;
        Session.AreaLoading -= OnAreaLoading;
    }

    /// <summary>An area transition hands the camera back to the player.</summary>
    void OnAreaLoading(LoadAreaMessage _) => _attach.Reset();

    void ClearModule()
    {
        _attach.Reset();
        // Welcome can discard held old-module notices, including cutscene-off and
        // pause/rest completion. Reset local presentation at the replacement boundary.
        // Preserve a manually hidden HUD when cutscene mode did not hide it.
        if (_cutscene) SetCutscene(false);
        _paused = false;
        RestActive = false;
        RestDuration = RestElapsed = 0;
        _banner.Text = "";
    }

    // ----- combat announcements -----

    /// <summary>是否在战斗中（上一次 abilities 里的 turn.inCombat）。</summary>
    bool _inCombat;
    bool _combatKnown;
    /// <summary>战斗播报大字到什么时候撤（秒，Time.GetTicksMsec/1000）。</summary>
    double _combatBannerUntil;

    /// <summary>
    /// 进出战斗的播报：进战斗时中间出「战斗！」+ 聊天行 + toast，打完了出「战斗结束」；
    /// 大字 2.5 秒后自动撤（暂停/休息时不动，免得把「Paused」「Resting…」顶掉）。
    /// </summary>
    void CombatWatch(JsonElement d)
    {
        if (!d.TryGetProperty("turn", out var turn) || turn.ValueKind != JsonValueKind.Object) return;
        bool fighting = turn.TryGetProperty("inCombat", out var ic) && ic.ValueKind == JsonValueKind.True;
        if (_combatKnown && fighting == _inCombat) { MoveWatch(turn); return; }
        bool was = _inCombat;
        _inCombat = fighting;
        _combatKnown = true;
        if (!was && fighting)
        {
            _banner.Text = UiLanguage.T("Combat!");
            _combatBannerUntil = Time.GetTicksMsec() / 1000.0 + 2.5;
            if (!_classicRest) Chat.Feedback(UiLanguage.T("Combat begins."), "#ff9070");
            HudParts.Toasts.Instance?.Show(UiLanguage.T("Combat!"), "", "combat", Palette.Warning);
        }
        else if (was && !fighting)
        {
            _banner.Text = UiLanguage.T("Combat over");
            _combatBannerUntil = Time.GetTicksMsec() / 1000.0 + 2.5;
            if (!_classicRest) Chat.Feedback(UiLanguage.T("Combat over."), "#90d0a0");
            HudParts.Toasts.Instance?.Show(UiLanguage.T("Combat over"), "", "combat", Palette.Info);
        }
        MoveWatch(turn);
    }

    // 「移动动作已用完」：轮到自己、移动资源从有到无的那一刻提示一次（文案在 cn.tsv）
    bool _moveSpentSaid;

    void MoveWatch(JsonElement turn)
    {
        bool activeHere = turn.TryGetProperty("move", out var mv) && mv.ValueKind == JsonValueKind.Object
            && mv.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
        bool spent = activeHere && mv.TryGetProperty("spent", out var s) && s.ValueKind == JsonValueKind.True;
        if (!activeHere) { _moveSpentSaid = false; return; }
        if (!spent) { _moveSpentSaid = false; return; }
        if (_moveSpentSaid) return;
        _moveSpentSaid = true;
        // 提示放在屏幕中间靠上（复用「休息中」那条大横幅），不进小角落的 toast
        if (_banner != null) _banner.Text = UiLanguage.T("Out of movement");
        _combatBannerUntil = Time.GetTicksMsec() / 1000.0 + 2.0;
        if (!_classicRest) Chat.Feedback(UiLanguage.T("Your move action is used up: click the ground again to spend your standard action and keep moving."), "#ffb080");
    }

    void OnNotify(NotifyMessage m)
    {
        using var doc = JsonDocument.Parse(m.Json);
        var d = doc.RootElement;
        bool mine = m.Subject == Session.ControlledId;
        switch (m.Kind)
        {
            case "fade": Fade(d); break;
            case "gui-death":
                ShowDeath(d.GetProperty("respawn").GetBoolean(), d.GetProperty("waitForHelp").GetBoolean(), d.TryGetProperty("help", out var help) ? help.GetString() ?? "" : "");
                break;
            case "gui-death-close":
                _death.Visible = _sawDead = false;
                break;
            case "gui-panel" when d.GetProperty("panel").GetInt32() == 0: // GUI_PANEL_PLAYER_DEATH
                ShowDeath(true, true, "");
                break;
            case "cutscene": SetCutscene(d.GetProperty("enabled").GetBoolean()); break;
            case "camera": CameraOp(d); break;
            case "camera-store": _stored = (Camera.Yaw, Camera.Pitch, Camera.Distance); break;
            case "post-string": PostString(d); break;
            case "hud" when d.GetProperty("self").TryGetProperty("effects", out var effects):
                SyncEffects(effects);
                break;
            case "active-effects":
                SyncActiveSpells(d.GetProperty("effects"));
                break;
            case "effect-icon-flash" when mine:
                int iconId = d.GetProperty("icon").GetInt32();
                if (d.GetProperty("flashing").GetBoolean()) _flashingIcons.Add(iconId);
                else _flashingIcons.Remove(iconId);
                break;
            case "party": Party(d); break;
            case "xp-changed" when mine:
            {
                int xp = d.GetProperty("xp").GetInt32();
                if (_lastXp >= 0 && xp > _lastXp) HudParts.Toasts.Instance?.Show($"+{xp - _lastXp:N0} experience", "", "levelup", Palette.Xp, 2.5);
                _lastXp = xp;
                // The classic interface keeps to the original's chat lines (the server's "Experience Points Gained").
                if (!_classicRest)
                    Chat.Feedback(UiLanguage.F("Experience: {0:N0}", xp) + (d.TryGetProperty("canLevelUp", out var up) && up.GetBoolean() ? UiLanguage.T("  ·  you can level up!") : ""), "#a0d0ff");
                // A level just became available: the original plays gui_level_up (levelup scene); "*Level Up!*" floats
                // over the head from SpeechText.
                if (d.TryGetProperty("levelUpReady", out var ready) && ready.GetBoolean() && Session.Content is { } content)
                    Classic.ClassicSounds.Play(Classic.ClassicAssets.For(content), "gui_level_up");
            }
            break;
            case "pause":
            {
                bool was = _playerPaused;
                _paused = d.GetProperty("state").GetInt32() != 0;
                _playerPaused = (d.GetProperty("state").GetInt32() & 2) != 0;
                // The player pause: the original says so in red in the chat window, and shows no banner (pausegame).
                if (_playerPaused != was) Chat.Feedback(UiLanguage.T(_playerPaused ? "PAUSED" : "UNPAUSED"), "#ff0101");
                bool classic = Settings.Current.Interface.Classic;
                _banner.Text = _paused && !classic ? UiLanguage.T("Paused") : RestActive && !_classicRest ? UiLanguage.T("Resting\u2026") : "";
                break;
            }
            case "boot":
                _banner.Text = "Disconnected";
                Chat.Feedback(UiLanguage.T("You were removed from the game: ") + (d.TryGetProperty("reason", out var reason) ? reason.GetString() : ""), "#ff8080");
                break;
            case "achievement":
                Chat.Feedback(UiLanguage.T("Achievement unlocked: ") + d.GetProperty("id").GetString(), "#ffd060");
                break;
            case "targeting-mode": Targeting(d); break;
            // 进出战斗的播报（和「休息中…」同一套：中间大字 + 一行聊天 + 一条 toast）
            case "abilities" or "abilities-turn" when mine:
                CombatWatch(d);
                break;
            case "rest" when mine:
                RestActive = d.GetProperty("state").GetString() == "started";
                RestElapsed = 0;
                RestDuration = RestActive ? d.GetProperty("duration").GetSingle() : 0;
                switch (d.GetProperty("state").GetString())
                {
                    // The server sends the original's "Resting." / "Done resting." / "Cancelled Rest." lines;
                    // the classic interface keeps to those.

                    case "started": if (!_classicRest) Chat.Feedback(UiLanguage.F("Resting... ({0:0} s)", d.GetProperty("duration").GetSingle()), "#b0c8ff"); _banner.Text = _paused ? "Paused" : _classicRest ? "" : "Resting\u2026"; break;
                    case "finished": if (!_classicRest) Chat.Feedback(UiLanguage.T("You feel refreshed."), "#b0c8ff"); _banner.Text = _paused ? "Paused" : ""; HudParts.Toasts.Instance?.Show("Rested", "You feel refreshed.", "rest", Palette.Info); break;
                    case "cancelled": if (!_classicRest) Chat.Feedback(UiLanguage.T("Your rest was interrupted."), "#ffb080"); _banner.Text = _paused ? "Paused" : ""; HudParts.Toasts.Instance?.Show("Rest interrupted", "", "rest", Palette.Warning); break;

                }
                break;
            case "action-mode":
            {
                uint who = d.GetProperty("creature").GetUInt32();
                int mode = d.GetProperty("mode").GetInt32();
                bool on = d.GetProperty("on").GetBoolean();
                if (who == Session.ControlledId)
                {
                    if (mode == 1) Input_.Stealth = on;
                    else if (mode == 0) Input_.Detect = on;
                }
                // The player sees her own character translucent in stealth; others in stealth that she sees are drawn
                // normally (visual scene stealthview: a spotted stealthy NPC is opaque, a heard-only one faint).
                if (mode == 1 && Session.Objects.TryGetValue(who, out var view))
                    view.SetStealth(on && who == Session.ControlledId);
                break;
            }
            case "stealth-visibility":
            {
                // Creatures in stealth that this player neither sees nor hears disappear.
                if (Session.Objects.TryGetValue(d.GetProperty("target").GetUInt32(), out var view))
                    view.SetStealthVisibility(d.GetProperty("stealth").GetBoolean() && !d.GetProperty("seen").GetBoolean() && !d.GetProperty("heard").GetBoolean());
                break;
            }
        }
    }

    // ----- fades -----

    void Fade(JsonElement d)
    {
        string op = d.GetProperty("op").GetString() ?? "";
        // FADE_SPEED_* is the alpha change per frame at the original's frame rate (~30 fps).
        float speed = d.TryGetProperty("speed", out var s) ? s.GetSingle() : 0.01f;
        switch (op)
        {
            case "to-black": _fadeTarget = 1; _fadeStep = speed * 30; break;
            case "from-black": _fadeAlpha = Math.Max(_fadeAlpha, 1); _fadeTarget = 0; _fadeStep = speed * 30; break;
            case "black": _fadeAlpha = _fadeTarget = 1; break;
            case "stop": _fadeAlpha = _fadeTarget = 0; break;
        }
    }

    Bar? _restBar;
    VBoxContainer _buffStrip = null!;
    HFlowContainer _buffSelf = null!, _buffOther = null!;
    double _buffPoll;
    readonly Dictionary<(bool Self, int Spell), (VBoxContainer Chip, Label Time)> _buffChips = new();

    public override void _Process(double delta)
    {
        if (_attach.Target != 0) FollowAttached();
        if (RestActive && !_paused) RestElapsed = Math.Min(RestDuration, RestElapsed + (float)delta);
        // 状态图标：每秒向服务端要一次，保证剩余时间是最新的
        _buffPoll -= delta;
        if (_buffPoll <= 0)
        {
            _buffPoll = 1.0;
            Session.Request("active-effects");
            RefreshBuffStrip();
        }
        // 休息进度条：贴着 HUD 图标排的上方
        if (_restBar != null)
        {
            bool show = RestActive && !_paused;
            _restBar.Visible = show;
            if (show) _restBar.Set(RestProgress * 100f, 100f);
        }
        if (_fadeAlpha != _fadeTarget)
        {
            float step = (float)delta * Math.Max(0.05f, _fadeStep);
            _fadeAlpha = _fadeAlpha < _fadeTarget ? Math.Min(_fadeTarget, _fadeAlpha + step) : Math.Max(_fadeTarget, _fadeAlpha - step);
        }
        _fade.Color = new Color(0, 0, 0, _fadeAlpha);
        double now = Time.GetTicksMsec() / 1000.0;
        // 战斗播报的大字到点撤掉（别在暂停/休息时把它们的提示顶掉）
        if (_combatBannerUntil > 0 && now > _combatBannerUntil)
        {
            _combatBannerUntil = 0;
            if (!_paused && !RestActive) _banner.Text = "";
        }
        foreach (var (id, (label, until)) in _posted.ToList())
            if (now > until) { label.QueueFree(); _posted.Remove(id); }
        foreach (var (id, icon) in _effectIcons)
            icon.Modulate = new Color(1, 1, 1, _flashingIcons.Contains(id) ? 0.5f + 0.5f * MathF.Sin((float)now * MathF.Tau) : 1);
        // The death panel goes away once the player is alive again; a script may show it to the living too, who keep it.
        if (_death.Visible && Session.Controlled is { } me)
        {
            bool dead = (me.Flags & ObjectFlags.Dead) != 0;
            if (dead) _sawDead = true;
            else if (_sawDead) _death.Visible = _sawDead = false;
        }
    }

    // ----- death -----

    void ShowDeath(bool respawn, bool wait, string help)
    {
        if (DeathPanel != null) { DeathPanel(respawn, wait, help); return; }
        _load.Visible = LoadGame != null;
        _respawn.Visible = respawn;
        _wait.Visible = wait;
        _exit.Visible = ExitGame != null;
        _deathText.Text = help.Length > 0 ? help : "Your journey is not over. Return to the living, or wait for an ally to raise you.";
        if (_death.Visible) return;
        _sawDead = false;
        _death.Visible = true;
        _death.Modulate = _death.Modulate with { A = 0 };
        _death.CreateTween().TweenProperty(_death, "modulate:a", 1f, 1.2).SetEase(Tween.EaseType.Out);
    }

    /// <summary>Full screen: the world drained of colour behind a vignette, the verdict, and the choices.</summary>
    void BuildDeath()
    {
        _death = new Control { AnchorRight = 1, AnchorBottom = 1, Visible = false, MouseFilter = Control.MouseFilterEnum.Stop };
        AddChild(_death);
        var veil = new ColorRect { AnchorRight = 1, AnchorBottom = 1, MouseFilter = Control.MouseFilterEnum.Ignore };
        veil.Material = new ShaderMaterial
        {
            Shader = new Shader
            {
                Code = """
                shader_type canvas_item;
                uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap;
                void fragment() {
                    vec3 c = textureLod(screen_tex, SCREEN_UV, 1.0).rgb;
                    float l = dot(c, vec3(0.3, 0.59, 0.11));
                    vec3 grey = vec3(l) * vec3(1.0, 0.86, 0.84) * 0.6;
                    float v = smoothstep(1.15, 0.25, length(SCREEN_UV - 0.5) * 1.6);
                    COLOR = vec4(grey * v, 1.0);
                }
                """,
            },
        };
        _death.AddChild(veil);
        var center = new CenterContainer { AnchorRight = 1, AnchorBottom = 1, MouseFilter = Control.MouseFilterEnum.Ignore };
        _death.AddChild(center);
        var col = Ui.VBox(14);
        col.Alignment = BoxContainer.AlignmentMode.Center;
        center.AddChild(col);
        var skull = Icons.Rect("death", 52, Palette.Danger.Lightened(0.1f));
        skull.SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter;
        col.AddChild(skull);
        var title = Ui.Overlay("You have fallen", 54, Palette.Danger.Lightened(0.25f), Fonts.DisplayBold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        col.AddChild(title);
        col.AddChild(new Divider { Color = Palette.Danger, CustomMinimumSize = new Vector2(460, 1), SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter });
        _deathText = Ui.Text("", Ui.TextStyle.Reading, Palette.Text);
        _deathText.HorizontalAlignment = HorizontalAlignment.Center;
        _deathText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _deathText.CustomMinimumSize = new Vector2(520, 0);
        col.AddChild(_deathText);
        var buttons = Ui.HBox(16);
        buttons.Alignment = BoxContainer.AlignmentMode.Center;
        col.AddChild(Ui.Pad(buttons, 0, 10, 0, 0));
        _load = Ui.Button("Load Game", () =>
        {
            // The save list lies under this layer: step aside until it is closed.
            _choosingSave = true;
            _death.Visible = false;
            LoadGame?.Invoke();
        });
        _load.CustomMinimumSize = new Vector2(170, 44);
        buttons.AddChild(_load);
        _respawn = Ui.Primary("Respawn", () => { Session.Request("respawn"); _death.Visible = false; });
        _respawn.CustomMinimumSize = new Vector2(170, 44);
        buttons.AddChild(_respawn);
        _wait = Ui.Button("Wait for help", () => _death.Visible = false);
        _wait.CustomMinimumSize = new Vector2(170, 44);
        buttons.AddChild(_wait);
        _exit = Ui.Button("Exit to main menu", () => ConfirmOverlay.Show(_death, UiLanguage.T("Exit to the main menu?"),
            UiLanguage.T(LoadGame != null ? "Exit to the main menu? Progress since your last save will be lost." : "Exit to the main menu? You will leave the server."),
            UiLanguage.T("Exit"), () => ExitGame?.Invoke(), danger: true));
        _exit.CustomMinimumSize = new Vector2(170, 44);
        buttons.AddChild(_exit);
    }

    // ----- cutscenes and camera -----

    void SetCutscene(bool enabled)
    {
        _cutscene = enabled;
        Hud.Visible = !enabled;
        if (Dialog != null) Dialog.Cutscene = enabled;
        _effects.Visible = !enabled;
        Input_.SetProcessUnhandledInput(!enabled);
        Input_.SetProcess(!enabled);
        Interaction.SetProcessUnhandledInput(!enabled);
        Interaction.Suspended = enabled;
    }

    void CameraOp(JsonElement d)
    {
        switch (d.GetProperty("op").GetString())
        {
            case "facing":
            {
                // NWN: direction the camera looks (0 = east, counter-clockwise), pitch 0 = straight down; -1 keeps one.
                float dir = d.GetProperty("direction").GetSingle(), dist = d.GetProperty("distance").GetSingle(), pitch = d.GetProperty("pitch").GetSingle();
                float? yaw = Gameplay.CameraScript.Direction(dir) is { } facing ? Mathf.DegToRad(facing - 90) : null;
                // Within SetCameraLimits (visual scene camglide3: pitch 85 with a 60 limit frames as 60).
                float? tilt = pitch >= 0 ? Math.Clamp(-Mathf.DegToRad(Math.Clamp(90 - pitch, 5, 90)), Camera.TopPitch, Camera.BottomPitch) : null;
                float? arm = dist >= 0 ? Math.Clamp(dist, Camera.MinDistance, Camera.MaxDistance) : null;
                int transition = d.TryGetProperty("transition", out var t) ? t.GetInt32() : 0;
                if (transition > 0) { Camera.GlideTo(yaw, tilt, arm, transition); break; }
                if (yaw is { } y) Camera.Yaw = y;
                if (tilt is { } p) Camera.Pitch = p;
                if (arm is { } a) Camera.Distance = a;
                Camera.Snap();
                break;
            }
            case "mode":
                // SetCameraMode: CAMERA_MODE_* (0 chase, 1 top down, 2 stiff chase / driving).
                Camera.Mode = Gameplay.CameraModes.FromInt(d.GetProperty("mode").GetInt32());
                break;
            case "restore":
                if (_stored is { } s) { Camera.Yaw = s.Yaw; Camera.Pitch = s.Pitch; Camera.Distance = s.Distance; Camera.Snap(); }
                break;
            case "height":
            {
                float h = d.GetProperty("height").GetSingle();
                Camera.HeightOffset = h > 0 ? h : OrbitCamera.DefaultHeight;
                break;
            }
            case "limits":
            {
                (Camera.MinDistance, Camera.MaxDistance) = Gameplay.CameraScript.DistanceLimits(
                    d.GetProperty("minDistance").GetSingle(), d.GetProperty("maxDistance").GetSingle(), 2.5f, 30f);
                Camera.Distance = Math.Clamp(Camera.Distance, Camera.MinDistance, Camera.MaxDistance);
                Camera.SetPitchLimits(d.TryGetProperty("minPitch", out var minP) ? minP.GetSingle() : -1, d.TryGetProperty("maxPitch", out var maxP) ? maxP.GetSingle() : -1);
                break;
            }
            case "flags":
                Camera.Flags = d.GetProperty("flags").GetInt32();
                break;
            case "attach":
            {
                // AttachCamera: the camera follows another creature or placeable, once the player sees it; the
                // player's own character (or none) hands it back.
                _attach.Request(d.GetProperty("target").GetUInt32(), Session.ControlledId, InvalidObject,
                    d.TryGetProperty("findClearView", out var clear) && clear.GetBoolean());
                if (_attach.Target == 0 && Session.Controlled is { } me) { Camera.Target = me; Camera.Snap(); }
                else FollowAttached();
                break;
            }
        }
    }

    readonly Gameplay.CameraAttachment _attach = new();
    const uint InvalidObject = 0x7F000000;

    /// <summary>The camera goes to the object it is attached to whenever that object is shown and it isn't there.</summary>
    void FollowAttached()
    {
        uint following = (Camera.Target as Views.ObjectView) is { } v && IsInstanceValid(v) ? v.ObjectId : 0;
        if (_attach.Due(id => Session.Objects.TryGetValue(id, out var view) && IsInstanceValid(view), following) is not var (target, clear)) return;
        Camera.Target = Session.Objects[target];
        if (clear) Camera.LookAlong(Camera.Target);
        Camera.Snap();
    }

    // ----- PostString -----

    void PostString(JsonElement d)
    {
        int id = d.GetProperty("id").GetInt32();
        if (_posted.Remove(id, out var old)) old.Label.QueueFree();
        string text = NwnText.Strip(d.GetProperty("text").GetString() ?? "");
        if (text.Length == 0) return;
        // Positions are in character cells from the anchor (SCREEN_ANCHOR_* 0..8: top-left, top, top-right, ...).
        const float cellW = 9, cellH = 18;
        int anchor = d.GetProperty("anchor").GetInt32();
        var label = UiTheme.Label(text, 16, RgbaColor(d.GetProperty("rgba").GetUInt32()));
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        label.AddThemeConstantOverride("outline_size", 5);
        float ax = (anchor % 3) * 0.5f, ay = (anchor / 3) * 0.5f;
        label.AnchorLeft = label.AnchorRight = ax;
        label.AnchorTop = label.AnchorBottom = ay;
        label.OffsetLeft = d.GetProperty("x").GetInt32() * cellW;
        label.OffsetTop = d.GetProperty("y").GetInt32() * cellH;
        _strings.AddChild(label);
        float life = d.GetProperty("life").GetSingle();
        _posted[id == 0 ? -_posted.Count - 1 : id] = (label, life > 0 ? Time.GetTicksMsec() / 1000.0 + life : double.MaxValue);
    }

    static Color RgbaColor(uint rgba) => new((rgba >> 24 & 255) / 255f, (rgba >> 16 & 255) / 255f, (rgba >> 8 & 255) / 255f, Math.Max(1, rgba & 255) / 255f);

    /// <summary>What the buff window shows: icon resref, name and whether it is about to run out.</summary>
    public List<(string Resref, string Name, bool Flashing)> ActiveEffects()
    {
        var list = new List<(string, string, bool)>();
        foreach (var (id, icon) in _effectIcons)
        {
            if (icon is not EffectTile tile) continue;
            list.Add((tile.Resref, tile.TooltipText ?? "", _flashingIcons.Contains(id)));
        }
        return list;
    }

    /// <summary>Set by the HUD: opens the buff list window.</summary>
    public Action? OpenBuffs;

    /// <summary>The death panel's Load Game (single player only: not set in multiplayer).</summary>
    public Action? LoadGame;
    /// <summary>The save list opened by <see cref="LoadGame"/> was closed: a player still dead gets the panel back.</summary>
    public void SavesClosed()
    {
        if (!_choosingSave) return;
        _choosingSave = false;
        if (Session.Controlled is { } me && (me.Flags & ObjectFlags.Dead) != 0) _death.Visible = true;
    }

    /// <summary>The death panel's way to the main menu.</summary>
    public Action? ExitGame;

    /// <summary>服务端下发的当前法术效果（名字、图标 resref、剩余秒数、是否自己施放）。</summary>
    public readonly List<(int Spell, string Name, string Icon, double Remaining, bool Self, bool HasSpell)> Buffs = new();

    void SyncActiveSpells(System.Text.Json.JsonElement list)
    {
        Buffs.Clear();
        var content = Session.Content;
        if (content == null) return;
        var spells = content.Resources.TwoDA("spells");
        var icons = content.Resources.TwoDA("effecticons");
        foreach (var e in list.EnumerateArray())
        {
            int spell = e.GetProperty("spell").GetInt32();
            int icon = e.GetProperty("icon").GetInt32();
            double remaining = e.GetProperty("remaining").GetDouble();
            bool self = e.GetProperty("self").GetBoolean();
            // 法术名：spells 表的 Name；没有法术来源时退回效果名
            string name = "";
            int strref = spells.GetInt(spell, "Name", -1);
            if (strref >= 0) name = NwnText.Strip(content.Resources.TlkString(unchecked((uint)strref)));
            if (name.Length == 0)
            {
                int effectStr = icons.GetInt(icon, "StrRef", -1);
                if (effectStr >= 0) name = NwnText.Strip(content.Resources.TlkString(unchecked((uint)effectStr)));
                if (name.Length == 0) name = icons.Get(icon, "Label");
            }
            // 图标优先用「法术」的图标（spells.IconResRef），取不到再退回效果图标
            string resref = spells.Get(spell, "IconResRef").ToLowerInvariant();
            if (resref is "****" or "") resref = icons.Get(icon, "Icon").ToLowerInvariant();
            bool hasSpell = spell >= 0 && strref >= 0;
            Buffs.Add((spell, name, resref, remaining, self, hasSpell));
        }
    }

    void RefreshBuffStrip()
    {
        if (_buffStrip == null) return;
        FillRow(_buffSelf, self: true);
        FillRow(_buffOther, self: false);
        _buffStrip.Visible = _buffSelf.GetChildCount() > 0 || _buffOther.GetChildCount() > 0;
    }

    void FillRow(Container row, bool self)
    {
        var content = Session.Content;
        if (content == null) return;
        var assets = Classic.ClassicAssets.For(content);

        // 同一法术合并
        var wanted = Buffs
            .Where(b => b.Self == self && b.HasSpell)
            .GroupBy(b => b.Spell)
            .Select(g => (
                Key: (self, g.Key),
                Name: g.First().Name,
                Icon: g.First().Icon,
                Remaining: g.Any(b => b.Remaining < 0) ? -1 : g.Max(b => b.Remaining)))
            .ToList();

        // 先删掉已经消失的
        foreach (var (key, entry) in _buffChips.ToList())
        {
            if (key.Self != self) continue;
            if (wanted.Any(w => w.Key == key)) continue;
            row.RemoveChild(entry.Chip);
            entry.Chip.QueueFree();
            _buffChips.Remove(key);
        }

        // 再补新的；已有的只更新时间文字，不重建（否则 tooltip 每秒被打断）
        foreach (var w in wanted)
        {
            if (!_buffChips.TryGetValue(w.Key, out var entry))
            {
                var chip = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass };
                chip.AddThemeConstantOverride("separation", 0);
                chip.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
                chip.GuiInput += e =>
                {
                    if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                    {
                        OpenBuffs?.Invoke();
                        chip.AcceptEvent();
                    }
                };

                var icon = new TextureRect
                {
                    CustomMinimumSize = new Vector2(30, 30), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    Texture = assets.Texture(w.Icon), MouseFilter = Control.MouseFilterEnum.Pass,
                };
                chip.AddChild(icon);

                var time = Ui.Text("", Ui.TextStyle.Caption, Palette.TextSecondary, 10);
                time.HorizontalAlignment = HorizontalAlignment.Center;
                time.AddThemeColorOverride("font_outline_color", Colors.Black);
                time.AddThemeConstantOverride("outline_size", 4);
                chip.AddChild(time);

                row.AddChild(chip);
                entry = (chip, time);
                _buffChips[w.Key] = entry;
            }

            entry.Chip.TooltipText = w.Name;
            entry.Time.Text = w.Remaining < 0 ? "∞" : w.Remaining >= 60 ? $"{(int)(w.Remaining / 60)}m" : $"{w.Remaining:0}s";
            entry.Time.AddThemeColorOverride("font_color",
                w.Remaining >= 0 && w.Remaining <= 6 ? Palette.Warning : Palette.TextSecondary);
        }
    }

    // ----- effect icons -----

    /// <summary>换行容器的横向与纵向间距。</summary>
    public static void WrapSpacing(Container flow, int gap)
    {
        flow.AddThemeConstantOverride("h_separation", gap);
        flow.AddThemeConstantOverride("v_separation", gap);
    }

    /// <summary>Move the same authoritative icons into the active interface's host.</summary>
    public void SetEffectsHost(Container host)
    {
        if (_effects == host) return;
        foreach (var icon in _effectIcons.Values) icon.Reparent(host);
        _effects = host;
        ResizeEffects();

    }

    void ResizeEffects()
    {
        bool classic = _effects.HasMeta("classic_effects");
        foreach (var icon in _effectIcons.Values)
        {
            icon.CustomMinimumSize = new Vector2(classic ? 40 : 26, classic ? 40 : 26);
            icon.QueueRedraw();
        }
    }

    void SyncEffects(JsonElement effects)
    {
        var wanted = effects.EnumerateArray().Select(e => e.GetInt32()).ToHashSet();
        foreach (var id in _effectIcons.Keys.Where(id => !wanted.Contains(id)).ToArray())
        {
            var old = _effectIcons[id];
            old.GetParent()?.RemoveChild(old);
            old.QueueFree();
            _effectIcons.Remove(id);
            _flashingIcons.Remove(id);
        }
        if (Session.Content is not { } content) return;
        var table = content.Resources.TwoDA("effecticons");
        foreach (int id in effects.EnumerateArray().Select(e => e.GetInt32()))
        {
            if (_effectIcons.ContainsKey(id)) continue;
            string resref = table.Get(id, "Icon").ToLowerInvariant();
            if (resref.Length == 0) continue;
            var control = new EffectTile { Assets = Classic.ClassicAssets.For(content), Resref = resref, CustomMinimumSize = new Vector2(26, 26) };
            int strref = table.GetInt(id, "StrRef", -1);
            control.TooltipText = strref >= 0 ? content.Resources.TlkString(unchecked((uint)strref)) : table.Get(id, "Label");
            control.SetMeta(Classic.ClassicTooltip.Meta, control.TooltipText);
            control.MouseFilter = Control.MouseFilterEnum.Pass;
            _effects.AddChild(control);
            _effectIcons[id] = control;
        }
        ResizeEffects();
    }

    partial class EffectTile : Control
    {
        public Classic.ClassicAssets Assets = null!;
        public string Resref = "";
        // The classic party bar shows the name in its own hover box (the "classic_hover" meta), not Godot's.
        public override string _GetTooltip(Vector2 atPosition) => GetParent()?.HasMeta("classic_effects") == true ? "" : TooltipText;
        public override void _Draw()
        {
            bool classic = GetParent().HasMeta("classic_effects");
            if (classic && Assets.Model("ctl_ig_plreffect") is { } frame)
                Classic.GuiDraw.Model(this, Assets, frame.Rest, -frame.Bounds.Position, Colors.White,
                    skip: m => m.Texture.Equals("gui_replace01", StringComparison.OrdinalIgnoreCase));
            if (Assets.Texture(Resref) is { } texture)
            {
                var size = new Vector2(classic ? 32 : 26, classic ? 32 : 26);
                DrawTextureRect(texture, new Rect2((Size - size) / 2, size), false);
            }
        }
    }

    // ----- party -----

    // The party list is drawn by the HUD (HudParts.PartyFrames) from the "hud" and "party" notifies.
    static void Party(JsonElement d) { }

    // ----- targeting mode -----

    void Targeting(JsonElement d)
    {
        int types = d.GetProperty("types").GetInt32();
        if (types == 0) { Interaction.Targeting = null; return; }
        // The cursors the script asked for (MOUSECURSOR_MAGIC / NOMAGIC by default) and which object types count.
        HudParts.Cursors.TargetTypes = types;
        HudParts.Cursors.TargetCursor = d.TryGetProperty("cursor", out var good) ? good.GetInt32() : HudParts.Cursors.Original.Magic;
        HudParts.Cursors.BadTargetCursor = d.TryGetProperty("badCursor", out var bad) ? bad.GetInt32() : HudParts.Cursors.Original.NoMagic;
        Interaction.Targeting = (target, ground) =>
        {
            Interaction.Targeting = null;
            var at = ground ?? (target != null ? Rendering.Convert.N(target.Position) : System.Numerics.Vector3.Zero);
            Session.Request("target", new { @object = target?.ObjectId ?? 0x7F000000u, position = new[] { at.X, at.Y, at.Z } });
        };
        // SetEnterTargetingModeData's shape, for shaders that draw it (targetShape*), while the mode lasts.
        var handler = Interaction.Targeting;
        int I(string name, int fallback) => d.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;
        float F(string name) => d.TryGetProperty(name, out var v) && v.TryGetSingle(out var f) ? f : 0f;
        Rendering.Shaders.ShaderGlobals.SetTargeting(
            new Rendering.Shaders.ShaderGlobals.TargetingShape(I("shape", 0), F("sizeX"), F("sizeY"), I("flags", 0), F("range"), I("spell", -1), I("feat", -1)),
            () => Interaction.Targeting == handler, () => Interaction.PickGround(Interaction.GetViewport().GetMousePosition()));
    }
}
