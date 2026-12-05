using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenWinter.Client.Preferences;

// Godot-free: the settings model, its defaults, validation and JSON form. Applying it to the engine is
// done by OpenWinter.Client.Settings (client/Settings); tests compile this folder directly.

public enum WindowMode { Windowed, Borderless, Fullscreen }
public enum Upscaler { Bilinear, Fsr1, Fsr2 }
public enum Msaa { Off, X2, X4, X8 }
public enum PostAntiAlias { Off, Fxaa, Smaa, Taa }
public enum ShadowQuality { Off, Low, Medium, High, Ultra }
/// <summary>Original: the look measured on the original. Enhanced: OpenWinter's own additions on top (each can be turned off).</summary>
public enum VisualStyle { Original, Enhanced }
public enum WaterQuality { Original, Simple, Full, Reflections }
public enum LightShadowQuality { Off, Low, Medium, High }
public enum AirQuality { Off, Low, High }
public enum GrassQuality { Original, Low, Medium, High }
public enum TextureFiltering { Bilinear, Aniso2, Aniso4, Aniso8, Aniso16 }

/// <summary>Everything the player can change in Options, persisted as user://settings.json.</summary>
public sealed class GameSettings
{
    public const int CurrentVersion = 2;
    public int Version { get; set; } = CurrentVersion;
    public GraphicsSettings Graphics { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public ControlSettings Controls { get; set; } = new();
    public InterfaceSettings Interface { get; set; } = new();
    public GameplaySettings Gameplay { get; set; } = new();
    public ProfileSettings Profile { get; set; } = new();
    /// <summary>便利性调整（本项目的"mod"）：默认全关，在选项的二级菜单里开关。</summary>
    public ConvenienceSettings Convenience { get; set; } = new();

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Reads settings; unreadable or missing input gives the defaults. Values are clamped to their valid ranges.</summary>
    public static GameSettings FromJson(string? json)
    {
        GameSettings s;
        try { s = string.IsNullOrWhiteSpace(json) ? new GameSettings() : JsonSerializer.Deserialize<GameSettings>(json, Json) ?? new GameSettings(); }
        catch (JsonException) { s = new GameSettings(); }
        catch (NotSupportedException) { s = new GameSettings(); }
        s.Normalize();
        return s;
    }

    public GameSettings Clone() => FromJson(ToJson());

    /// <summary>
    /// Every "don't remind me again" holds for one release: when the program running is another one than at the last
    /// start, the notices come back, so that nobody misses a new one for having ticked an old one. False when it is the
    /// same release (nothing changed). Options the player set on purpose, such as the update check itself, stay.
    /// </summary>
    public bool RearmNotices(string release)
    {
        if (Interface.LastRunRelease == release) return false;
        Interface.LastRunRelease = release;
        Interface.HideAssetPackPrompt = false;
        Interface.LastPromptedUpdate = "";
        Interface.HideNotesRelease = "";
        Gameplay.HideRulesNotice = false;
        Gameplay.HideClassPanelNotice = false;
        Gameplay.HidePackNotice = false;
        return true;
    }

    /// <summary>Fills missing sections and clamps every value into range.</summary>
    public void Normalize()
    {
        // Version 2: the armour and shield bonus fix is on by default, and goes on once for settings saved before.
        if (Version < 2 && Gameplay != null) Gameplay.PnpArmorBonus = true;
        Version = CurrentVersion;
        Graphics ??= new();
        Audio ??= new();
        Controls ??= new();
        Interface ??= new();
        Gameplay ??= new();
        Profile ??= new();
        Convenience ??= new();
        Graphics.Normalize();
        Audio.Normalize();
        Controls.Normalize();
        Interface.Normalize();
        Gameplay.Normalize();
        Profile.Normalize();
    }

    internal static float Clamp(float v, float min, float max) => float.IsNaN(v) ? min : Math.Clamp(v, min, max);
}

public sealed class GraphicsSettings
{
    public WindowMode WindowMode { get; set; } = WindowMode.Windowed;
    /// <summary>Window size in windowed mode (0 = the default 1600 x 900, shrunk to fit the screen).</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    public bool VSync { get; set; } = true;
    /// <summary>Frames per second cap (0 = unlimited).</summary>
    public int FrameCap { get; set; }
    /// <summary>3D resolution relative to the window (0.5 - 2.0).</summary>
    public float RenderScale { get; set; } = 1f;
    public Upscaler Upscaler { get; set; } = Upscaler.Fsr1;
    public float Sharpness { get; set; } = 0.2f;
    public Msaa Msaa { get; set; } = Msaa.X2;
    public PostAntiAlias PostAntiAlias { get; set; } = PostAntiAlias.Off;
    public ShadowQuality Shadows { get; set; } = ShadowQuality.High;
    public TextureFiltering TextureFiltering { get; set; } = TextureFiltering.Aniso8;
    public bool Ssao { get; set; } = true;
    public bool Glow { get; set; } = true;
    /// <summary>Whether the enhanced style's options (<see cref="Water"/>, <see cref="LightShadows"/> and the softer light) are used.</summary>
    public VisualStyle Style { get; set; } = VisualStyle.Original;
    /// <summary>Enhanced style: how water is drawn.</summary>
    public WaterQuality Water { get; set; } = WaterQuality.Reflections;
    /// <summary>Enhanced style: how many torches, braziers and lamps near the player cast shadows.</summary>
    public LightShadowQuality LightShadows { get; set; } = LightShadowQuality.Medium;
    /// <summary>Enhanced style: light that shows in the air (volumetric fog).</summary>
    public AirQuality Air { get; set; } = AirQuality.Low;
    /// <summary>Enhanced style: how grass is drawn (shading and bending at Low; thicker and seen further above it).</summary>
    public GrassQuality Grass { get; set; } = GrassQuality.Medium;
    /// <summary>Enhanced style: a slight colour grade and darker corners.</summary>
    public bool ColourGrade { get; set; } = true;
    /// <summary>Enhanced style: rain splashes, softly landing snow and lightning that casts shadows.</summary>
    public bool WeatherDetail { get; set; } = true;
    /// <summary>Enhanced style: dawn and dusk skies fade into each other, and stars come out at night.</summary>
    public bool SkyDetail { get; set; } = true;
    /// <summary>Enhanced style: smoke, fire and mist fade out where they meet the ground and walls.</summary>
    public bool SoftParticles { get; set; } = true;
    /// <summary>Cut a hole through walls and roofs between the camera and the player (the original's keyholing, on by default).</summary>
    public bool Keyholing { get; set; } = true;
    /// <summary>Exposure multiplier (0.5 - 1.5).</summary>
    public float Brightness { get; set; } = 1f;
    /// <summary>Display gamma (1.6 - 2.8; 2.2 = neutral).</summary>
    public float Gamma { get; set; } = 2.2f;

