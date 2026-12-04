using System.Diagnostics;
using OpenWinter.Aurora.Resources;
using OpenWinter.Client.Gameplay;
using OpenWinter.Client.UI;
using OpenWinter.Client.UI.Nui;
using OpenWinter.Content;
using OpenWinter.Game;
using OpenWinter.Net.Nwn.Bridge;
using OpenWinter.Net.Nwn.Session;
using OpenWinter.Net;
using Godot;

namespace OpenWinter.Client;

/// <summary>
/// Entry point. Single-player: hosts the server in-process over a loopback
/// connection and runs the client against it.
/// Command line (after --): --area resref, --appearance row, --capture dir,
/// --look x,y,z,yaw,pitch,dist (screenshot from a fixed viewpoint).
/// </summary>
public partial class Main : Node3D
{
    GameServer? _server;
    ClientSession _session = null!;
    OrbitCamera _camera = null!;
    PlayerInput _input = null!;
    public InventoryPanel Inventory = null!;
    public StorePanel Store = null!;
    public CharacterPanel Character = null!;
    public NuiManager Nui = null!;
    public JournalPanel Journal = null!;
    public MapPanel Map = null!;
    Minimap? _minimap;
    public ExaminePanel Examine = null!;
    public ClassPanelWindow ClassPanel = null!;
    public UI.GraftWindow Graft = null!;
    Interaction _interaction = null!;
    public SpellCasting Casting = null!;
    public SpellbookPanel Spellbook = null!;
    public QuickCastPanel QuickCast = null!;
    public ActionBar ActionBar = null!;
    UI.DM.DmUi _dm = null!;
    UI.HudParts.HudState? _hudState;
    ChatLog? _chatLog;
    double _accumulator;
    bool _attached;
    readonly Dictionary<string, string> _args = new();

