using System.Text.Json;
using OpenWinter.Client.Gameplay;
using OpenWinter.Client.Preferences;
using OpenWinter.Client.UI.CharGen;
using OpenWinter.Client.UI.Kit;
using Godot;

namespace OpenWinter.Client.UI.Classic.Creation;

/// <summary>
/// The level step screens: cg_levup_attrib (ability increase), cg_skills, cg_feats (with cg_feats_popup for a master
/// feat's choices and cg_spellinfo for a feat's text), cg_school, cg_domain, cg_spells and cg_familiar (familiar or
/// animal companion). Layouts, captions and behaviour as measured on the original (c24-c37, l04-l26).
/// </summary>
public abstract partial class CgFlow
{
    static readonly string[] AbilityTags = { "Str", "Dex", "Con", "Int", "Wis", "Cha" };
    static readonly uint[] AbilityInfoTitles = { 473, 474, 475, 477, 476, 479 };
    static readonly uint[] AbilityInfoTexts = { 459, 460, 461, 463, 462, 478 };
    static readonly uint[] AbilityNameRefs = { 135, 133, 132, 134, 136, 131 };

    /// <summary>A child button on a row at one of the row model's nodes (skill up / down, add / remove, help).</summary>
    protected CgButton RowButton(CgButton row, string node, string model, Action pressed)
    {
        var b = CgButton.Make(A, model);
        b.PlaceOrigin(row.Model?.Node(node) is { } n ? n + row.Origin : new Vector2(row.Size.X - 36, row.Size.Y - 4));
        b.Pressed += pressed;
        row.AddChild(b);
        return b;
    }

    /// <summary>The help text of an ability: the scores that make it, then its description (c20).</summary>
    protected string AbilityInfo(int a, int baseScore, int racial, int classBonus)
    {
        int final = baseScore + racial + classBonus;
        return $"{A.Tlk(61919)}: {baseScore}\n{A.Tlk(6273)}: {Signed(racial)}\n{A.Tlk(6388)}: {classBonus}\n{A.Tlk(6275)}: {final}\n{A.Tlk(6274)}: {Signed(Mod(final))}\n\n{A.Tlk(AbilityInfoTexts[a])}";
    }

    // ------------------------------------------------------------------ ability increase (every fourth level)

    protected abstract int[] AbilitiesBefore { get; }
    protected abstract int[] RacialAdjustments { get; }

    void OpenAbilityIncrease()
    {
        if (ShowScreen("cg_levup_attrib") is not { } p) return;
        SetHelp(A.Tlk(261), A.Tlk(457));
        WireStepButtons(() => Choice.Ability >= 0);
        On("RecommendButton", () =>
        {
            int primary = Model?.Classes.GetValueOrDefault(Choice.Class) is { } c ? AbilityIndex(c.Str("primary")) : -1;
            if (primary >= 0) { Choice.Ability = primary; Validate(); RefreshScreen?.Invoke(); }
        });
        var before = AbilitiesBefore;
        var racial = RacialAdjustments;
        for (int i = 0; i < 6; i++)
        {
            int a = i;
            if (p.Get<GuiButton>(AbilityTags[i] + "Label") is { } label)
                label.Pressed += () => SetHelp(A.Tlk(AbilityInfoTitles[a]), AbilityInfo(a, before[a] + (Choice.Ability == a ? 1 : 0), racial[a], 0));
            On(AbilityTags[i] + "UpButton", () => { if (Choice.Ability < 0) { Choice.Ability = a; Validate(); RefreshScreen?.Invoke(); } });
            On(AbilityTags[i] + "DownButton", () => { if (Choice.Ability == a) { Choice.Ability = -1; Validate(); RefreshScreen?.Invoke(); } });
        }
        RefreshScreen = () =>
        {
            for (int i = 0; i < 6; i++)
            {
                int score = before[i] + racial[i] + (Choice.Ability == i ? 1 : 0);
                if (p.Get<GuiLabel>(AbilityTags[i] + "Edit") is { } edit) edit.Text = $"{score} ({Signed(Mod(score))})";
            }
            if (p.Get<GuiButton>("PointsEdit") is { } points) points.Caption = (Choice.Ability >= 0 ? 0 : 1).ToString();
            Enable("OkButton", Choice.Ability >= 0);
        };
        RefreshScreen();
    }

    protected static int AbilityIndex(string label) => label.ToUpperInvariant() switch
    {
        "STR" => 0,
        "DEX" => 1,
        "CON" => 2,
        "INT" => 3,
        "WIS" => 4,
        "CHA" => 5,
        _ => -1,
    };

    // ------------------------------------------------------------------ skills

    int _skillSelected = -1;

    void OpenSkills()
    {
        if (ShowScreen("cg_skills", Title(A.Tlk(396))) is not { } p) return;
        SetHelp(A.Tlk(58250), A.Tlk(58251) + "\n\n" + UiLanguage.T("Hold Shift while clicking to go straight to the highest or lowest rank."));
        _skillSelected = -1;
        WireStepButtons();
        On("RecommendButton", () => Recommend("skills"));
        var list = CgList.Attach(p, "SkillsButtonBox");
        var remaining = p.Get<GuiLabel>("PtsRemainingBox");
        var cost = p.Get<GuiLabel>("CostBox");
        var rows = new Dictionary<int, (CgButton Row, GuiLabel Ranks)>();
        void Build()
        {
            if (list == null || Model == null) return;
            int top = list.Top;
            list.Clear();
            rows.Clear();
            var plan = Plan;
            foreach (var sk in Model.Skills.Values.Where(s => !s.Bool("hidden")).OrderBy(s => s.Name))
            {
                var opt = plan?.Skills.FirstOrDefault(o => o.Id == sk.Id);
                bool canBuy = opt is { Id: >= 0 } && plan!.Skills.Any(o => o.Id == sk.Id);
                bool classSkill = canBuy && opt!.Value.ClassSkill;
                int id = sk.Id;
                var row = CgButton.Make(A, "ctl_cg_btn_skill", sk.Name + (classSkill ? " " + A.Tlk(52951) : ""), ChargenModel.Icon(A.Content, sk.Icon));
                row.Greyed = !canBuy;
                row.Selected = id == _skillSelected;
                row.Pressed += () => SelectSkill(id);
                // The rank box (ctl_cg_numbox3, 34 px) on the row model's skillrank node, the number centred in it (c24).
                var at = row.Model?.Node("skillrank") is { } sr ? sr + row.Origin : new Vector2(266, 41);
                var box = GuiModelView.Create(A, "ctl_cg_numbox3");
                box.PlaceOrigin(at);
                row.AddChild(box);
                var ranks = GuiLabel.Create(A, "", CgKit.Font, Colors.White, 0.5f, 0.5f);
                ranks.Position = box.Position;
                ranks.Size = box.Size;
                row.AddChild(ranks);
                RowButton(row, "skillup", "ctl_cg_btn_skup", () => ChangeSkill(id, true));
                RowButton(row, "skilldown", "ctl_cg_btn_skdn", () => ChangeSkill(id, false));
                list.Add(row);
                rows[id] = (row, ranks);
            }
            list.ScrollTo(top);
        }
        void SelectSkill(int id)
        {
            _skillSelected = id;
            foreach (var (k, r) in rows) r.Row.Selected = k == id;
            ShowSkillHelp(id);
            Update();
        }
        void ChangeSkill(int id, bool up)
        {
            var plan = Plan;
            var opt = plan?.Skills.FirstOrDefault(o => o.Id == id);
            if (plan == null || opt is not { } o || !plan.Skills.Any(x => x.Id == id)) return;
            int added = Choice.SkillRanks(id);
            int after = SkillRankStep.After(added, up, Input.IsKeyPressed(Key.Shift), o.Current, o.Max, o.Cost, SkillLeft());
            if (after == added) return;
            Choice.Skills[id] = after;
            if (Choice.Skills[id] == 0) Choice.Skills.Remove(id);
            if (_skillSelected != id) SelectSkill(id);
            else ShowSkillHelp(id);
            Update();
            Validate();
        }
        void Update()
        {
            var plan = Plan;
            if (remaining != null) remaining.Text = SkillLeft().ToString();
            var opt = plan?.Skills.FirstOrDefault(o => o.Id == _skillSelected);
            if (cost != null) cost.Text = _skillSelected >= 0 && plan != null && plan.Skills.Any(o => o.Id == _skillSelected) ? opt!.Value.Cost.ToString() : "";
            foreach (var (id, r) in rows)
            {
                var o = plan?.Skills.FirstOrDefault(x => x.Id == id);
                int current = plan != null && plan.Skills.Any(x => x.Id == id) ? o!.Value.Current : CurrentRanks(id);
                r.Ranks.Text = (current + Choice.SkillRanks(id)).ToString();
            }
        }
        Build();
        Update();
        int planCount = Plan?.Skills.Count ?? -1;
        RefreshScreen = () =>
        {
            if ((Plan?.Skills.Count ?? -1) != planCount || rows.Count == 0) { planCount = Plan?.Skills.Count ?? -1; Build(); }
            Update();
        };
    }

