using System.Text.Json;
using Godot;
using OpenWinter.Client.Gameplay;
using OpenWinter.Net;

namespace OpenWinter.Client.UI;

/// <summary>
/// 回合制行动范围：**两段**。
/// <list type="bullet">
/// <item>内圈 = 这一回合「移动动作」还能走的距离；</item>
/// <item>外圈 = 再加上「标准动作」还能换来的那一次（移动动作没用完时几乎看不见；标准动作一旦用掉就整段消失）。</item>
/// </list>
/// 移动动作用完、标准动作还在时，外圈整段**亮起来**（这时再走就会花标准动作）。
/// <para>
/// 观感参数是主人按实机调好的固定值（选项里的滑杆已删除）。
/// 尺寸是**一次性**算出来的：每回合只在「轮次/行动者变了」时重新锚定，之后每帧按玩家实际走开的距离扣减，
/// 不会再被 0.2 秒一次的推送反复重建（那样看起来像「构建两次」）。
/// </para>
/// </summary>
public partial class TurnRange : Node
{
    public required ClientSession Session;
    const float MetresPerFoot = 0.3048f;

    // 观感参数（主人调好的值）
    /// <summary>圆盘离地高度（米）。</summary>
    const float Lift = 0.10f;
    /// <summary>内圈（移动动作）描边亮度。</summary>
    const float RingAlpha = 0.05f;
    /// <summary>内圈填充亮度（0 = 不填）。</summary>
    const float FillAlpha = 0f;
    /// <summary>外圈没激活（还留着标准动作那一段）时的整体透明度。</summary>
    const float DimAlpha = 0.15f;
    /// <summary>外圈激活（移动动作真用完）时的整体透明度。</summary>
    const float LitAlpha = 0.99f;
    /// <summary>圆环描边的粗细（占半径的比例）。</summary>
    const float RingWidth = 0.015f;

    MeshInstance3D? _inner, _outer;
    float _moveFeet, _totalFeet;
    bool _active, _standard;

    /// <summary>本回合的锚：收到这份数据时玩家站在哪、还剩多少。只在换回合/换人时重置。</summary>
    Vector3 _anchor;
    float _anchorMove, _anchorTotal;
    /// <summary>当前锚定的回合（行动者 id + 轮次），变了才重新锚定。</summary>
    string _anchorKey = "";

    static readonly Shader Code = new()
    {
        Code = """
            shader_type spatial;
            render_mode unshaded, blend_mix, depth_draw_never, cull_disabled, shadows_disabled;
            uniform vec4 tint : source_color = vec4(1.0, 1.0, 1.0, 1.0);
            uniform float ring_alpha = 0.05;
            uniform float fill_alpha = 0.0;
            uniform float ring_width = 0.015;

            void fragment() {
                vec2 d = UV - 0.5;
                float r = length(d) * 2.0;
                float inner = 1.0 - ring_width;
                float ring = smoothstep(inner, inner + ring_width * 0.5, r) * (1.0 - smoothstep(1.0 - ring_width * 0.5, 1.0, r));
                float fill = (1.0 - smoothstep(0.0, 1.0, r)) * fill_alpha * 3.0 + (1.0 - smoothstep(0.85, 1.0, r)) * fill_alpha * 2.0;
                ALBEDO = tint.rgb;
                ALPHA = max(ring * ring_alpha, fill) * tint.a;
            }
            """,
    };

    public override void _Ready()
    {
        Session.NotifyReceived += OnNotify;
        _inner = MakeDisc(new Color(1f, 1f, 1f));
        _outer = MakeDisc(new Color(0.78f, 0.78f, 0.78f));
    }

    public override void _ExitTree()
    {
        Session.NotifyReceived -= OnNotify;
        _inner?.QueueFree();
        _outer?.QueueFree();
    }

