using System.Text.Json;
using OpenWinter.Aurora.Resources;
using OpenWinter.Client.Gameplay;
using OpenWinter.Client.Preferences;
using OpenWinter.Client.UI.Kit;
using OpenWinter.Game.Progression;
using OpenWinter.Net;
using Godot;

namespace OpenWinter.Client.UI.CharGen;

/// <summary>
/// New character wizard, NWN style: gender, race, portrait, class, alignment, abilities (point
/// buy), package, class options, skills, languages, feats, spells, appearance (live 3D preview), details,
/// finish. Every rule comes from the server ("chargen-data", "chargen-validate" plans), so a
/// module's hak 2DAs decide what is offered; the server builds and saves the character.
/// Laid out by <see cref="WizardFrame"/>: step rail, step content, summary and descriptions.
/// </summary>
public partial class CharGenWindow : UiTheme.Window
{
    public enum Step { Gender, Race, Template, Portrait, Class, Alignment, Abilities, Package, Options, Skills, Languages, Feats, Spells, Appearance, Details, Finish }
    static readonly string[] StepNames = { "Gender", "Race", "Template", "Portrait", "Class", "Alignment", "Abilities", "Package", "Class options", "Skills", "Languages", "Feats", "Spells", "Appearance", "Details", "Finish" };
    static readonly string[] StepHints =
    {
        "Gender decides the body models, portraits and voices offered. Both are equal in the rules.",
        "Your race sets ability adjustments, racial feats, skill points and the favoured class. Double-click to choose and continue.",
        "What the character was born as or made into. Its level adjustment counts toward your effective level. Optional.",
        "The picture other players see for your character.",
        "Your first class. Prestige classes open up later, through level-up.",
        "Your character's moral and ethical outlook. Some classes require particular alignments.",
        "Spend your points on the six abilities. Higher scores cost more; racial adjustments apply on top.",
        "A package is a ready-made build for your class. Recommended lets it choose your skills, feats and spells.",
        "Choices your class makes at its first level.",
        "Class skills cost one point per rank, cross-class skills two. Unspent points are saved for later levels.",
        "The languages you learnt besides those of your race, one for each point of Intelligence bonus.",
        "Select a feat to read about it; double-click to add or remove it.",
        "Choose the spells your character starts with.",
        "Head, body, colours and voice. Drag the preview to turn your character.",
        "Your name is how other players will know you. Deity, age and description are for role-play.",
        "Check your character, then create it. It is saved to your vault and enters the game.",
    };

    public ClientSession Session = null!;
    /// <summary>The player left the wizard (back to character selection).</summary>
    public Action? Cancelled;

    ChargenModel? _model;
    public ChargenModel? Model => _model;
    readonly NewCharacter _n = new();
    public NewCharacter Character => _n;
    LevelPlanView? _plan;
    public LevelPlanView? Plan => _plan;
    List<(string Code, string Message)> _identity = new();
    int _pointsSpent, _budget;

    // 属性规则：NWN 点购 / D&D 3.5 掷骰（4d6 去最低，掷 6 组自行分配）
    /// <summary>0 = NWN 30 buy、1 = 掷骰、2 = 28 buy、3 = 32 buy（选项 → DND3R 规则集）。</summary>
    static int CharGenRule
    {
        get
        {
            int rule = Settings.Current.Gameplay.PnpCharGenRule;
            // 掷骰是选装 mod：没装就按 NWN 30 buy 处理（选项里也不会出现这一档）
            return rule == 1 && !Client.Mods.MayRoll(Settings.Current) ? 0 : rule;
        }
    }
    bool _rollMode;
    bool _ruleDirty;
    readonly List<int> _rollPool = new();
    readonly int[] _rollAssigned = new int[6];
    bool RollReady => _rollAssigned.All(v => v > 0);
    bool AbilitiesDone(int left) => !_rollMode ? left == 0 : RollReady;
    Step _step = Step.Gender;
    public Step Current => _step;
    readonly List<(int Id, string ResRef)> _portraits = new();
    (int Race, int Gender) _portraitsFor = (-1, -1);
    readonly Dictionary<(string, int), (string Name, string Text)> _descCache = new();
    (string Kind, int Id) _describing;
    string? _pendingAutoPart;
    bool _creating;
    LevelSteps _steps = null!;
    WizardFrame _f = null!;
    List<Step> _shownSteps = new();
    PreviewStage? _stage;
    string _previewKey = "";
    /// <summary>The live 3D preview of the character (shown on every step).</summary>
    public CreaturePreview? Preview => _stage?.Preview;

    public static CharGenWindow Create(ClientSession session)
    {
        var w = Create<CharGenWindow>("New character", new Vector2(1240, 700));
        w.Session = session;
        // 统一的金色双线框（Styles.Window，和角色卡/背包/对话窗口同一套皮）；框本身不透明，直接盖在选人/角色卡上。
        w.Material = null;
        w.AnchorLeft = w.AnchorRight = w.AnchorTop = w.AnchorBottom = 0.5f;
        w.OffsetLeft = -620; w.OffsetRight = 620; w.OffsetTop = -350; w.OffsetBottom = 350;
        w.Closed += () => w.Cancelled?.Invoke();
        return w;
    }

    public override void _Ready()
    {
        // The HUD is a CanvasLayer, which stops the root window's theme reaching its windows.
        Theme = GameTheme.Theme;
        _f = WizardFrame.Build(Body, "New character", summary: true);
        _f.Cancel.Pressed += () => Close();
        _f.Back.Pressed += () => Go(-1);
        _f.Next.Pressed += () => { if (_step == Step.Finish) Finish(); else Go(+1); };
        _f.Recommend.Pressed += OnRecommend;
        _f.Export.Pressed += () =>
        {
            if (_model != null) BuildFileUi.Save(this, Session, _model, _n.Level, _n.Abilities, _n.LawChaos, _n.GoodEvil, _n.Race);
        };
        _f.Import.Pressed += () => BuildFileUi.Load(this, Session, ApplyBuild);
        _f.Rail.StepClicked += i => { if (i < _shownSteps.Count) GoTo(_shownSteps[i]); };
        // The character preview lives in the side column for the whole wizard, so every choice shows on the
        // model as it is made.
        _stage = PreviewStage.Create(Session.Content, zoomButtons: false);
        _f.Stage.AddChild(_stage);
        Session.NotifyReceived += OnNotify;
    }

    /// <summary>Opens the wizard from the start (data is fetched once).</summary>
    public void Open()
    {
        Visible = true;
        _creating = false;
        if (_model == null) Session.Request("chargen-data");
        else Render();
    }

