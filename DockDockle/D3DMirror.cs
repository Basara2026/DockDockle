using System.Windows;
#if USE_D3D_GENIE
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Color4 = Vortice.Mathematics.Color4;
#endif

namespace DockDockle;

#if !USE_D3D_GENIE
/// <summary>Direct3D を使わないビルドでは何もしない(WPF がそのまま描く)。</summary>
internal sealed class D3DMirror
{
    public static D3DMirror? Attach(Window window) => null;
    public void SetHoles(List<Int32Rect> holes) { }
}
#else
/// <summary>
/// WPF のウィンドウの見た目を、Direct3D 11 + DirectComposition で描く。
/// WPF の要素はレイアウトと入力(クリック・ドラッグ・ドロップ)だけに使い、画面には出さない(Opacity = 0)。
/// 要素の描画内容(四角形・画像・文字など)を読み取り、ウィンドウの真上に重ねた「クリックを通すウィンドウ」に描く。
/// WPF 側のウィンドウには、クリックを受けるための、ほぼ透明(アルファ 1/255)の四角形だけを描く。
/// Direct3D が使えない・失敗した場合は、WPF の描画に戻し、少し後で作り直す。
/// </summary>
internal sealed class D3DMirror
{
    private const int Floats = 20;
    private const int Stride = Floats * 4;

    private const string Shader = @"
struct V { float2 pos : POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0;
           float4 loc : TEXCOORD1; float4 prm : TEXCOORD2; float4 clip : TEXCOORD3; };
struct P { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0;
           float4 loc : TEXCOORD1; float4 prm : TEXCOORD2; float4 clip : TEXCOORD3; };
Texture2D tex : register(t0);
SamplerState smp : register(s0);
P VS(V i) { P o; o.pos = float4(i.pos, 0, 1); o.uv = i.uv; o.col = i.col; o.loc = i.loc; o.prm = i.prm; o.clip = i.clip; return o; }
float4 PS(P i) : SV_Target
{
    float4 t = tex.Sample(smp, i.uv);
    if (i.pos.x < i.clip.x || i.pos.y < i.clip.y || i.pos.x > i.clip.z || i.pos.y > i.clip.w) discard;
    float r = i.prm.x, stroke = i.prm.y, soft = i.prm.z;
    float2 q = abs(i.loc.xy) - i.loc.zw + r;
    float d = length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
    float cov = 1;
    if (soft > 0) cov = saturate(0.5 - d / (2 * soft));
    if (stroke > 0) cov *= saturate(0.5 + d + stroke);
    float4 c = i.prm.w > 0.5 ? t * i.col : i.col;
    return c * cov;
}
";

    private sealed class Tex : IDisposable
    {
        public ID3D11Texture2D Texture = null!;
        public ID3D11ShaderResourceView View = null!;
        public int W, H;
        public long Used;
        public void Dispose() { View?.Dispose(); Texture?.Dispose(); }
    }

    /// <summary>四角形 1 枚分(px)。前のコマと同じなら描き直さないので、値で比べられる型にする。</summary>
    private readonly record struct Cmd(
        float X0, float Y0, float X1, float Y1,
        float U0, float V0, float U1, float V1,
        float R, float G, float B, float A,
        float Radius, float Stroke, float Soft, Tex? Texture,
        float CL, float CT, float CR, float CB);

    // ---- 全ウィンドウで共通の Direct3D デバイス ----
    private static ID3D11Device? _device;
    private static ID3D11DeviceContext _ctx = null!;
    private static IDCompositionDevice _dcomp = null!;
    private static ID3D11VertexShader _vs = null!;
    private static ID3D11PixelShader _ps = null!;
    private static ID3D11InputLayout _inputLayout = null!;
    private static ID3D11SamplerState _sampler = null!;
    private static ID3D11RasterizerState _raster = null!;
    private static ID3D11BlendState _blend = null!, _opaque = null!;
    private static int _generation;

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

    private const uint WS_EX_LAYERED = 0x00080000;