    public static readonly int[] FrameCaps = { 0, 30, 60, 75, 90, 120, 144, 165, 240 };

    /// <summary>Shadow-casting lights near the player (0: none), by style and quality.</summary>
    [JsonIgnore]
    public int ShadowedLights => Style != VisualStyle.Enhanced || Shadows == ShadowQuality.Off ? 0
        : LightShadows switch { LightShadowQuality.Low => 2, LightShadowQuality.Medium => 4, LightShadowQuality.High => 8, _ => 0 };

    /// <summary>How water is drawn, by style and quality.</summary>
    [JsonIgnore]
    public WaterQuality EffectiveWater => Style == VisualStyle.Enhanced ? Water : WaterQuality.Original;

    [JsonIgnore]
    public AirQuality EffectiveAir => Style == VisualStyle.Enhanced ? Air : AirQuality.Off;
    [JsonIgnore]
    public GrassQuality EffectiveGrass => Style == VisualStyle.Enhanced ? Grass : GrassQuality.Original;
    [JsonIgnore]
    public bool Graded => Style == VisualStyle.Enhanced && ColourGrade;
    [JsonIgnore]
    public bool DetailedWeather => Style == VisualStyle.Enhanced && WeatherDetail;
    [JsonIgnore]
    public bool DetailedSky => Style == VisualStyle.Enhanced && SkyDetail;
    [JsonIgnore]
    public bool SoftEdges => Style == VisualStyle.Enhanced && SoftParticles;