    /// <summary>Skill points left by the latest plan and the picks made since.</summary>
    protected int SkillLeft()
    {
        return Plan?.SkillLeftWith(Choice.Skills) ?? 0;
    }

    /// <summary>Ranks the character already has in a skill (for skills this class can't raise).</summary>
    protected virtual int CurrentRanks(int skill) => 0;

    void ShowSkillHelp(int id)
    {
        if (Model?.Skills.GetValueOrDefault(id) is not { } sk) return;
        var plan = Plan;
        var opt = plan?.Skills.FirstOrDefault(o => o.Id == id);
        int ranks = (plan != null && plan.Skills.Any(o => o.Id == id) ? opt!.Value.Current : CurrentRanks(id)) + Choice.SkillRanks(id);
        int mod = SkillModifier(id, sk);
        Describe("skill", id, (name, text) => SetHelp(name, $"{A.Tlk(6597)}: {ranks}\n{A.Tlk(6596)}: {mod}\n{A.Tlk(6598)}: {ranks + mod}\n{text}"));
    }

    /// <summary>
    /// A skill's modifier: the record's total less its ranks when there is a record (feats and racial bonuses count),
    /// else the key ability's modifier (c25: Concentration with Constitution 12 shows 1).
    /// </summary>
    int SkillModifier(int id, ChargenEntry sk)
    {
        if (Record is { } r && r.TryGetProperty("sheet", out var sheet) && sheet.TryGetProperty("skills", out var skills))
            foreach (var e in skills.EnumerateArray())
                if (e.GetProperty("id").GetInt32() == id) return e.GetProperty("total").GetInt32() - e.GetProperty("ranks").GetInt32();
        int a = AbilityIndex(sk.Str("ability"));
        var ab = AbilitiesAfter;
        return a >= 0 && ab.Length == 6 ? Mod(ab[a] + RacialAdjustments[a]) : 0;
    }

    // ------------------------------------------------------------------ feats

    /// <summary>The languages are the only step left (the package took care of the rest).</summary>
    protected bool LanguagesOnly;
    /// <summary>Whether the language screen carries the language system's switch (character creation).</summary>
    protected virtual bool OffersLanguageRule => false;

    bool _otherLanguagesOpen;

    /// <summary>A new character's languages, on the feat screen's two lists: those to choose from, and those spoken.</summary>
    void OpenLanguages()
    {
        if (ShowScreen("cg_feats", Title(UiLanguage.T("Languages"))) is not { } p) return;
        var available = CgList.Attach(p, "AvailBox");
        var known = CgList.Attach(p, "KnownBox");
        var remaining = p.Get<GuiLabel>("RemainLabel");
        foreach (var (tag, text) in new[] { ("AvailTitle", "Available languages"), ("KnownTitle", "Languages you speak"), ("TGuiLabel", "Languages to choose") })
            if (p.Get<GuiLabel>(tag) is { } label) label.Text = UiLanguage.T(text);
        int Left() => (Plan?.LanguageSlots ?? 0) - Choice.Languages.Count;
        On("OkButton", () =>
        {
            if (Left() != 0) return;
            bool only = LanguagesOnly;
            LanguagesOnly = false;
            if (only) { CurrentStep = null; LevelStepsDone(); } else NextStep();
        });
        On("CancelButton", () => { LanguagesOnly = false; LevelStepsCancelled(); });
        // Where Recommend stands: the language system's switch, its explanation above it.
        CgButton? use = null;
        if (Btn("RecommendButton") is { } recommend)
        {
            recommend.Visible = false;
            if (OffersLanguageRule)
            {
                CgButton Beside(float up, Action pressed)
                {
                    var b = new CgButton { Assets = recommend.Assets, Name = up == 0 ? "LanguageRule" : "LanguageExplain", Font = recommend.Font, AlignH = recommend.AlignH, AlignV = recommend.AlignV, CaptionColor = recommend.CaptionColor };
                    b.Model = recommend.Model;
                    b.Position = recommend.Position - new Vector2(0, up * (recommend.Size.Y + 4));
                    b.Size = recommend.Size;
                    b.Pressed += pressed;
                    p.AddChild(b);
                    return b;
                }
                use = Beside(0, () => { LanguageRuleSwitch.Set(!LanguageRuleSwitch.On); Validate(); RefreshScreen?.Invoke(); });
                var explain = Beside(1, () => ClassicPopup.OkScroll(this, A, UiLanguage.T(LanguageRuleSwitch.Explanation)));
                explain.Caption = UiLanguage.T(LanguageRuleSwitch.Explain);
                available?.EndAbove(explain.Position.Y);
            }
        }
        On("ResetButton", () => { Choice.Languages.Clear(); Validate(); RefreshScreen?.Invoke(); });
        CgButton Row(string name, bool add, bool greyed, Action arrow)
        {
            var row = CgButton.Make(A, "ctl_cg_btn_feat", name, null);
            row.Greyed = greyed;
            RowButton(row, "addremovebutton", add ? "ctl_cg_btn_right" : "ctl_cg_btn_left", arrow).Disabled = greyed;
            return row;
        }
        void Build()
        {
            if (use != null) use.Caption = UiLanguage.T(LanguageRuleSwitch.On ? "Languages: on" : "Languages: off");
            if (Plan is not { } plan || available == null || known == null) return;
            if (remaining != null) remaining.Text = Left().ToString();
            int topA = available.Top, topK = known.Top;
            available.Clear();
            known.Clear();
            var (main, other) = plan.LanguageGroups();
            void Offer(List<(int Id, string Name)> list)
            {
                foreach (var (id, name) in list)
                    if (!Choice.Languages.Contains(id))
                        available.Add(Row(name, true, Left() <= 0, () => { if (Left() <= 0) return; Choice.Languages.Add(id); Validate(); Build(); }));
            }
            Offer(main);
            if (other.Count > 0)
            {
                // the rarer ones fold away under this row
                var fold = CgButton.Make(A, "ctl_cg_btn_feat", UiLanguage.F(_otherLanguagesOpen ? "[-] Other languages ({0})" : "[+] Other languages ({0})", other.Count(l => !Choice.Languages.Contains(l.Id))));
                fold.Name = "OtherLanguages";
                fold.Pressed += () => { _otherLanguagesOpen = !_otherLanguagesOpen; Callable.From(Build).CallDeferred(); };
                available.Add(fold);
                if (_otherLanguagesOpen) Offer(other);
            }
            foreach (var (_, name) in plan.OwnLanguages) known.Add(Row(name, false, true, () => { }));
            foreach (var l in Choice.Languages)
            {
                int id = l;
                known.Add(Row(plan.LanguageChoices.FirstOrDefault(c => c.Id == id).Name ?? "", false, false, () => { Choice.Languages.Remove(id); Validate(); Build(); }));
            }
            available.ScrollTo(topA);
            known.ScrollTo(topK);
            Enable("OkButton", Left() == 0);
        }
        Build();
        RefreshScreen = Build;
    }