    void OnNotify(NotifyMessage m)
    {
        if (!Visible && m.Kind != "chargen-data") return;
        switch (m.Kind)
        {
            case "chargen-data":
                _model = ChargenModel.Parse(m.Json);
                _n.Level.PnpFamiliars = _model.PnpFamiliarsDefault && _model.PnpFamiliars.Count > 0;
                _steps = new LevelSteps
                {
                    Model = _model, Content = Session.Content, Choice = () => _n.Level, Plan = () => _plan,
                    Changed = () => { Validate(); Render(); }, Describe = Describe, Recommend = part => Recommend(part),
                    Request = (kind, data) => Session.Request(kind, data),
                    ExplainLanguages = () => SetDescription(LanguageRuleSwitch.Title, UiLanguage.T(LanguageRuleSwitch.Explanation)),
                };
                if (_n.Race < 0) Defaults();
                Render();
                break;
            case "chargen-portraits":
            {
                using var doc = JsonDocument.Parse(m.Json);
                _portraits.Clear();
                foreach (var p in doc.RootElement.GetProperty("portraits").EnumerateArray())
                    _portraits.Add((p.GetProperty("id").GetInt32(), p.GetProperty("resref").GetString() ?? ""));
                if (_n.PortraitId < 0 && _n.Portrait.Length == 0 && _portraits.Count > 0) _n.PortraitId = _portraits[0].Id;
                if (_step == Step.Portrait) Render();
                RenderSummary();
                break;
            }
            case "chargen-class-prereqs": ShowRequirements(m.Json); break;
            case "chargen-plan":
            {
                using var doc = JsonDocument.Parse(m.Json);
                var root = doc.RootElement;
                _plan = LevelPlanView.Parse(root.GetProperty("plan"));
                if (_plan.TrimLanguages(_n.Level)) Validate();
                _identity = root.GetProperty("identity").EnumerateArray().Select(e => (e.GetProperty("code").GetString() ?? "", e.GetProperty("message").GetString() ?? "")).ToList();
                _pointsSpent = root.GetProperty("pointsSpent").GetInt32();
                _budget = root.GetProperty("pointsBudget").GetInt32();
                if (_plan.Auto is { } auto && _pendingAutoPart != null)
                {
                    var completed = LevelChoice.FromJson(auto);
                    if (_pendingAutoPart is "skills" or "all") _n.Level.Skills = completed.Skills;
                    if (_pendingAutoPart is "feats" or "all") _n.Level.Feats = completed.Feats;
                    if (_pendingAutoPart is "spells" or "all") _n.Level.Spells = completed.Spells;
                    if (_pendingAutoPart == "all")
                    {
                        _n.Level.Domain1 = completed.Domain1; _n.Level.Domain2 = completed.Domain2; _n.Level.School = completed.School;
                        _n.Level.Familiar = completed.Familiar; _n.Level.Companion = completed.Companion;
                    }
                    _pendingAutoPart = null;
                    Validate();
                }
                // Steps that don't show the plan only refresh the step list and summary (the preview stays).
                if (_step is Step.Appearance or Step.Details or Step.Gender or Step.Race or Step.Portrait) RenderChrome();
                else Render();
                break;
            }
            case "chargen-describe":
            {
                using var doc = JsonDocument.Parse(m.Json);
                var r = doc.RootElement;
                var key = (r.GetProperty("kind").GetString() ?? "", r.GetProperty("id").GetInt32());
                _descCache[key] = (r.GetProperty("name").GetString() ?? "", r.GetProperty("text").GetString() ?? "");
                if (_describing == key) ShowDescription(key.Item1, key.Item2);
                break;
            }
            case "chargen-associate":
                if (_steps?.TakeAssociate(m.Json) == true) Render();
                break;
            case "chargen-result":
            {
                using var doc = JsonDocument.Parse(m.Json);
                var r = doc.RootElement;
                _creating = false;
                if (r.GetProperty("ok").GetBoolean()) { Visible = false; return; }
                _f.ShowErrors(r.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("message").GetString() ?? ""));
                _f.Next.Disabled = false;
                break;
            }
        }
    }

    void Defaults()
    {
        var m = _model!;
        _n.Gender = 0;
        _n.Race = m.Races.Keys.Contains(6) ? 6 : m.Races.Keys.FirstOrDefault(-1);
        _n.Abilities = Enumerable.Repeat(m.AbilityMin, 6).ToArray();
        _n.FirstName = "";
        _n.SoundSet = DefaultSoundSet();
        _n.BodyParts = OpenWinter.Game.Progression.CharacterFactory.DefaultBodyParts();
        _n.Colors = new[] { 0, 0, 0, 0 };
        RaceLooks();
    }

    int DefaultSoundSet() => _model?.SoundSets.Values.Where(s => s.Int("gender") == _n.Gender).Select(s => s.Id).DefaultIfEmpty(-1).First() ?? -1;

    // ------------------------------------------------------------------ server round trips

    /// <summary>Asks the server for the plan of the build so far.</summary>
    void Validate(bool auto = false)
    {
        _n.AbilityRule = CharGenRule;
        Session.Request("chargen-validate", new { character = _n.ToJson(), auto });
    }

    /// <summary>Fills one part (skills, feats, spells, or "all") from the class package.</summary>
    public void Recommend(string part)
    {
        _pendingAutoPart = part;
        if (part is "skills" or "all") _n.Level.Skills.Clear();
        if (part is "feats" or "all") _n.Level.Feats.Clear();
        if (part is "spells" or "all") _n.Level.Spells.Clear();
        Validate(auto: true);
    }

    void OnRecommend()
    {
        switch (_step)
        {
            case Step.Abilities: RecommendAbilities(); break;
            case Step.Package: case Step.Options: Recommend("all"); break;
            case Step.Skills: Recommend("skills"); break;
            case Step.Feats: Recommend("feats"); break;
            case Step.Spells: Recommend("spells"); break;
        }
    }

    void Describe(string kind, int id)
    {
        _describing = (kind, id);
        if (_descCache.ContainsKey((kind, id))) ShowDescription(kind, id);
        else Session.Request("chargen-describe", new { kind, id });
    }

    void ShowDescription(string kind, int id)
    {
        var (name, text) = _descCache[(kind, id)];
        string icon = kind switch
        {
            "feat" => _model?.Feats.GetValueOrDefault(id)?.Icon ?? "",
            "spell" => _model?.Spells.GetValueOrDefault(id)?.Icon ?? "",
            "skill" => _model?.Skills.GetValueOrDefault(id)?.Icon ?? "",
            "domain" => _model?.Domains.GetValueOrDefault(id)?.Icon ?? "",
            "class" => _model?.Classes.GetValueOrDefault(id)?.Icon ?? "",
            _ => "",
        };
        SetDescription(name, text, icon);
    }

    /// <summary>A step's help text, shown when entering the step (entry descriptions replace it while there).</summary>
    void StepHelp(string title, string text)
    {
        if (_helpFor == _step) return;
        _helpFor = _step;
        _describing = ("", -1);
        SetDescription(title, text);
    }
    Step _helpFor = (Step)(-1);

    void SetDescription(string title, string text, string icon = "") =>
        _f.SetDescription(title, text, ChargenModel.Icon(Session.Content, icon));

    // ------------------------------------------------------------------ navigation

    bool StepShown(Step s) => s switch
    {
        Step.Options => _plan?.HasOptions == true,
        Step.Languages => _plan?.HasLanguages == true || _plan != null && LanguageRuleSwitch.Available,
        // Only where the tabletop template rules are played and the table has inherited templates to offer.
        Step.Template => _model?.Templates.Count > 0,
        Step.Spells => _plan?.HasSpells == true,
        _ => true,
    };

    /// <summary>Why the player can't leave a step yet (empty when they can).</summary>
    List<string> StepErrors(Step s)
    {
        var p = _plan;
        var list = new List<string>();
        switch (s)
        {
            case Step.Race: if (_n.Race < 0) list.Add("Choose a race."); break;
            case Step.Portrait: if (_n.PortraitId < 0 && _n.Portrait.Length == 0) list.Add("Choose a portrait."); break;
            case Step.Class:
                if (_n.Level.Class < 0) list.Add("Choose a class.");
                else if (p != null) list.AddRange(p.ErrorsFor("class", "prereq"));
                break;
            case Step.Alignment: if (p != null) list.AddRange(p.ErrorsFor("alignment")); break;
            case Step.Abilities: list.AddRange(_identity.Where(e => e.Code == "abilities").Select(e => e.Message)); break;
            case Step.Options: if (p != null) list.AddRange(p.ErrorsFor("domains", "school", "familiar", "companion")); break;
            case Step.Skills: if (p != null) list.AddRange(p.ErrorsFor("skills")); break;
            case Step.Languages:
                if (p == null) break;
                list.AddRange(p.ErrorsFor("languages"));
                if (_n.Level.Languages.Count < p.LanguageSlots) list.Add("Choose all of your languages.");
                break;
            case Step.Feats: if (p != null) list.AddRange(p.ErrorsFor("feats", "feat-prereq", "feats-unspent")); break;
            case Step.Spells: if (p != null) list.AddRange(p.ErrorsFor("spells", "spell-swap")); break;
            case Step.Details: if (_n.FirstName.Trim().Length == 0) list.Add("Enter a first name."); break;
            case Step.Finish:
                list.AddRange(_identity.Select(e => e.Message));
                if (p != null) list.AddRange(p.Errors.Select(e => e.Message));
                break;
        }
        return list;
    }

    void Go(int dir)
    {
        if (dir > 0 && StepErrors(_step) is { Count: > 0 } errs) { _f.ShowErrors(errs); return; }
        var s = _step;
        do s = (Step)Math.Clamp((int)s + dir, 0, (int)Step.Finish);
        while (!StepShown(s) && s != Step.Finish && s != Step.Gender);
        GoTo(s);
    }

    public void GoTo(Step s)
    {
        _step = s;
        if (s == Step.Portrait && _portraitsFor != (_n.Race, _n.Gender)) RequestPortraits();
        if (s >= Step.Abilities) Validate();
        Render();
    }

    void RequestPortraits()
    {
        _portraitsFor = (_n.Race, _n.Gender);
        _portraits.Clear();
        Session.Request("chargen-portraits", new { race = _n.Race, gender = _n.Gender });
    }

    // ------------------------------------------------------------------ rendering

    void Render()
    {
        if (_model == null || !IsInsideTree()) return;
        RenderChrome();
        SyncPreview();
        var content = _f.Content;
        foreach (var c in content.GetChildren()) { content.RemoveChild(c); c.QueueFree(); }
        _appearanceControls = null;
        _colourPicker = null;
        switch (_step)
        {
            case Step.Gender: RenderGender(); break;
            case Step.Race: RenderRace(); break;
            case Step.Template: RenderTemplate(); break;
            case Step.Portrait: RenderPortrait(); break;
            case Step.Class: RenderClass(); break;
            case Step.Alignment: RenderAlignment(); break;
            case Step.Abilities: RenderAbilities(); break;
            case Step.Package: RenderPackage(); break;
            case Step.Options:
                content.AddChild(_steps.Options());
                StepHelp("Class options", "Choices your class makes at its first level: a cleric's domains, a wizard's school of magic, a familiar or animal companion.");
                break;
            case Step.Skills:
                content.AddChild(_steps.Skills());
                StepHelp("Skills", "Class skills cost one point per rank, cross-class skills two. Ranks are capped at level + 3 (half that for skills none of your classes has). Unspent points are saved for later levels.");
                break;
            case Step.Languages:
                content.AddChild(_steps.Languages());
                StepHelp("Languages", "You speak the languages of your race. For each point of Intelligence bonus you choose one more, from those your race or class may learn. Later levels can buy more with skill points. Some classes require a language.");
                break;
            case Step.Feats:
                content.AddChild(_steps.Feats());
                StepHelp("Feats", "Select a feat to read about it; double-click to add or remove it. The switch shows those whose requirements you don't meet yet, in grey.");
                break;
            case Step.Spells:
                content.AddChild(_steps.Spells());
                StepHelp("Spells", "Click spells to learn them; their descriptions show here.");
                break;
            case Step.Appearance: RenderAppearance(); break;
            case Step.Details: RenderDetails(); break;
            case Step.Finish: RenderFinish(); break;
        }
        _f.ShowErrors(Array.Empty<string>());
        // A step with wide content stretches the window and it never shrinks back: settle on the smallest size the step needs.
        Callable.From(() => { if (IsInsideTree() && Size.X > Math.Max(CustomMinimumSize.X, GetCombinedMinimumSize().X)) Size = new Vector2(Math.Max(CustomMinimumSize.X, GetCombinedMinimumSize().X), Size.Y); }).CallDeferred();
    }

    /// <summary>Step rail, navigation buttons and summary (the step's content stays).</summary>
    void RenderChrome()
    {
        if (_model == null || !IsInsideTree()) return;
        _shownSteps = Enumerable.Range(0, (int)Step.Finish + 1).Select(i => (Step)i).Where(StepShown).ToList();
        var entries = new List<StepRail.Entry>();
        for (int i = 0; i < _shownSteps.Count; i++)
        {
            var s = _shownSteps[i];
            bool reachable = s <= _step || _shownSteps.Take(i).All(x => StepErrors(x).Count == 0);
            entries.Add(new StepRail.Entry(StepNames[(int)s], s < _step, s == _step, reachable, s < _step && StepErrors(s).Count > 0));
        }
        _f.SetSteps(entries, Math.Max(0, _shownSteps.IndexOf(_step)), StepNames[(int)_step], StepHints[(int)_step]);
        TitleLabel.Text = "New character";
        _f.Back.Disabled = _step == Step.Gender;
        // From the class step on: a build is for the race already chosen.
        _f.Import.Visible = _step >= Step.Class;
        _f.Export.Visible = _step >= Step.Class && _n.Level.Class >= 0;
        _f.Next.Text = _step == Step.Finish ? "Create character" : "Next";
        _f.Next.Disabled = _creating || (_step == Step.Abilities && _rollMode && !RollReady);
        _f.Recommend.Visible = _model.Recommended && _step is Step.Abilities or Step.Package or Step.Skills or Step.Feats or Step.Spells
            || _model.Recommended && _step == Step.Options;
        // The stage is tall where looks are the point and shorter where the description matters;
        // on the appearance step it takes the whole side column.
        bool looks = _step is Step.Gender or Step.Portrait or Step.Details or Step.Finish;
        // Class texts are long and a class barely changes the figure: that step gives the description the room.
        _f.SetStage(looks ? 290 : _step == Step.Class ? 0 : _step == Step.Race ? 160 : 230, _step == Step.Appearance);
        if (_stage != null) _stage.ZoomButtons = _step == Step.Appearance;
        _f.Recommend.TooltipText = _step == Step.Abilities ? "Scores your class suggests, fitted to your points" : "Let your class package choose for you";
        RenderSummary();
    }

    void RenderSummary()
    {
        if (_model == null) return;
        var box = _f.SummaryBox;
        foreach (var c in box.GetChildren()) { box.RemoveChild(c); c.QueueFree(); }
        var row = Ui.HBox(12);
        box.AddChild(row);
        var frame = new PanelContainer();
        frame.AddThemeStyleboxOverride("panel", Styles.Box(Palette.Bg0, Palette.RadiusSmall, Palette.AccentDim, 1, 2));
        var tex = ChargenModel.Portrait(Session.Content, PortraitResRef(), "l");
        if (tex != null) frame.AddChild(new TextureRect { Texture = tex, CustomMinimumSize = new Vector2(60, 78), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered });
        else frame.AddChild(Icons.Rect("character", 60, Palette.TextMuted));
        row.AddChild(frame);
        var who = Ui.VBox(2);
        who.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        who.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        row.AddChild(who);
        var name = Ui.Text(_n.FullName.Length > 0 ? _n.FullName : "Unnamed hero", Ui.TextStyle.Title, _n.FullName.Length > 0 ? null : Palette.TextMuted);
        name.ClipText = true;
        name.CustomMinimumSize = new Vector2(200, 0);
        who.AddChild(name);
        who.AddChild(Ui.Text(UiLanguage.T(_n.Gender == 1 ? "Female" : "Male") + " " + _model.Races.GetValueOrDefault(_n.Race)?.Name, Ui.TextStyle.Small));
        if (_n.Level.Class >= 0) who.AddChild(Ui.Text(_model.ClassName(_n.Level.Class) + " 1", Ui.TextStyle.Small, Palette.Text));
        if (_step > Step.Alignment) who.AddChild(Ui.Text(_model.Alignments.FirstOrDefault(a => a.LawChaos == _n.LawChaos && a.GoodEvil == _n.GoodEvil).Name ?? "", Ui.TextStyle.Small));
        if (_plan is { Abilities.Length: 6 } p && _step > Step.Abilities)
        {
            var grid = new GridContainer { Columns = 6 };
            grid.AddThemeConstantOverride("h_separation", 4);
            for (int i = 0; i < 6; i++)
            {
                var cell = Ui.VBox(0);
                cell.CustomMinimumSize = new Vector2(46, 0);
                var l = Ui.Text(ChargenModel.AbilityShort[i], Ui.TextStyle.Caption, Palette.TextSecondary, 10);
                l.HorizontalAlignment = HorizontalAlignment.Center;
                cell.AddChild(l);
                var v = Ui.Text(p.Abilities[i].ToString(), Ui.TextStyle.Strong, null, 17);
                v.HorizontalAlignment = HorizontalAlignment.Center;
                cell.AddChild(v);
                grid.AddChild(cell);
            }
            box.AddChild(new Divider { Color = Palette.LineStrong, Fade = Divider.FadeMode.Both, CustomMinimumSize = new Vector2(0, 1) });
            box.AddChild(grid);
        }
    }

    string PortraitResRef() =>
        _n.PortraitId >= 0 ? _portraits.FirstOrDefault(p => p.Id == _n.PortraitId).ResRef ?? "" : _n.Portrait;

    void RenderGender()
    {
        var row = Ui.HBox(16);
        _f.Content.AddChild(row);
        foreach (var (g, name, sub) in new[] { (0, "Male", "He / him"), (1, "Female", "She / her") })
        {
            var card = SelectCard.Create(name, sub, Icons.Get("character", 128), 72, vertical: true, pad: 20);
            card.CustomMinimumSize = new Vector2(200, 190);
            card.Selected = _n.Gender == g;
            card.Pressed += () => SetGender(g);
            card.DoubleClicked += () => { SetGender(g); Go(+1); };
            row.AddChild(card);
        }
        SetDescription("Gender", "Male and female characters are equal in the rules; gender changes appearance, portraits and voice.");
    }

    public void SetGender(int g)
    {
        if (_n.Gender != g)
        {
            _n.Gender = g;
            _n.PortraitId = -1;
            _n.Portrait = "";
            _n.SoundSet = DefaultSoundSet();
            _n.BodyParts[0] = 1;
            RaceLooks();
        }
        Render();
    }

    void RenderRace()
    {
        var m = _model!;
        var (scroll, grid) = WizardFrame.CardGrid(2);
        var column = Ui.VBox(8);
        column.SizeFlagsVertical = SizeFlags.ExpandFill;
        var raceTabs = Ui.HBox(6);
        var raceGroup = new ButtonGroup();
        foreach (var (text, only) in new[] { ("All races", false), ("Refined races", true) })
        {
            var tab = new Button { Text = text, ToggleMode = true, ButtonGroup = raceGroup, ButtonPressed = _restoredRacesOnly == only, FocusMode = FocusModeEnum.None, Name = only ? "RestoredRacesTab" : "AllRacesTab" };
            tab.Pressed += () => { if (_restoredRacesOnly != only) { _restoredRacesOnly = only; _raceCards.ScrollToTop(); Render(); } };
            raceTabs.AddChild(tab);
        }
        column.AddChild(raceTabs);
        if (_restoredRacesOnly) column.AddChild(Ui.Text("Races we have implemented to the 3.5 book: gold tag \"Fully restored\" has every rule, \"Mostly restored\" most of them.", Ui.TextStyle.Caption, Palette.AccentBright));
        column.AddChild(_raceCards.Header(canHide: false, "Search races: Chinese name, pinyin initials, English", filters: true, kindChips: false, races: true));
        column.AddChild(scroll);
        _raceCards.KeepScroll(scroll);
        _f.Content.AddChild(column);
        var raceTable = Session.Content?.Resources.TwoDA("racialtypes");
        foreach (var r in m.Races.Values.Where(r => !_restoredRacesOnly || r.Int("restored") > 0).OrderBy(r => _restoredRacesOnly ? -r.Int("restored") : 0).ThenBy(r => r.Id))
        {
            int fav = r.Int("favored", -1);
            var card = SelectCard.Create(r.Name, fav >= 0 ? UiLanguage.F("Favoured class: {0}", m.ClassName(fav)) : "Favoured class: any");
            card.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            card.CustomMinimumSize = new Vector2(0, 92);
            var adj = r.Ints("adjust");
            var chips = Ui.HBox(6);
            chips.MouseFilter = MouseFilterEnum.Ignore;
            for (int i = 0; i < 6 && i < adj.Length; i++)
                if (adj[i] != 0) chips.AddChild(Chip.Create($"{UiLanguage.T(ChargenModel.AbilityShort[i])} {ChargenModel.Signed(adj[i])}", adj[i] > 0 ? Palette.Success : Palette.Danger));
            if (chips.GetChildCount() == 0) chips.AddChild(Chip.Create("No adjustments", Palette.TextSecondary));
            if (Chip.Restored(r.Int("restored")) is { } restoredTag) card.Trailing.AddChild(restoredTag);
            card.Body.AddChild(new Control { CustomMinimumSize = new Vector2(0, 4), MouseFilter = MouseFilterEnum.Ignore });
            card.Body.AddChild(chips);
            card.Selected = r.Id == _n.Race;
            int id = r.Id;
            card.Pressed += () => SetRace(id);
            card.DoubleClicked += () => { SetRace(id); Go(+1); };
            _raceCards.Add(card, r, r.Name, label: raceTable?.Get(id, "Label"));
            grid.AddChild(card);
        }
        _raceCards.Apply();
        if (m.Races.TryGetValue(_n.Race, out var sel)) ShowRace(sel);
    }

    void ShowRace(ChargenEntry r)
    {
        var m = _model!;
        int fav = r.Int("favored", -1);
        SetDescription(r.Name, r.Description + "\n\n" + UiLanguage.F("Ability points: {0}", r.Int("budget")) + "\n" + (fav >= 0 ? UiLanguage.F("Favoured class: {0}", m.ClassName(fav)) : UiLanguage.T("Favoured class: any")));
    }

    public void SetRace(int race)
    {
        if (_n.Race != race)
        {
            _n.Race = race;
            _n.PortraitId = -1;
            _n.Portrait = "";
            _n.BodyParts[0] = 1;
            _n.Wings = _n.Tail = 0;
            RaceLooks();
            _n.Level = new LevelChoice { Class = _n.Level.Class, Package = _n.Level.Package };
        }
        if (_model!.Races.TryGetValue(race, out var r)) ShowRace(r);
        Render();
    }

    /// <summary>
    /// Templates taken at birth (request 332 point 1): the inherited ones this race may take, what each gives and its
    /// level adjustment. Optional — a character with none is the ordinary one the game has always made.
    /// </summary>
    void RenderTemplate()
    {
        var m = _model!;
        var (scroll, grid) = WizardFrame.CardGrid(1);
        var column = Ui.VBox(8);
        column.SizeFlagsVertical = SizeFlags.ExpandFill;
        var intro = Ui.Text("A template is what the character was born as or made into. It gives supernatural effects and feats, and its level adjustment counts toward your effective level, so the same experience buys fewer class levels. Leave them all off for an ordinary character.", Ui.TextStyle.Caption, Palette.AccentBright);
        intro.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        intro.CustomMinimumSize = new Vector2(0, 0);
        column.AddChild(intro);
        column.AddChild(scroll);
        _f.Content.AddChild(column);
        string race = RaceLabelOf(_n.Race);
        foreach (var t in m.Templates.OrderBy(t => t.LA).ThenBy(t => t.Name))
        {
            bool fits = t.Races.Length == 0 || t.Races.Any(x => string.Equals(x, race, StringComparison.OrdinalIgnoreCase));
            bool chosen = _n.Templates.Contains(t.Label, StringComparer.OrdinalIgnoreCase);
            bool clashes = !chosen && _n.Templates.Any(p => t.Excludes.Contains(p, StringComparer.OrdinalIgnoreCase));
            var card = SelectCard.Create(t.Name, t.LA > 0 ? UiLanguage.F("Level adjustment +{0}", t.LA) : UiLanguage.T("No level adjustment"), PackIcons.Template(TemplateIconCode(t.Label), 80), 40);
            card.Trailing.AddChild(Chip.Create(t.LA > 0 ? $"LA +{t.LA}" : UiLanguage.T("LA 0"), t.LA > 0 ? Palette.AccentBright : Palette.TextSecondary, solid: t.LA > 0));
            card.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            card.CustomMinimumSize = new Vector2(0, 92);
            var chips = Ui.HBox(6);
            chips.MouseFilter = MouseFilterEnum.Ignore;
            if (!fits) chips.AddChild(Chip.Create(UiLanguage.T("Not for this race"), Palette.Danger));
            else if (clashes) chips.AddChild(Chip.Create(UiLanguage.T("Conflicts with a template you took"), Palette.Danger));
            else if (chosen) chips.AddChild(Chip.Create(UiLanguage.T("Taken"), Palette.Success));
            if (chips.GetChildCount() > 0)
            {
                card.Body.AddChild(new Control { CustomMinimumSize = new Vector2(0, 4), MouseFilter = MouseFilterEnum.Ignore });
                card.Body.AddChild(chips);
            }
            card.Selected = chosen;
            if (!fits || clashes) card.Modulate = new Color(1, 1, 1, 0.5f);
            string label = t.Label;
            card.Pressed += () => { ToggleTemplate(label); Render(); };
            card.DoubleClicked += () => { ToggleTemplate(label); Go(+1); };
            grid.AddChild(card);
            if (chosen) ShowTemplate(t);
        }
    }

    void ShowTemplate(ChargenModel.TemplateEntry t) =>
        SetDescription(t.Name, (t.Description.Length > 0 ? t.Description : UiLanguage.T("No description written for this template."))
            + (t.LA > 0 ? "\n\n" + UiLanguage.F("Level adjustment +{0}: experience you gain later is counted at your effective character level.", t.LA) : ""));

    /// <summary>The icon code (PackIcons.Template) of a template row label: its family, not the row (all half-dragons share one).</summary>
    static string TemplateIconCode(string label)
    {
        var l = label.ToLowerInvariant();
        foreach (var family in new[] { "halfcelestial", "halffiend", "halfdragon", "celestial", "fiendish", "lycan", "vampire" })
            if (l.StartsWith(family)) return family;
        return l;
    }

    /// <summary>The race's label in racialtypes.2da — the way fork_template.2da names the races a template allows.</summary>
    string RaceLabelOf(int race)
    {
        var table = Session.Content?.Resources.TwoDA("racialtypes");
        return table != null && race >= 0 && race < table.RowCount ? table.Get(race, "Label") : "";
    }

    /// <summary>
    /// Takes a template off, or puts it on. Whether the race may take it, and whether it clashes with one already taken,
    /// is the server's ruling: the character step shows both, and the build refuses one it can't have.
    /// </summary>
    public void ToggleTemplate(string label)
    {
        int at = _n.Templates.FindIndex(x => string.Equals(x, label, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) _n.Templates.RemoveAt(at);
        else _n.Templates.Add(label);
    }

    void RenderPortrait()
    {
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _f.Content.AddChild(scroll);
        WizardFrame.KeepScroll(scroll, _scrolls, $"portraits:{_n.Race}/{_n.Gender}");
        var grid = new HFlowContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 10);
        grid.AddThemeConstantOverride("v_separation", 10);
        scroll.AddChild(Ui.Pad(grid, 4, 4, 12, 4));
        ((MarginContainer)grid.GetParent()).SizeFlagsHorizontal = SizeFlags.ExpandFill;
        if (_portraits.Count == 0) grid.AddChild(Ui.Text("Loading portraits…", Ui.TextStyle.Secondary));
        foreach (var (id, resref) in _portraits)
        {
            var tex = ChargenModel.Portrait(Session.Content, resref, "l"); // 128x200, drawn smaller: sharp even at high UI scales
            if (tex == null) continue; // listed in portraits.2da but not installed
            int pid = id;
            grid.AddChild(PortraitButton(tex, resref, _n.PortraitId == id, () => SetPortrait(pid)));
        }
        if (_model!.CustomPortraits && _portraits.Count > 0) AddCustomPortraits(scroll);
        if (_model!.CustomPortraits)
        {
            var row = Ui.HBox(10);
            row.AddChild(Ui.Text("Custom portrait", Ui.TextStyle.Small));
            var edit = new LineEdit { Text = _n.PortraitId < 0 ? _n.Portrait : "", PlaceholderText = "po_...", CustomMinimumSize = new Vector2(220, 0), MaxLength = 16 };
            edit.TextSubmitted += t => { _n.PortraitId = -1; _n.Portrait = t.Trim().ToLowerInvariant(); Render(); };
            row.AddChild(edit);
            row.AddChild(Ui.Text("Press Enter to use it", Ui.TextStyle.Caption));
            _f.Content.AddChild(row);
        }
        SetDescription("Portrait", "The picture other players see for your character, in the party list, on the character sheet and in conversations.");
    }

    Button PortraitButton(Texture2D tex, string tip, bool on, Action pick)
    {
        var b = new Button { CustomMinimumSize = new Vector2(82, 108), ToggleMode = true, ButtonPressed = on, FocusMode = FocusModeEnum.None, TooltipText = tip, MouseDefaultCursorShape = CursorShape.PointingHand };
        var normal = Styles.Box(Palette.Bg0, Palette.RadiusSmall, Palette.Line, 1, 3);
        var hover = Styles.Box(Palette.Bg0, Palette.RadiusSmall, Palette.AccentDim, 1, 3);
        var sel = Styles.Box(Palette.Bg0, Palette.RadiusSmall, Palette.AccentBright, 2, 3);
        sel.ShadowColor = Palette.AccentGlow;
        sel.ShadowSize = 10;
        b.AddThemeStyleboxOverride("normal", on ? sel : normal);
        b.AddThemeStyleboxOverride("hover", on ? sel : hover);
        b.AddThemeStyleboxOverride("pressed", sel);
        b.AddThemeStyleboxOverride("hover_pressed", sel);
        b.AddChild(new TextureRect { Texture = tex, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered, AnchorRight = 1, AnchorBottom = 1, OffsetLeft = 3, OffsetTop = 3, OffsetRight = -3, OffsetBottom = -3, MouseFilter = MouseFilterEnum.Ignore });
        b.Pressed += pick;
        return b;
    }

    /// <summary>How many Workshop and custom portraits are shown before "Show more", and the name filter.</summary>
    int _customShown = CustomPage;
    string _customFilter = "";
    const int CustomPage = 120;

    /// <summary>
    /// Under the race's portraits: those in the user's portraits folder and the subscribed Workshop items'
    /// portraits folders, with a name filter and a page at a time (a Workshop pack can hold over a thousand).
    /// </summary>
    void AddCustomPortraits(ScrollContainer scroll)
    {
        var listed = _portraits.Select(p => p.ResRef).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = ChargenModel.CustomPortraitFiles(Session.Content).Where(r => !listed.Contains(r)).ToList();
        if (all.Count == 0) return;
        var box = (Container)scroll.GetChild(0);
        var grid0 = box.GetChild(0);
        var col = Ui.VBox(8);
        col.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        box.RemoveChild(grid0);
        box.AddChild(col);
        col.AddChild(grid0);
        col.AddChild(Ui.Section("Workshop and custom portraits"));
        var bar = Ui.HBox(10);
        var filter = new LineEdit { Text = _customFilter, PlaceholderText = UiLanguage.T("Filter by name"), CustomMinimumSize = new Vector2(220, 0), ClearButtonEnabled = true };
        filter.TextSubmitted += t => { _customFilter = t.Trim().ToLowerInvariant(); _customShown = CustomPage; Render(); };
        bar.AddChild(filter);
        var hits = _customFilter.Length == 0 ? all : all.Where(r => r.Contains(_customFilter, StringComparison.Ordinal)).ToList();
        bar.AddChild(Ui.Text(UiLanguage.F("{0} found (press Enter to filter)", hits.Count), Ui.TextStyle.Caption, Palette.TextMuted));
        col.AddChild(bar);
        var grid = new HFlowContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 10);
        grid.AddThemeConstantOverride("v_separation", 10);
        col.AddChild(grid);
        foreach (var resref in hits.Take(_customShown))
        {
            var tex = ChargenModel.Portrait(Session.Content, resref, "l");
            if (tex == null) continue;
            var r = resref;
            grid.AddChild(PortraitButton(tex, resref, _n.PortraitId < 0 && _n.Portrait == resref, () => { _n.PortraitId = -1; _n.Portrait = r; Render(); }));
        }
        if (hits.Count > _customShown)
        {
            var more = Ui.Button(UiLanguage.F("Show more ({0} left)", hits.Count - _customShown));
            more.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
            more.Pressed += () => { _customShown += CustomPage; Render(); };
            col.AddChild(more);
        }
    }

    /// <summary>For screenshots: picks the first Workshop or custom portrait and scrolls the portrait list to it.</summary>
    public bool ShowCustomPortraits()
    {
        var listed = _portraits.Select(p => p.ResRef).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ChargenModel.CustomPortraitFiles(Session.Content).FirstOrDefault(r => !listed.Contains(r)) is not { } first) return false;
        _n.PortraitId = -1;
        _n.Portrait = first;
        _scrolls[$"portraits:{_n.Race}/{_n.Gender}"] = 1_000_000; // the bar stops at its end
        Render();
        return true;
    }

    public void SetPortrait(int id)
    {
        _n.PortraitId = id;
        _n.Portrait = "";
        Render();
    }

    public IReadOnlyList<(int Id, string ResRef)> Portraits => _portraits;

    readonly ClassCards _classCards = new(), _raceCards = new();

    enum ClassTab { All, Base, Prestige, Restored }

    ClassTab _classTab = ClassTab.Base;
    /// <summary>The race list shows only the races tagged as restored to their book.</summary>
    bool _restoredRacesOnly;

    /// <summary>For screenshots: the race list and class list on their "refined" tabs (true) or back on all races and base classes.</summary>
    public void ShowRefined(bool on)
    {
        _restoredRacesOnly = on;
        _classTab = on ? ClassTab.Restored : ClassTab.Base;
        Render();
    }

    /// <summary>Where the portrait and package lists were scrolled to, for the redraw after a pick.</summary>
    readonly Dictionary<string, int> _scrolls = new();

    /// <summary>The starred classes, each a way back to its description (or, for a base class, a pick); null without any.</summary>
    Control? FavoriteBar()
    {
        var starred = Settings.Current.Interface.FavoriteClasses.Where(_model!.Classes.ContainsKey).Select(id => _model.Classes[id]).ToList();
        if (starred.Count == 0) return null;
        var row = new HFlowContainer();
        row.AddThemeConstantOverride("h_separation", 6);
        row.AddThemeConstantOverride("v_separation", 4);
        row.AddChild(Ui.Text(UiLanguage.F("Starred {0}/{1}", starred.Count, Preferences.InterfaceSettings.MaxFavoriteClasses), Ui.TextStyle.Caption, Palette.TextMuted));
        if (starred.Any(c => c.Bool("prestige")))
        {
            var all = Ui.Button(UiLanguage.T("Their requirements"), () => Session.Request("chargen-class-prereqs", new { classes = starred.Select(c => c.Id).ToArray() }), "GhostButton");
            all.FocusMode = FocusModeEnum.None;
            all.TooltipText = UiLanguage.T("What the starred prestige classes ask for, one by one and all together.");
            row.AddChild(all);
        }
        foreach (var c in starred)
        {
            var entry = c;
            var b = Ui.Button("★ " + c.Name, () =>
            {
                bool prestige = entry.Bool("prestige");
                var tabOf = prestige ? ClassTab.Prestige : ClassTab.Base;
                if (_classTab != tabOf) { _classTab = tabOf; _classCards.ScrollToTop(); Render(); }
                if (prestige) ShowPrestige(entry); else SetClass(entry.Id);
            }, "GhostButton");
            b.FocusMode = FocusModeEnum.None;
            b.TooltipText = UiLanguage.T("Show this class.");
            row.AddChild(b);
        }
        return row;
    }

    Button FavoriteStar(int id)
    {
        var starred = Settings.Current.Interface.FavoriteClasses;
        bool on = starred.Contains(id), full = !on && starred.Count >= Preferences.InterfaceSettings.MaxFavoriteClasses;
        var b = Ui.Button(on ? "★" : "☆", () =>
        {
            Settings.Update(s =>
            {
                var list = s.Interface.FavoriteClasses;
                if (!list.Remove(id) && list.Count < Preferences.InterfaceSettings.MaxFavoriteClasses) list.Add(id);
            });
            if (_step == Step.Class) Render();
        }, "GhostButton");
        b.CustomMinimumSize = new Vector2(28, 0);
        b.FocusMode = FocusModeEnum.None;
        b.Disabled = full;
        b.TooltipText = UiLanguage.T(full ? "All the stars are used: take one away first." : on ? "Take the star away." : "Star this class: starred classes stay at the top.");
        return b;
    }

    PopupPanel? _requirements;

    void ShowRequirements(string json)
    {
        if (_model == null) return;
        using var doc = JsonDocument.Parse(json);
        _requirements?.QueueFree();
        var popup = _requirements = new PopupPanel();
        AddChild(popup);
        var column = Ui.VBox(8);
        popup.AddChild(Ui.Pad(column, 16, 14, 16, 14));
        column.AddChild(Ui.Text(UiLanguage.T("What the starred classes ask for"), Ui.TextStyle.Title));
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(480, 380), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        column.AddChild(scroll);
        var list = Ui.VBox(4);
        list.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scroll.AddChild(list);
        void Line(string text, Color? color = null)
        {
            var line = Ui.Text("· " + text, Ui.TextStyle.Small, color);
            line.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            line.CustomMinimumSize = new Vector2(440, 0);
            list.AddChild(line);
        }
        // All together: of what several classes ask for, the most.
        var most = new Dictionary<(string, string), (int Value, string Text)>();
        int classes = 0;
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (!e.GetProperty("class").TryGetInt32(out int id) || !_model.Classes.TryGetValue(id, out var entry) || !entry.Bool("prestige")) continue;
            classes++;
            list.AddChild(Ui.Text(entry.Name, Ui.TextStyle.Strong, Palette.AccentBright));
            bool chinese = ClassReasonText.HasChinese(entry.Name), any = false;
            foreach (var r in e.GetProperty("reqs").EnumerateArray())
            {
                any = true;
                string kind = r.GetProperty("kind").GetString() ?? "", text = r.GetProperty("text").GetString() ?? "";
                int value = r.GetProperty("value").GetInt32();
                if (chinese) text = ClassReasonText.Chinese(text);
                Line(text);
                var key = (kind, r.GetProperty("key").GetString() ?? "");
                if (kind != "script" && (!most.TryGetValue(key, out var known) || value > known.Value)) most[key] = (value, text);
            }
            // The book's own words, which name the scripted conditions too.
            foreach (var text in Prerequisites(entry.Description)) { any = true; Line(text, Palette.TextMuted); }
            if (!any) Line(UiLanguage.T("No requirements."));
        }
        if (classes > 1 && most.Count > 0)
        {
            list.AddChild(new Divider { Color = Palette.AccentDim, CustomMinimumSize = new Vector2(0, 1) });
            list.AddChild(Ui.Text(UiLanguage.F("All {0} classes together", classes), Ui.TextStyle.Strong, Palette.AccentBright));
            foreach (var (_, text) in most.Values) Line(text);
        }
        column.AddChild(Ui.Button(UiLanguage.T("Close"), () => popup.Hide(), "GhostButton"));
        popup.PopupCentered();
    }

    /// <summary>The lines under a class description's "Prerequisites:" heading, up to the next blank line.</summary>
    static IEnumerable<string> Prerequisites(string description)
    {
        bool inside = false;
        foreach (var raw in description.Split('\n'))
        {
            string line = raw.Trim();
            if (!inside) inside = line.TrimEnd(':', '：') is "先决条件" or "前置条件" or "Prerequisites" or "Requirements" && line.Length > 0 && line[^1] is ':' or '：';
            else if (line.Length == 0) yield break;
            else yield return line;
        }
    }

    void ShowPrestige(ChargenEntry entry) =>
        SetDescription(entry.Name, UiLanguage.T("Prestige class: take it by levelling up once you meet the requirements.") + "\n\n" + entry.Description, entry.Icon);

    void RenderClass()
    {
        var m = _model!;
        var (scroll, grid) = WizardFrame.CardGrid(2);
        var column = Ui.VBox(8);
        column.SizeFlagsVertical = SizeFlags.ExpandFill;
        // Tabs: every class, the classes to start with, and the prestige classes (not takeable at level 1, listed so a new player can see what the game offers).
        var tabs = Ui.HBox(6);
        var group = new ButtonGroup();
        foreach (var (text, which) in new[] { ("All classes", ClassTab.All), ("Base classes", ClassTab.Base), ("Prestige classes", ClassTab.Prestige), ("Refined classes", ClassTab.Restored) })
        {
            var tab = new Button { Text = text, ToggleMode = true, ButtonGroup = group, ButtonPressed = _classTab == which, FocusMode = FocusModeEnum.None, Name = $"{which}Tab" };
            tab.Pressed += () => { if (_classTab != which) { _classTab = which; _classCards.ScrollToTop(); Render(); } };
            tabs.AddChild(tab);
        }
        // The class planner (H line): lay out the levels ahead from this character and see when a prestige class opens.
        tabs.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });
        var planner = Ui.Button("Plan levels", () => ClassPlannerWindow.Show(this, Session, _n, _model));
        planner.Name = "PlannerButton";
        planner.TooltipText = "Plan the levels ahead: which classes to take and when each prestige class opens.";
        tabs.AddChild(planner);
        column.AddChild(tabs);
        if (FavoriteBar() is { } favorites) column.AddChild(favorites);
        if (ComponentPouchSwitch.Available && _n.Level.Class >= 0 && m.Classes.TryGetValue(_n.Level.Class, out var picked) && picked.Bool("casting"))
        {
            var pouchRow = Ui.HBox(8);
            var pouch = new CheckBox { Text = UiLanguage.T(ComponentPouchSwitch.Question), ButtonPressed = ComponentPouchSwitch.On, FocusMode = FocusModeEnum.None, Name = "ComponentPouchSwitch" };
            pouch.Toggled += on => ComponentPouchSwitch.Set(on);
            pouchRow.AddChild(pouch);
            pouchRow.AddChild(Ui.Ghost("Explain", () => SetDescription(ComponentPouchSwitch.Title, UiLanguage.T(ComponentPouchSwitch.Explanation))));
            column.AddChild(pouchRow);
        }
        if (_classTab == ClassTab.Restored) column.AddChild(Ui.Text("Classes we have implemented to the 3.5 book: gold tag \"Fully restored\" has every rule, \"Mostly restored\" most of them.", Ui.TextStyle.Caption, Palette.AccentBright));
        if (_classTab != ClassTab.Base) column.AddChild(Ui.Text("Prestige classes can't be taken at level 1. Browse them here; you pick one when levelling up, once you meet its requirements.", Ui.TextStyle.Caption, Palette.TextMuted));
        column.AddChild(_classCards.Header(canHide: false, filters: true, kindChips: false));
        column.AddChild(scroll);
        _classCards.KeepScroll(scroll);
        _f.Content.AddChild(column);
        foreach (var c in m.Classes.Values.Where(c => c.Bool("player") && _classTab switch
            {
                ClassTab.All => true,
                ClassTab.Restored => c.Int("restored") > 0,
                _ => c.Bool("prestige") == (_classTab == ClassTab.Prestige),
            }).OrderBy(c => _classTab == ClassTab.Restored ? -c.Int("restored") : 0).ThenBy(c => c.Name))
        {
            var card = SelectCard.Create(c.Name, UiLanguage.F("d{0} hit die  ·  {1} + INT skill points", c.Int("hitDie"), c.Int("skillPoints")), ChargenModel.Icon(Session.Content, c.Icon), 38);
            card.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            if (Chip.Restored(c.Int("restored")) is { } restoredTag) card.Trailing.AddChild(restoredTag);
            if (c.Bool("caster")) card.Trailing.AddChild(Chip.Create("Spells", Palette.Magic));
            card.Trailing.AddChild(FavoriteStar(c.Id));
            if (m.Races.GetValueOrDefault(_n.Race)?.Int("favored", -1) == c.Id) card.Trailing.AddChild(Chip.Create("Favoured", Palette.Accent, tooltip: "Your race's favoured class: no multiclass experience penalty"));
            card.Selected = c.Id == _n.Level.Class;
            int id = c.Id;
            if (c.Bool("prestige"))
            {
                // Browsing only: shows the class's description without choosing it.
                card.Disabled = true;
                card.Trailing.AddChild(Chip.Create("Prestige", Palette.Plot));
                var entry = c;
                card.Pressed += () => ShowPrestige(entry);
            }
            else
            {
                card.Pressed += () => SetClass(id);
                card.DoubleClicked += () => { SetClass(id); Go(+1); };
            }
            _classCards.Add(card, c, c.Name);
            grid.AddChild(card);
        }
        _classCards.Apply();
        if (_classTab is ClassTab.All or ClassTab.Base && m.Classes.TryGetValue(_n.Level.Class, out var sel)) ShowClass(sel);
    }

    void ShowClass(ChargenEntry c)
    {
        var m = _model!;
        var allowed = c.Bools("alignments");
        string align = allowed.All(x => x) ? UiLanguage.T("any") : string.Join(", ", m.Alignments.Where((a, i) => i < allowed.Length && allowed[i]).Select(a => UiLanguage.T(a.Name)));
        SetDescription(c.Name, UiLanguage.F("Hit die: d{0}\nSkill points: {1} + INT per level\nAlignment: {2}", c.Int("hitDie"), c.Int("skillPoints"), align) + "\n\n" + c.Description, c.Icon);
    }

    /// <summary>Fills creation in from a build file; the server judges it like picks made by hand.</summary>
    void ApplyBuild(ImportedBuild build)
    {
        if (_model == null) return;
        int cls = build.Choice.Class;
        if (_model.Classes.GetValueOrDefault(cls) is not { } entry || !entry.Bool("player") || entry.Bool("prestige"))
        {
            BuildFileUi.Tell(this, "Import build", UiLanguage.F("{0} can't be taken at first level.", NwnText.Strip(_model.ClassName(cls))));
            return;
        }
        var notes = new List<string>();
        SetClass(cls);
        var choice = build.Choice;
        if (choice.Package < 0) choice.Package = _n.Level.Package;
        choice.Ability = -1; // no score rises at first level
        _n.Level = choice;
        if (build.Abilities is { } scores) _n.Abilities = (int[])scores.Clone();
        if (build.LawChaos >= 0)
        {
            var allowed = entry.Bools("alignments");
            int i = _model.Alignments.FindIndex(a => a.LawChaos == build.LawChaos && a.GoodEvil == build.GoodEvil);
            if (i >= 0 && i < allowed.Length && allowed[i]) (_n.LawChaos, _n.GoodEvil) = (build.LawChaos, build.GoodEvil);
        }
        if (build.Race >= 0 && build.Race != _n.Race && _model.Races.GetValueOrDefault(build.Race) is { } race)
            notes.Add(UiLanguage.F("The file was made for another race ({0}); your race is unchanged.", NwnText.Strip(race.Name)));
        Validate();
        Render();
        BuildFileUi.Report(this, build, notes);
    }

    public void SetClass(int cls)
    {
        var m = _model!;
        if (_n.Level.Class != cls)
        {
            int pkg = m.Classes.TryGetValue(cls, out var c) ? c.Int("defaultPackage", -1) : -1;
            _n.Level = new LevelChoice { Class = cls, Package = pkg };
            // Keep the alignment legal for the class.
            var allowed = m.Classes.GetValueOrDefault(cls)?.Bools("alignments") ?? Array.Empty<bool>();
            int current = m.Alignments.FindIndex(a => a.LawChaos == _n.LawChaos && a.GoodEvil == _n.GoodEvil);
            if (current < 0 || current >= allowed.Length || !allowed[current])
            {
                int first = Array.IndexOf(allowed, true);
                if (first >= 0) { _n.LawChaos = m.Alignments[first].LawChaos; _n.GoodEvil = m.Alignments[first].GoodEvil; }
            }
        }
        if (m.Classes.TryGetValue(cls, out var e)) ShowClass(e);
        Validate();
        Render();
    }

    static readonly Dictionary<string, string> AlignmentBlurbs = new()
    {
        ["Lawful Good"] = "Honour and compassion", ["Neutral Good"] = "Kindness above rules", ["Chaotic Good"] = "Freedom and goodwill",
        ["Lawful Neutral"] = "Order and tradition", ["True Neutral"] = "Balance in all things", ["Chaotic Neutral"] = "Following one's whims",
        ["Lawful Evil"] = "Tyranny with a code", ["Neutral Evil"] = "Selfish and ruthless", ["Chaotic Evil"] = "Cruelty and destruction",
    };

    void RenderAlignment()
    {
        var m = _model!;
        var grid = new GridContainer { Columns = 3, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 10);
        grid.AddThemeConstantOverride("v_separation", 10);
        _f.Content.AddChild(grid);
        var cls = m.Classes.GetValueOrDefault(_n.Level.Class);
        var allowed = cls?.Bools("alignments") ?? Array.Empty<bool>();
        for (int i = 0; i < m.Alignments.Count; i++)
        {
            var (lc, ge, name) = m.Alignments[i];
            var card = SelectCard.Create(name, AlignmentBlurbs.GetValueOrDefault(name, ""), vertical: true, pad: 16);
            card.CustomMinimumSize = new Vector2(0, 96);
            card.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            card.Selected = _n.LawChaos == lc && _n.GoodEvil == ge;
            bool ok = i >= allowed.Length || allowed[i];
            card.Disabled = !ok;
            if (!ok) card.Tooltip = () => Tip.Card(name, "Not allowed", footer: UiLanguage.F("{0} characters can't be {1}.", cls?.Name ?? "", UiLanguage.T(name)), width: 240);
            else card.Pressed += () => SetAlignment(lc, ge);
            grid.AddChild(card);
        }
        SetDescription("Alignment", "Lawful characters respect order and tradition; chaotic ones value freedom. Good characters protect others; evil ones harm them for gain. Neutral characters keep to the middle.\n\nSome classes need a particular alignment: paladins are lawful good, monks lawful, druids neutral on at least one axis, and bards and barbarians can't be lawful.");
    }

    public void SetAlignment(int lc, int ge)
    {
        _n.LawChaos = lc;
        _n.GoodEvil = ge;
        Validate();
        Render();
    }

    static readonly string[] AbilityBlurbs =
    {
        "Melee attacks and damage, carrying", "Armour class, ranged attacks, Reflex", "Hit points, Fortitude",
        "Skill points, wizard spells", "Will, divine spells, Spot and Listen", "Social skills, sorcerer and bard spells",
    };

    /// <summary>掷 6 组 4d6 去最低（3.5 标准），从高到低摆进池子。</summary>
    void RollAbilities()
    {
        _rollPool.Clear();
        Array.Clear(_rollAssigned);
        var rng = Random.Shared;
        var vals = new int[6];
        for (int i = 0; i < 6; i++)
        {
            int a = rng.Next(1, 7), b = rng.Next(1, 7), c = rng.Next(1, 7), d = rng.Next(1, 7);
            vals[i] = a + b + c + d - Math.Min(Math.Min(a, b), Math.Min(c, d));
        }
        _rollPool.AddRange(vals.OrderByDescending(v => v));
        SyncRoll();
    }

    /// <summary>把掷骰结果同步成角色数值（未分配的先按最低值占位）。</summary>
    void SyncRoll()
    {
        var m = _model!;
        for (int i = 0; i < 6; i++) _n.Abilities[i] = _rollAssigned[i] > 0 ? _rollAssigned[i] : m.AbilityMin;
        ResetLevelPicks();
        Validate();
    }

    void AssignRoll(int ability)
    {
        if (!_rollMode) return;
        if (_rollAssigned[ability] > 0)
        {
            _rollPool.Add(_rollAssigned[ability]);
            _rollAssigned[ability] = 0;
            _rollPool.Sort((x, y) => y.CompareTo(x));
        }
        else if (_rollPool.Count > 0)
        {
            _rollAssigned[ability] = _rollPool[0];
            _rollPool.RemoveAt(0);
        }
        SyncRoll();
        Render();
    }

    /// <summary>属性点预算：种族的 budget（NWN 默认 30）或 28 / 32 档；掷骰模式不看预算。</summary>
    public static int BudgetFor(ChargenModel m, int race)
    {
        int baseBudget = m.Races.GetValueOrDefault(race)?.Int("budget", 30) ?? 30;
        return CharGenRule switch { 2 => 28, 3 => 32, _ => baseBudget };
    }

    void RenderAbilities()
    {
        var m = _model!;
        var race = m.Races.GetValueOrDefault(_n.Race);
        var adj = race?.Ints("adjust") ?? new int[6];
        int budget = BudgetFor(m, _n.Race);
        int spent = Enumerable.Range(0, 6).Sum(i => m.CostOf(_n.Abilities[i]));
        int left = budget - spent;

        bool roll = CharGenRule == 1;
        if (roll != _rollMode) { _ruleDirty = true; _rollMode = roll; }
        if (!_rollMode) _rollPool.Clear();
        if (_rollMode && (_rollPool.Count == 0 || _ruleDirty) && !RollReady) { _ruleDirty = false; RollAbilities(); }

        // 当前规则 + 掷骰池（规则本身在「选项 → 游戏玩法 → DND3R 规则集」里切换）
        var ruleRow = Ui.HBox(8);
        ruleRow.AddChild(Ui.Text(_rollMode ? UiLanguage.T("Ability rule: rolled (3.5)") : UiLanguage.F("Ability rule: point buy {0} points", BudgetFor(_model!, _n.Race)), Ui.TextStyle.Caption, Palette.TextSecondary));
        if (_rollMode)
        {
            ruleRow.AddChild(Ui.Ghost(UiLanguage.T("Reroll"), () => { RollAbilities(); Render(); }));
            foreach (int v in _rollPool.ToList())
            {
                int value = v;
                var chip = Ui.Button(value.ToString(), () =>
                {
                    int target = Array.FindIndex(_rollAssigned, x => x == 0);
                    if (target < 0) return;
                    _rollPool.Remove(value);
                    _rollAssigned[target] = value;
                    SyncRoll();
                    Render();
                });
                chip.TooltipText = UiLanguage.T("Put it on the first free ability (in Strength to Charisma order)");
                ruleRow.AddChild(chip);
            }
            // 末端：这 6 个掷骰值的合计（分配前后不变）
            ruleRow.AddChild(new VSeparator());
            int rolledTotal = _rollAssigned.Sum() + _rollPool.Sum();
            var totalLabel = Ui.Text(UiLanguage.F("Total {0}", rolledTotal), Ui.TextStyle.Caption, Palette.AccentBright);
            totalLabel.TooltipText = UiLanguage.T("Sum of the six rolls (the same before and after assigning)");
            ruleRow.AddChild(totalLabel);
            if (_rollPool.Count == 0) ruleRow.AddChild(Ui.Text(UiLanguage.T("All 6 values placed"), Ui.TextStyle.Caption, Palette.Success));
        }
        _f.Content.AddChild(ruleRow);

        // Points remaining.
        var top = new PanelContainer();
        top.AddThemeStyleboxOverride("panel", Styles.Box(Palette.Bg2, Palette.Radius, left == 0 ? Palette.Success with { A = 0.5f } : Palette.Line, 1, 16, 10));
        var tr = Ui.HBox(12);
        top.AddChild(tr);
        var tl = Ui.VBox(0);
        tl.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        tl.AddChild(Ui.Text(_rollMode ? "ROLLED SCORES" : "POINTS REMAINING", Ui.TextStyle.Caption, Palette.TextSecondary));
        tl.AddChild(Ui.Text(_rollMode
            ? UiLanguage.F("4d6 drop the lowest for each score ({0} rolls), assigned as you like; racial adjustments come on top.", 6)
            : UiLanguage.F("Scores start at {0} and go up to {1} before racial adjustments.", m.AbilityMin, m.AbilityMax), Ui.TextStyle.Small));
        tr.AddChild(tl);
        int shown = _rollMode ? _rollAssigned.Count(v => v == 0) : left;
        tr.AddChild(Ui.Text(shown.ToString(), Ui.TextStyle.Display,
            (_rollMode ? shown == 0 : left == 0) ? Palette.Success : left < 0 ? Palette.Danger : Palette.AccentBright, 34));
        var of = Ui.Text(_rollMode ? UiLanguage.T("/ 6 to place") : $"/ {budget}", Ui.TextStyle.Secondary);
        of.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        tr.AddChild(of);
        _f.Content.AddChild(top);

        var list = Ui.VBox(6);
        _f.Content.AddChild(list);
        for (int i = 0; i < 6; i++)
        {
            int a = i;
            var card = new TipPanel { MouseFilter = MouseFilterEnum.Stop };
            var normal = Styles.Box(Palette.Bg2, Palette.Radius, Palette.Line, 1, 14, 6);
            card.AddThemeStyleboxOverride("panel", normal);
            card.MouseEntered += () => card.AddThemeStyleboxOverride("panel", Styles.Box(Palette.Bg3, Palette.Radius, Palette.AccentDim, 1, 14, 6));
            card.MouseExited += () => card.AddThemeStyleboxOverride("panel", normal);
            var row = Ui.HBox(12);
            row.MouseFilter = MouseFilterEnum.Ignore;
            card.AddChild(row);
            var names = Ui.VBox(0);
            names.MouseFilter = MouseFilterEnum.Ignore;
            names.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            names.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            names.AddChild(Ui.Text(ChargenModel.AbilityNames[i], Ui.TextStyle.Strong));
            names.AddChild(Ui.Text(AbilityBlurbs[i], Ui.TextStyle.Caption));
            row.AddChild(names);
            int nextCost = m.CostOf(_n.Abilities[i] + 1) - m.CostOf(_n.Abilities[i]);
            bool unassigned = _rollMode && _rollAssigned[i] == 0;
            var minus = RoundButton("−", _rollMode ? unassigned : _n.Abilities[i] <= m.AbilityMin,
                () => { if (_rollMode) AssignRoll(a); else SetAbility(a, _n.Abilities[a] - 1); },
                _rollMode ? UiLanguage.T("Return this roll to the pool") : "Lower");
            row.AddChild(minus);
            var bas = Ui.Text(unassigned ? "—" : _n.Abilities[i].ToString(), Ui.TextStyle.Display,
                unassigned ? Palette.TextMuted : Palette.Text, 26);
            bas.HorizontalAlignment = HorizontalAlignment.Center;
            bas.CustomMinimumSize = new Vector2(44, 0);
            row.AddChild(bas);
            var plus = RoundButton("+", _rollMode ? _rollAssigned[i] > 0 || _rollPool.Count == 0
                    : _n.Abilities[i] >= m.AbilityMax || spent + nextCost > budget,
                () => { if (_rollMode) AssignRoll(a); else SetAbility(a, _n.Abilities[a] + 1); },
                _rollMode ? UiLanguage.T("Put the highest value in the pool on this ability") : _n.Abilities[i] >= m.AbilityMax ? "At the maximum" : UiLanguage.F("Raise (costs {0} points)", nextCost));
            row.AddChild(plus);
            var racial = Ui.HBox(0);
            racial.CustomMinimumSize = new Vector2(64, 0);
            racial.Alignment = BoxContainer.AlignmentMode.Center;
            if (adj.Length > i && adj[i] != 0) racial.AddChild(Chip.Create(UiLanguage.F("{0} race", ChargenModel.Signed(adj[i])), adj[i] > 0 ? Palette.Success : Palette.Danger));
            row.AddChild(racial);
            int score = _n.Abilities[i] + (adj.Length > i ? adj[i] : 0);
            var arrow = Ui.Text("→", Ui.TextStyle.Secondary, Palette.TextMuted);
            arrow.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            row.AddChild(arrow);
            var total = Ui.Text(unassigned ? "—" : score.ToString(), Ui.TextStyle.Display,
                unassigned ? Palette.TextMuted : Palette.AccentBright, 26);
            total.HorizontalAlignment = HorizontalAlignment.Center;
            total.CustomMinimumSize = new Vector2(44, 0);
            row.AddChild(total);
            int mod = ChargenModel.Modifier(score);
            var modBox = Ui.HBox(0);
            modBox.CustomMinimumSize = new Vector2(44, 0);
            modBox.Alignment = BoxContainer.AlignmentMode.Center;
            modBox.AddChild(Chip.Create(ChargenModel.Signed(mod), mod > 0 ? Palette.Accent : mod < 0 ? Palette.Danger : Palette.TextSecondary, fontSize: 13));
            row.AddChild(modBox);
            list.AddChild(card);
        }
        SetDescription("Ability scores", "Strength: melee attack and damage, carrying.\nDexterity: armour class, ranged attacks, reflexes.\nConstitution: hit points, fortitude.\nIntelligence: skill points, wizard spells.\nWisdom: will, cleric and druid spells.\nCharisma: social skills, sorcerer and bard spells.\n\nYour class's important abilities are listed in its description. Recommended picks the scores your class suggests.");
    }

    static Button RoundButton(string text, bool disabled, Action pressed, string tooltip)
    {
        var b = new Button { Text = text, Disabled = disabled, CustomMinimumSize = new Vector2(34, 34), FocusMode = FocusModeEnum.None, TooltipText = tooltip, SizeFlagsVertical = SizeFlags.ShrinkCenter, MouseDefaultCursorShape = CursorShape.PointingHand };
        b.AddThemeStyleboxOverride("normal", Styles.Box(new Color(0, 0, 0, 0.3f), 17, Palette.LineStrong, 1, 0, 0));
        b.AddThemeStyleboxOverride("hover", Styles.Box(Palette.Bg4, 17, Palette.Accent, 1, 0, 0));
        b.AddThemeStyleboxOverride("pressed", Styles.Box(Palette.AccentDim, 17, Palette.Accent, 1, 0, 0));
        b.AddThemeStyleboxOverride("disabled", Styles.Box(Colors.Transparent, 17, Palette.Line, 1, 0, 0));
        b.AddThemeFontOverride("font", Fonts.UiBold);
        b.AddThemeFontSizeOverride("font_size", Palette.Scaled(18));
        b.Pressed += pressed;
        return b;
    }

    public void SetAbility(int a, int score)
    {
        var m = _model!;
        _n.Abilities[a] = Math.Clamp(score, m.AbilityMin, m.AbilityMax);
        ResetLevelPicks();
        Validate();
        Render();
    }

    public void SetAbilities(int[] scores)
    {
        _n.Abilities = (int[])scores.Clone();
        ResetLevelPicks();
        Validate();
        Render();
    }

    /// <summary>The class's suggested scores (classes.2da), lowered until they fit the point budget.</summary>
    public void RecommendAbilities()
    {
        var m = _model!;
        var c = m.Classes.GetValueOrDefault(_n.Level.Class);
        var rec = c?.Ints("recommended") is { Length: 6 } r ? r : Enumerable.Repeat(10, 6).ToArray();
        var scores = rec.Select(v => Math.Clamp(v, m.AbilityMin, m.AbilityMax)).ToArray();
        int budget = BudgetFor(m, _n.Race);
        while (scores.Sum(m.CostOf) > budget)
        {
            int hi = Array.IndexOf(scores, scores.Max());
            scores[hi]--;
        }
        // Spend what's left on the scores the class suggests highest.
        foreach (int i in Enumerable.Range(0, 6).OrderByDescending(i => rec[i]))
            while (scores[i] < m.AbilityMax && scores.Select((v, k) => k == i ? v + 1 : v).Sum(m.CostOf) <= budget && scores[i] < rec[i] + 2) scores[i]++;
        SetAbilities(scores);
    }

    void ResetLevelPicks()
    {
        _n.Level.Skills.Clear();
        _n.Level.Feats.Clear();
        _n.Level.Spells.Clear();
    }

    void RenderPackage()
    {
        var m = _model!;
        var (scroll, grid) = WizardFrame.CardGrid(1, 8);
        _f.Content.AddChild(scroll);
        WizardFrame.KeepScroll(scroll, _scrolls, $"package:{_n.Level.Class}");
        var ids = m.Packages.Values.Where(p => p.Int("class", -1) == _n.Level.Class).OrderBy(p => p.Id).ToList();
        foreach (var p in ids)
        {
            var desc = NwnText.Strip(p.Description).Replace('\n', ' ').Trim();
            var card = SelectCard.Create(p.Name, Tip.Trim(desc, 120));
            card.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            if (card.SubtitleLabel != null) card.SubtitleLabel.CustomMinimumSize = new Vector2(380, 0);
            card.Selected = p.Id == _n.Level.Package;
            if (p.Id == m.Classes.GetValueOrDefault(_n.Level.Class)?.Int("defaultPackage", -1)) card.Trailing.AddChild(Chip.Create("Default", Palette.Accent));
            var pkg = p;
            card.Pressed += () => { _n.Level.Package = pkg.Id; SetDescription(pkg.Name, pkg.Description); Render(); };
            grid.AddChild(card);
        }
        var sel = ids.FirstOrDefault(p => p.Id == _n.Level.Package);
        if (sel != null) SetDescription(sel.Name, sel.Description);
    }

    // ------------------------------------------------------------------ appearance

    static readonly string[] ColorNames = { "Skin", "Hair", "Tattoo 1", "Tattoo 2" };
    static readonly string[] ColorPalettes = { "pal_skin01", "pal_hair01", "pal_tattoo01", "pal_tattoo01" };
    readonly Dictionary<string, List<int>> _headCache = new();

    /// <summary>Head numbers with models for the current race, gender and phenotype.</summary>
    List<int> Heads()
    {
        var content = Session.Content;
        if (content == null) return new List<int> { 1 };
        var looks = content.Resources.TwoDA("appearance");
        var race = looks.Get(AppearanceRow(), "RACE").ToLowerInvariant();
        string prefix = $"p{OpenWinter.Game.Rules.ForkRaceLooks.PartGender(looks, AppearanceRow(), _n.Gender)}{race}{_n.Phenotype}_head";
        string key = prefix + "/" + _n.Race + "/" + _n.Gender;
        if (_headCache.TryGetValue(key, out var cached)) return cached;
        var heads = content.Resources.All(ResType.Mdl).Select(k => k.ResRef.ToLowerInvariant())
            .Where(r => r.StartsWith(prefix) && int.TryParse(r[prefix.Length..], out _)).Select(r => int.Parse(r[prefix.Length..])).Distinct().OrderBy(x => x).ToList();
        if (heads.Count == 0) heads.Add(1);
        // Request 21: a race may keep some heads to itself (fork_race_heads.2da)
        heads = OpenWinter.Game.Rules.ForkRaceLooks.Heads(content.Resources.TwoDA(OpenWinter.Game.Rules.ForkRaceLooks.Table), _n.Race, _n.Gender, heads);
        return _headCache[key] = heads;
    }

    /// <summary>The race's starting head, colours, wings and tail (requests 21 and 320, fork_race_heads.2da), after a race or gender pick.</summary>
    void RaceLooks()
    {
        if (Session.Content is not { } content || _n.Race < 0) return;
        if (_n.BodyParts.Length == 0) _n.BodyParts = OpenWinter.Game.Progression.CharacterFactory.DefaultBodyParts();
        OpenWinter.Game.Rules.ForkRaceLooks.ApplyDefaults(content.Resources.TwoDA(OpenWinter.Game.Rules.ForkRaceLooks.Table),
            _n.Race, _n.Gender, Heads(), _n.BodyParts, _n.Colors, ref _n.Wings, ref _n.Tail);
    }

    int AppearanceRow() => _n.Appearance >= 0 ? _n.Appearance : _model?.Races.GetValueOrDefault(_n.Race)?.Int("appearance") ?? 6;

    Appearance PreviewAppearance() => new()
    {
        Type = AppearanceRow(), Gender = (byte)_n.Gender, Phenotype = (byte)_n.Phenotype,
        BodyParts = _n.BodyParts.Select(p => (ushort)p).ToArray(), Colors = _n.Colors.Select(c => (byte)c).ToArray(),
        Wings = _n.Wings, Tail = _n.Tail,
    };

    /// <summary>Shows the character as built so far on the side stage (rebuilt only when the look changed).</summary>
    void SyncPreview()
    {
        if (_stage == null || _model == null || _n.Race < 0) return;
        _stage.Preview.Content ??= Session.Content;
        var a = PreviewAppearance();
        string key = $"{a.Type}/{a.Gender}/{a.Phenotype}/{string.Join(",", a.BodyParts)}/{string.Join(",", a.Colors)}/{a.Wings}/{a.Tail}";
        if (key == _previewKey) return;
        _previewKey = key;
        _stage.Preview.Show(a);
    }

    void RenderAppearance()
    {
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _f.Content.AddChild(scroll);
        _appearanceScroll = scroll;
        _appearanceControls = Ui.VBox(12);
        _appearanceControls.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scroll.AddChild(Ui.Pad(_appearanceControls, 0, 0, 12, 0));
        ((MarginContainer)_appearanceControls.GetParent()).SizeFlagsHorizontal = SizeFlags.ExpandFill;
        BuildAppearanceControls();
        SetDescription("Appearance", "Choose your character's head, body type, colours and voice. Armour and clothing will cover most of the body in play.\n\nDrag the preview to turn the character.");
    }

    VBoxContainer? _appearanceControls;
    ScrollContainer? _appearanceScroll;
    ColourPicker? _colourPicker;
    int _colourChannel;

    void BuildAppearanceControls()
    {
        var m = _model!;
        var controls = _appearanceControls!;
        foreach (var c in controls.GetChildren()) { controls.RemoveChild(c); c.QueueFree(); }
        var group = Group(controls, "Head and body");
        // Two columns: head and body type, then wings and tail.
        var body = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("h_separation", 18);
        body.AddThemeConstantOverride("v_separation", 8);
        group.AddChild(body);
        var heads = Heads();
        body.AddChild(Stepper("Head", _n.BodyParts[0], heads, v => { _n.BodyParts[0] = v; Zoom(1); RefreshPreview(); }));
        if (m.Phenotypes.Count > 1)
        {
            var pheno = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Body type" };
            foreach (var p in m.Phenotypes.Values.OrderBy(p => p.Id)) { pheno.AddItem(p.Name, p.Id); if (p.Id == _n.Phenotype) pheno.Select(pheno.ItemCount - 1); }
            pheno.ItemSelected += i => { _n.Phenotype = pheno.GetItemId((int)i); _n.BodyParts[0] = Math.Max(1, _n.BodyParts[0]); Zoom(0); RefreshPreview(); };
            body.AddChild(Labeled("Body", pheno));
        }
        if (m.Wings > 1) body.AddChild(Stepper("Wings", _n.Wings, Enumerable.Range(0, Math.Min(m.Wings, 100)).ToList(), v => { _n.Wings = v; Zoom(0); RefreshPreview(); }));
        if (m.Tails > 1) body.AddChild(Stepper("Tail", _n.Tail, Enumerable.Range(0, Math.Min(m.Tails, 100)).ToList(), v => { _n.Tail = v; Zoom(0); RefreshPreview(); }));

        var colours = Group(controls, "Colours");
        _colourPicker = ColourPicker.Create(Session.Content, ColorNames, ColorPalettes, _n.Colors, ColourPicked, _colourChannel);
        _colourPicker.ChannelChanged = ch => { _colourChannel = ch; Zoom(ch == 1 ? 1 : 0); };
        colours.AddChild(_colourPicker);

        var voice = Group(controls, "Voice");
        var voices = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "The voice set your character speaks with" };
        foreach (var s in m.SoundSets.Values.Where(s => s.Int("gender") == _n.Gender).OrderBy(s => s.Name)) { voices.AddItem(s.Name, s.Id); if (s.Id == _n.SoundSet) voices.Select(voices.ItemCount - 1); }
        voices.ItemSelected += i => _n.SoundSet = voices.GetItemId((int)i);
        voice.AddChild(Labeled("Voice set", voices));
    }

    void Zoom(float z) { if (_stage != null) _stage.Preview.Zoom = z; }

    static VBoxContainer Group(VBoxContainer parent, string title)
    {
        var card = new PanelContainer();
        card.AddThemeStyleboxOverride("panel", Styles.Card(12));
        var v = Ui.VBox(8);
        card.AddChild(v);
        v.AddChild(Ui.Section(title));
        parent.AddChild(card);
        return v;
    }

    /// <summary>After a head or body change: the preview, and the controls (the head list depends on the body).</summary>
    void RefreshPreview()
    {
        SyncPreview();
        if (_step == Step.Appearance && _appearanceControls != null && IsInstanceValid(_appearanceControls)) BuildAppearanceControls();
    }

    static HBoxContainer Labeled(string label, Control c)
    {
        if (c is OptionButton ob) { ob.ClipText = true; ob.FitToLongestItem = false; ob.CustomMinimumSize = new Vector2(150, 0); }
        var row = Ui.HBox(10);
        row.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        var l = Ui.Text(label, Ui.TextStyle.Small);
        l.CustomMinimumSize = new Vector2(50, 0);
        l.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        row.AddChild(l);
        c.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        row.AddChild(c);
        return row;
    }

    static HBoxContainer Stepper(string label, int value, List<int> values, Action<int> set)
    {
        int idx = Math.Max(0, values.IndexOf(value));
        var box = Ui.HBox(8);
        var prev = RoundButton("‹", false, () => set(values[(idx - 1 + values.Count) % values.Count]), "Previous");
        var next = RoundButton("›", false, () => set(values[(idx + 1) % values.Count]), "Next");
        box.AddChild(prev);
        var l = Ui.Text($"{value}", Ui.TextStyle.Title);
        l.CustomMinimumSize = new Vector2(46, 0);
        l.HorizontalAlignment = HorizontalAlignment.Center;
        l.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        box.AddChild(l);
        box.AddChild(next);
        var count = Ui.Text($"{idx + 1} of {values.Count}", Ui.TextStyle.Caption);
        count.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        box.AddChild(count);
        return Labeled(label, box);
    }

    /// <summary>The colour picker chose a colour: the preview follows at once (the controls stay, so the palette keeps its scroll).</summary>
    void ColourPicked(int channel, int value)
    {
        _n.Colors[channel] = value;
        _colourChannel = channel;
        SyncPreview();
    }

    /// <summary>Sets a colour channel (skin, hair, tattoo 1, tattoo 2) as the picker would.</summary>
    public void SetColor(int channel, int value)
    {
        if (_colourPicker != null && IsInstanceValid(_colourPicker) && _colourPicker.IsInsideTree())
        {
            if (_colourPicker.Channel != channel) _colourPicker.SelectChannel(channel);
            _colourPicker.Pick(value);
            ScrollToColour(_colourPicker);
        }
        else ColourPicked(channel, value);
    }

    /// <summary>Brings the chosen swatch into view (it may be among the extended colours further down), once the palette is laid out.</summary>
    async void ScrollToColour(ColourPicker picker)
    {
        for (int i = 0; i < 2; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (IsInstanceValid(picker) && picker.SelectedSwatch is { } sw && _appearanceScroll != null && IsInstanceValid(_appearanceScroll))
            _appearanceScroll.EnsureControlVisible(sw);
    }

    /// <summary>Shows a colour channel's palette in the picker.</summary>
    public void SelectColourChannel(int channel)
    {
        if (_colourPicker != null && IsInstanceValid(_colourPicker)) _colourPicker.SelectChannel(channel);
        else _colourChannel = channel;
    }

    public void SetHead(int head)
    {
        _n.BodyParts[0] = head;
        Zoom(1);
        RefreshPreview();
    }

    public List<int> AvailableHeads => Heads();

    // ------------------------------------------------------------------ details and finish

    void RenderDetails()
    {
        var card = new PanelContainer();
        card.AddThemeStyleboxOverride("panel", Styles.Card(16));
        _f.Content.AddChild(card);
        var form = Ui.VBox(12);
        card.AddChild(form);
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 16);
        grid.AddThemeConstantOverride("v_separation", 10);
        form.AddChild(grid);
        void Field(string label, string value, Action<string> set, int max = 40, string placeholder = "", bool required = false)
        {
            var l = Ui.Text(label + (required ? "  *" : ""), Ui.TextStyle.Small, required ? Palette.Text : null);
            l.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            l.CustomMinimumSize = new Vector2(96, 0);
            grid.AddChild(l);
            var e = new LineEdit { Text = value, CustomMinimumSize = new Vector2(340, 36), MaxLength = max, PlaceholderText = placeholder };
            e.TextChanged += t => { set(t); if (required) RenderSummary(); };
            grid.AddChild(e);
        }
        Field("First name", _n.FirstName, t => _n.FirstName = t, placeholder: "Required", required: true);
        Field("Last name", _n.LastName, t => _n.LastName = t, placeholder: "Optional");
        Field("Age", _n.Age >= 0 ? _n.Age.ToString() : _model!.DefaultAge(_n.Race, _n.Level.Class).ToString(), t => _n.Age = int.TryParse(t, out var a) ? a : -1, 4);
        if (_model!.AgeHint(_n.Race, _n.Level.Class) is { Length: > 0 } ageHint)
        {
            grid.AddChild(new Control());
            var hint = Ui.Text(ageHint, Ui.TextStyle.Caption, Palette.TextSecondary);
            hint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            hint.CustomMinimumSize = new Vector2(340, 0);
            grid.AddChild(hint);
        }
        Field("Deity", _n.Deity, t => _n.Deity = t, 64, "None");
        Field("Subrace", _n.Subrace, t => _n.Subrace = t, 64, "None");
        form.AddChild(Ui.Section("Description"));
        var desc = new TextEdit { Text = _n.Description, CustomMinimumSize = new Vector2(0, 170), WrapMode = TextEdit.LineWrappingMode.Boundary, PlaceholderText = "What others see when they examine your character." };
        desc.AddThemeFontOverride("font", Fonts.Reading);
        desc.AddThemeFontSizeOverride("font_size", Palette.Scaled(17));
        desc.TextChanged += () => _n.Description = desc.Text;
        form.AddChild(desc);
        SetDescription("Details", "Your character's name is how other players will know you. Deity, age and description are for role-play.");
    }

    public void SetName(string first, string last)
    {
        _n.FirstName = first;
        _n.LastName = last;
        Render();
    }

    public void SetDetails(string deity, string description)
    {
        _n.Deity = deity;
        _n.Description = description;
        Render();
    }

    void RenderFinish()
    {
        var m = _model!;
        var p = _plan;
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _f.Content.AddChild(scroll);
        var box = Ui.VBox(14);
        box.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scroll.AddChild(Ui.Pad(box, 0, 0, 12, 0));
        ((MarginContainer)box.GetParent()).SizeFlagsHorizontal = SizeFlags.ExpandFill;

        var hero = new PanelContainer();
        hero.AddThemeStyleboxOverride("panel", Styles.Card(14));
        box.AddChild(hero);
        var top = Ui.HBox(18);
        hero.AddChild(top);
        var frame = new PanelContainer();
        frame.AddThemeStyleboxOverride("panel", Styles.Box(Palette.Bg0, Palette.RadiusSmall, Palette.Accent, 1, 2));
        frame.AddChild(new TextureRect { Texture = ChargenModel.Portrait(Session.Content, PortraitResRef(), "l"), CustomMinimumSize = new Vector2(110, 142), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered });
        top.AddChild(frame);
        var info = Ui.VBox(8);
        info.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        top.AddChild(info);
        info.AddChild(Ui.Text(_n.FullName.Length > 0 ? _n.FullName : "Unnamed hero", Ui.TextStyle.Heading));
        var align = m.Alignments.FirstOrDefault(a => a.LawChaos == _n.LawChaos && a.GoodEvil == _n.GoodEvil).Name;
        info.AddChild(Ui.Text(UiLanguage.T(_n.Gender == 1 ? "Female" : "Male") + $" {m.Races.GetValueOrDefault(_n.Race)?.Name}   ·   {UiLanguage.T(align ?? "")}" + (_n.Deity.Length > 0 ? $"   ·   {_n.Deity}" : ""), Ui.TextStyle.Secondary));
        var chips = Ui.HBox(8);
        var cls = m.Classes.GetValueOrDefault(_n.Level.Class);
        chips.AddChild(ClassChip(cls));
        info.AddChild(chips);
        if (p is { Abilities.Length: 6 })
        {
            int hp = Math.Max(1, p.HitDie + ChargenModel.Modifier(p.Abilities[2]));
            var stats = Ui.HBox(8);
            foreach (var (label, value) in new[] { ("HP", hp.ToString()), ("BAB", ChargenModel.Signed(p.Bab)), ("FORT", ChargenModel.Signed(p.Fortitude)), ("REF", ChargenModel.Signed(p.Reflex)), ("WILL", ChargenModel.Signed(p.Will)) })
                stats.AddChild(MiniStat(label, value));
            info.AddChild(stats);
        }

        if (p is { Abilities.Length: 6 })
        {
            var abilities = Ui.HBox(8);
            for (int i = 0; i < 6; i++)
            {
                var t = MiniStat(ChargenModel.AbilityShort[i], p.Abilities[i].ToString(), ChargenModel.Signed(ChargenModel.Modifier(p.Abilities[i])));
                t.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                abilities.AddChild(t);
            }
            box.AddChild(abilities);
        }
        var skills = _n.Level.Skills.Where(k => k.Value > 0).Select(k => (Name: $"{m.SkillName(k.Key)} {k.Value}", Icon: m.Skills.GetValueOrDefault(k.Key)?.Icon ?? "")).ToList();
        ChipSection(box, UiLanguage.T("Skills") + (p != null && p.SkillLeft > 0 ? UiLanguage.F("  ·  {0} points saved", p.SkillLeft) : ""), skills, "None");
        var feats = (p?.Granted ?? new List<int>()).Concat(_n.Level.Feats).Distinct().Select(f => (Name: m.FeatName(f), Icon: m.Feats.GetValueOrDefault(f)?.Icon ?? "")).ToList();
        ChipSection(box, "Feats", feats, "None");
        var spells = _n.Level.Spells.SelectMany(k => k.Value).Select(s => (Name: m.SpellName(s), Icon: m.Spells.GetValueOrDefault(s)?.Icon ?? "")).ToList();
        if (spells.Count > 0) ChipSection(box, "Spells", spells, "");
        var errors = StepErrors(Step.Finish);
        if (errors.Count > 0)
        {
            var e = new PanelContainer();
            e.AddThemeStyleboxOverride("panel", Styles.Box(Palette.Warning with { A = 0.08f }, Palette.RadiusSmall, Palette.Warning with { A = 0.4f }, 1, 12, 8));
            var t = Ui.Text(UiLanguage.T("Still to do:") + "\n" + string.Join("\n", errors.Distinct().Take(6).Select(x => "•  " + UiLanguage.T(x))), Ui.TextStyle.Small, Palette.Warning);
            t.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            t.CustomMinimumSize = new Vector2(380, 0);
            e.AddChild(t);
            box.AddChild(e);
        }
        SetDescription("Finish", "Check your character. \"Create character\" saves it to your vault and enters the game.");
    }

    Control ClassChip(ChargenEntry? cls)
    {
        var chip = new PanelContainer { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        chip.AddThemeStyleboxOverride("panel", Styles.Box(new Color(0, 0, 0, 0.3f), Palette.RadiusSmall, Palette.LineStrong, 1, 8, 3));
        var h = Ui.HBox(6);
        if (ChargenModel.Icon(Session.Content, cls?.Icon ?? "") is { } ci)
            h.AddChild(new TextureRect { Texture = ci, CustomMinimumSize = new Vector2(22, 22), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
        h.AddChild(Ui.Text(cls?.Name ?? "", Ui.TextStyle.Strong, null, 14));
        h.AddChild(Ui.Text("1", Ui.TextStyle.Strong, Palette.AccentBright, 14));
        chip.AddChild(h);
        return chip;
    }

    static PanelContainer MiniStat(string label, string value, string? sub = null)
    {
        var tile = new PanelContainer { CustomMinimumSize = new Vector2(64, 0) };
        tile.AddThemeStyleboxOverride("panel", Styles.Box(Palette.Bg2, Palette.RadiusSmall, Palette.Line, 1, 8, 5));
        var v = Ui.VBox(0);
        var l = Ui.Text(label, Ui.TextStyle.Caption, Palette.TextSecondary, 10);
        l.HorizontalAlignment = HorizontalAlignment.Center;
        v.AddChild(l);
        var n = Ui.Text(value, Ui.TextStyle.Display, null, 20);
        n.HorizontalAlignment = HorizontalAlignment.Center;
        v.AddChild(n);
        if (sub != null)
        {
            var s = Ui.Text(sub, Ui.TextStyle.Caption, Palette.Accent);
            s.HorizontalAlignment = HorizontalAlignment.Center;
            v.AddChild(s);
        }
        tile.AddChild(v);
        return tile;
    }

    void ChipSection(VBoxContainer box, string title, List<(string Name, string Icon)> items, string empty)
    {
        box.AddChild(Ui.Section(title));
        var flow = new HFlowContainer();
        flow.AddThemeConstantOverride("h_separation", 6);
        flow.AddThemeConstantOverride("v_separation", 6);
        box.AddChild(flow);
        if (items.Count == 0 && empty.Length > 0) flow.AddChild(Ui.Text(empty, Ui.TextStyle.Small, Palette.TextMuted));
        foreach (var (name, icon) in items)
        {
            var chip = new PanelContainer();
            chip.AddThemeStyleboxOverride("panel", Styles.Box(Palette.Bg2, Palette.RadiusSmall, Palette.Line, 1, 6, 3));
            var h = Ui.HBox(6);
            if (ChargenModel.Icon(Session.Content, icon) is { } tex)
                h.AddChild(new TextureRect { Texture = tex, CustomMinimumSize = new Vector2(20, 20), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
            var l = Ui.Text(name, Ui.TextStyle.Small, Palette.Text);
            l.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            h.AddChild(l);
            chip.AddChild(h);
            flow.AddChild(chip);
        }
    }

    /// <summary>Asks the server to build and save the character and enter the game.</summary>
    public void Finish()
    {
        var errors = StepErrors(Step.Finish);
        if (errors.Count > 0) { _f.ShowErrors(errors); return; }
        _creating = true;
        _f.Next.Disabled = true;
        _n.AbilityRule = CharGenRule;
        Session.Request("chargen-create", new { character = _n.ToJson() });
    }
}