    internal void Normalize()
    {
        if (Width < 0 || Height < 0 || (Width > 0 && Width < 640) || (Height > 0 && Height < 360)) Width = Height = 0;
        Width = Math.Min(Width, 16384);
        Height = Math.Min(Height, 16384);
        FrameCap = Math.Clamp(FrameCap, 0, 1000);
        RenderScale = GameSettings.Clamp(RenderScale, 0.5f, 2f);
        Sharpness = GameSettings.Clamp(Sharpness, 0f, 2f);
        Brightness = GameSettings.Clamp(Brightness, 0.5f, 1.5f);
        Gamma = GameSettings.Clamp(Gamma, 1.6f, 2.8f);
        if (!Enum.IsDefined(WindowMode)) WindowMode = WindowMode.Windowed;
        if (!Enum.IsDefined(Upscaler)) Upscaler = Upscaler.Fsr1;
        if (!Enum.IsDefined(Msaa)) Msaa = Msaa.X2;
        if (!Enum.IsDefined(PostAntiAlias)) PostAntiAlias = PostAntiAlias.Off;
        if (!Enum.IsDefined(Shadows)) Shadows = ShadowQuality.High;
        if (!Enum.IsDefined(Style)) Style = VisualStyle.Original;
        if (!Enum.IsDefined(Water)) Water = WaterQuality.Reflections;
        if (!Enum.IsDefined(Air)) Air = AirQuality.Low;
        if (!Enum.IsDefined(Grass)) Grass = GrassQuality.Medium;
        if (!Enum.IsDefined(LightShadows)) LightShadows = LightShadowQuality.Medium;
        if (!Enum.IsDefined(TextureFiltering)) TextureFiltering = TextureFiltering.Aniso8;
    }

    /// <summary>A named starting point for the quality options.</summary>
    public void ApplyPreset(int level)
    {
        // 0 low, 1 medium, 2 high, 3 ultra
        Shadows = level switch { 0 => ShadowQuality.Low, 1 => ShadowQuality.Medium, 2 => ShadowQuality.High, _ => ShadowQuality.Ultra };
        Msaa = level switch { 0 => Msaa.Off, 1 => Msaa.X2, 2 => Msaa.X2, _ => Msaa.X4 };
        PostAntiAlias = level == 0 ? PostAntiAlias.Fxaa : PostAntiAlias.Off;
        Ssao = level >= 2;
        Glow = level >= 1;
        // What the enhanced style uses when it is on; the presets don't choose the style.
        Water = level switch { 0 => WaterQuality.Original, 1 => WaterQuality.Simple, _ => WaterQuality.Reflections };
        LightShadows = level switch { 0 => LightShadowQuality.Off, 1 => LightShadowQuality.Low, 2 => LightShadowQuality.Medium, _ => LightShadowQuality.High };
        Air = level switch { 0 or 1 => AirQuality.Off, 2 => AirQuality.Low, _ => AirQuality.High };
        Grass = level switch { 0 => GrassQuality.Original, 1 => GrassQuality.Low, 2 => GrassQuality.Medium, _ => GrassQuality.High };
        ColourGrade = level >= 1;
        WeatherDetail = level >= 1;
        SkyDetail = level >= 1;
        SoftParticles = level >= 1;
        TextureFiltering = level switch { 0 => TextureFiltering.Aniso2, 1 => TextureFiltering.Aniso4, 2 => TextureFiltering.Aniso8, _ => TextureFiltering.Aniso16 };
        RenderScale = level == 0 ? 0.77f : 1f;
    }
}

public sealed class AudioSettings
{
    public float Master { get; set; } = 0.9f;
    public float Music { get; set; } = 0.7f;
    public float Ambient { get; set; } = 0.8f;
    public float Effects { get; set; } = 0.9f;
    public float Voice { get; set; } = 1f;
    public float Interface { get; set; } = 0.7f;
    /// <summary>Balance of 2D effects and positional sounds; music is independent.</summary>
    public float SpatialBias { get; set; } = 1f;
    public bool MuteWhenUnfocused { get; set; }

    /// <summary>The volume buses: settings name and display name.</summary>
    public static readonly (string Bus, string Label)[] Buses =
    {
        ("Master", "Master"), ("Music", "Music"), ("Ambient", "Ambience"), ("Effects", "Sound effects"), ("Voice", "Voices"), ("Interface", "Interface"),
    };

    public float Get(string bus) => bus switch
    {
        "Master" => Master,
        "Music" => Music,
        "Ambient" => Ambient,
        "Effects" => Effects,
        "Voice" => Voice,
        "Interface" => Interface,
        _ => 1f,
    };

    public void Set(string bus, float v)
    {
        v = GameSettings.Clamp(v, 0, 1);
        switch (bus)
        {
            case "Master": Master = v; break;
            case "Music": Music = v; break;
            case "Ambient": Ambient = v; break;
            case "Effects": Effects = v; break;
            case "Voice": Voice = v; break;
            case "Interface": Interface = v; break;
        }
    }