    // ------------------------------------------------------------------ class variants (a fork addition)

    /// <summary>The class variants and substitution levels the level can take, on the feat screen's two lists (what the original has no screen for).</summary>
    void OpenVariants()
    {
        if (ShowScreen("cg_feats", Title(UiLanguage.T("Class variants"))) is not { } p) return;
        var available = CgList.Attach(p, "AvailBox");
        var known = CgList.Attach(p, "KnownBox");
        foreach (var (tag, text) in new[] { ("AvailTitle", "Available variants"), ("KnownTitle", "Variants you take"), ("TGuiLabel", "Variants to choose") })
            if (p.Get<GuiLabel>(tag) is { } label) label.Text = UiLanguage.T(text);
        if (p.Get<GuiLabel>("RemainLabel") is { } remaining) remaining.Text = "";
        if (Btn("RecommendButton") is { } recommend) recommend.Visible = false;
        On("OkButton", NextStep);
        On("CancelButton", LevelStepsCancelled);
        On("ResetButton", () => { Choice.Variants.Clear(); Choice.SubLevel = ""; Validate(); RefreshScreen?.Invoke(); });
        bool Taken(CharGen.LevelPlanView.VariantView v) => v.SubLevel ? Choice.SubLevel == v.Label : Choice.Variants.Contains(v.Label);
        CgButton Row(string name, bool add, bool greyed, Action arrow)
        {
            var row = CgButton.Make(A, "ctl_cg_btn_feat", name, null);
            row.Greyed = greyed;
            RowButton(row, "addremovebutton", add ? "ctl_cg_btn_right" : "ctl_cg_btn_left", arrow).Disabled = greyed;
            return row;
        }
        void Build()
        {
            if (Plan is not { } plan || available == null || known == null) return;
            int topA = available.Top, topK = known.Top;
            available.Clear();
            known.Clear();
            var taken = plan.Variants.Where(Taken).ToList();
            foreach (var v in plan.Variants)
            {
                var shown = v;
                if (Taken(v))
                {
                    known.Add(Row(v.Name, false, false, () => { if (shown.SubLevel) Choice.SubLevel = ""; else Choice.Variants.Remove(shown.Label); Validate(); Build(); }));
                    continue;
                }
                // greyed when it clashes with one already taken, or the server holds it back
                var with = taken.Select(o => (o, on: v.ClashWith(o))).FirstOrDefault(t => t.on != null);
                bool greyed = v.Blocked || with.on != null;
                string name = v.SubLevel ? UiLanguage.F("{0} (level {1})", v.Name, v.Level) : v.Name;
                if (with.on != null) name += " " + UiLanguage.T("(clashes)");
                available.Add(Row(name, true, greyed, () =>
                {
                    if (greyed) return;
                    if (shown.SubLevel) Choice.SubLevel = shown.Label; else Choice.Variants.Add(shown.Label);
                    Validate(); Build();
                }));
            }
            available.ScrollTo(topA);
            known.ScrollTo(topK);
        }
        Build();
        RefreshScreen = Build;
    }

    readonly CgFeatTabs.State _featTabs = new();