    MeshInstance3D MakeDisc(Color tint)
    {
        var material = new ShaderMaterial { Shader = Code };
        material.SetShaderParameter("tint", tint);
        material.SetShaderParameter("ring_alpha", RingAlpha);
        material.SetShaderParameter("fill_alpha", FillAlpha);
        material.SetShaderParameter("ring_width", RingWidth);
        var node = new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new Vector2(1, 1) },
            MaterialOverride = material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        Session.Space.AddChild(node);
        return node;
    }

    void OnNotify(NotifyMessage m)
    {
        if (m.Kind is not ("abilities" or "abilities-turn") || m.Subject != Session.ControlledId) return;
        using var doc = JsonDocument.Parse(m.Json);
        if (!doc.RootElement.TryGetProperty("turn", out var turn) || turn.ValueKind != JsonValueKind.Object) return;
        if (!turn.TryGetProperty("initiative", out var init) || init.ValueKind != JsonValueKind.Object)
        {
            _active = false;
            _anchorKey = "";
            return;
        }
        _active = init.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True
            && init.TryGetProperty("myTurn", out var mm) && mm.ValueKind == JsonValueKind.True;
        uint who = init.TryGetProperty("current", out var cur) && cur.TryGetUInt32(out uint cid) ? cid : 0;
        int round = init.TryGetProperty("rounds", out var rn) && rn.TryGetInt32(out int rv) ? rv : 0;
        float speed = init.TryGetProperty("speed", out var sp) && sp.TryGetSingle(out float sv) ? sv : 0f;
        _moveFeet = 0f;
        _totalFeet = 0f;
        _standard = false;
        if (turn.TryGetProperty("move", out var mv) && mv.ValueKind == JsonValueKind.Object)
        {
            _moveFeet = mv.TryGetProperty("left", out var l) && l.TryGetSingle(out float lv) ? lv : 0f;
            _totalFeet = mv.TryGetProperty("total", out var t) && t.TryGetSingle(out float tv) ? tv : _moveFeet;
            _standard = mv.TryGetProperty("standard", out var st) && st.ValueKind == JsonValueKind.True;
        }
        if (_totalFeet <= 0.5f) _totalFeet = _moveFeet + (speed > 0 && _standard ? speed : 0f);

        if (!_active)
        {
            _anchorKey = "";
            return;
        }
        // 只在「换了回合 / 换了行动者」时重新锚定；同一回合内中途的推送不再重建，避免圈跳一下
        string key = $"{who}:{round}";
        var pos = Session.Controlled is { } view && IsInstanceValid(view) ? view.Position : Vector3.Zero;
        if (key != _anchorKey)
        {
            _anchorKey = key;
            _anchor = pos;
            _anchorMove = _moveFeet;
            _anchorTotal = _totalFeet;
            return;
        }
        // 同一回合：只有服务端说「比预测的还多」才校正（例如残余值刷新），不然保持一次性的锚
        float walked = _anchor == Vector3.Zero ? 0f : (pos - _anchor).Length() / MetresPerFoot;
        if (_moveFeet > Math.Max(0f, _anchorMove - walked) + 0.5f || _totalFeet > Math.Max(0f, _anchorTotal - walked) + 0.5f)
        {
            _anchor = pos;
            _anchorMove = _moveFeet;
            _anchorTotal = _totalFeet;
        }
    }

    public override void _Process(double delta)
    {
        var me = Session.Controlled;
        if (me == null || !IsInstanceValid(me))
        {
            Gameplay.PlayerInput.MovementLock = false;
            if (_inner != null) _inner.Visible = false;
            if (_outer != null) _outer.Visible = false;
            return;
        }
        float walked = _anchor == Vector3.Zero ? 0f : (me.Position - _anchor).Length() / MetresPerFoot;
        float moveFeet = Math.Max(0f, _anchorMove - walked);
        float totalFeet = Math.Max(0f, _anchorTotal - walked);
        // 全走完（含标准动作那一段）才锁走位
        Gameplay.PlayerInput.MovementLock = _active && totalFeet <= 0.05f;
        if (_inner == null || _outer == null) return;
        bool show = _active && totalFeet > 0.05f && me.Visible;
        var basis = new Basis(new Vector3(1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 1, 0));
        var at = me.Position + new Vector3(0, 0, Lift);
        bool outerLit = moveFeet <= 0.05f;   // 移动动作真的用完才点亮外圈
        // 外圈：含标准动作的总距离
        if (show && _standard && totalFeet > moveFeet + 0.05f)
        {
            _outer!.Visible = true;
            _outer.Basis = basis;
            _outer.Scale = new Vector3(totalFeet * MetresPerFoot * 2f, 1f, totalFeet * MetresPerFoot * 2f);
            _outer.Position = at;
            if (_outer.MaterialOverride is ShaderMaterial om)
                om.SetShaderParameter("tint", outerLit ? new Color(1f, 1f, 1f, LitAlpha) : new Color(0.78f, 0.78f, 0.78f, DimAlpha));
        }
        else _outer!.Visible = false;
        // 内圈：只剩移动动作的那一段
        if (show && moveFeet > 0.05f)
        {
            _inner!.Visible = true;
            _inner.Basis = basis;
            _inner.Scale = new Vector3(moveFeet * MetresPerFoot * 2f, 1f, moveFeet * MetresPerFoot * 2f);
            _inner.Position = at;
        }
        else _inner!.Visible = false;
    }
}