    public override void _Ready()
    {
        var a = OS.GetCmdlineUserArgs();
        for (int i = 0; i < a.Length; i++)
            if (a[i].StartsWith("--")) _args[a[i][2..]] = i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[++i] : "true";
        OpenWinter.Client.Rendering.ForkShaderGlobals.Ensure(); // before any material compiles

        if (_args.TryGetValue("verify-module-content", out var moduleProbeDir))
        {
            async void Verify() => GetTree().Quit(await ModuleContentProbe.Run(this, moduleProbeDir));
            Verify();
            return;
        }

        if (_args.TryGetValue("verify-tile-occlusion", out var tileProbeDir))
        {
            async void Verify() => GetTree().Quit(await Views.TileOcclusionProbe.Run(this, tileProbeDir));
            Verify();
            return;
        }

        if (_args.TryGetValue("verify-doors", out var doorProbeDir))
        {
            async void Verify() => GetTree().Quit(await Views.DoorPresentationProbe.Run(this, doorProbeDir));
            Verify();
            return;
        }

        if (_args.TryGetValue("verify-hilite-occlusion", out var hiliteProbeDir))
        {
            async void Verify() => GetTree().Quit(await Rendering.HiliteOcclusionProbe.Run(this, hiliteProbeDir));
            Verify();
            return;
        }

        if (_args.TryGetValue("verify-shield-attachment", out var shieldProbeDir))
        {
            GetTree().Quit(Views.ShieldAttachmentProbe.Run(shieldProbeDir));
            return;
        }

        if (_args.TryGetValue("verify-trap-detection", out var trapProbeDir))
        {
            GetTree().Quit(Views.WorldFx.TrapDetectionProbe.Run(trapProbeDir));
            return;
        }

        if (_args.TryGetValue("verify-dm-radial", out var dmProbeDir))
        {
            GetTree().Quit(UI.RadialMenu.VerifyDmDirections(dmProbeDir));
            return;
        }

        if (_args.TryGetValue("verify-disappear-visibility", out var disappearProbeDir))
        {
            GetTree().Quit(Views.DisappearVisibilityProbe.Run(disappearProbeDir));
            return;
        }

        if (_args.TryGetValue("verify-potion-targeting", out var potionProbeDir))
        {
            GetTree().Quit(UI.RadialMenu.VerifyPotionTargeting(potionProbeDir));
            return;
        }

        // --fx-verbose: log every visual effect and world effect message (diagnosing effects in captures).
        if (_args.ContainsKey("fx-verbose")) Views.WorldFx.WorldFxPlayer.Verbose = true;
        // --visual-placeable-light "range,attenuation,energy": placeable light experiments.
        if (_args.TryGetValue("visual-placeable-light", out var pl))
        {
            var v = pl.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            (Views.StaticObjectView.PlaceableLightRange, Views.StaticObjectView.PlaceableLightAttenuation, Views.StaticObjectView.PlaceableLightEnergy) = (v[0], v[1], v[2]);
        }
        // --visual-particle-gamma "blended,additive,blended alpha": the powers applied to emitter colours, textures and opacity.
        if (_args.TryGetValue("visual-particle-gamma", out var pg))
        {
            var v = pg.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Rendering.Emitters.AuroraEmitter.ColorGamma = v[0];
            if (v.Length > 1) Rendering.Emitters.AuroraEmitter.AdditiveGamma = v[1];
            if (v.Length > 2) Rendering.Emitters.AuroraEmitter.BlendedAlphaGamma = v[2];
        }
        // --visual-creature-light "height,range scale,attenuation,energy[,shadow opacity]": torch light experiments (Views.CreatureLight).
        if (_args.TryGetValue("visual-creature-light", out var cl))
        {
            var v = cl.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            (Views.CreatureLight.Height, Views.CreatureLight.RangeScale, Views.CreatureLight.Attenuation, Views.CreatureLight.Energy) = (v[0], v[1], v[2], v[3]);
            if (v.Length > 4) Views.CreatureLight.ShadowOpacity = v[4];
        }
        if (_args.TryGetValue("visual-static-light", out var sl))
        {
            var v = sl.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            (Views.StaticObjectView.StaticLightRange, Views.StaticObjectView.StaticLightAttenuation, Views.StaticObjectView.StaticLightEnergy) = (v[0], v[1], v[2]);
        }
        UI.Kit.Palette.FontScale = Settings.Current.Interface.FontScale;   // the theme takes its sizes from it
        void PlayerContent(Preferences.GameSettings s) =>
            ResMan.UsePlayerContent(s.Gameplay.Workshop, s.Gameplay.PatchHaks);
        PlayerContent(Settings.Current);
        Settings.Changed += PlayerContent;
        TreeExiting += () => Settings.Changed -= PlayerContent;
        UI.Kit.GameTheme.Install(GetTree());
        Settings.Changed += FontSize;
        TreeExiting += () => Settings.Changed -= FontSize;
        void FontSize(Preferences.GameSettings s)
        {
            if (UI.Kit.Palette.FontScale == s.Interface.FontScale) return;
            UI.Kit.Palette.FontScale = s.Interface.FontScale;
            UI.Kit.GameTheme.Rebuild(GetTree());
        }
        UI.HudParts.Cursors.InstallPointer();
        // A player's install has no config/local.json: find the game, and keep OpenWinter's writes in its own user folder.
        var cfg = LocalConfig.Find(ProjectSettings.GlobalizePath("res://")) ?? LocalConfig.Detect(System.IO.Path.Combine(OS.GetUserDataDir(), "userdata"));
        if (cfg == null)
        {
            OS.Alert("Neverwinter Nights: Enhanced Edition was not found.\n\nInstall it from Steam, GOG or Beamdog, or create " +
                "config/local.json next to OpenWinter with its location:\n{ \"gameRoot\": \"C:/Path/To/Neverwinter Nights\" }", "OpenWinter");
            GetTree().Quit(1);
            return;
        }
        _cfg = cfg;
        UI.Kit.UiLanguage.Install(_cfg.Language);
        _paths = new GamePaths(_cfg.GameRoot, _cfg.UserRoot, _cfg.Language);
        OpenWinter.Game.Persistence.PersistenceSystem.SandboxRoot = _cfg.WriteRoot;
        InitFrontEnd(); // settings, loading screen, overlays (Main.FrontEnd.cs)
        UI.FrontEnd.FrontEndContent.Begin(_paths);
        // The original cursors come from the game data, which opens in the background.
        UI.FrontEnd.FrontEndContent.BaseAsync.ContinueWith(_ => Callable.From(UI.HudParts.Cursors.InstallPointer).CallDeferred());

        // Command-line play (development, captures) starts straight away; otherwise the main menu decides.
        TakeEditorPlay(); // Editor/Main.Editor.cs: a test play started from the editor
        if (_args.Keys.Any(k => k is "module" or "connect" or "connect-nwn" or "character" or "area" or "bench" or "look" or "dm" or "load" or "playtest" || k.StartsWith("capture") && k is not "capture-menu" and not "capture-classic" and not "capture-menu-switch"))
            StartGame();
        else if (_args.TryGetValue("capture-classic", out var classicDir))
            _ = UI.Classic.ClassicCapture.Run(this, classicDir, _args.GetValueOrDefault("classic-only"), _args.GetValueOrDefault("classic-models"),
                async () => await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame), () => GetTree().Quit());
        else if (BackToEditor()) { } // Editor/Main.Editor.cs: back from a test play
        else if (_args.TryGetValue("toolset", out var toolsetModule)) ShowToolset(toolsetModule); // Editor/Main.Editor.cs
        else if (_args.TryGetValue("editor", out var editorModule)) ShowEditor(editorModule); // Editor/Main.Editor.cs
        else ShowMainMenu();
    }

    LocalConfig _cfg = null!;
    GamePaths _paths = null!;

    /// <summary>Starts a game from the current arguments: --connect host[:port] to join a server, otherwise --module (default: the configured one) in single player.</summary>
    void StartGame()
    {
        var cfg = _cfg;
        var paths = _paths;
        var sw = Stopwatch.StartNew();
        IConnection client;
        if (_args.TryGetValue("connect", out var endpoint))
        {
            var parts = endpoint.Split(':');
            client = new NetClientConnection(parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 5121);
            GD.Print($"[client] connecting to {endpoint}");
        }
        else if (_args.TryGetValue("connect-nwn", out var nwnServer))
        {
            // An NWN:EE server running WSNetLayer: ws://host:port, or wss:// behind a TLS proxy.
            var keyArg = _args.GetValueOrDefault("nwn-key", System.IO.Path.Combine(cfg.UserRoot, "cdkey.ini"));
            var key = keyArg == "generate" ? NwnCdKey.Generate() : NwnCdKey.FromIni(keyArg);
            client = new NwnBridgeConnection(new NwnBridgeOptions(new Uri(nwnServer), key, _args.GetValueOrDefault("password", ""))
            {
                RecordTo = _args.GetValueOrDefault("nwn-record"), // every frame, for diagnostics and replay tests
                Log = GD.Print,
            }, new NwnResManData(paths));
            GD.Print($"[client] connecting to NWN server {nwnServer} with CD key {key.PublicKey}");
        }
        else
        {
            var rm = ResMan.ForModule(paths, _args.GetValueOrDefault("module", cfg.Module));
            if (ScriptDir() is { } scriptDir) rm.AddFirst(new DirectorySource(scriptDir));
            if (_args.ContainsKey("capture-fx")) Views.WorldFx.FxCapture.AddTestScripts(rm);
            var world = new World(rm);
            // Single player's difficulty is the player's option (--difficulty for captures and the visual harness).
            world.GameDifficulty = int.TryParse(_args.GetValueOrDefault("difficulty"), out var difficulty) ? Math.Clamp(difficulty, 1, 4) : Settings.Current.Gameplay.Difficulty;
            // 便利性调整（mod 包）：整包装上才出现开关，包里的开关各自默认关。
            world.UnlimitedCantrips = Mods.Enabled(Mods.Convenience) && Settings.Current.Convenience.UnlimitedCantrips;
            world.EpicAttackProgression = Mods.Enabled(Mods.Convenience) && Settings.Current.Convenience.EpicAttacks;
            world.ArchvAllSpells = Mods.Enabled(Mods.Convenience) && Settings.Current.Convenience.ArchvAllSpells;
            world.FiveESpellPrep = Mods.Enabled(Mods.Convenience) && Settings.Current.Convenience.FiveESpellPrep;
            world.BuffInstant = Mods.Enabled(Mods.Convenience) && Settings.Current.Convenience.BuffInstant;
            world.CharGenRoll = Mods.Enabled(Mods.Convenience) && Settings.Current.Convenience.CharGenRoll;
            world.PnpOffChoice = Settings.Current.Gameplay.PnpOff;
            world.PnpOff2Choice = Settings.Current.Gameplay.PnpOff2;
            world.NeutralClericsInflict = Settings.Current.Gameplay.NeutralClericsInflict;
            {
                void Convenience(Preferences.GameSettings s)
                {
                    if (_server == null) return;
                    _server.World.UnlimitedCantrips = Mods.Enabled(Mods.Convenience) && s.Convenience.UnlimitedCantrips;
                    _server.World.EpicAttackProgression = Mods.Enabled(Mods.Convenience) && s.Convenience.EpicAttacks;
                    _server.World.ArchvAllSpells = Mods.Enabled(Mods.Convenience) && s.Convenience.ArchvAllSpells;
                    _server.World.FiveESpellPrep = Mods.Enabled(Mods.Convenience) && s.Convenience.FiveESpellPrep;
                    _server.World.BuffInstant = Mods.Enabled(Mods.Convenience) && s.Convenience.BuffInstant;
                    _server.World.CharGenRoll = Mods.Enabled(Mods.Convenience) && s.Convenience.CharGenRoll;
                    _server.World.PnpOffChoice = s.Gameplay.PnpOff;
                    _server.World.PnpOff2Choice = s.Gameplay.PnpOff2;
                    _server.World.NeutralClericsInflict = s.Gameplay.NeutralClericsInflict;
                }
                Settings.Changed += Convenience;
                TreeExiting += () => Settings.Changed -= Convenience;
            }
            if (!_args.ContainsKey("difficulty"))
            {
                void Difficulty(Preferences.GameSettings s) { if (_server != null) _server.World.GameDifficulty = s.Gameplay.Difficulty; }
                Settings.Changed += Difficulty;
                TreeExiting += () => Settings.Changed -= Difficulty;
            }
            world.EnableScripts();
            world.Scripts!.Log = line => { GD.Print(line); VisualLog(line); };
            // A loaded game keeps the rules it was saved with; a new one starts with the player's choice.
            if (!_args.ContainsKey("load")) world.ClassicChoice = Settings.Current.Gameplay.ClassicRules;
            if (!_args.ContainsKey("load")) world.TurnBasedChoice = Settings.Current.Gameplay.TurnBased;
            if (!_args.ContainsKey("load"))
                foreach (var (code, newVersion) in Settings.Current.Gameplay.SystemChoices()) world.SystemChoices[code] = newVersion;
            world.LoadModule();
            // Party control: a new game starts with the player's choice (a saved game keeps its own, a module variable decides).
            if (!_args.ContainsKey("load") && !OpenWinter.Game.Players.ForkPartyControl.FixedByModule(world))
                OpenWinter.Game.Players.ForkPartyControl.Choose(world, Settings.Current.Gameplay.PartyControl);
            _server = new GameServer(world, new ServerOptions
            {
                StartArea = _args.GetValueOrDefault("area"), // the module's entry point unless --area
                DefaultAppearance = int.TryParse(_args.GetValueOrDefault("appearance"), out var app) ? app : -1,
                DefaultCharacter = _args.GetValueOrDefault("character"),
                DevCommands = true,
                // Single player plays from the local vault; --character skips the selection screen.
                CharacterSelection = true,
                Vault = VaultMode.Local,
                DMPassword = _args.GetValueOrDefault("dm-password", ""), // local games take DMs (--dm)
                SaveGames = true,
                ServeContent = true, // Module presentation resources use the same verified transfer as remote games.
                ModulePath = _args.GetValueOrDefault("module", cfg.Module),
                LoadOnLogin = _args.GetValueOrDefault("load"), // Load Game / Continue from the main menu
            });
            GD.Print($"[server] module loaded: {world.Areas.Count} areas in {sw.ElapsedMilliseconds} ms");
            if (int.TryParse(_args.GetValueOrDefault("hour"), out var hour)) world.Clock.Set(hour, 0, 0, 0);
            var (loop, serverEnd) = LoopbackConnection.CreatePair();
            _server.Accept(serverEnd);
            client = loop;
        }
        _session = new ClientSession { Name = "Session", Connection = client, Paths = paths };
        AddChild(_session);
        _camera = new OrbitCamera { Current = true };
        AddChild(_camera);
        AddChild(new Rendering.HiliteGlow { Camera = _camera });
        AddChild(new Rendering.Vignette { Session = _session });
        AddChild(new Rendering.Shaders.PostProcess { Session = _session, Camera = _camera });
        _input = new PlayerInput { Session = _session, Camera = _camera };
        AddChild(_input);
        var hudState = _hudState = new UI.HudParts.HudState(_session);
        var hud = new Hud { Session = _session, Camera = _camera, State = hudState };
        AddChild(hud);
        var chat = _chatLog = new ChatLog { Session = _session };
        hud.AddChild(chat);
        _session.ChatReceived += chat.Add;
        // Content download progress shows on the loading screen.
        var dialog = new DialogPanel { Reply = choice => _session.Send(new DialogReplyMessage { Choice = choice }.Write()), Session = _session, Camera = _camera };
        // Conversations get their own layer above the HUD and above script fades (PlayerFx, layer 5): cutscene mode
        // hides the HUD, and cutscene and narrator lines are often spoken over a black screen.
        var dialogLayer = new CanvasLayer { Layer = 6, Name = "Dialog" };
        AddChild(dialogLayer);
        dialogLayer.AddChild(dialog);
        _session.DialogReceived += dialog.ShowStep;
        // The conversation takes the bottom of the screen: the chat steps aside while it's open.
        dialog.VisibilityChanged += () => chat.Visible = !dialog.Visible;
        Inventory = InventoryPanel.Create(_session);
        hud.AddChild(Inventory);
        Store = StorePanel.Create(_session, Inventory);
        hud.AddChild(Store);
        _input.ToggleInventory = Inventory.Toggle;
        Character = CharacterPanel.Create(_session);
        hud.AddChild(Character);
        _input.ToggleCharacter = Character.Toggle;
        Nui = new NuiManager { Session = _session, JuiDirectory = ScriptDir() };
        hud.AddChild(Nui);
        Journal = JournalPanel.Create(_session);
        // The original prints the journal line in yellow (255, 255, 1 in scene journalpc).
        Journal.Updated += text => chat.Feedback(text, "#ffff00");
        Journal.AttentionChanged += () => hud.Menu?.Attention("Journal", Journal.Attention);
        hud.AddChild(Journal);
        _input.ToggleJournal = Journal.Toggle;
        Map = MapPanel.Create(_session);
        hud.AddChild(Map);
        _input.ToggleMap = Map.Toggle;
        // ui-world: the minimap, top-right (the lead places it in the HUD).
        _minimap = new Minimap { Session = _session, OpenMap = Map.Toggle, SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter };
        hud.AttachMinimap(_minimap);
        Examine = ExaminePanel.Create(_session);
        hud.AddChild(Examine);
        Inventory.Examine = Examine.Examine;
        Store.Examine = Examine.Examine;
        var loot = ContainerPanel.Create(_session, Inventory);
        loot.Examine = Examine.Examine;
        hud.AddChild(loot);
        var barter = BarterPanel.Create(_session, Inventory);
        barter.Examine = Examine.Examine;
        hud.AddChild(barter);
        var hover = new UI.HudParts.ObjectLabel();
        hover.Visible = false;
        hud.AddChild(hover);
        _interaction = new Interaction { Session = _session, Camera = _camera, HoverLabel = hover, ShowPlayerNames = _server == null, Examine = Examine.Examine };
        AddChild(_interaction);
        hud.Interaction = _interaction;
        Inventory.PickGround = _interaction.PickGround;
        _interaction.CarryGroundItem = Inventory.CarryGroundItem;
        // Over-head speech has its own layer: cutscene mode hides the HUD but not what creatures say.
        var speechLayer = new CanvasLayer { Layer = 2, Name = "Speech" };
        AddChild(speechLayer);
        var speech = new UI.HudParts.SpeechText { Session = _session, Camera = _camera, Interaction = _interaction };
        speechLayer.AddChild(speech);
        _session.SpeechReceived += speech.Say;
        AddChild(new UI.HudParts.Cursors { Session = _session, Interaction = _interaction, State = hudState });
        _session.Space.AddChild(new CommandReticle { Session = _session });
        var effects = new Views.EffectPlayer { Session = _session };
        AddChild(effects);
        _session.NotifyReceived += effects.Handle;
        Casting = new SpellCasting { Session = _session, Interaction = _interaction };
        hud.FormSlot.AddChild(new FormAbilityBar { Session = _session, Casting = Casting }); // needs Casting
        Spellbook = SpellbookPanel.Create(_session, Casting);
        // 「快速增益 → 对队友施放」要挑人，队伍名单直接从 HUD 状态取
        Spellbook.PartySource = () => _hudState?.Party ?? (IReadOnlyList<UI.HudParts.Vitals>)Array.Empty<UI.HudParts.Vitals>();
        hud.AddChild(Spellbook);
        QuickCast = QuickCastPanel.Create(_session, Casting);
        // 快速增益的「队友」标签要列队伍成员；✎ 打开法术书编对应方案
        QuickCast.PartySource = () => _hudState?.Party ?? (IReadOnlyList<UI.HudParts.Vitals>)Array.Empty<UI.HudParts.Vitals>();
        QuickCast.SelfNameSource = () => _hudState?.Self?.Name;
        QuickCast.EditBuffPlan = target => Spellbook.ShowBuffPlan(target);
        Gameplay.BuffSet.OwnerSource = () => _hudState?.Self?.Name;
        hud.AddChild(QuickCast);
        // Action bar, radial (right-click) menu and abilities window (K).
        ActionBar = new ActionBar { Session = _session, Casting = Casting };
        hud.ActionBarSlot.AddChild(ActionBar);
        hud.TurnSlot.AddChild(new TurnBar { Session = _session });
        // 回合制先攻条（屏幕上方）+ 玩家回合的行动范围圈（脚下半透明圆）
        var initiative = new UI.InitiativeBar { Session = _session };
        initiative.FocusOn = FocusTurn;
        // 先攻条的高亮通道：当前行动者一直亮、悬浮头像亮对应生物（都走 ObjectFx 的悬停通道，直接改 Hilite 会被它每帧清掉）
        initiative.SetTurnHighlight = v => _interaction.TurnHighlight = v;
        // 换人（含新回合）：还没轮到的生物停掉手上的动作/动画，回到常规战斗站姿
        initiative.SettleOthers = (ids, current) =>
        {
            foreach (var id in ids)
            {
                if (id == current) continue;
                if (_session.Objects.TryGetValue(id, out var v) && IsInstanceValid(v) && v is Views.CreatureView cv && cv.Animator is { } an)
                {
                    an.SetDrive(MovementMode.Stand);
                    an.StopGesture();
                }
            }
        };
        initiative.SetHoverHighlight = v => _interaction.BoardHover = v;
        // 右键先攻条上的头像 = 右键那个生物（同一个径向菜单，弹在鼠标位置）
        initiative.OpenRadial = id =>
        {
            if (_session.Objects.TryGetValue(id, out var view) && IsInstanceValid(view))
                _interaction.OpenRadial?.Invoke(view, GetViewport().GetMousePosition());
        };
        hud.InitiativeSlot.AddChild(initiative);
        hud.AddChild(new UI.TurnRange { Session = _session });
        hud.PowerAttackSlot.AddChild(new PowerAttackChip { Session = _session });
        hud.ExpertiseSlot.AddChild(new PowerAttackChip { Session = _session, Kind = "ea" });
        PowerAttackWindow.Layer = hud;
        // The class panel (the dragonkith's dragon, metamagic waiting on the next spell, ...): the server describes it, the
        // window draws it; the action bar's button appears once there is something to show.
        ClassPanel = ClassPanelWindow.Create();
        (ClassPanel.Book, ClassPanel.User) = AbilityServices.For(_session, Casting);
        ClassPanel.SelectObject = id => _hudState?.Select(id);
        ClassPanel.Poll = () => _session.Request(ClassPanelWindow.NotifyKind);
        ClassPanel.User!.PanelPress = ClassPanel.PressSlot;   // a panel button kept on the quickbar
        hud.AddChild(ClassPanel);
        ClassPanelNotice.Watch(ClassPanel, hud);
        _session.NotifyReceived += m => { if (m.Kind == ClassPanelWindow.NotifyKind) ClassPanel.Receive(System.Text.Json.JsonDocument.Parse(m.Json).RootElement); };
        ActionBar.ClassPanel = ClassPanel;
        // The status channel (ForkStatus): rows without a group are the strip's chips, rows with one join the class panel.
        hud.Status.User = ClassPanel.User;
        // The graft panel (request 234): a script opens it ("graft-panel"); the class panel's Grafts group gets a button for it.
        Graft = UI.GraftWindow.Create(_session);
        hud.AddChild(Graft);
        hud.Status.Grouped = rows => ClassPanel.SetStatusGroups(UI.GraftWindow.WithOpenRow(rows), r =>
        {
            if (r.Act == UI.GraftWindow.OpenAct) Graft.Open(0);
            else hud.Status.Press(r);
        });
        // The key works under both interfaces (the classic one has no button for it); nothing to show, nothing opens.
        _input.ToggleClassPanel = () => { if (ClassPanel.Visible || ClassPanel.Groups.Count > 0) ClassPanel.Toggle(); };
        hud.AddChild(new CraftWindow { Session = _session });
        hud.QuickbarSlot2.AddChild(new ActionBar { Session = _session, Casting = Casting, Main = ActionBar, RowPage = 1 });
        hud.QuickbarSlot3.AddChild(new ActionBar { Session = _session, Casting = Casting, Main = ActionBar, RowPage = 2 });
        Spellbook.AddToQuickbar = ActionBar.Add;
        Spellbook.AddSlotToQuickbar = ActionBar.Add;
        Inventory.Radial = new RadialMenu { Session = _session, Casting = Casting, Examine = Examine.Examine };
        hud.AddChild(Inventory.Radial);
        _session.ControlledChanged += _ =>
        {
            _interaction.Targeting = null;
            Inventory.Radial.Close();
            GetViewport().GuiCancelDrag();
        };
        hud.AddChild(AbilitiesPanel.Create(_session, Casting));
        _input.ToggleSpellbook = Spellbook.Toggle;
        _input.ToggleQuickCast = QuickCast.Toggle;
        var players = PlayerListPanel.Create(_session);
        hud.AddChild(players);
        _input.OpenPlayerList = players.Toggle;
        var quickChat = new QuickChatMenu { Session = _session };
        hud.AddChild(quickChat);
        _input.OpenQuickChat = quickChat.Toggle;
        _input.KeyboardMenuOpen = () => quickChat.CapturingKeys;
        _input.CycleInventory = Inventory.Cycle;
        _input.ToggleGui = () => hud.Visible = !hud.Visible;
        _input.Feedback = text => chat.Feedback(text);
        _input.SinglePlayer = _server != null;
        _input.HudState = hudState;
        _input.Interaction = _interaction;
        var spellFx = new Views.SpellFx { Session = _session, Effects = effects };
        AddChild(spellFx);
        _session.NotifyReceived += spellFx.Handle;
        var playerFx = new PlayerFx { Session = _session, Camera = _camera, Hud = hud, Dialog = dialog, Chat = chat, Input_ = _input, Interaction = _interaction, EffectsHost = hud.Player.Effects };
        AddChild(playerFx);
        // buff 列表窗口：点屏幕右上角 buff 图标条打开（数据来自 active-effects，和图标条同源）
        var buffs = new BuffsWindow
        {
            Session = _session,
            Source = () => playerFx.Buffs,
            Poll = () => _session.Request("active-effects"),
        };
        AddChild(buffs);
        AddChild(new IncarnumWindow { Session = _session });
        playerFx.OpenBuffs = buffs.Toggle;
        // PRC8 windows with a panel of our own open that panel instead (C-PRC舊介面盤點). Not PRC8's spellbook yet: its
        // incarnum and rune scar pages have no panel here.
        Nui.Replaced["prc_psi_cfg"] = Spellbook.ShowPsionics;
        Nui.Replaced["nui_prc_power_attack_window"] = () => PowerAttackWindow.OpenPrc(_session);
        Nui.Replaced["DurationNUI"] = () => { if (!buffs.Visible) buffs.Toggle(); };        AddChild(new GuiPanels { Session = _session, Input_ = _input }); // SetGuiPanelDisabled, PopUpGUIPanel, GUI events
        var saves = SaveLoadPanel.Create(_session);
        saves.Input_ = _input;
        saves.Feedback = text => chat.Feedback(text);
        hud.AddChild(saves);
        // Single player: the death panel can load a game. The HUD may be hidden (a cutscene); the save list lives in it.
        if (_server != null) playerFx.LoadGame = () => { hud.Visible = true; saves.Open(SaveLoadPanel.Mode.Load); };
        saves.VisibilityChanged += () => { if (!saves.Visible) playerFx.SavesClosed(); };
        playerFx.ExitGame = ExitToMainMenu;
        var select = CharacterSelectPanel.Create(_session, _paths.UserFolder("localvault"));
        // New characters are saved to the sandboxed user folder in development runs.
        if (cfg.WriteRoot != null) select.ExtraVaults.Add(System.IO.Path.Combine(cfg.WriteRoot, "localvault"));
        if (_server != null)
            select.Rules = new CharacterSelectPanel.RulesChooser(
                () => _server.World.ClassicRules,
                () => _server.World.RulesFixedByModule,
                classic =>
                {
                    _server.World.ChooseRules(classic);
                    Settings.Update(s => s.Gameplay.ClassicRules = classic);
                },
                () => !Settings.Current.Gameplay.HideRulesNotice,
                () => Settings.Update(s => s.Gameplay.HideRulesNotice = true));
        // Turn-based combat (unfinished), next to the rules choice: the host chooses, a module that sets it itself decides.
        if (_server != null)
            select.TurnBased = new CharacterSelectPanel.TurnBasedChooser(
                () => _server.World.TurnBasedWanted,
                () => _server.World.TurnBasedFixedByModule,
                on =>
                {
                    _server.World.ChooseTurnBased(on);
                    Settings.Update(s => s.Gameplay.TurnBased = on);
                });
        // Party control (test version), beside it: the same arrangement, read live from the module (it goes with saved games).
        if (_server != null)
            select.PartyControl = new CharacterSelectPanel.TurnBasedChooser(
                () => OpenWinter.Game.Players.ForkPartyControl.Enabled(_server.World),
                () => OpenWinter.Game.Players.ForkPartyControl.FixedByModule(_server.World),
                on =>
                {
                    OpenWinter.Game.Players.ForkPartyControl.Choose(_server.World, on);
                    Settings.Update(s => s.Gameplay.PartyControl = on);
                });
        // The replaced systems, next to the rules choice, the same way.
        if (_server != null)
            select.Systems = new CharacterSelectPanel.SystemsChooser(
                () => OpenWinter.Game.Rules.ForkSystems.All(_server.World)
                    .Select(s => new CharacterSelectPanel.SystemEntry(s.Code, s.Name, s.Description, _server.World.SystemWanted(s.Code), _server.World.SystemFixedByModule(s.Code)))
                    .ToList(),
                () => _server.World.SystemsLocked,
                (code, newVersion) =>
                {
                    _server.World.ChooseSystem(code, newVersion);
                    Settings.Update(s => s.Gameplay.ChooseSystem(code, newVersion));
                });
        hud.AddChild(select);
        UI.CharGen.LanguageRuleSwitch.Host = () => _server?.World;
        var chargen = UI.CharGen.CharGenWindow.Create(_session);
        hud.AddChild(chargen);
        select.NewCharacterRequested = chargen.Open;
        chargen.Cancelled = () => { if (_session.ControlledId == 0) select.Reopen(); };
        // The classic interface's creation and level-up (client/UI/Classic/Creation) take over in classic mode.
        UI.Classic.Creation.ClassicCreation.Wire(hud, _session, select, chargen, _server != null);
        var levelUp = UI.CharGen.LevelUpWindow.Create(_session);
        levelUp.SinglePlayer = _server != null;
        hud.AddChild(levelUp);
        // Spells an earlier version lost: the server offers them again once the player is in the game.
        hud.AddChild(UI.CharGen.SpellRelearnWindow.Create(_session));
        UI.PackMissingNotice.Watch(_session, hud);
        Character.LevelUpRequested = () => UI.Classic.Creation.ClassicCreation.OpenLevelUp(levelUp.Open);
        hud.OpenCharacter = Character.Toggle;
        hud.OpenInventory = Inventory.Toggle;
        hud.OpenSpellbook = Spellbook.Toggle;
        hud.OpenJournal = Journal.Toggle;
        hud.OpenMap = Map.Toggle;
        hud.Rest = () => _session.Request("rest");
        if (Inventory.Radial != null) Inventory.Radial.LevelUpFor = id => levelUp.Open(id);
        hud.OpenLevelUp = () => UI.Classic.Creation.ClassicCreation.OpenLevelUp(levelUp.Open);
        hud.OpenMenu = () => GameMenu?.Toggle();
        if (_args.TryGetValue("capture-select", out var selectDir)) _ = CaptureSelect(selectDir, select);
        var worldFx = new Views.WorldFx.WorldFxPlayer { Name = "WorldFx", Session = _session, Camera = _camera };
        _interaction.TrapUnder = point => worldFx.Traps?.At(point);
        AddChild(worldFx);
        _session.NotifyReceived += worldFx.Handle;
        if (_args.TryGetValue("capture-chargen", out var chargenDir)) _ = CaptureChargen(chargenDir, select, chargen, levelUp);
        if (_args.TryGetValue("capture-graft", out var graftDir)) _ = CaptureGraft(graftDir, select);
        if (_args.TryGetValue("capture-verify", out var verifyDir)) CaptureVerify(verifyDir, select, chargen, levelUp); // client/MainVerifyCapture.cs
        if (_args.TryGetValue("capture-classic-chargen", out var classicChargenDir)) _ = UI.Classic.Creation.CreationCapture.Run(classicChargenDir, select, _session, Shot, Wait, () => GetTree().Quit());
        // Chat entry and the Dungeon Master client (dormant unless the server says we are a DM: --dm [--dm-password pw]).
        var chatInput = new UI.DM.ChatInput { Session = _session };
        hud.AddChild(chatInput);
        _dm = UI.DM.DmUi.Create(_session, _camera, _interaction, chat, chatInput);
        AddChild(_dm);
        // 城主工具台（Ctrl+D）：非城主時 ToggleBoard 直接忽略，所以一般玩家按了不會有反應。
        _input.OpenDmBoard = _dm.ToggleBoard;
        AttachFrontEnd(hud, saves, select); // loading screen, game menu, options (Main.FrontEnd.cs)
        AttachPortal(chat); // ActivatePortal's prompt (Main.Portal.cs)
        // The classic interface (Options → Interface → Interface style, or --ui classic) replaces the modern pieces it has built.
        // Its context is kept so the style can be switched during play (Main.FrontEnd.cs ApplyInterfaceStyle).
        _classic = new UI.Classic.ClassicContext
        {
            Main = this, Session = _session, Camera = _camera, Input = _input, Interaction = _interaction, Casting = Casting, State = hudState,
            Hud = hud, Chat = chat, ChatInput = chatInput, Dialog = dialog, Inventory = Inventory, Store = Store, Loot = loot,
            Character = Character, Spellbook = Spellbook, Journal = Journal, Map = Map, Examine = Examine, ActionBar = ActionBar,
            Players = players, LevelUp = levelUp, GameMenu = GameMenu,
        };
        _session.ModuleCleared += () =>
        {
            WindowStack.CloseAll();
            Nui.CloseAll();
            dialog.ShowStep(new DialogMessage { Ended = true });
            _interaction.Targeting = null;
            Casting.Info.Clear();
        };
        if (Settings.Current.Interface.Classic) UI.Classic.ClassicGame.Attach(_classic);
        // Modern 界面也可以只用原版轮盘（Options → Interface → 原版轮盘）；Classic 时由上面的 Attach 接管。
        UI.Classic.ClassicHud.ApplyModernRadial(_classic);
        if (_args.TryGetValue("capture-frontend", out var frontDir)) _ = CaptureFrontEnd(frontDir);
        client.Send(new HelloMessage
        {
            PlayerName = _args.GetValueOrDefault("name", "Player"), PlayerKey = PlayerKey(), AreaReadyHandshake = true,
            // On an NWN server, --character picks that server-vault character without the selection screen.
            CharacterResRef = _args.ContainsKey("connect-nwn") ? _args.GetValueOrDefault("character", "") : "",
            DM = _args.ContainsKey("dm") || _args.ContainsKey("capture-dm"), DMPassword = _args.GetValueOrDefault("dm-password", ""),
            PortalWaypoint = _args.GetValueOrDefault("portal-waypoint", ""), // arriving through ActivatePortal (Main.Portal.cs)
            Password = _args.GetValueOrDefault("password", ""),
            DeviceProperties = DeviceProperties(),
        }.Write());
        _session.AreaLoaded += () => GD.Print($"[client] area loaded at {sw.ElapsedMilliseconds} ms");
        if (_args.TryGetValue("capture-prologue", out var prologueDir)) _ = CapturePrologue(prologueDir);
        if (_args.TryGetValue("capture-nwn-chargen", out var nwnChargenDir)) _ = CaptureNwnChargen(nwnChargenDir);
        if (_args.TryGetValue("mp-trace", out var mpDir)) StartMultiplayerTrace(mpDir, effects, hudState); // client/MainMultiplayerTrace.cs
        if (_args.ContainsKey("playtest")) StartPlaytest(hud); // client/Playtest/Main.Playtest.cs
    }

    /// <summary>
    /// What scripts can read about this client with GetPlayerDeviceProperty, as the original client advertises it:
    /// the window size, the interface scale in percent (what CCOH picks its font tables by) and the large-font option.
    /// Only what is known goes in; the rest stays unavailable (-1).
    /// </summary>
    Dictionary<string, int> DeviceProperties()
    {
        var size = GetTree().Root.Size;
        var ui = Settings.Current.Interface;
        int scale = (int)Math.Round((ui.Classic ? ui.ClassicScale(size.X, size.Y) : ui.EffectiveScale(size.Y)) * 100);
        return new(StringComparer.Ordinal)
        {
            ["gui_width"] = size.X, ["gui_height"] = size.Y, ["gui_scale"] = scale, ["ui.scale"] = scale,
            ["ui.large-font"] = ui.HighResolutionFont ? 1 : 0,
        };
    }

    public override void _PhysicsProcess(double delta)
    {
        // A held single-player game stands still on screen too (a multiplayer world goes on whatever this window does).
        if (_session != null) _session.LocalPause = _server != null && WorldPaused;
        if (_server == null || WorldPaused) return; // client of a remote server, still on the main menu, or paused in a menu
        _accumulator += delta;
        float step = 1f / GameServer.TickRate;
        while (_accumulator >= step)
        {
            _server.Tick(step);
            _accumulator -= step;
        }
    }

    uint _cameraControlledId;

    /// <summary>
    /// 回合制：轮到某个生物行动时把镜头对到它身上；<paramref name="id"/> = 0 或轮到自己时切回自己。
    /// 玩家一走动就切回自己（不然镜头盯着敌人、人却已经在跑了，最容易迷路）。
    /// </summary>
    // 镜头平滑过渡：借一个锚点节点从当前位置飘到新的行动者，到位后再把 Target 换成真正的生物
    Node3D? _focusAnchor;
    Node3D? _focusGoal;

    void FocusTurn(uint id)
    {
        if (!_attached || _session == null) return;
        if (id == 0 || id == _session.ControlledId)
        {
            GlideToView(_session.Controlled);
            return;
        }
        if (_session.Objects.TryGetValue(id, out var view) && IsInstanceValid(view)) GlideToView(view);
    }

    /// <summary>把镜头**平滑**移到一个对象上（锚点插值，避免跳变）；null 时什么都不做。</summary>
    void GlideToView(Node3D? view)
    {
        if (view == null) return;
        if (_focusAnchor != null && IsInstanceValid(_focusAnchor) && _camera.Target == _focusAnchor && _focusGoal == view) return;
        if (_camera.Target == view && _focusGoal == null) return;
        _focusGoal = view;
        if (_focusAnchor == null || !IsInstanceValid(_focusAnchor))
        {
            _focusAnchor = new Node3D();
            _session.Space.AddChild(_focusAnchor);
            // 从当前镜头焦点起步，而不是从生物身上起步
            _focusAnchor.Position = _camera.Target is { } t && IsInstanceValid(t) ? t.Position : view.Position;
        }
        _camera.Target = _focusAnchor;
    }

    public override void _Process(double delta)
    {
        OpenWinter.Client.Diag.FrameLog.Sample(delta);
        if (_session == null) return; // still on the main menu
        // 平滑跟随：锚点朝目标移动，到位后换成真正的生物。
        // 目标被销毁 / 锚点丢了 / 拖太久，都要能回到玩家自己身上，不能把镜头永久锁死在某个锚点上。
        if (_focusAnchor != null || _focusGoal != null)
        {
            bool anchorOk = _focusAnchor != null && IsInstanceValid(_focusAnchor);
            bool goalOk = _focusGoal != null && IsInstanceValid(_focusGoal) && _focusGoal.IsInsideTree();
            if (!anchorOk || !goalOk)
            {
                _camera.Target = _session.Controlled is { } back && IsInstanceValid(back) ? back : null;
                if (anchorOk) _focusAnchor!.QueueFree();
                _focusAnchor = null;
                _focusGoal = null;
            }
            else
            {
                var to = _focusGoal!.Position;
                var d = _focusAnchor!.Position.DistanceTo(to);
                if (d < 0.15f) { _camera.Target = _focusGoal; _focusGoal = null; _focusAnchor!.QueueFree(); _focusAnchor = null; }
                else _focusAnchor!.Position = _focusAnchor.Position.Lerp(to, Mathf.Clamp((float)(6.0 * delta), 0f, 1f));
            }
        }
        // 镜头被先攻条借走时，玩家一按下移动键就还回来
        if (_attached && _camera.Target != null && _session.Controlled is { } actor && _camera.Target != actor
            && Gameplay.PlayerInput.KeyInput != Vector2.Zero)
        {
            _camera.Target = actor;
            _camera.Snap();
        }
        // A loaded game (or area change) replaces the player's view: follow the new one.
        if (_attached && _session.Controlled is { } now && (_cameraControlledId != _session.ControlledId || _camera.Target == null || !IsInstanceValid(_camera.Target))) { _cameraControlledId = _session.ControlledId; _camera.Target = now; _camera.Snap(); }
        if (_attached || _session.Controlled == null) return;
        _attached = true;
        _cameraControlledId = _session.ControlledId;
        _camera.Target = _session.Controlled;
        _camera.Snap();
        if (_args.TryGetValue("look", out var look)) _ = Look(look);
        else if (_args.TryGetValue("capture", out var dir)) _ = Capture(dir);
        else if (_args.TryGetValue("capture-ui", out var uiDir)) _ = CaptureUi(uiDir);
        else if (_args.TryGetValue("capture-class-panel", out var classPanelDir)) _ = CaptureClassPanel(classPanelDir);
        else if (_args.TryGetValue("capture-moon", out var moonDir)) _ = CaptureMoon(moonDir);
        else if (_args.TryGetValue("capture-lycan", out var lycanDir)) _ = CaptureLycan(lycanDir);
        else if (_args.TryGetValue("capture-lycan-panel", out var lycanPanelDir)) _ = CaptureLycanPanel(lycanPanelDir);
        else if (_args.TryGetValue("capture-lycan-real", out var lycanRealDir)) _ = CaptureLycanReal(lycanRealDir);
        else if (_args.TryGetValue("capture-action-queue", out var actionQueueDir)) _ = CaptureActionQueue(actionQueueDir);
        else if (_args.TryGetValue("capture-drop-freeze", out var dropFreezeDir)) _ = CaptureDropFreeze(dropFreezeDir);
        else if (_args.TryGetValue("capture-hotbar-state", out var hotbarStateDir)) _ = CaptureHotbarState(hotbarStateDir);
        else if (_args.TryGetValue("capture-classic-rest", out var restDir)) _ = UI.Classic.ClassicRestCapture.Run(restDir, Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-quickbar", out var quickbarDir)) _ = QuickbarCapture.Run(quickbarDir, _session, ActionBar, Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-quickbar-radial", out var quickbarRadialDir))
            _ = QuickbarRadialCapture.Run(quickbarRadialDir, ActionBar, GetTree().Root.FindChildren("*", "Control", true, false).OfType<RadialMenu>().First(), Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-hud", out var hudDir)) _ = CaptureHud(hudDir);
        else if (_args.TryGetValue("capture-nwn", out var nwnDir)) _ = CaptureNwn(nwnDir);
        else if (_args.TryGetValue("capture-nwn-nui", out var nwnNuiDir)) _ = CaptureNwnNui(nwnNuiDir);
        else if (_args.TryGetValue("capture-nwn-camera", out var nwnCameraDir)) _ = CaptureNwnCamera(nwnCameraDir);
        else if (_args.TryGetValue("capture-camera-timeline", out var cameraTimelineDir)) _ = CaptureCameraTimeline(cameraTimelineDir);
        else if (_args.TryGetValue("capture-nwn-actions", out var nwnActionsDir)) _ = CaptureNwnActions(nwnActionsDir);
        else if (_args.TryGetValue("capture-nwn-inventory", out var nwnInvDir)) _ = CaptureNwnInventory(nwnInvDir);
        else if (_args.TryGetValue("capture-nwn-dialog", out var nwnDialogDir)) _ = CaptureNwnDialog(nwnDialogDir);
        else if (_args.TryGetValue("capture-nwn-fx", out var nwnFxDir)) _ = CaptureNwnFx(nwnFxDir);
        else if (_args.TryGetValue("capture-nwn-play", out var nwnPlayDir)) _ = CaptureNwnPlay(nwnPlayDir);
        else if (_args.TryGetValue("capture-nwn-combat", out var nwnCombatDir)) _ = CaptureNwnCombat(nwnCombatDir);
        else if (_args.TryGetValue("capture-nwn-party", out var nwnPartyDir)) _ = CaptureNwnParty(nwnPartyDir);
        else if (_args.TryGetValue("capture-nwn-levelup", out var nwnLevelUpDir)) _ = CaptureNwnLevelUp(nwnLevelUpDir);
        else if (_args.TryGetValue("capture-nwn-gui", out var nwnGuiDir)) _ = CaptureNwnGui(nwnGuiDir);
        else if (_args.TryGetValue("capture-cutscene", out var cutDir)) _ = CaptureCutscene(cutDir);
        else if (_args.TryGetValue("capture-world", out var worldDir)) _ = CaptureWorld(worldDir);
        else if (_args.TryGetValue("capture-items", out var itemsDir)) _ = CaptureItems(itemsDir);
        else if (_args.TryGetValue("capture-spells", out var spellDir)) _ = CaptureSpells(spellDir);
        else if (_args.TryGetValue("capture-item-center", out var itemCenterDir))
            _ = UI.ItemCenterCapture.Run(itemCenterDir, _session, _camera, _interaction,
                GetTree().Root.FindChildren("*", "Control", true, false).OfType<RadialMenu>().First(), Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-inventory-radial", out var inventoryRadialDir))
            _ = UI.InventoryRadialCapture.Run(inventoryRadialDir, _session, _interaction, Inventory, Inventory.Radial!, Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-small-item-radial", out var smallItemDir))
            _ = UI.SmallItemRadialCapture.Run(smallItemDir, _session, _camera, _interaction,
                GetTree().Root.FindChildren("*", "Control", true, false).OfType<RadialMenu>().First(), Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-ground-item", out var groundItemDir))
            _ = UI.GroundItemCapture.Run(groundItemDir, _session, _camera, _interaction,
                GetTree().Root.FindChildren("*", "Control", true, false).OfType<RadialMenu>().First(), Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-trap-radial", out var trapRadialDir))
            _ = UI.TrapRadialCapture.Run(trapRadialDir, _session, _camera, _interaction,
                GetTree().Root.FindChildren("*", "Control", true, false).OfType<RadialMenu>().First(), Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-object-radial", out var objectRadialDir))
            _ = UI.ObjectRadialCapture.Run(objectRadialDir, _session, _camera, _interaction,
                GetTree().Root.FindChildren("*", "Control", true, false).OfType<RadialMenu>().First(), Shot, Wait, code => GetTree().Quit(code));
        else if (_args.TryGetValue("capture-radial", out var radialDir))
            _ = UI.RadialCapture.Run(radialDir, _session, _camera, GetTree().Root.FindChildren("*", "Control", true, false).OfType<RadialMenu>().First(), Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-abilities", out var abilityDir)) _ = AbilitiesCapture.Run(abilityDir, _session, _camera, ActionBar, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-character", out var charDir)) _ = CaptureCharacter(charDir);
        else if (_args.TryGetValue("bench", out var benchSeconds)) _ = Bench(double.Parse(benchSeconds, System.Globalization.CultureInfo.InvariantCulture));
        else if (_args.TryGetValue("capture-nui", out var nuiDir)) _ = CaptureNui(nuiDir);
        else if (_args.TryGetValue("capture-fx", out var fxDir)) _ = Views.WorldFx.FxCapture.Run(this, _session, _camera, fxDir);
        else if (_args.TryGetValue("capture-beam-lifetime", out var beamDir)) _ = Views.WorldFx.BeamLifetimeCapture.Run(this, _session, beamDir);
        else if (_args.TryGetValue("capture-controls", out var controlsDir)) _ = CaptureControls(controlsDir);
        else if (_args.TryGetValue("capture-modern-map-flow", out var modernMapDir)) _ = Map.CapturePins(modernMapDir, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-classic-map-flow", out var mapFlowDir)) _ = UI.Classic.Sheets.ClassicMapFlowCapture.Run(mapFlowDir, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-visual", out var visualDir)) _ = CaptureVisual(visualDir);
        else if (_args.TryGetValue("capture-shaders", out var shadersDir)) _ = CaptureShaders(shadersDir);
        else if (_args.TryGetValue("capture-classic-sheets", out var sheetsDir)) _ = UI.Classic.Sheets.SheetsCapture.Run(sheetsDir, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-dm", out var dmDir)) _ = _dm.Capture(dmDir, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-style-switch", out var switchDir)) _ = UI.Classic.StyleSwitchCapture.Run(switchDir, new UI.Classic.StyleSwitchCapture.PlayerInputHandle(_input), Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-classic-hud", out var classicHudDir)) _ = UI.Classic.ClassicHudCapture.Run(classicHudDir, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-classic-chat", out var classicChatDir)) _ = UI.Classic.ClassicChatCapture.Run(classicChatDir, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-classic-dialogs", out var classicDialogsDir)) _ = UI.Classic.ClassicDialogsCapture.Run(classicDialogsDir, _session, Shot, Wait, () => GetTree().Quit());
        else if (_args.TryGetValue("capture-classic-inventory", out var classicInvDir)) _ = CaptureClassicInventory(classicInvDir); // UI/Classic/Inventory
    }

    /// <summary>
    /// Dev override directory for scripts and .jui files (--script-dir), defaulting
    /// to the repo's tests/scripts for NUI capture runs. Loaded ahead of the module.
    /// </summary>
    string? ScriptDir()
    {
        if (_args.TryGetValue("script-dir", out var dir)) return System.IO.Path.GetFullPath(dir);
        return _args.ContainsKey("capture-nui") ? System.IO.Path.GetFullPath(ProjectSettings.GlobalizePath("res://../tests/scripts")) : null;
    }

    /// <summary>
    /// Screenshots of script-driven NUI windows: runs each --nui-script (comma
    /// separated, via the /script dev command), captures it, then performs that
    /// script's --nui-click actions ("script=window:element[:row]|@x,y|@x,y>x2,y2;script2=...":
    /// scripted button clicks, or real mouse clicks / drags at screen pixels) and captures again.
    /// </summary>
    async Task CaptureNui(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Wait(1.5);
        var clicks = _args.GetValueOrDefault("nui-click", "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
        foreach (var script in _args.GetValueOrDefault("nui-script", "nui_form").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            _session.Send(new ChatSendMessage { Text = "/script " + script }.Write());
            await Wait(1.2);
            await Shot(dir, script);
            if (clicks.TryGetValue(script, out var actions))
            {
                foreach (var action in actions.Split('|'))
                {
                    if (action.StartsWith('@'))
                    {
                        // "@x,y" clicks, "@x,y>x2,y2" drags with the real input path (screen pixels).
                        var pts = action[1..].Split('>').Select(v => v.Split(',')).Select(v => new Vector2(float.Parse(v[0]), float.Parse(v[1]))).ToArray();
                        await MouseDrag(pts[0], pts[^1]);
                        GD.Print($"[capture] mouse {action}");
                        await Wait(0.4);
                        continue;
                    }
                    var p = action.Split(':');
                    if (p.Length < 2) continue;
                    bool ok = Nui.Click(p[0], p[1], p.Length > 2 && int.TryParse(p[2], out var row) ? row : -1);
                    GD.Print($"[capture] click {action}: {(ok ? "ok" : "not found")}");
                    await Wait(0.4);
                }
                await Wait(0.6);
                await Shot(dir, script + "_clicked");
            }
            Nui.CloseAll();
            await Wait(0.3);
        }
        GetTree().Quit();
    }

    /// <summary>The HUD: at rest, with a target selected, in a fight (combat text, chat combat log), with effects, then dead.</summary>
    async Task CaptureHud(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        _camera.Distance = 9;
        await Wait(4.5);
        await Shot(dir, "30_hud");
        GetChildren().OfType<UI.HudParts.Cursors>().FirstOrDefault()?.SaveSheet(System.IO.Path.Combine(dir, "cursors.png"));
        // Holding the highlight key (Tab) lights up and names everything usable.
        Input.ActionPress(Preferences.ActionCatalog.HighlightObjects);
        await Wait(0.5);
        await Shot(dir, "30b_highlight_all");
        Input.ActionRelease(Preferences.ActionCatalog.HighlightObjects);
        // A hostile goblin (red) and one moved to the Defender faction (green: they like players).
        _session.Send(new ChatSendMessage { Text = "/spawn nw_goblina" }.Write());
        _session.Send(new ChatSendMessage { Text = "/spawn nw_goblina 4" }.Write());
        await Wait(2.0);
        Input.ActionPress(Preferences.ActionCatalog.HighlightObjects);
        await Wait(0.5);
        await Shot(dir, "30c_highlight_reactions");
        Input.ActionRelease(Preferences.ActionCatalog.HighlightObjects);
        var me = _session.Controlled;
        var npc = _session.Objects.Values.Where(v => v.Kind == ObjectKind.Creature && v != me)
            .OrderBy(v => v.GlobalPosition.DistanceTo(me!.GlobalPosition)).FirstOrDefault();
        if (npc != null)
        {
            _hudState!.Select(npc.ObjectId);
            await Wait(1.0);
            await Shot(dir, "31_target");
        }
        _session.Send(new ChatSendMessage { Text = "/effect haste" }.Write());
        _session.Send(new ChatSendMessage { Text = "/effect ac_increase" }.Write());
        _session.Send(new ChatSendMessage { Text = "/attack" }.Write());
        await Wait(3.2);
        await Shot(dir, "32_combat");
        await Wait(2.0);
        await Shot(dir, "33_combat2");
        _session.Send(new ChatSendMessage { Text = "/kill" }.Write());
        await Wait(5.0);
        await Shot(dir, "34_death");
        GetTree().Quit();
    }

    /// <summary>Screenshots of the game windows: inventory, then a store.</summary>
    async Task CaptureUi(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Wait(1.5);
        Inventory.Toggle();
        await Wait(1.0);
        await Shot(dir, "11_inventory");
        _session.Send(new ChatSendMessage { Text = "/store" + (_args.TryGetValue("store", out var tag) ? " " + tag : "") }.Write());
        await Wait(1.5);
        await Shot(dir, "12_store");
        Store.Close();
        Inventory.Close();
        Character.Toggle();
        await Wait(1.0);
        await Shot(dir, "13_character");
        Character.Close();
        _session.Send(new ChatSendMessage { Text = "/journal" }.Write());
        await Wait(0.5);
        Journal.Toggle();
        await Wait(1.0);
        await Shot(dir, "14_journal");
        Journal.Close();
        // Walk a little so the map has explored ground, then open it.
        _session.Send(new MoveInputMessage { Direction = new System.Numerics.Vector3(0, 1, 0) }.Write());
        await Wait(2.5);
        _session.Send(new MoveInputMessage { Direction = System.Numerics.Vector3.Zero }.Write());
        Map.Toggle();
        await Wait(1.2);
        await Shot(dir, "15_map");
        Map.Close();
        // Examine the main-hand weapon (or any carried item).
        var examined = Inventory.Equipped.GetValueOrDefault(4) ?? Inventory.Carried.FirstOrDefault();
        if (examined != null)
        {
            Examine.Examine(examined.Id);
            await Wait(1.0);
            await Shot(dir, "16_examine");
        }
        Examine.Close();
        _session.Send(new ChatSendMessage { Text = "/loot" }.Write());
        await Wait(2.0);
        await Shot(dir, "16b_loot");
        _session.Send(new ChatSendMessage { Text = "/effect haste" }.Write());
        _session.Send(new ChatSendMessage { Text = "/effect ac_increase" }.Write());
        await Wait(0.5);
        _session.Send(new ChatSendMessage { Text = "/kill" }.Write());
        await Wait(2.5);
        await Shot(dir, "17_death");
        _session.Send(new ChatSendMessage { Text = "/effect haste" }.Write());
        _session.Send(new ChatSendMessage { Text = "/effect ac_increase" }.Write());
        _session.Send(new ChatSendMessage { Text = "/effect ability_increase" }.Write());
        await Wait(1.0);
        await Shot(dir, "18_effects");
        GetTree().Quit();
    }

    /// <summary>ui-world screenshots: minimap, journal (with history), map, then a conversation with the nearest creature.</summary>
    async Task CaptureWorld(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Wait(1.5);
        _session.Send(new MoveInputMessage { Direction = new System.Numerics.Vector3(0, 1, 0) }.Write());
        await Wait(2.0);
        _session.Send(new MoveInputMessage { Direction = System.Numerics.Vector3.Zero }.Write());
        await Wait(1.0);
        await Shot(dir, "w1_minimap");
        _session.Send(new ChatSendMessage { Text = "/journal demo" }.Write());
        await Wait(0.6);
        Journal.Toggle();
        await Wait(1.0);
        await Shot(dir, "w2_journal");
        Journal.SetTab(false);
        await Wait(0.4);
        await Shot(dir, "w2b_journal_active");
        Journal.Close();
        Map.Toggle();
        await Wait(1.2);
        await Shot(dir, "w3_map");
        Map.Close();
        _session.Send(new ChatSendMessage { Text = "/explore" }.Write());
        await Wait(0.5);
        Map.Toggle();
        await Wait(1.2);
        await Shot(dir, "w3b_map_explored");
        Map.Close();
        var me = _session.Controlled;
        var npc = _session.Objects.Values.Where(v => v.Kind == ObjectKind.Creature && v != me)
            .OrderBy(v => v.GlobalPosition.DistanceTo(me!.GlobalPosition)).FirstOrDefault();
        if (npc != null)
        {
            _session.Send(new ActionRequestMessage { Action = ActionKind.Talk, Target = npc.ObjectId }.Write());
            await Wait(6.0);
            // Point at the first reply to show its hover state.
            var talk = GetTree().Root.FindChildren("*", "Control", true, false).OfType<DialogPanel>().FirstOrDefault();
            if (talk?.ReplyPosition(0) is { } at) Input.ParseInputEvent(new InputEventMouseMotion { Position = at, GlobalPosition = at });
            await Wait(0.4);
            await Shot(dir, "w4_dialog");
            Input.ParseInputEvent(new InputEventKey { PhysicalKeycode = Key.Key1, Pressed = true });
            await Wait(2.5);
            await Shot(dir, "w5_dialog_next");
            if (talk?.ReplyPosition(1) is { } at2)
            {
                Input.WarpMouse(at2);
                Input.ParseInputEvent(new InputEventMouseMotion { Position = at2, GlobalPosition = at2 });
                await Wait(0.4);
                GD.Print($"[capture] hovered: {GetViewport().GuiGetHoveredControl()?.GetPath()}");
                await Shot(dir, "w6_dialog_hover");
            }
        }
        GetTree().Quit();
    }

    /// <summary>Spellbook, then casting the first ready spell on yourself (conjure and release).</summary>
    async Task CaptureSpells(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Wait(1.5);
        Spellbook.Toggle();
        await Wait(1.0);
        await Shot(dir, "20_spellbook");
        Spellbook.Close();
        _camera.Distance = 6;
        // Cheat-cast so the visuals show whatever the character has memorised (--spell, default Bless).
        _session.Send(new ChatSendMessage { Text = "/cast " + _args.GetValueOrDefault("spell", "58") + " nearest" }.Write());
        await Wait(0.8);
        await Shot(dir, "21_conjure");
        await Wait(1.4);
        await Shot(dir, "22_cast");
        await Wait(1.0);
        await Shot(dir, "23_after");
        GetTree().Quit();
    }

    /// <summary>Screenshots of the character selection screen, then of the game after choosing.</summary>
    async Task CaptureSelect(string dir, CharacterSelectPanel select)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Wait(2.5);
        await Shot(dir, "00_select");
        select.Play();
        await Wait(4.0);
        await Shot(dir, "01_entered");
        GetTree().Quit();
    }

    /// <summary>
    /// Screenshots of character creation (an elf wizard: every wizard step, recommended picks), entering
    /// the game with the new character, then a level-up from the character sheet.
    /// </summary>
    async Task CaptureChargen(string dir, CharacterSelectPanel select, UI.CharGen.CharGenWindow gen, UI.CharGen.LevelUpWindow lvl)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Wait(2.5);
        await Shot(dir, "00_select");
        select.Visible = false;
        gen.Open();
        await Wait(2.0);
        // The first step, untouched: the preview must already show the default character.
        await Shot(dir, "01a_first_step");
        gen.SetGender(1);
        await Wait(0.3);
        await Shot(dir, "01_gender");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Race);
        gen.SetRace(1);
        await Wait(0.4);
        await Shot(dir, "02_race");
        gen.ShowRefined(true);
        await Wait(0.5);
        await Shot(dir, "02b_race_refined");
        gen.ShowRefined(false);
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Portrait);
        await Wait(1.5);
        if (gen.Portraits.Count > 2) gen.SetPortrait(gen.Portraits[2].Id);
        await Wait(0.5);
        await Shot(dir, "03_portrait");
        if (gen.ShowCustomPortraits()) { await Wait(1.5); await Shot(dir, "03b_portrait_custom"); }
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Class);
        gen.SetClass(10);
        await Wait(0.6);
        await Shot(dir, "04_class");
        gen.ShowRefined(true);
        await Wait(0.5);
        await Shot(dir, "04b_class_refined");
        gen.ShowRefined(false);
        if (gen.FindChild("PlannerButton", true, false) is Button plannerButton)
        {
            plannerButton.EmitSignal(BaseButton.SignalName.Pressed);
            await Wait(1.5);
            await Shot(dir, "04c_planner");
            foreach (var w in gen.GetChildren().OfType<UI.CharGen.ClassPlannerWindow>()) w.QueueFree();
            await Wait(0.3);
        }
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Alignment);
        gen.SetAlignment(50, 85);
        await Wait(0.4);
        await Shot(dir, "05_alignment");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Abilities);
        gen.RecommendAbilities();
        await Wait(0.8);
        await Shot(dir, "06_abilities");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Package);
        await Wait(0.6);
        await Shot(dir, "07_package");
        gen.Recommend("all");
        await Wait(1.2);
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Options);
        await Wait(1.5);
        await Shot(dir, "08_options");
        // Another familiar (the pseudo dragon), then a druid's animal companion, then back to the wizard.
        gen.Character.Level.Familiar = gen.Model!.Familiars.Values.FirstOrDefault(f => f.Name.Contains("Pseudo", StringComparison.OrdinalIgnoreCase))?.Id ?? 0;
        gen.Character.Level.FamiliarName = "Ember";
        gen.Character.Level.Variants.Add("Tomekeeper");     // a class variant taken (the card is selected, those that clash with it are greyed)
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Options);
        await Wait(1.5);
        await Shot(dir, "08b_familiar");
        gen.Character.Level.Variants.Clear();
        gen.SetClass(3);
        gen.Recommend("all");
        await Wait(1.2);
        gen.Character.Level.Companion = gen.Model!.Companions.Values.FirstOrDefault(f => f.Name.Contains("Wolf", StringComparison.OrdinalIgnoreCase))?.Id ?? gen.Character.Level.Companion;
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Options);
        await Wait(1.5);
        await Shot(dir, "08c_companion");
        gen.SetClass(10);
        gen.Recommend("all");
        await Wait(1.2);
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Skills);
        await Wait(0.8);
        await Shot(dir, "09_skills");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Feats);
        await Wait(0.8);
        await Shot(dir, "10_feats");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Spells);
        await Wait(0.8);
        await Shot(dir, "11_spells");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Appearance);
        await Wait(1.5);
        await Shot(dir, "12a_appearance_default");
        var heads = gen.AvailableHeads;
        if (heads.Count > 3) gen.SetHead(heads[3]);
        gen.SetColor(1, 22);
        await Wait(1.5);
        await Shot(dir, "12b_hair");
        gen.SetColor(0, 4);
        if (gen.Preview != null) gen.Preview.Zoom = 0;
        await Wait(1.5);
        await Shot(dir, "12_appearance");
        gen.SelectColourChannel(2);
        gen.SetColor(2, 30);
        await Wait(1.0);
        await Shot(dir, "12c_tattoo");
        // An extended colour: the picker scrolls to it.
        gen.SetColor(1, 141);
        await Wait(1.5);
        await Shot(dir, "12d_extended");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Details);
        gen.SetName("Lirael", "Starwind");
        gen.SetDetails("Corellon Larethian", "A young elven wizard who left the forest to study the ruins.");
        await Wait(0.4);
        await Shot(dir, "13_details");
        gen.GoTo(UI.CharGen.CharGenWindow.Step.Finish);
        await Wait(1.0);
        await Shot(dir, "14_finish");
        gen.Finish();
        await Wait(6.0);
        await Shot(dir, "15_entered");
        _session.Send(new ChatSendMessage { Text = "/xp 1000" }.Write());
        await Wait(1.0);
        Character.Toggle();
        await Wait(1.2);
        await Shot(dir, "16_sheet");
        lvl.Open();
        await Wait(1.5);
        lvl.SetClass(10);
        await Wait(1.0);
        await Shot(dir, "17_levelup_class");
        lvl.GoTo(UI.CharGen.LevelUpWindow.Step.Options);
        await Wait(1.2);
        await Shot(dir, "17a_levelup_options");
        lvl.Choice.SubLevel = "Elven_Scholar";            // the substitution level taken (the card is selected)
        lvl.GoTo(UI.CharGen.LevelUpWindow.Step.Options);
        await Wait(1.2);
        await Shot(dir, "17a2_levelup_sublevel_selected");
        // Multiclassing into druid brings the animal companion choice, with its preview.
        lvl.SetClass(3);
        await Wait(1.0);
        lvl.GoTo(UI.CharGen.LevelUpWindow.Step.Options);
        await Wait(1.5);
        await Shot(dir, "17b_levelup_companion");
        lvl.SetClass(10);
        await Wait(1.0);
        lvl.Recommend("all");
        await Wait(1.2);
        lvl.GoTo(UI.CharGen.LevelUpWindow.Step.Skills);
        await Wait(0.6);
        await Shot(dir, "18_levelup_skills");
        lvl.GoTo(UI.CharGen.LevelUpWindow.Step.Spells);
        await Wait(0.6);
        await Shot(dir, "19_levelup_spells");
        lvl.GoTo(UI.CharGen.LevelUpWindow.Step.Confirm);
        await Wait(0.6);
        await Shot(dir, "20_levelup_confirm");
        lvl.Choice.SubLevel = "Elven_Scholar";
        lvl.Apply();
        await Wait(1.5);
        await Shot(dir, "21_after_levelup");
        Character.Close();
        Spellbook.Toggle();
        await Wait(1.2);
        await Shot(dir, "22_spellbook");
        GetTree().Quit();
    }

    /// <summary>This install's persistent player key (like a public CD key), created on first run.</summary>
    static string PlayerKey()
    {
        const string path = "user://player_key.txt";
        if (Godot.FileAccess.FileExists(path)) return Godot.FileAccess.GetFileAsString(path).Trim();
        var key = Guid.NewGuid().ToString("N").ToUpperInvariant();
        using var f = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Write);
        f?.StoreString(key);
        return key;
    }

    /// <summary>
    /// --bench-compare "Style=Original|Style=Enhanced;Air=High": the graphics card's time with each set of graphics
    /// options, taking turns in one session (runs differ too much from each other), over the same slow turn of the camera.
    /// </summary>
    async Task BenchCompare(string[] sets, double seconds)
    {
        var viewport = GetViewport().GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(viewport, true);
        var times = sets.Select(_ => new List<double>()).ToArray();
        var rounds = sets.Select(_ => new List<double>()).ToArray();
        float yaw = _camera.Yaw;
        await Wait(8.0); // the server's first steps, the loading screen's fade
        // --look-weather works here too (the server's first steps set the area's own weather, so after them).
        var weather = GetNodeOrNull<Views.WorldFx.WorldFxPlayer>("WorldFx")?.Weather;
        if (int.TryParse(_args.GetValueOrDefault("look-weather"), out var shown)) { weather?.Set(shown, 0); await Wait(7.0); }
        for (int round = 0; round < 6; round++)
            for (int i = 0; i < sets.Length; i++)
            {
                GraphicsOverrides(sets[i]);
                _camera.Yaw = yaw;
                await Wait(1.2); // shadows fade in, shaders compile
                var part = new List<double>();
                double start = Time.GetTicksMsec() / 1000.0;
                while (Time.GetTicksMsec() / 1000.0 - start < seconds)
                {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    _camera.Yaw = yaw + (float)((Time.GetTicksMsec() / 1000.0 - start) / seconds * Mathf.Tau);
                    part.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport));
                }
                if (round == 0) continue; // warming up
                part.Sort();
                rounds[i].Add(part[part.Count / 2]);
                times[i].AddRange(part);
            }
        for (int i = 0; i < sets.Length; i++)
        {
            times[i].Sort();
            rounds[i].Sort();
            GD.Print($"[compare] {_session.Area?.Info.Name} | {sets[i]} | gpu {times[i][times[i].Count / 2]:0.000} ms, rounds {rounds[i][0]:0.000}-{rounds[i][^1]:0.000}, " +
                $"draw calls {Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)}, clock {_session.Area?.ClockMinutes:0.0}, weather {weather?.Current}");
        }
        GetTree().Quit();
    }

    /// <summary>Frame-time benchmark: settles, then slowly orbits the camera and prints fps and render statistics.</summary>
    async Task Bench(double seconds)
    {
        GraphicsOverrides();
        await Wait(3.0);
        if (_args.TryGetValue("bench-compare", out var sets)) { await BenchCompare(sets.Split('|'), seconds); return; }
        var frames = new List<double>();
        double start = Time.GetTicksMsec() / 1000.0, last = start;
        long drawCalls = 0, primitives = 0, samples = 0;
        // The graphics card's own time, which a busy CPU doesn't change.
        var viewport = GetViewport().GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(viewport, true);
        var gpu = new List<double>();
        while (Time.GetTicksMsec() / 1000.0 - start < seconds)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            double now = Time.GetTicksMsec() / 1000.0;
            frames.Add(now - last);
            last = now;
            _camera.Yaw += 0.01f;
            drawCalls += (long)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
            primitives += (long)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame);
            samples++;
            if (samples > 10) gpu.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport));
        }
        frames.Sort();
        gpu.Sort();
        double avg = frames.Average(), p99 = frames[(int)(frames.Count * 0.99)];
        GD.Print($"[bench] {_session.Area?.Info.Name}: {frames.Count} frames, avg {1 / avg:0.0} fps ({avg * 1000:0.00} ms), 1% low {1 / p99:0.0} fps, " +
            $"gpu {(gpu.Count == 0 ? 0 : gpu[gpu.Count / 2]):0.00} ms (95%: {(gpu.Count == 0 ? 0 : gpu[(int)(gpu.Count * 0.95)]):0.00}), " +
            $"draw calls {drawCalls / Math.Max(1, samples)}, primitives {primitives / Math.Max(1, samples)}, objects {Performance.GetMonitor(Performance.Monitor.RenderTotalObjectsInFrame)}, " +
            $"nodes {Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)}, video mem {Performance.GetMonitor(Performance.Monitor.RenderVideoMemUsed) / 1048576:0} MB");
        GetTree().Quit();
    }

    /// <summary>Synthesised left-button press at a, motion to b, release at b.</summary>
    async Task MouseDrag(Vector2 a, Vector2 b)
    {
        Input.ParseInputEvent(new InputEventMouseMotion { Position = a, GlobalPosition = a });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = a, GlobalPosition = a, ButtonMask = MouseButtonMask.Left });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        for (int i = 1; i <= 8; i++)
        {
            var p = a.Lerp(b, i / 8f);
            Input.ParseInputEvent(new InputEventMouseMotion { Position = p, GlobalPosition = p, Relative = (b - a) / 8, ButtonMask = MouseButtonMask.Left });
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = b, GlobalPosition = b });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    /// <summary>--capture-graft dir: the graft panel with made-up offers (no table rows ship yet), all and only-ready.</summary>
    async Task CaptureGraft(string dir, CharacterSelectPanel select)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Wait(2.5);
        select.Visible = false;
        Graft.Open(0);
        Graft.Receive(UI.GraftWindow.Sample());
        await Wait(0.8);
        Graft.PointAt("EYES");
        await Wait(0.2);
        await Shot(dir, "graft_all");
        Graft.PointAt("SKIN");
        await Wait(0.2);
        await Shot(dir, "graft_taken");
        Graft.PointAt("");
        Graft.ShowOnlyReady(true);
        await Wait(0.4);
        await Shot(dir, "graft_ready");
        Graft.ShowOnlyReady(false);
        Graft.Receive(UI.GraftWindow.Sample() with { Job = 5 });
        await Wait(0.4);
        await Shot(dir, "graft_job");
        Graft.Receive(UI.GraftWindow.Sample(empty: true));
        await Wait(0.4);
        await Shot(dir, "graft_empty");
        GetTree().Quit();
    }

    async Task Wait(double seconds) => await ToSignal(GetTree().CreateTimer(seconds), SceneTreeTimer.SignalName.Timeout);

    async Task Shot(string dir, string name)
    {
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        GetViewport().GetTexture().GetImage().SavePng(System.IO.Path.Combine(dir, name + ".png"));
        GD.Print($"captured {name}");
    }

    /// <summary>Screenshots from fixed viewpoints: "x,y,z,yaw,pitch,dist[;...]" in area coordinates, saved to --out.</summary>
    async Task Look(string spec)
    {
        GraphicsOverrides();
        string dir = _args.GetValueOrDefault("out", "out/look");
        System.IO.Directory.CreateDirectory(dir);
        await Wait(1.0);
        // --look-weather 1: rain (2 snow), shown once it has faded in; --look-strike: a lightning flash before each picture.
        var weather = GetNodeOrNull<Views.WorldFx.WorldFxPlayer>("WorldFx")?.Weather;
        if (int.TryParse(_args.GetValueOrDefault("look-weather"), out var shown)) { weather?.Set(shown, 0); await Wait(7.0); }
        int n = 0;
        foreach (var view in spec.Split(';'))
        {
            var v = view.Split(',').Select(s => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var anchor = new Node3D { Position = new Vector3(v[0], v[1], v[2]) };
            _session.Space.AddChild(anchor);
            _camera.Target = anchor;
            _camera.Yaw = Mathf.DegToRad(v[3]);
            _camera.Pitch = Mathf.DegToRad(v[4]);
            _camera.Distance = v[5];
            _camera.HeightOffset = 0;
            _camera.Snap();
            await Wait(0.5);
            if (_args.ContainsKey("look-strike")) { weather?.Strike(); await Wait(0.05); }
            await Shot(dir, $"look_{n++:00}");
            anchor.QueueFree();
        }
        GetTree().Quit();
    }

    /// <summary>Scripted demo: idle, walk, gesture while walking, run, combat stance, attack, overview.</summary>
    async Task Capture(string dir)
    {
        GraphicsOverrides();
        System.IO.Directory.CreateDirectory(dir);
        _camera.Distance = 5.5f;
        _camera.Pitch = Mathf.DegToRad(-12);
        _camera.HeightOffset = 1.0f;
        _camera.Snap();
        await Wait(1.0);
        await Shot(dir, "01_idle");
        // Close-up from the front.
        float yaw = _camera.Yaw, dist = _camera.Distance, height = _camera.HeightOffset, pitch = _camera.Pitch;
        _camera.Yaw = (_session.Controlled?.Rotation.Z ?? 0) + Mathf.Pi;
        _camera.Distance = 2.6f;
        _camera.HeightOffset = 1.45f;
        _camera.Pitch = Mathf.DegToRad(-6);
        _camera.Snap();
        await Wait(0.4);
        await Shot(dir, "00_portrait");
        _camera.Yaw = yaw; _camera.Distance = dist; _camera.HeightOffset = height; _camera.Pitch = pitch;
        _camera.Snap();
        _input.Scripted = (new Vector2(1, 0), true);
        await Wait(1.6);
        await Shot(dir, "02_walk");
        _input.Gesture();
        await Wait(0.7);
        await Shot(dir, "03_walk_gesture");
        _input.Scripted = (new Vector2(1, 0), false);
        await Wait(1.5);
        await Shot(dir, "04_run");
        _input.Scripted = (Vector2.Zero, false);
        _input.ToggleStance();
        await Wait(1.3);
        await Shot(dir, "05_combat");
        _input.Attack();
        await Wait(0.35);
        await Shot(dir, "06_attack");
        _camera.Distance = 45;
        _camera.Pitch = Mathf.DegToRad(-55);
        await Wait(1.2);
        await Shot(dir, "07_overview");

        // Visual effects and a fight with the nearest creature.
        _session.Send(new ChatSendMessage { Text = "/vfx 20" }.Write());
        _camera.Target = _session.Controlled;
        _camera.Distance = 9;
        _camera.Pitch = Mathf.DegToRad(-25);
        await Wait(0.6);
        await Shot(dir, "09_vfx");
        _session.Send(new ChatSendMessage { Text = "/attack" }.Write());
        await Wait(5.0);
        await Shot(dir, "10_combat");

        // Talk to the nearest other creature.
        var me = _session.Controlled;
        var npc = _session.Objects.Values.Where(v => v.Kind == ObjectKind.Creature && v != me)
            .OrderBy(v => v.GlobalPosition.DistanceTo(me!.GlobalPosition)).FirstOrDefault();
        GD.Print($"[capture] creatures visible: {_session.Objects.Values.Count(v => v.Kind == ObjectKind.Creature)}, nearest: {npc?.DisplayName}");
        if (npc != null)
        {
            _session.Send(new ActionRequestMessage { Action = ActionKind.Talk, Target = npc.ObjectId }.Write());
            _camera.Target = npc;
            _camera.Distance = 7;
            _camera.Pitch = Mathf.DegToRad(-20);
            await Wait(8.0);
            await Shot(dir, "08_dialog");
        }
        GetTree().Quit();
    }
}