    void OpenFeats()
    {
        if (ShowScreen("cg_feats", Title(A.Tlk(397))) is not { } p) return;
        var available = CgList.Attach(p, "AvailBox");
        var known = CgList.Attach(p, "KnownBox");
        var remaining = p.Get<GuiLabel>("RemainLabel");
        On("OkButton", () => { if (FeatsDone()) NextStep(); });
        On("CancelButton", LevelStepsCancelled);
        On("RecommendButton", () => Recommend("feats"));
        On("ResetButton", () => { Choice.Feats.Clear(); Validate(); RefreshScreen?.Invoke(); });
        string Icon(int f) => Model?.Feats.GetValueOrDefault(f)?.Icon ?? "";
        string selected = "";
        CgFeatTabs? tabs = null;
        CgButton FeatRow(int f, string name, string icon, bool add, bool greyed, Action arrow, Action info)
        {
            var row = CgButton.Make(A, "ctl_cg_btn_feat", name, ChargenModel.Icon(A.Content, icon));
            row.Greyed = greyed;
            string key = (add ? "+" : "-") + name;
            // A clicked row is selected (blue) and shows its help button (c28); its arrow takes or gives back the feat.
            var help = RowButton(row, "helpbutton", "ctl_cg_btn_help", info);
            help.Visible = row.Selected = key == selected;
            row.Pressed += () =>
            {
                selected = key;
                foreach (var l in new[] { available, known })
                    foreach (var r in l?.Rows.OfType<CgButton>() ?? Enumerable.Empty<CgButton>())
                    {
                        r.Selected = r == row;
                        foreach (var h in r.GetChildren().OfType<CgButton>().Where(c => c.Name == "ctl_cg_btn_help")) h.Visible = r == row;
                    }
            };
            var a = RowButton(row, "addremovebutton", add ? "ctl_cg_btn_right" : "ctl_cg_btn_left", arrow);
            a.Disabled = greyed;
            return row;
        }
        void Build()
        {
            if (Model == null || available == null || known == null) return;
            var plan = Plan;
            int left = FeatsLeft();
            if (remaining != null) remaining.Text = left.ToString();
            int topA = available.Top, topK = known.Top;
            available.Clear();
            known.Clear();
            bool OnTab(int f) => _featTabs.Tab == "all" || Model.FeatTab(f) == _featTabs.Tab;
            if (plan != null)
            {
                // Choosable feats with a slot left for them, by name; a master feat's choices share one row (its popup lists them).
                var options = plan.FeatOptions(Choice.Feats).ToList();
                var locked = _featTabs.Locked ? plan.LockedChoices.Where(l => !Choice.Feats.Contains(l.Feat)).ToList() : new();
                tabs?.Show(options.Concat(locked.Select(l => l.Feat)).Select(Model.FeatTab).ToHashSet());
                var groups = options.Where(OnTab).GroupBy(f => Model.Feats.GetValueOrDefault(f)?.Int("master", -1) ?? -1).ToList();
                var entries = new List<(string Name, Action Add, Action Info, string Icon)>();
                foreach (var g in groups)
                {
                    if (g.Key >= 0 && Model.MasterFeats.TryGetValue(g.Key, out var master) && g.Count() > 1)
                    {
                        var subs = g.ToList();
                        entries.Add((master.Name, () => MasterPopup(master, subs), () => ShowInfo("masterfeat", master.Id, master.Icon), master.Icon));
                    }
                    else foreach (var f in g)
                    {
                        int id = f;
                        var picks = plan.GroupsOf(f);
                        entries.Add((picks.Length > 0 ? $"{Model.FeatName(f)}（{picks}）" : Model.FeatName(f), () => { if (Plan?.FeatFits(id, Choice.Feats) != true) return; Choice.Feats.Add(id); Validate(); Build(); }, () => ShowInfo("feat", id, Icon(id)), Icon(f)));
                    }
                }
                var rows = entries.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(e => FeatRow(-1, e.Name, e.Icon, true, false, e.Add, e.Info)).ToList();
                // With the switch on, those whose prerequisites aren't met follow, greyed; what is missing shows at the pointer and in the information.
                string unmet = UiLanguage.T("Prerequisites not met");
                var lockedRows = new List<(string Name, string Icon, string Why, Action Info)>();
                foreach (var g in locked.Where(l => OnTab(l.Feat)).GroupBy(l => Model.Feats.GetValueOrDefault(l.Feat)?.Int("master", -1) ?? -1))
                {
                    if (g.Key >= 0 && Model.MasterFeats.TryGetValue(g.Key, out var master) && g.Count() > 1)
                    {
                        string each = string.Join("\n", g.Select(l => Model.FeatName(l.Feat) + " - " + LockedWhy(l.Why).Replace("\n", " / ")));
                        string why = g.Select(l => l.Why).Distinct().Count() == 1 ? LockedWhy(g.First().Why) : "";
                        lockedRows.Add((master.Name, master.Icon, why, () => ShowInfo("masterfeat", master.Id, master.Icon, $"{unmet}\n{each}\n\n")));
                    }
                    else foreach (var l in g)
                    {
                        string why = LockedWhy(l.Why);
                        int id = l.Feat;
                        lockedRows.Add((Model.FeatName(id), Icon(id), why, () => ShowInfo("feat", id, Icon(id), $"{unmet}\n{why}\n\n")));
                    }
                }
                foreach (var (name, icon, why, info) in lockedRows.OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var row = FeatRow(-1, name, icon, true, true, () => { }, info);
                    row.TooltipText = why.Length > 0 ? unmet + "\n" + why : unmet;
                    rows.Add(row);
                }
                available.AddAll(rows);
            }
            // Gained automatically (greyed, by name), then the chosen ones in the order taken (c31).
            if (plan != null)
                foreach (var f in plan.Granted.OrderBy(Model.FeatName))
                {
                    int id = f;
                    known.Add(FeatRow(f, Model.FeatName(f), Icon(f), false, true, () => { }, () => ShowInfo("feat", id, Icon(id))));
                }
            foreach (var f in Choice.Feats)
            {
                int id = f;
                known.Add(FeatRow(f, Model.FeatName(f), Icon(f), false, false, () => { Choice.Feats.Remove(id); Validate(); Build(); }, () => ShowInfo("feat", id, Icon(id))));
            }
            available.ScrollTo(topA);
            known.ScrollTo(topK);
            Enable("OkButton", FeatsDone());
        }
        if (available != null && known != null) tabs = new CgFeatTabs(A, p, available, known, _featTabs, () => { available.ScrollTo(0); Build(); });
        Build();
        RefreshScreen = Build;
    }

    static string LockedWhy(string reasons) => OpenWinter.Client.Gameplay.ClassReasonText.FeatChinese(reasons);

    /// <summary>A master feat's choices (cg_feats_popup): pick one, OK takes it.</summary>
    void MasterPopup(ChargenEntry master, List<int> subs)
    {
        var p = ShowPopup("cg_feats_popup");
        if (p == null || Model == null) return;
        if (p.Get<GuiLabel>("TGuiLabel") is { } t) t.Text = master.Name;
        var list = CgList.Attach(p, "FeatsList");
        int picked = -1;
        var rows = new List<CgButton>();
        foreach (var f in subs.OrderBy(Model.FeatName))
        {
            int id = f;
            var row = CgButton.Make(A, "ctl_cg_btn_feat", Model.FeatName(f), ChargenModel.Icon(A.Content, Model.Feats.GetValueOrDefault(f)?.Icon ?? ""));
            row.Pressed += () => { picked = id; foreach (var r in rows) r.Selected = r == row; };
            rows.Add(row);
            list?.Add(row);
        }
        if (p.Get<GuiButton>("OkButton") is { } ok) ok.Pressed += () =>
        {
            if (picked < 0 || Plan?.FeatFits(picked, Choice.Feats) != true) return;
            ClosePopup();
            Choice.Feats.Add(picked);
            Validate();
            RefreshScreen?.Invoke();
        };
        if (p.Get<GuiButton>("CancelButton") is { } cancel) cancel.Pressed += ClosePopup;
    }

    protected int FeatsLeft()
    {
        var plan = Plan;
        return plan == null ? 0 : Math.Max(0, plan.FeatSlots - Choice.Feats.Count);
    }

    /// <summary>OK is open once every feat slot is used, or nothing is left to take (c27: greyed with one feat left; c30: open).</summary>
    protected bool FeatsDone()
    {
        var plan = Plan;
        if (plan == null) return false;
        if (FeatsLeft() == 0) return !plan.ErrorsFor("feats", "feat-prereq").Any();
        return !plan.FeatOptions(Choice.Feats).Any();
    }

    // ------------------------------------------------------------------ school of magic

    static readonly string[] SchoolTags = { "General", "Abjuration", "Conjuration", "Divination", "Enchantment", "Evocation", "Illusion", "Necromancy", "Transmutation" };