    internal void Normalize()
    {
        foreach (var (bus, _) in Buses) Set(bus, Get(bus));
        SpatialBias = GameSettings.Clamp(SpatialBias, 0.1f, 1.9f);
    }

    public float SpatialGain(bool positional) => Math.Min(1f, positional ? SpatialBias : 2f - SpatialBias);
}

public sealed class ControlSettings
{
    /// <summary>Bindings the player changed: action id → its keys (an empty list unbinds it). Actions not listed use their defaults.</summary>
    public Dictionary<string, List<KeyBind>> Bindings { get; set; } = new();

    internal void Normalize()
    {
        Bindings ??= new();
        foreach (var key in Bindings.Keys.ToList())
        {
            if (ActionCatalog.Find(key) == null) { Bindings.Remove(key); continue; }
            Bindings[key] = (Bindings[key] ?? new()).Where(b => b != null && !b.IsEmpty).Take(ActionCatalog.SlotsPerAction).ToList();
        }
    }
}

public sealed class InterfaceSettings
{
    /// <summary>Interface scale (0 = automatic from the window height).</summary>
    public float UiScale { get; set; }
    /// <summary>Scales the text only, not the layout (0.8-1.5).</summary>
    public float FontScale { get; set; } = 1f;
    public const int MaxFavoriteClasses = 8;
    /// <summary>The classes starred on the class step, in the order they were starred.</summary>
    public List<int> FavoriteClasses { get; set; } = new();
    /// <summary>The spells ("s:123") and maneuvers ("m:45") the player put away from the lists (see HiddenSpells).</summary>
    public List<string> HiddenSpells { get; set; } = new();
    public bool Glass { get; set; } = true;
    public bool ShowFps { get; set; }
    public bool CombatText { get; set; } = true;
    /// <summary>The original game's cursors (gui_mp_*, replaceable by haks) instead of the modern brass set.</summary>
    public bool OriginalCursors { get; set; } = true;
    public int ChatFontSize { get; set; } = 15;
    /// <summary>
    /// The classic quickbar's key labels (F1 ...) also on slots that hold something. The original draws them only on
    /// empty slots (quickbarradial, encumberspeed); on by default (a deliberate difference), off for the original's look.
    /// </summary>
    public bool QuickbarKeyLabels { get; set; } = true;
    /// <summary>
    /// The small icons OpenWinter draws itself (status icons, 接口 55; template icons, 接口 336) in their colour set instead
    /// of the single-colour silhouettes. Off by default; a missing colour icon shows the silhouette.
    /// </summary>
    public bool ColourIcons { get; set; }
    /// <summary>快捷施法窗口里在每个法术图标下方显示法术名。</summary>
    public bool QuickCastNames { get; set; } = true;
    /// <summary>Close the quick cast window by itself after casting a spell or a quick buff.</summary>
    public bool QuickCastAutoClose { get; set; } = true;
    /// <summary>快捷施法窗口的缩放倍率（0.6-1.6），作用在基准尺寸上。</summary>
    public float QuickCastScale { get; set; } = 1f;
    /// <summary>快捷施法的悬浮提示：0 = 完整法术卡，1 = 只显示法术名，2 = 不显示。</summary>
    public int QuickCastTip { get; set; }
    /// <summary>快捷施法窗口底图的不透明度（0 = 全透明，1 = 不透明）。</summary>
    public float QuickCastOpacity { get; set; } = 0.72f;
    /// <summary>角色面板：主手伤害行是否展开（点击攻击加值切换，记住上次状态）。</summary>
    public bool SheetMainDamage { get; set; }
    /// <summary>角色面板：副手伤害行是否展开。</summary>
    public bool SheetOffDamage { get; set; }
    /// <summary>The modern interface shows the second (Shift) and third (Ctrl) quickbar above the first.</summary>
    public bool QuickbarRow2 { get; set; }
    public bool QuickbarRow3 { get; set; }
    /// <summary>NWN's large-font option: the serif high-resolution face instead of the regular sans-serif face.</summary>
    public bool HighResolutionFont { get; set; }
    /// <summary>Spoken and floating text over creatures, in points; a fixed size on screen, as in the original.</summary>
    public int OverheadTextSize { get; set; } = 16;
    /// <summary>Nameplates: 0 off, 1 text only, 2 text, portrait and bubble (NWN's Text bubble mode).</summary>
    public int TextBubbleMode { get; set; } = 1;
    /// <summary>回合动作规则：0 = NWN 经典（只显示进度条，不拦）；1 = PnP（一轮一个标准/迅捷/立即动作，全力攻击后不能再做标准动作）。</summary>
    public int TurnRules { get; set; }
    /// <summary>Which releases the update check follows: "" the finished ones, "dev" the maintainers' pre-releases (switched on by a code on the Updates page).</summary>
    public string UpdateChannel { get; set; } = "";
    /// <summary>Look for a newer release when the main menu opens and ask whether to install it (one request to GitHub per start).</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>The release the start-up prompt last asked about, so it asks once per version.</summary>
    public string LastPromptedUpdate { get; set; } = "";
    /// <summary>The start-up suggestion to install CEP 1/2/3 and Project Q was ticked "don't remind me again".</summary>
    public bool HideAssetPackPrompt { get; set; }
    /// <summary>The release whose highlights, shown after an update, were ticked "don't remind me again".</summary>
    public string HideNotesRelease { get; set; } = "";
    /// <summary>The release that ran at the last start; see <see cref="GameSettings.RearmNotices"/>.</summary>
    public string LastRunRelease { get; set; } = "";
    /// <summary>放宽的军道恢复：不要求本轮做过近战攻击，有迅捷动作就能迅捷恢复。</summary>
    public bool LooseManeuverRecovery { get; set; } = true;
    /// <summary>The main menu's backdrop: "" the default scene, "module" the configured module, "none", or a named scene id.</summary>
    public string MenuScene { get; set; } = "";
    /// <summary>"modern" (the default): OpenWinter's redesigned interface; or "classic", the original game's, drawn from its own art. Takes effect on the next menu or game.</summary>
    public string Style { get; set; } = "modern";
    public bool Classic => Style == "classic";
    /// <summary>
    /// 右键轮盘用原版（NWN:EE）的样式：原版的 gui_ra_* 图、56 px 圆盘、8 个方位，即使整体界面是 Modern。
    /// 界面风格选 Classic 时本来就是原版轮盘，这一项只影响 Modern。
    /// </summary>
    public bool ClassicRadial { get; set; } = true;