    // ---- ウィンドウごと ----
    private readonly Window _window;
    private readonly HitLayer _hit = new();
    private UIElement? _content;
    private Grid? _host;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private IntPtr _hwnd;
    private IDXGISwapChain1? _swap;
    private ID3D11RenderTargetView? _rtv;
    private IDCompositionTarget? _target;
    private IDCompositionVisual? _visual;
    private int _myGeneration;
    private int _w, _h, _x, _y;
    private bool _shown, _closed, _dirty = true;
    private DateTime _retryAt = DateTime.MinValue;
    private long _frame;
    private readonly Dictionary<object, Tex> _textures = new();
    private List<Cmd> _cmds = new(), _last = new();
    private List<Int32Rect> _holes = new();
    private List<Rect> _hitRects = new(), _lastHitRects = new();
    private double _sx = 1, _sy = 1;

    private D3DMirror(Window window)
    {
        _window = window;
        _timer.Tick += (_, _) => Render();
        window.IsVisibleChanged += (_, _) =>
        {
            if (window.IsVisible)
            {
                _timer.Start();
                window.Dispatcher.InvokeAsync(Render, DispatcherPriority.Loaded);
            }
            else
            {
                _timer.Stop();
                Hide();
            }
        };
        window.Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            Release();
        };
        if (window.IsVisible) _timer.Start();
    }

    /// <summary>window.Content を設定した後に呼ぶ。</summary>
    public static D3DMirror? Attach(Window window)
    {
        if (window.Content is not UIElement content) return null;
        var m = new D3DMirror(window) { _content = content };
        window.Content = null;
        var host = new Grid();
        host.Children.Add(m._hit);
        host.Children.Add(content);
        m._host = host;
        window.Content = host;
        try
        {
            if (App.Settings.UseD3D)
            {
                EnsureDevice();
                content.Opacity = 0;
            }
        }
        catch (Exception ex)
        {
            m.Fail(ex);
        }
        return m;
    }

    /// <summary>何も描かずに残す範囲(px)。DWM のライブサムネイルが見えるようにするため。</summary>
    public void SetHoles(List<Int32Rect> holes)
    {
        _holes = holes;
        _dirty = true;
    }

    // ---------------------------------------------------------------- 毎コマ

    private void Render()
    {
        if (_closed || _host == null || _content == null || !_window.IsVisible) return;
        if (!App.Settings.UseD3D)
        {
            UseWpf();
            return;
        }
        if (DateTime.UtcNow < _retryAt) return;
        try
        {
            var owner = new WindowInteropHelper(_window).Handle;
            if (owner == IntPtr.Zero || !NativeMethods.GetWindowRect(owner, out var wr)) return;
            int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
            if (w <= 0 || h <= 0) return;

            EnsureDevice();
            EnsureSurface(owner, wr.Left, wr.Top, w, h);
            _content.Opacity = 0;

            _window.UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(_window);
            _sx = dpi.DpiScaleX;
            _sy = dpi.DpiScaleY;

            _frame++;
            _cmds.Clear();
            _hitRects.Clear();
            Walk(_content, _window.Opacity, new Rect(0, 0, w, h), true);
            UpdateHitLayer();

            if (_dirty || !_cmds.SequenceEqual(_last))
            {
                Draw();
                (_cmds, _last) = (_last, _cmds);
                _dirty = false;
            }
            if (!_shown)
            {
                NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
                _shown = true;
            }
            if (_textures.Count > 256) TrimTextures();
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Walk(DependencyObject node, double opacity, Rect clip, bool isRoot)
    {
        if (node is not UIElement el || el.Visibility != Visibility.Visible) return;
        if (!isRoot) opacity *= el.Opacity;   // 一番上の Opacity は、WPF 側を隠すために 0 にしている
        if (opacity <= 0.002) return;

        var toHost = el.TransformToAncestor(_host!);
        Rect Px(Rect local)
        {
            var r = toHost.TransformBounds(local);
            return new Rect(r.X * _sx, r.Y * _sy, r.Width * _sx, r.Height * _sy);
        }

        if (el is FrameworkElement fe && System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(fe) is { } lc)
            clip.Intersect(Px(lc.Bounds));
        if (VisualTreeHelper.GetClip(el) is { } vc) clip.Intersect(Px(vc.Bounds));
        if (clip.IsEmpty) return;

        if (el.Effect is DropShadowEffect fx) AddShadow(el, fx, Px(new Rect(el.RenderSize)), opacity, clip);

        var drawing = VisualTreeHelper.GetDrawing(el);
        if (drawing != null && !drawing.Bounds.IsEmpty)
        {
            if (el is TextBlock tb) AddText(tb, drawing, Px(drawing.Bounds), opacity, clip);
            else AddDrawing(drawing, Matrix.Identity, Px, opacity, clip);
        }

        int n = VisualTreeHelper.GetChildrenCount(el);
        for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(el, i), opacity, clip, false);
    }

    private void AddDrawing(Drawing d, Matrix m, Func<Rect, Rect> px, double opacity, Rect clip)
    {
        switch (d)
        {
            case DrawingGroup g:
                var gm = g.Transform is { } t ? t.Value * m : m;
                foreach (var child in g.Children) AddDrawing(child, gm, px, opacity * g.Opacity, clip);
                break;
            case ImageDrawing { ImageSource: { } src } img:
                var ir = px(Rect.Transform(img.Rect, m));
                Add(ir, new Rect(0, 0, 1, 1), Colors.White, opacity, 0, 0, 0, ImageTex(src), clip);
                break;
            case GeometryDrawing gd:
                AddGeometry(gd, m, px, opacity, clip);
                break;
            case GlyphRunDrawing gr:
                AddRaster(gr, $"glyph|{gr.Bounds}|{gr.ForegroundBrush}|{string.Join(',', gr.GlyphRun.GlyphIndices)}",
                          px(Rect.Transform(gr.Bounds, m)), opacity, clip);
                break;
        }
    }

    private void AddGeometry(GeometryDrawing gd, Matrix m, Func<Rect, Rect> px, double opacity, Rect clip)
    {
        var geo = gd.Geometry;
        if (geo == null) return;
        double radius = 0;
        Rect rect;
        switch (geo)
        {
            case RectangleGeometry rg:
                rect = rg.Rect;
                radius = rg.RadiusX;
                break;
            case EllipseGeometry eg:
                rect = new Rect(eg.Center.X - eg.RadiusX, eg.Center.Y - eg.RadiusY, eg.RadiusX * 2, eg.RadiusY * 2);
                radius = Math.Min(eg.RadiusX, eg.RadiusY);
                break;
            default:
                // 四角形・円以外(スクロールバーの矢印など)は、いったん画像にする
                var path = geo.GetFlattenedPathGeometry().ToString(CultureInfo.InvariantCulture);
                AddRaster(gd, $"geo|{path}|{gd.Brush}|{gd.Pen?.Brush}|{gd.Pen?.Thickness}",
                          px(Rect.Transform(gd.Bounds, m)), opacity, clip);
                return;
        }
        if (!geo.Transform.Value.IsIdentity) rect = Rect.Transform(rect, geo.Transform.Value);
        rect = Rect.Transform(rect, m);
        var dst = px(rect);
        double scale = rect.Width > 0 ? dst.Width / rect.Width : _sx;

        switch (gd.Brush)
        {
            case SolidColorBrush s:
                Add(dst, default, s.Color, opacity * s.Opacity, radius * scale, 0, 0.5, null, clip);
                break;
            case ImageBrush { ImageSource: { } src } ib:
                var uv = ib.ViewboxUnits == BrushMappingMode.RelativeToBoundingBox ? ib.Viewbox : new Rect(0, 0, 1, 1);
                Add(dst, uv, Colors.White, opacity * ib.Opacity, 0, 0, 0, ImageTex(src), clip);
                break;
            case GradientBrush { GradientStops.Count: > 0 } gb:
                Add(dst, default, gb.GradientStops[0].Color, opacity * gb.Opacity, radius * scale, 0, 0.5, null, clip);
                break;
        }

        if (gd.Pen is { Brush: SolidColorBrush pen, Thickness: > 0 } p)
        {
            double half = p.Thickness / 2;
            var outer = rect;
            outer.Inflate(half, half);
            Add(px(outer), default, pen.Color, opacity * pen.Opacity, (radius > 0 ? radius + half : 0) * scale,
                Math.Max(1, p.Thickness * scale), 0.5, null, clip);
        }
    }

    private void AddShadow(UIElement el, DropShadowEffect fx, Rect r, double opacity, Rect clip)
    {
        double rad = fx.Direction * Math.PI / 180;
        r.Offset(Math.Cos(rad) * fx.ShadowDepth * _sx, -Math.Sin(rad) * fx.ShadowDepth * _sy);
        double corner = el is Border b ? b.CornerRadius.TopLeft : 0;
        Add(r, default, fx.Color, opacity * fx.Opacity, corner * _sx, 0, Math.Max(0.5, fx.BlurRadius * _sx / 2), null, clip, hit: false);
    }

    private void Add(Rect r, Rect uv, Color c, double opacity, double radius, double stroke, double soft,
                     Tex? tex, Rect clip, bool hit = true)
    {
        float a = (float)Math.Clamp(c.A / 255.0 * opacity, 0, 1);
        if (a <= 0.001f || r.IsEmpty || r.Width <= 0 || r.Height <= 0) return;
        radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2);

        float cr = a, cg = a, cb = a;   // 乗算済みアルファ(画像は全体の不透明度だけを掛ける)
        if (tex == null)
        {
            cr = c.R / 255f * a;
            cg = c.G / 255f * a;
            cb = c.B / 255f * a;
        }
        _cmds.Add(new Cmd((float)r.Left, (float)r.Top, (float)r.Right, (float)r.Bottom,
            (float)uv.Left, (float)uv.Top, (float)uv.Right, (float)uv.Bottom,
            cr, cg, cb, a, (float)radius, (float)stroke, (float)soft, tex,
            (float)clip.Left, (float)clip.Top, (float)clip.Right, (float)clip.Bottom));

        if (hit)
        {
            var vis = Rect.Intersect(r, clip);
            if (vis.IsEmpty) return;
            // 拡大アニメーションのたびに WPF 側を描き直さないよう、8 DIP 単位に広げる
            const double g = 8;
            double x0 = Math.Floor(vis.Left / _sx / g) * g, y0 = Math.Floor(vis.Top / _sy / g) * g;
            double x1 = Math.Ceiling(vis.Right / _sx / g) * g, y1 = Math.Ceiling(vis.Bottom / _sy / g) * g;
            _hitRects.Add(new Rect(x0, y0, x1 - x0, y1 - y0));
        }
    }

    private void UpdateHitLayer()
    {
        if (_hitRects.SequenceEqual(_lastHitRects)) return;
        (_hitRects, _lastHitRects) = (_lastHitRects, _hitRects);
        _hit.Set(_lastHitRects);
    }

    /// <summary>設定がオフのときは、WPF の描画に戻す(オンに戻されたら、次のコマから Direct3D で描く)。</summary>
    private void UseWpf()
    {
        if (_hwnd != IntPtr.Zero) Release();
        _content!.Opacity = 1;
        _hitRects.Clear();
        UpdateHitLayer();
    }

    // ---------------------------------------------------------------- テクスチャ

    private void AddText(TextBlock tb, DrawingGroup drawing, Rect dst, double opacity, Rect clip)
    {
        var b = drawing.Bounds;
        double sx = dst.Width / b.Width, sy = dst.Height / b.Height;
        string key = $"text|{tb.Text}|{tb.FontFamily.Source}|{tb.FontWeight}|{tb.FontSize}|{tb.Foreground}|{b}|{sx:F3}|{tb.TextWrapping}";
        AddRaster(drawing, key, dst, opacity, clip);
    }

    /// <summary>描画内容を画面の解像度の画像にして、ドットがぼけないよう整数の位置に置く。</summary>
    private void AddRaster(Drawing drawing, string key, Rect dst, double opacity, Rect clip)
    {
        int w = (int)Math.Ceiling(dst.Width), h = (int)Math.Ceiling(dst.Height);
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return;
        if (!_textures.TryGetValue(key, out var tex))
        {
            var b = drawing.Bounds;
            double sx = dst.Width / b.Width, sy = dst.Height / b.Height;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.PushTransform(new MatrixTransform(sx, 0, 0, sy, -b.X * sx, -b.Y * sy));
                dc.DrawDrawing(drawing);
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            _textures[key] = tex = CreateTex(rtb);
        }
        tex.Used = _frame;
        Add(new Rect(Math.Round(dst.X), Math.Round(dst.Y), tex.W, tex.H), new Rect(0, 0, 1, 1),
            Colors.White, opacity, 0, 0, 0, tex, clip);
    }

    private Tex ImageTex(ImageSource src)
    {
        if (!_textures.TryGetValue(src, out var tex))
        {
            BitmapSource bmp;
            if (src is BitmapSource bs) bmp = bs;
            else
            {
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen()) dc.DrawImage(src, new Rect(0, 0, 256, 256));
                var rtb = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(visual);
                bmp = rtb;
            }
            _textures[src] = tex = CreateTex(bmp);
        }
        tex.Used = _frame;
        return tex;
    }

    private static Tex CreateTex(BitmapSource bmp)
    {
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        BitmapSource src = bmp.Format == PixelFormats.Pbgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Pbgra32, null, 0);
        var level0 = new byte[w * h * 4];
        src.CopyPixels(level0, w * 4, 0);
        var mips = MipCache.Build(level0, w, h).Levels;

        var handles = new GCHandle[mips.Count];
        var data = new SubresourceData[mips.Count];
        try
        {
            for (int i = 0; i < mips.Count; i++)
            {
                handles[i] = GCHandle.Alloc(mips[i].Data, GCHandleType.Pinned);
                data[i] = new SubresourceData(handles[i].AddrOfPinnedObject(), (uint)(mips[i].W * 4));
            }
            var desc = new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = (uint)mips.Count,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            };
            var t = new Tex { W = w, H = h };
            t.Texture = _device!.CreateTexture2D(desc, data);
            t.View = _device.CreateShaderResourceView(t.Texture);
            return t;
        }
        finally
        {
            foreach (var hnd in handles) if (hnd.IsAllocated) hnd.Free();
        }
    }

    private void TrimTextures()
    {
        foreach (var key in _textures.Where(p => p.Value.Used < _frame).Select(p => p.Key).ToList())
        {
            _textures[key].Dispose();
            _textures.Remove(key);
        }
    }

    // ---------------------------------------------------------------- 描画

    private void Draw()
    {
        var verts = new float[(_cmds.Count + _holes.Count) * 6 * Floats];
        int o = 0;
        void Quad(in Cmd c)
        {
            // ふちのぼかし・なめらかさの分だけ、色の四角形は外側へ広げる
            float pad = c.Texture == null && c.Soft > 0 ? c.Soft + 1 : 0;
            float hw = (c.X1 - c.X0) / 2, hh = (c.Y1 - c.Y0) / 2;
            Span<int> corners = stackalloc int[] { 0, 1, 2, 1, 3, 2 };
            foreach (int k in corners)
            {
                bool right = (k & 1) != 0, bottom = (k & 2) != 0;
                float x = right ? c.X1 + pad : c.X0 - pad, y = bottom ? c.Y1 + pad : c.Y0 - pad;
                float[] v =
                {
                    x / _w * 2 - 1, 1 - y / _h * 2,
                    right ? c.U1 : c.U0, bottom ? c.V1 : c.V0,
                    c.R, c.G, c.B, c.A,
                    right ? hw + pad : -hw - pad, bottom ? hh + pad : -hh - pad, hw, hh,
                    c.Radius, c.Stroke, c.Soft, c.Texture != null ? 1 : 0,
                    c.CL, c.CT, c.CR, c.CB,
                };
                v.CopyTo(verts, o);
                o += Floats;
            }
        }

        foreach (var c in _cmds) Quad(c);
        foreach (var r in _holes)
            Quad(new Cmd(r.X, r.Y, r.X + r.Width, r.Y + r.Height, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, 0, 0, _w, _h));

        _ctx.OMSetRenderTargets(_rtv!);
        _ctx.ClearRenderTargetView(_rtv!, new Color4(0f, 0f, 0f, 0f));
        if (verts.Length > 0)
        {
            var handle = GCHandle.Alloc(verts, GCHandleType.Pinned);
            ID3D11Buffer vb;
            try
            {
                vb = _device!.CreateBuffer(new BufferDescription((uint)(verts.Length * 4), BindFlags.VertexBuffer),
                    new SubresourceData(handle.AddrOfPinnedObject()));
            }
            finally
            {
                handle.Free();
            }
            using (vb)
            {
                _ctx.RSSetViewport(0, 0, _w, _h);
                _ctx.RSSetState(_raster);
                _ctx.OMSetBlendState(_blend);
                _ctx.IASetInputLayout(_inputLayout);
                _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _ctx.IASetVertexBuffer(0, vb, Stride, 0);
                _ctx.VSSetShader(_vs);
                _ctx.PSSetShader(_ps);
                _ctx.PSSetSampler(0, _sampler);
                for (int i = 0; i < _cmds.Count; i++)
                {
                    if (_cmds[i].Texture is { } tex) _ctx.PSSetShaderResource(0, tex.View);
                    _ctx.Draw(6, (uint)(i * 6));
                }
                if (_holes.Count > 0)
                {
                    _ctx.OMSetBlendState(_opaque);   // 透明色で上書きする
                    _ctx.Draw((uint)(_holes.Count * 6), (uint)(_cmds.Count * 6));
                }
            }
        }
        if (_swap!.Present(0, PresentFlags.None).Failure) throw new InvalidOperationException("Present");
    }

    // ---------------------------------------------------------------- 準備と後始末

    private static void EnsureDevice()
    {
        if (_device != null) return;
        FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
        if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels,
                out ID3D11Device device, out FeatureLevel _, out ID3D11DeviceContext context).Failure)
            throw new InvalidOperationException("D3D11CreateDevice");

        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        Guid iid = typeof(IDCompositionDevice).GUID;
        Check(DCompNative.DCompositionCreateDevice(dxgiDevice.NativePointer, ref iid, out IDCompositionDevice dcomp), "DCompositionCreateDevice");

        byte[] vsBytes = Compile("VS", "vs_4_0");
        _vs = device.CreateVertexShader(vsBytes);
        _ps = device.CreatePixelShader(Compile("PS", "ps_4_0"));
        _inputLayout = device.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 16, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32G32B32A32_Float, 32, 0),
            new InputElementDescription("TEXCOORD", 2, Format.R32G32B32A32_Float, 48, 0),
            new InputElementDescription("TEXCOORD", 3, Format.R32G32B32A32_Float, 64, 0),
        }, vsBytes);
        _sampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxAnisotropy = 1,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });
        _raster = device.CreateRasterizerState(new RasterizerDescription
        {
            CullMode = CullMode.None,
            FillMode = FillMode.Solid,
            DepthClipEnable = true,
        });
        _blend = device.CreateBlendState(BlendDescription.AlphaBlend);   // 乗算済みアルファ
        _opaque = device.CreateBlendState(BlendDescription.Opaque);

        _ctx = context;
        _dcomp = dcomp;
        _device = device;
        _generation++;
    }

    private static byte[] Compile(string entry, string profile)
    {
        byte[] src = System.Text.Encoding.ASCII.GetBytes(Shader);
        int hr = D3DCompiler.D3DCompile(src, (UIntPtr)src.Length, null, IntPtr.Zero, IntPtr.Zero, entry, profile, 0, 0,
            out IntPtr code, out IntPtr errors);
        try
        {
            Check(hr, "D3DCompile " + entry);
            var blob = (ID3DBlob)Marshal.GetObjectForIUnknown(code);
            var bytes = new byte[(int)blob.GetBufferSize()];
            Marshal.Copy(blob.GetBufferPointer(), bytes, 0, bytes.Length);
            Marshal.ReleaseComObject(blob);
            return bytes;
        }
        finally
        {
            if (code != IntPtr.Zero) Marshal.Release(code);
            if (errors != IntPtr.Zero) Marshal.Release(errors);
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} 0x{hr:X8}");
    }

    private void EnsureSurface(IntPtr owner, int x, int y, int w, int h)
    {
        if (_hwnd != IntPtr.Zero && _myGeneration != _generation) Release();
        if (_hwnd == IntPtr.Zero)
        {
            // 所有ウィンドウにするので、重なり順は常に WPF のウィンドウの真上になる
            uint ex = NativeMethods.WS_EX_NOREDIRECTIONBITMAP | NativeMethods.WS_EX_TOPMOST | WS_EX_LAYERED
                    | (uint)NativeMethods.WS_EX_TOOLWINDOW | (uint)NativeMethods.WS_EX_NOACTIVATE | (uint)NativeMethods.WS_EX_TRANSPARENT;
            _hwnd = NativeMethods.CreateWindowExW(ex, "Static", null, NativeMethods.WS_POPUP,
                x, y, w, h, owner, IntPtr.Zero, NativeMethods.GetModuleHandleW(null), IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx");
            SetLayeredWindowAttributes(_hwnd, 0, 255, 2 /* LWA_ALPHA */);
            _myGeneration = _generation;
            (_x, _y, _w, _h) = (x, y, w, h);

            using var dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();
            _swap = factory.CreateSwapChainForComposition(_device, new SwapChainDescription1
            {
                Width = (uint)w,
                Height = (uint)h,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Premultiplied,
            }, null);
            CreateTargetView();
            Check(_dcomp.CreateTargetForHwnd(_hwnd, true, out var target), "CreateTargetForHwnd");
            _target = target;
            Check(_dcomp.CreateVisual(out var visual), "CreateVisual");
            _visual = visual;
            Check(_visual.SetContent(_swap.NativePointer), "SetContent");
            Check(_target.SetRoot(_visual), "SetRoot");
            Check(_dcomp.Commit(), "Commit");
            _dirty = true;
            return;
        }

        if (w != _w || h != _h)
        {
            _ctx.ClearState();   // 面の参照を外してから大きさを変える
            _rtv?.Dispose();
            _rtv = null;
            _swap!.ResizeBuffers(2, (uint)w, (uint)h);
            (_w, _h) = (w, h);
            CreateTargetView();
            _dirty = true;
        }
        if (x != _x || y != _y || w != _w || h != _h || _dirty)
        {
            (_x, _y) = (x, y);
            NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, NativeMethods.SWP_NOACTIVATE | 0x4 /* NOZORDER */);
        }
    }

    private void CreateTargetView()
    {
        using var backBuffer = _swap!.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device!.CreateRenderTargetView(backBuffer);
    }

    private void Hide()
    {
        if (_hwnd != IntPtr.Zero) NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        _shown = false;
        _dirty = true;
    }

    private void Release()
    {
        foreach (var t in _textures.Values) t.Dispose();
        _textures.Clear();
        _cmds.Clear();
        _last.Clear();
        _rtv?.Dispose();
        _rtv = null;
        _swap?.Dispose();
        _swap = null;
        if (_visual != null) Marshal.ReleaseComObject(_visual);
        if (_target != null) Marshal.ReleaseComObject(_target);
        _visual = null;
        _target = null;
        if (_hwnd != IntPtr.Zero) NativeMethods.DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        _shown = false;
        _dirty = true;
    }

    /// <summary>失敗(GPU のリセットなど)。WPF の描画に戻して、5 秒後に作り直す。</summary>
    private void Fail(Exception ex)
    {
        AppLog.Write($"d3d mirror failed: {ex.Message}");
        _retryAt = DateTime.UtcNow.AddSeconds(5);
        try { Release(); } catch { }
        _device = null;   // 次回、デバイスから作り直す(他のウィンドウも世代の違いで作り直す)
        if (_content != null) _content.Opacity = 1;
    }

    /// <summary>クリックを受ける範囲。アルファ 1/255 なので見えないが、レイヤードウィンドウの当たり判定には入る。</summary>
    private sealed class HitLayer : FrameworkElement
    {
        private static readonly Brush Faint = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        private GeometryGroup? _shape;

        public HitLayer() => IsHitTestVisible = false;

        public void Set(List<Rect> rects)
        {
            var g = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var r in rects) g.Children.Add(new RectangleGeometry(r));
            _shape = g;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_shape != null) dc.DrawGeometry(Faint, null, _shape);
        }
    }
}
#endif