    void OpenSchool()
    {
        if (ShowScreen("cg_school", Title(A.Tlk(381))) is not { } p) return;
        SetHelp(A.Tlk(381), A.Tlk(381));
        WireStepButtons(() => Choice.School >= 0);
        On("RecommendButton", () => Recommend("school"));
        var buttons = new Dictionary<int, CgButton>();
        for (int i = 0; i < SchoolTags.Length; i++)
        {
            if (p.Get<GuiButton>(SchoolTags[i]) is not { } b) continue;
            int id = i;
            var c = CgButton.From(b);
            if (Model?.Schools.GetValueOrDefault(id) is { } s) c.Caption = s.Name;
            c.Pressed += () =>
            {
                if (id != Choice.School) Choice.Barred.Clear();
                Choice.School = id;
                if (Model?.Schools.GetValueOrDefault(id) is { } sc) SetHelp(sc.Name, sc.Description);
                Validate();
                RefreshScreen?.Invoke();
            };
            buttons[id] = c;
        }
        // The package's school is chosen when the screen opens (c32: General for the generalist).
        if (Choice.School < 0) Choice.School = PackageSchool();
        RefreshScreen = () => { foreach (var (id, b) in buttons) b.Selected = id == Choice.School; Enable("OkButton", Choice.School >= 0); };
        RefreshScreen();
        Validate();
    }

    /// <summary>
    /// The spellcasting class a prestige level adds a caster level to (tabletop "+1 level of an existing spellcasting class",
    /// ForkCastAdvance), on the school screen's buttons: one per class it could raise, highest caster level first, the rest
    /// hidden. The server's pick is selected until the player chooses. <paramref name="divine"/>: the divine half of a class
    /// raising one of each kind.
    /// </summary>
    void OpenCastAdvance(bool divine)
    {
        var plan = Plan;
        var choices = (divine ? plan?.CastAdvanceDivineChoices : plan?.CastAdvanceChoices) ?? new List<int>();
        bool two = plan?.CastAdvanceDivineChoices.Count > 0;
        string title = divine ? "Divine spellcasting class this level raises" : two ? "Arcane spellcasting class this level raises" : "Spellcasting class this level raises";
        if (ShowScreen("cg_school", Title(title)) is not { } p) return;
        SetHelp(title, "This level adds a spellcasting level (spells per day, spells known, caster level) to one class you have.");
        int Chosen() => divine ? (Choice.CastAdvanceDivine >= 0 ? Choice.CastAdvanceDivine : plan?.CastAdvanceDivineChosen ?? -1)
                               : (Choice.CastAdvance >= 0 ? Choice.CastAdvance : plan?.CastAdvanceChosen ?? -1);
        WireStepButtons(() => choices.Contains(Chosen()));
        On("RecommendButton", () =>
        {
            if (divine) Choice.CastAdvanceDivine = -1; else Choice.CastAdvance = -1;
            Validate();
            RefreshScreen?.Invoke();
        });
        var buttons = new Dictionary<int, CgButton>();
        for (int i = 0; i < SchoolTags.Length; i++)
        {
            if (p.Get<GuiButton>(SchoolTags[i]) is not { } b) continue;
            if (i >= choices.Count) { b.Visible = false; continue; }
            int cls = choices[i];
            var c = CgButton.From(b);
            c.Caption = Model?.ClassName(cls) ?? "";
            c.Pressed += () =>
            {
                if (divine) Choice.CastAdvanceDivine = cls; else Choice.CastAdvance = cls;
                if (Model?.Classes.GetValueOrDefault(cls) is { } e) SetHelp(e.Name, e.Description);
                Validate();
                RefreshScreen?.Invoke();
            };
            buttons[cls] = c;
        }
        RefreshScreen = () => { foreach (var (id, b) in buttons) b.Selected = id == Chosen(); Enable("OkButton", choices.Contains(Chosen())); };
        RefreshScreen();
        Validate();
    }

    /// <summary>The schools a specialist gives up (tabletop rules), on the school screen's own buttons.</summary>
    void OpenBarredSchools()
    {
        int needed = Plan?.BarredSchools ?? 0;
        string title = needed == 1 ? "Choose a school to give up" : "Choose two schools to give up";
        if (ShowScreen("cg_school", Title(title)) is not { } p) return;
        SetHelp(title, "You will never learn or cast their spells, nor use their scrolls and wands.");
        WireStepButtons(() => Choice.Barred.Count == needed);
        On("RecommendButton", () => Recommend("school"));
        var buttons = new Dictionary<int, CgButton>();
        for (int i = 0; i < SchoolTags.Length; i++)
        {
            if (p.Get<GuiButton>(SchoolTags[i]) is not { } b) continue;
            int id = i;
            var c = CgButton.From(b);
            if (Model?.Schools.GetValueOrDefault(id) is { } s) c.Caption = s.Name;
            c.Pressed += () =>
            {
                // "General", divination and the specialty itself can't be given up; a press toggles, the oldest makes room.
                if (id is 0 or 3 || id == Choice.School) return;
                if (!Choice.Barred.Remove(id))
                {
                    if (Choice.Barred.Count >= needed && Choice.Barred.Count > 0) Choice.Barred.RemoveAt(0);
                    Choice.Barred.Add(id);
                }
                if (Model?.Schools.GetValueOrDefault(id) is { } sc) SetHelp(sc.Name, sc.Description);
                Validate();
                RefreshScreen?.Invoke();
            };
            buttons[id] = c;
        }
        RefreshScreen = () =>
        {
            foreach (var (id, b) in buttons)
            {
                b.Selected = Choice.Barred.Contains(id);
                b.Greyed = id is 0 or 3 || id == Choice.School;
            }
            Enable("OkButton", Choice.Barred.Count == needed);
        };
        RefreshScreen();
        Validate();
    }

    /// <summary>The school the class package names (packages.2da School), else General.</summary>
    protected virtual int PackageSchool() => 0;

    // ------------------------------------------------------------------ domains