    /// <summary>The classic chat window's menu (right-click its bar): split into two windows side by side (server messages, combat and dice rolls in the right one).</summary>
    public bool ChatSplit { get; set; }
    /// <summary>Lines shown by the classic chat window (the left one when split) and by the right one when split; 0 leaves just the bar (the original saves both heights).</summary>
    public int ChatLines { get; set; } = 4;
    public int ChatSecondaryLines { get; set; } = 4;
    /// <summary>Kinds of line the classic chat window leaves out ("Talk", "Shouts", "Server", "Party", "Dice", "Dialog", "Combat", "Dm").</summary>
    public List<string> ChatExcluded { get; set; } = new();

    internal void Normalize()
    {
        ChatLines = Math.Clamp(ChatLines, 0, 60);
        ChatSecondaryLines = Math.Clamp(ChatSecondaryLines, 0, 60);
        ChatExcluded ??= new();
        FontScale = float.IsNaN(FontScale) || FontScale <= 0 ? 1f : Math.Clamp(FontScale, 0.8f, 1.5f);
        HiddenSpells = (HiddenSpells ?? new()).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
        FavoriteClasses = (FavoriteClasses ?? new()).Distinct().Take(MaxFavoriteClasses).ToList();
        UiScale = UiScale <= 0 || float.IsNaN(UiScale) ? 0 : Math.Clamp(UiScale, 0.75f, 2f);
        ChatFontSize = Math.Clamp(ChatFontSize, 11, 24);
        OverheadTextSize = OverheadTextSize <= 0 ? 16 : Math.Clamp(OverheadTextSize, 11, 30);
        TextBubbleMode = Math.Clamp(TextBubbleMode, 0, 2);
        MenuScene ??= "";
        // An unknown value means the default (modern); a player who chose classic keeps it.
        Style = Style == "classic" ? "classic" : "modern";
    }

    /// <summary>The automatic interface scale: 1 up to 1080 lines, then in quarter steps (1440 → 1.25, 2160 → 2).</summary>
    public static float AutoScale(int windowHeight) => Math.Clamp(MathF.Floor(windowHeight / 1080f * 4f + 0.25f) / 4f, 1f, 2f);

    public float EffectiveScale(int windowHeight) => UiScale > 0 ? UiScale : AutoScale(windowHeight);