    void OpenDomains()
    {
        if (ShowScreen("cg_domain", Title(A.Tlk(5982))) is not { } p) return;
        WireStepButtons(() => Choice.Domain1 >= 0 && Choice.Domain2 >= 0);
        On("RecommendButton", () => Recommend("domains"));
        var list = CgList.Attach(p, "DomainListBox");
        // The description box: its name label is the help title, the text in text0..text1, the two chosen domains at
        // its domain1 / domain2 nodes (l16, l17).
        CgText? body = null;
        GuiLabel? name = p.Get<GuiLabel>("DomainName");
        if (name != null) name.Text = "";
        Vector2 slot1 = default, slot2 = default;
        var chosenHost = new Control { MouseFilter = MouseFilterEnum.Pass };
        p.AddChild(chosenHost);
        if (p.Get<GuiList>("DomainDesc") is { Frame: { } frame } desc)
        {
            desc.Bar.Visible = false;
            foreach (var c in desc.GetChildren().OfType<Control>()) if (c != frame) c.Visible = false;
            var text = frame.Node("text0") is { } t0 && frame.Node("text1") is { } t1 ? new Rect2(t0, Vector2.Zero).Expand(t1) : new Rect2(8, 10, 320, 260);
            var bar = CgHelp.BarRect(A, frame, text);
            body = CgText.Create(A, new Rect2(desc.Position + text.Position, text.Size), new Rect2(desc.Position + bar.Position, bar.Size), p);
            body.Justify = false;
            slot1 = desc.Position + (frame.Node("domain1") ?? new Vector2(17, 352));
            slot2 = desc.Position + (frame.Node("domain2") ?? new Vector2(17, 396));
        }
        int shown = -1;
        void ShowDomain(int id)
        {
            shown = id;
            if (Model?.Domains.GetValueOrDefault(id) is not { } d) return;
            if (name != null) name.Text = d.Name;
            body?.Let(b => b.Text = d.Description);
        }
        CgButton Row(int id, bool add)
        {
            var d = Model!.Domains[id];
            var row = CgButton.Make(A, "ctl_cg_btn_dom", d.Name, ChargenModel.Icon(A.Content, d.Icon));
            row.Selected = id == shown;
            row.Pressed += () => { ShowDomain(id); RefreshScreen?.Invoke(); };
            RowButton(row, "addremovebutton", add ? "ctl_cg_btn_right" : "ctl_cg_btn_left", () =>
            {
                if (add)
                {
                    if (Choice.Domain1 < 0) Choice.Domain1 = id;
                    else if (Choice.Domain2 < 0) Choice.Domain2 = id;
                    else return;
                }
                else if (Choice.Domain1 == id) { Choice.Domain1 = Choice.Domain2; Choice.Domain2 = -1; }
                else if (Choice.Domain2 == id) Choice.Domain2 = -1;
                ShowDomain(id);
                Validate();
                RefreshScreen?.Invoke();
            });
            return row;
        }
        RefreshScreen = () =>
        {
            if (Model == null || list == null) return;
            int top = list.Top;
            list.Clear();
            foreach (var d in Model.Domains.Values.Where(d => d.Id != Choice.Domain1 && d.Id != Choice.Domain2).OrderBy(d => d.Name))
                list.Add(Row(d.Id, true));
            list.ScrollTo(top);
            foreach (var c in chosenHost.GetChildren()) c.QueueFree();
            foreach (var (id, at) in new[] { (Choice.Domain1, slot1), (Choice.Domain2, slot2) })
            {
                if (id < 0 || !Model.Domains.ContainsKey(id)) continue;
                var row = Row(id, false);
                row.PlaceOrigin(at);
                chosenHost.AddChild(row);
            }
            Enable("OkButton", Choice.Domain1 >= 0 && Choice.Domain2 >= 0);
        };
        RefreshScreen();
    }

    // ------------------------------------------------------------------ spells

    int _spellLevel = -1;