    /// <summary>
    /// The classic interface's scale in a window: the setting, but no more than the original allows there. Measured
    /// with the partyframes scene (ui.scale 1.1 to 2 at twelve window sizes, docs/CLASSIC_UI.md): the original keeps
    /// the virtual screen at least about <see cref="ClassicMinimumWidth"/> x <see cref="ClassicMinimumHeight"/>, the
    /// largest scale that does rounded to a tenth, and never below 1 (1600x900 at 1.5 draws at 1.2, 1440x960 at 2 at
    /// 1.3, 1024x900 at 1.5 at 1.1, 1280x720 at 1.5 at 1).
    /// </summary>
    public float ClassicScale(int windowWidth, int windowHeight) => Math.Min(EffectiveScale(windowHeight), ClassicScaleCap(windowWidth, windowHeight));

    public const float ClassicMinimumWidth = 937.5f, ClassicMinimumHeight = 750f;

    /// <summary>The largest scale the original's interface takes in a window of this size (see <see cref="ClassicScale"/>).</summary>
    public static float ClassicScaleCap(int windowWidth, int windowHeight) =>
        Math.Max(1f, MathF.Round(Math.Min(windowWidth / ClassicMinimumWidth, windowHeight / ClassicMinimumHeight) * 10f, MidpointRounding.AwayFromZero) / 10f);
}

public sealed class GameplaySettings
{
    /// <summary>Mouse-look speed multiplier (0.25 - 3).</summary>
    public float CameraSensitivity { get; set; } = 1f;
    public bool InvertY { get; set; }
    /// <summary>Speed of the keyboard camera turn (0.25 - 3).</summary>
    public float CameraKeySpeed { get; set; } = 1f;
    /// <summary>Walk unless the walk key is held (which then runs).</summary>
    public bool AlwaysWalk { get; set; }
    /// <summary>Movement keys: 0 follows the interface (Modern = WASD, Classic = the original's tank keys), 1 the original's
    /// keys (W/S, A/D turn, Q/E sidestep), 2 WASD relative to the camera (see <see cref="MoveStyles"/>).</summary>
    public int MoveStyle { get; set; }
    /// <summary>True third person: WASD relative to the camera, the camera stays behind the character and the mouse turns it
    /// (the pointer is captured, so a click acts on the screen centre; hold Alt, or open a window, to get the pointer back).</summary>
    public bool ThirdPerson { get; set; }
    /// <summary>Camera mode, numbered as CAMERA_MODE_*: 0 chase, 1 top down (the original's default), 2 driving.</summary>
    public int CameraMode { get; set; } = 1;
    /// <summary>Pull the camera in front of walls, only while keyholing is off. Off by default, as in the original.</summary>
    public bool CameraCollision { get; set; }
    /// <summary>Single player: the game pauses while the game menu or options are open.</summary>
    public bool PauseInMenus { get; set; } = true;
    /// <summary>Single player: the game pauses when the window loses focus (on by default, as the original's
    /// game.auto-pause.on-focus-loss).</summary>
    public bool PauseOnFocusLoss { get; set; } = true;
    /// <summary>Loading screens show gameplay hints.</summary>
    public bool LoadingHints { get; set; } = true;
    /// <summary>Single player's game difficulty (GAME_DIFFICULTY_*): 1 Easy (the original's default), 2 Normal,
    /// 3 D&amp;D Hardcore Rules, 4 Very Difficult. A server uses its own setting.</summary>
    public int Difficulty { get; set; } = 1;
    /// <summary>The rules a new single-player or hosted game starts with, chosen on the character selection screen:
    /// false = the tabletop (PnP) rules, true = the classic rules.</summary>
    public bool ClassicRules { get; set; }
    /// <summary>Turn-based combat (unfinished: the scheduling core only, nothing in the game uses it yet). Off by default; a module that sets
    /// OW_TURN_BASED itself decides, and it does nothing under the classic rules.</summary>
    public bool TurnBased { get; set; }