    void OpenSpells()
    {
        if (ShowScreen("cg_spells", Title(A.Tlk(368))) is not { } p) return;
        WireStepButtons(() => Plan != null && !Plan.ErrorsFor("spells", "spell-swap").Any());
        On("RecommendButton", () => Recommend("spells"));
        On("ResetButton", () => { Choice.Spells.Clear(); Validate(); RefreshScreen?.Invoke(); });
        var available = CgList.Attach(p, "AvailBox");
        var known = CgList.Attach(p, "KnownBox");
        var remaining = p.Get<GuiLabel>("RemainLabel");
        var empty = p.Get<GuiButton>("EmptySpellListLabel");
        var cannot = p.Get<GuiButton>("CannotLearn");
        // The labels hang inside the lists (hooked to their models); keep them over the rows, their two and three lines
        // centred (c36).
        if (empty != null) empty = CgButton.From(empty);
        if (cannot != null) cannot = CgButton.From(cannot);
        GuiLabel? levelName = null;
        if (empty != null)
        {
            empty.MouseFilter = MouseFilterEnum.Ignore;
            empty.GetParent().MoveChild(empty, -1);
            levelName = GuiLabel.Create(A, "", CgKit.Font, Colors.White, 0, 0.5f);
            levelName.Position = (available?.Position ?? Vector2.Zero) + new Vector2(50, 78);
            levelName.Size = new Vector2(200, 20);
            p.AddChild(levelName);
        }
        if (cannot != null) { cannot.MouseFilter = MouseFilterEnum.Ignore; cannot.GetParent().MoveChild(cannot, -1); }
        var tabs = new CgButton?[10];
        for (int l = 0; l < 10; l++)
        {
            if (p.Get<GuiButton>("SpellLevel" + l) is not { } b) continue;
            int lvl = l;
            var c = CgButton.From(b);
            c.IconSize = new Vector2(32, 32);
            c.ClickSound = "gui_select";
            c.Pressed += () => { if (lvl <= TopTab()) { _spellLevel = lvl; RefreshScreen?.Invoke(); } };
            tabs[l] = c;
        }
        // 自发施法换法术（术士等）：切到「换法术」模式，右栏列这一环可忘掉的已知法术、左栏列能换进来的。
        _swapMode = false;
        CgButton? swapToggle = null;
        GuiLabel? swapLine = null;
        if (Plan?.CanSwapSpells == true && known != null)
        {
            swapToggle = CgButton.Make(A, "ctl_cg_btn_feat", UiLanguage.T(Plan.Spells.Any(k => k.Class == Plan.SpellSwapClass && k.Kind == "invocation") ? "Exchange a known invocation" : "Exchange a known spell"));
            swapToggle.Position = known.Position + new Vector2(0, known.Size.Y + 8);
            swapToggle.ClickSound = "gui_select";
            swapToggle.Pressed += () => { _swapMode = !_swapMode; _spellLevel = -1; RefreshScreen?.Invoke(); };
            p.AddChild(swapToggle);
            swapLine = GuiLabel.Create(A, "", CgKit.Font, Colors.White, 0, 0.5f);
            swapLine.Position = swapToggle.Position + new Vector2(0, 40);
            swapLine.Size = new Vector2(known.Size.X + 60, 20);
            p.AddChild(swapLine);
        }
        string Icon(int sp) => Model?.Spells.GetValueOrDefault(sp)?.Icon ?? "";
        CgButton SpellRow(int sp, bool add, bool greyed, Action arrow)
        {
            var row = CgButton.Make(A, "ctl_cg_btn_feat", Model!.SpellName(sp), ChargenModel.Icon(A.Content, Icon(sp)));
            row.Greyed = greyed;
            var help = RowButton(row, "helpbutton", "ctl_cg_btn_help", () => ShowInfo("spell", sp, Icon(sp)));
            help.Visible = false;
            row.MouseEntered += () => help.Visible = true;
            row.MouseExited += () => help.Visible = help.IsHovered();
            help.MouseExited += () => help.Visible = row.IsHovered();
            RowButton(row, "addremovebutton", add ? "ctl_cg_btn_right" : "ctl_cg_btn_left", arrow).Disabled = greyed;
            return row;
        }
        int TopTab() => _swapMode && Plan != null ? Plan.SwapChoices.Keys.DefaultIfEmpty(0).Max()
            : Pick() is { } pk ? TopSpellLevel(pk) : Plan?.SwapChoices.Keys.DefaultIfEmpty(0).Max() ?? 0;
        RefreshScreen = () =>
        {
            var pick = Pick();
            if (Model == null || available == null || known == null) return;
            if (pick == null && Plan?.CanSwapSpells == true) _swapMode = true;
            if (swapToggle != null) { swapToggle.Selected = _swapMode; swapToggle.Visible = pick != null; }
            if (swapLine != null) swapLine.Text = Choice.SpellSwapForget >= 0
                ? UiLanguage.F("Forget {0} → learn {1}", Model.SpellName(Choice.SpellSwapForget), Choice.SpellSwapLearn >= 0 ? Model.SpellName(Choice.SpellSwapLearn) : "…")
                : "";
            if (_swapMode && Plan != null) { RefreshSwap(Plan); return; }
            if (pick == null) return;
            // The tab opened first is the highest level with spells to learn (l24: II).
            if (_spellLevel < 0 || !pick.Choices.ContainsKey(_spellLevel) && !pick.Granted.ContainsKey(_spellLevel))
                _spellLevel = Enumerable.Range(0, 10).Where(l => pick.PerLevel.GetValueOrDefault(l) > 0 || pick.AnyLevel > 0 && pick.Choices.ContainsKey(l)).DefaultIfEmpty(pick.Choices.Keys.DefaultIfEmpty(0).Max()).Max();
            // A tab for every level the class can cast, cantrips included, whether or not it has spells to learn
            // (l24: 0, I and II for a wizard 3).
            int top = TopSpellLevel(pick);
            for (int l = 0; l < 10; l++)
            {
                if (tabs[l] is not { } t) continue;
                bool has = l <= top;
                t.Icon = has ? A.Texture(l == 0 ? "ir_cantrips" : l <= 6 ? "ir_level" + l : "ir_level789") : null;
                t.Selected = false;
                t.Modulate = has && l != _spellLevel ? new Color(0.62f, 0.62f, 0.62f) : Colors.White;
            }
            int picked = Choice.Spells.Values.Sum(x => x.Count);
            int needed = pick.AnyLevel > 0 ? pick.AnyLevel : pick.PerLevel.Values.Sum();
            int leftTotal = Math.Max(0, needed - picked);
            int leftHere = pick.AnyLevel > 0 ? leftTotal : Math.Max(0, pick.PerLevel.GetValueOrDefault(_spellLevel) - (Choice.Spells.GetValueOrDefault(_spellLevel)?.Count ?? 0));
            if (remaining != null) remaining.Text = leftTotal.ToString();
            int topA = available.Top, topK = known.Top;
            available.Clear();
            known.Clear();
            var chosenHere = Choice.Spells.GetValueOrDefault(_spellLevel) ?? new List<int>();
            // The spells still to be had stay listed when none are left to choose (c35); their arrows then do nothing.
            foreach (var sp in (pick.Choices.GetValueOrDefault(_spellLevel) ?? new List<int>()).Where(s => !chosenHere.Contains(s)).OrderBy(Model.SpellName))
            {
                int id = sp, lvl = _spellLevel;
                available.Add(SpellRow(sp, true, false, () =>
                {
                    int room = pick.AnyLevel > 0 ? pick.AnyLevel - Choice.Spells.Values.Sum(x => x.Count) : pick.PerLevel.GetValueOrDefault(lvl) - (Choice.Spells.GetValueOrDefault(lvl)?.Count ?? 0);
                    if (room <= 0) return;
                    var l = Choice.Spells.TryGetValue(lvl, out var e) ? e : Choice.Spells[lvl] = new List<int>();
                    if (!l.Contains(id)) l.Add(id);
                    Validate();
                    RefreshScreen?.Invoke();
                }));
            }
            bool none = available.Rows.Count == 0;
            if (empty != null) empty.Visible = none;
            if (levelName != null) { levelName.Visible = none; levelName.Text = _spellLevel == 0 ? A.Tlk(691) : A.Tlk((uint)(61924 + _spellLevel - 1)); }
            foreach (var sp in (pick.Granted.GetValueOrDefault(_spellLevel) ?? new List<int>()).OrderBy(Model.SpellName))
                known.Add(SpellRow(sp, false, true, () => { }));
            // Chosen spells by name (c35).
            foreach (var sp in chosenHere.OrderBy(Model.SpellName))
            {
                int id = sp, lvl = _spellLevel;
                known.Add(SpellRow(sp, false, false, () => { Choice.Spells.GetValueOrDefault(lvl)?.Remove(id); Validate(); RefreshScreen?.Invoke(); }));
            }
            available.ScrollTo(topA);
            known.ScrollTo(topK);
            if (cannot != null) cannot.Visible = false;
            Enable("OkButton", Plan != null && !Plan.ErrorsFor("spells", "spell-swap").Any() && leftTotal == 0);
        };
        // 换法术模式：右栏 = 这一环可忘掉的已知法术（点了就是要忘的，再点取消），左栏 = 同环能换进来的（选一个）。
        void RefreshSwap(LevelPlanView plan)
        {
            var levels = plan.SwapChoices.Keys.Where(l => plan.SwappableSpells.Any(k => k.Level == l)).OrderBy(l => l).ToList();
            if (levels.Count == 0) return;
            int forgetLevel = plan.SwappableSpells.FirstOrDefault(k => k.Spell == Choice.SpellSwapForget, (Spell: -1, Level: -1)).Level;
            if (_spellLevel < 0 || !levels.Contains(_spellLevel)) _spellLevel = forgetLevel >= 0 ? forgetLevel : levels[^1];
            int top = levels[^1];
            for (int l = 0; l < 10; l++)
            {
                if (tabs[l] is not { } t) continue;
                bool has = levels.Contains(l);
                t.Icon = l <= top ? A.Texture(l == 0 ? "ir_cantrips" : l <= 6 ? "ir_level" + l : "ir_level789") : null;
                t.Selected = false;
                t.Modulate = has && l != _spellLevel ? new Color(0.62f, 0.62f, 0.62f) : has ? Colors.White : new Color(0.35f, 0.35f, 0.35f);
            }
            if (remaining != null) remaining.Text = Choice.SpellSwapForget >= 0 && Choice.SpellSwapLearn < 0 ? "1" : "0";
            int topA = available.Top, topK = known.Top;
            available.Clear();
            known.Clear();
            int lvlHere = _spellLevel;
            foreach (var k in plan.SwappableSpells.Where(k => k.Level == lvlHere).OrderBy(k => Model!.SpellName(k.Spell)))
            {
                int id = k.Spell;
                var row = SpellRow(id, false, false, () =>
                {
                    Choice.SpellSwapForget = Choice.SpellSwapForget == id ? -1 : id;
                    Choice.SpellSwapLearn = -1;
                    Validate();
                    RefreshScreen?.Invoke();
                });
                row.Selected = Choice.SpellSwapForget == id;
                known.Add(row);
            }
            bool canLearn = forgetLevel == lvlHere && Choice.SpellSwapForget >= 0;
            foreach (var sp in (plan.SwapChoices.GetValueOrDefault(lvlHere) ?? new List<int>()).OrderBy(Model!.SpellName))
            {
                int id = sp;
                var row = SpellRow(id, true, !canLearn, () =>
                {
                    if (!canLearn) return;
                    Choice.SpellSwapLearn = Choice.SpellSwapLearn == id ? -1 : id;
                    Validate();
                    RefreshScreen?.Invoke();
                });
                row.Selected = Choice.SpellSwapLearn == id;
                available.Add(row);
            }
            if (empty != null) empty.Visible = false;
            if (levelName != null) levelName.Visible = false;
            available.ScrollTo(topA);
            known.ScrollTo(topK);
            if (cannot != null) cannot.Visible = false;
            int left = Pick() is { } pk ? Math.Max(0, (pk.AnyLevel > 0 ? pk.AnyLevel : pk.PerLevel.Values.Sum()) - Choice.Spells.Values.Sum(x => x.Count)) : 0;
            Enable("OkButton", !plan.ErrorsFor("spells", "spell-swap").Any() && left == 0);
        }
        _spellLevel = -1;
        RefreshScreen();
    }

    bool _swapMode;

    LevelPlanView.SpellPickView? Pick() => Plan?.Spells.FirstOrDefault(s => s.Needed);

    static int TopSpellLevel(LevelPlanView.SpellPickView pick) =>
        new[] { pick.MaxLevel }.Concat(pick.Choices.Keys).Concat(pick.Granted.Keys).Concat(pick.PerLevel.Keys).DefaultIfEmpty(0).Max();

    // ------------------------------------------------------------------ familiar / animal companion

    /// <summary>Which familiars this character's level offers, when the server said so; null for a new character.</summary>
    protected virtual bool? FamiliarRule => null;

    void OpenAssociate(bool companion)
    {
        bool pnp = !companion && (FamiliarRule ?? Model?.PnpFamiliarsDefault == true) && Model?.PnpFamiliars.Count > 0;
        if (!companion) Choice.PnpFamiliars = pnp;
        string table = companion ? "hen_companion" : pnp ? "prc_familiar" : "hen_familiar";
        if (ShowScreen("cg_familiar", Title(companion ? A.Tlk(1933) : A.Tlk(5607))) is not { } p || Model == null) return;
        var entries = companion ? Model.Companions : pnp ? Model.PnpFamiliars : Model.Familiars;
        WireStepButtons();
        var list = CgList.Attach(p, "FamListBox");
        // The record's combat box ends 197 px below the panel's origin, 10 above OK (l04).
        var record = CgRecord.Create(A, p.Node("CharacterSheet") is { } at ? at : p.ModelOrigin + new Vector2(9, -221), p.ModelOrigin.Y + 197);
        record.ShowCombat = true;
        // The server sends the original's fixed saves for a familiar (-1 each, no class saves: FamiliarRecordTests).
        record.CreationSaves = true;
        p.AddChild(record);
        // The name box: an edit over the layout's box (the original generates a name when the screen opens: c37).
        LineEdit? edit = null;
        if (p.Get<GuiList>("NameEditBox") is { } box)
        {
            box.Bar.Visible = false;
            foreach (var c in box.GetChildren().OfType<Control>()) if (c != box.Frame) c.Visible = false;
            edit = CgEdit.Over(A, p, box, 32);
            edit.TextChanged += t => { if (companion) Choice.CompanionName = t; else Choice.FamiliarName = t; };
        }
        string Generated() => CgNames.Random(A.Content, companion ? "animal" : "familiar");
        On("GenNameButton", () => { if (edit != null) { edit.Text = Generated(); if (companion) Choice.CompanionName = edit.Text; else Choice.FamiliarName = edit.Text; } });
        int Current() => companion ? Choice.Companion : Choice.Familiar;
        void Set(int id)
        {
            if (companion) Choice.Companion = id; else Choice.Familiar = id;
            Session.Request("chargen-associate", new { table, id, level = AssociateLevel });
            Validate();
            RefreshScreen?.Invoke();
        }
        if (Current() < 0) { if (companion) Choice.Companion = DefaultAssociate(true); else Choice.Familiar = DefaultAssociate(false); }
        if (!entries.ContainsKey(Current()))
        {
            int first = entries.Keys.OrderBy(k => k).FirstOrDefault();
            if (companion) Choice.Companion = first; else Choice.Familiar = first;
        }
        string name = companion ? Choice.CompanionName : Choice.FamiliarName;
        if (name.Length == 0) { name = CurrentAssociateName(companion); if (name.Length == 0) name = Generated(); }
        if (edit != null) edit.Text = name;
        if (companion) Choice.CompanionName = name; else Choice.FamiliarName = name;
        var rows = new Dictionary<int, CgButton>();
        var helps = new List<CgButton>();
        // hen_familiar / hen_companion row order (c37: Bat, Panther, Hell Hound, Imp ...).
        foreach (var e in entries.Values.OrderBy(e => e.Id))
        {
            int id = e.Id;
            string description = e.Description;
            var row = CgButton.Make(A, "ctl_cg_btn_famil", e.Name);
            row.Pressed += () => Set(id);
            // The row under the pointer shows its ? (helpbutton), which stays on the last row hovered; pressing it selects
            // the row and opens the creature's description in a scrolling message box (level-up).
            var help = RowButton(row, "helpbutton", "ctl_cg_btn_help", () =>
            {
                Set(id);
                ClassicPopup.OkScroll(this, A, CgKit.Clean(description));
            });
            help.Visible = false;
            helps.Add(help);
            row.MouseEntered += () => { foreach (var h in helps) h.Visible = h == help; };
            rows[id] = row;
            list?.Add(row);
        }
        Session.Request("chargen-associate", new { table, id = Current(), level = AssociateLevel });
        RefreshScreen = () =>
        {
            foreach (var (id, r) in rows) r.Selected = id == Current();
            var rec = AssociateRecord(table, Current(), AssociateLevel);
            record.Identity = rec is { } x && x.TryGetProperty("sheet", out var sh) ? AssociateIdentity(sh) : Array.Empty<string>();
            record.Fill(rec, "");
        };
        RefreshScreen();
    }

    static string[] AssociateIdentity(JsonElement sheet)
    {
        string S(string n) => sheet.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? NwnText.Strip(v.GetString() ?? "") : "";
        var classes = sheet.TryGetProperty("classes", out var cls)
            ? cls.EnumerateArray().Select(c => $"{NwnText.Strip(c.GetProperty("name").GetString() ?? "")} ({c.GetProperty("level").GetInt32()})").ToList()
            : new List<string>();
        return IdentityText.Lines(S("race"), S("alignment"), classes, UiLanguage.T).ToArray();
    }

    /// <summary>The associate a screen opens with: the one the character has, else the package's.</summary>
    protected abstract int DefaultAssociate(bool companion);
    protected virtual string CurrentAssociateName(bool companion) => "";
}

static class ObjectLet
{
    public static void Let<T>(this T o, Action<T> a) where T : class => a(o);
}