    /// <summary>调试：战斗日志里多打一行伤害分项（力量/附魔/专精/猛力攻击…），默认关。</summary>
    public bool DamageBreakdown { get; set; }
    /// <summary>Party control (a fork addition, a test version): the player may take direct control of her own companions.
    /// Off until it is finished; a module that sets OW_PARTY_CONTROL itself decides. Works under both rule sets.</summary>
    public bool PartyControl { get; set; }
    /// <summary>"Don't remind me again" on the character selection screen's note about the two rule sets.</summary>
    public bool HideRulesNotice { get; set; }
    /// <summary>"Don't remind me again" on the reminder, on entering the game, that the character's classes have a panel.</summary>
    public bool HideClassPanelNotice { get; set; }
    /// <summary>"Don't remind me again" on the warning that a module doesn't use the expansion pack.</summary>
    public bool HidePackNotice { get; set; }
    /// <summary>DND3R 护甲/盾牌加值修正：装备基础 AC 与附魔合成一个护甲（盾牌）加值，同类型取最高。默认开，经典规则下不生效。</summary>
    public bool PnpArmorBonus { get; set; } = true;
    /// <summary>DND3R 装备加值不叠加：装备的属性、豁免、技能加值同一项只取最高一件（默认关，同原版相加）。</summary>
    public bool PnpItemNoStack { get; set; }
    /// <summary>DND3R PnP 魔宠：使用 PRC 的 prc_familiar（3.5 标准魔宠）；关闭时用 NWN 的 hen_familiar（皮克精等）。</summary>
    /// <summary>DND3R 原生猛力攻击：可选挡位，-N 命中 / +N 伤害（双手 +2N，轻型武器无加成）。</summary>
    public bool PnpPowerAttack { get; set; }
    /// <summary>DND3R 寓守于攻：可选挡位，-N 命中 / +N AC（上限 5）。</summary>
    public bool PnpExpertise { get; set; }
    /// <summary>DND3R 重击范围扩大不叠加（锐锋/冲击武器/精通重击只算一次，武器大师的 Ki Critical 仍叠加）。</summary>
    public bool PnpCritNoStack { get; set; }
    /// <summary>Tabletop rules: neutral clerics convert prepared spells into inflict spells instead of cures (the host's).</summary>
    public bool NeutralClericsInflict { get; set; }
    /// <summary>The parts of the tabletop rules left out (the host's): a bit for each PnpRule.</summary>
    public int PnpOff { get; set; }
    /// <summary>The same for PnpRule 32–63 (bit 0 is rule 32); an older settings file has none (all on).</summary>
    public int PnpOff2 { get; set; }
    /// <summary>Read Steam Workshop subscriptions (override folders and haks).</summary>
    public bool Workshop { get; set; } = true;
    /// <summary>Read the patch haks of the user folder's userpatch.ini.</summary>
    public bool PatchHaks { get; set; } = true;
    /// <summary>
    /// 开卡属性规则：0 = NWN 经典 30 buy（默认）、1 = 掷骰（4d6 去最低，自行分配）、
    /// 2 = 28 buy、3 = 32 buy。见「选项 → 游戏玩法 → DND3R 规则集」。
    /// </summary>
    public int PnpCharGenRule { get; set; }
    /// <summary>The replaced systems' versions a new game starts with, as "CODE=1;CODE=2" (1 new, 2 PRC8's); a system not named
    /// has its own default. Chosen on the character selection screen or in the options (World.SystemChoices).</summary>
    public string Systems { get; set; } = "";
    /// <summary>What <see cref="Systems"/> replaces: 1 = the new incarnum. Read from older settings files only.</summary>
    public int IncarnumRules { get; set; }

    public Dictionary<string, bool> SystemChoices()
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (Systems ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=');
            if (pair.Length == 2 && pair[0].Trim().Length > 0 && pair[1].Trim() is "1" or "2") map[pair[0].Trim().ToUpperInvariant()] = pair[1].Trim() == "1";
        }
        return map;
    }

    public void ChooseSystem(string code, bool newVersion)
    {
        var map = SystemChoices();
        map[code.ToUpperInvariant()] = newVersion;
        Systems = string.Join(";", map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + (p.Value ? "1" : "2")));
    }
    /// <summary>Party invitations open a window (the original's ui.party.invite-popup.enabled; "Never show this again." turns it off).</summary>
    public bool PartyInvitePopup { get; set; } = true;

    internal void Normalize()
    {
        CameraSensitivity = GameSettings.Clamp(CameraSensitivity, 0.25f, 3f);
        CameraKeySpeed = GameSettings.Clamp(CameraKeySpeed, 0.25f, 3f);
        if (CameraMode is < 0 or > 2) CameraMode = 1;
        if (Difficulty is < 1 or > 4) Difficulty = 1;
        Systems ??= "";
        if (IncarnumRules == 1 && !SystemChoices().ContainsKey("INCARNUM")) ChooseSystem("INCARNUM", true);
        IncarnumRules = 0;
    }
}

/// <summary>Remembered between sessions: player name and the servers joined lately.</summary>
/// <summary>
/// 便利性调整：本项目自带的一小组「mod」式规则开关。默认全关，进去（选项 → 便利性调整）才生效。
/// </summary>
public sealed class ConvenienceSettings
{
    /// <summary>Offers rolling (4d6, drop the lowest) among the ability score rules.</summary>
    public bool CharGenRoll { get; set; }
    /// <summary>
    /// 戏法（0 环）无限次：0 环法术位只限制「能准备/学会几种」，不限制施放次数。
    /// 走本作施法系统的施法者（PC）都适用；超魔戏法仍按原规则吃高环位并消耗；
    /// 准备型仍要先记忆；0 环栏位不允许放两个相同的戏法（去重）；自发型的 0 环池不再递减。
    /// </summary>
    public bool UnlimitedCantrips { get; set; }

    /// <summary>
    /// 传奇攻击次数：传奇等级给的 BAB 也计入迭代攻击，武僧不再走 3 点快速进程（无冬之夜 2 的成长方式）。
    /// 装了 mods/nwn2-epic-attacks.txt 才在「便利性调整」里出现这个开关，开关本身默认关。
    /// </summary>
    public bool EpicAttacks { get; set; }

    /// <summary>
    /// 快速增益的施放方案：每个角色、每个目标一份。法术书里编辑，快捷施法栏按它施放。
    /// </summary>
    public List<BuffPlan> BuffPlans { get; set; } = new();

    /// <summary>快速增益是否瞬间施放（一口气加在身上，省掉吟唱时间与动画）。仍然照常消耗法术位。默认关。</summary>
    public bool BuffInstant { get; set; }

    /// <summary>
    /// 卷宗学者升级时从 cls_spell_archv 的全部条目选（含 Advanced Learning/纯奥术），
    /// 不再只列 AL=0 的牧师/普通表。默认关。
    /// </summary>
    public bool ArchvAllSpells { get; set; }

    /// <summary>
    /// 5 版风格准备：准备型职业只准备法术种类（同环不重复），施放时按环位扣法术位，
    /// 不消耗某个具体准备的次数。默认关。
    /// </summary>
    public bool FiveESpellPrep { get; set; }
}

/// <summary>
/// 快速增益清单里的一条：法术、施放它的职业、超魔。
/// 与法术书里点一次"施放"时记下的三样一致，所以放出来和手动点完全同一条路。
/// </summary>
public sealed class BuffEntry
{
    public int Spell { get; set; }
    /// <summary>CLASS_TYPE_*，-1 表示任意职业。</summary>
    public int Class { get; set; } = -1;
    /// <summary>METAMAGIC_*，255（MetaAny）表示按法术位上准备的那个版本。</summary>
    public int Meta { get; set; } = 255;
}

/// <summary>
/// 一份快速增益方案：给谁、放哪些法术。
/// <para>
/// 目标键用「自己」空串或队友的**名字**，不能用 object id——队友的 id 每次读档都会变，
/// 存 id 的话读档后方案就全对不上人了。
/// </para>
/// </summary>
public sealed class BuffPlan
{
    /// <summary>方案属于哪个玩家角色（角色名）：每个角色各有一套方案。</summary>
    public string Owner { get; set; } = "";
    /// <summary>"" = 自己；否则是队友名字。</summary>
    public string Target { get; set; } = "";
    public List<BuffEntry> Spells { get; set; } = new();
}

public sealed class ProfileSettings
{    public string PlayerName { get; set; } = "";
    public List<RecentServer> RecentServers { get; set; } = new();
    public const int MaxRecent = 8;

    public void Remember(string address, DateTime when)
    {
        address = address.Trim();
        if (address.Length == 0) return;
        RecentServers.RemoveAll(r => string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase));
        RecentServers.Insert(0, new RecentServer { Address = address, LastJoined = when });
        if (RecentServers.Count > MaxRecent) RecentServers.RemoveRange(MaxRecent, RecentServers.Count - MaxRecent);
    }

    internal void Normalize()
    {
        PlayerName ??= "";
        if (PlayerName.Length > 32) PlayerName = PlayerName[..32];
        RecentServers = (RecentServers ?? new()).Where(r => r != null && !string.IsNullOrWhiteSpace(r.Address)).Take(MaxRecent).ToList();
    }
}

public sealed class RecentServer
{
    public string Address { get; set; } = "";
    public DateTime LastJoined { get; set; }
}
