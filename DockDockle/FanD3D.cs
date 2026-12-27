#if USE_D3D_GENIE
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Color4 = Vortice.Mathematics.Color4;

namespace DockDockle;

/// <summary>ファン表示の 1 つの項目(アイコン + 名前のラベル)。座標は DIP(作業領域の左上が原点)。</summary>
internal sealed class FanItem
{
    public string Path = "";
    public ImageSource Icon = null!;
    public BitmapSource LabelBitmap = null!;   // 名前のラベル(Pbgra32)
    public string LabelKey = "";
    public double LabelLeft, LabelTop, LabelW, LabelH;   // パネル左上からのラベルの位置と大きさ(DIP)
    public double PanelW, PanelH, IconCx, IconCy;        // パネルの大きさと、パネル内のアイコン中心(DIP)
    public double Cx, Cy, Angle;                         // 完成したときのアイコン中心(DIP)と傾き(度)
    public double StartDx, StartDy;                      // 飛び出し始めの位置(Dock のアイコン)との差(DIP)
}

/// <summary>
/// Direct3D 11 + DirectComposition によるファン表示。
/// アイコンとラベルをテクスチャにして、GPU で拡大・回転・移動して描く(WPF の透過ウィンドウのように、コマごとに
/// 画像をメモリへコピーしない)。アイコンの影は、同じアイコンのぼかした(低解像度のミップマップの)絵で描く。
/// 描画は専用のスレッドで、画面の更新(DWM の合成)ごとに 1 コマずつ行う。マウスの操作(ホバーの拡大・クリック・外側のクリックで閉じる)は、
/// この画面いっぱいのウィンドウ自身が受ける。
/// </summary>
internal sealed class FanD3D : IDisposable
{
    private const string ClassName = "DockDockleFanD3D";
    private const int VertexStride = 32;
    private const double BeginStepMs = 18, MoveMs = 240, FadeMs = 160, StartScale = 0.3, HoverScale = 1.15;

    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public float X, Y, U, V, R, G, B, A;
    }

    private const string Shader = @"
struct VSIn  { float2 pos : POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0; };
struct PSIn  { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0; };
Texture2D tex : register(t0);
SamplerState smp : register(s0);
SamplerState smpB : register(s1);
PSIn VS(VSIn i) { PSIn o; o.pos = float4(i.pos, 0, 1); o.uv = i.uv; o.col = i.col; return o; }
float4 PS(PSIn i) : SV_Target { return tex.Sample(smp, i.uv) * i.col; }
float4 PSShadow(PSIn i) : SV_Target { float a = tex.SampleLevel(smpB, i.uv, 3.5).a; return float4(0, 0, 0, a * i.col.a); }
";

    private sealed class Tex : IDisposable
    {
        public ID3D11Texture2D Texture = null!;
        public ID3D11ShaderResourceView View = null!;
        public int W, H;
        public void Dispose() { View?.Dispose(); Texture?.Dispose(); }
    }

    /// <summary>描画用に px へ換算した項目</summary>
    private sealed class LEntry
    {
        public string Path = "";
        public Tex Icon = null!, Label = null!;
        public double Cx, Cy, Cos, Sin, StartDx, StartDy, BeginMs;
        public double IconHalf;                       // アイコンの半分の大きさ(px)
        public double LabelL, LabelT, LabelR, LabelB; // アイコン中心からの、ラベルの範囲(px、拡大していない状態)
        public double PanelL, PanelT, PanelR, PanelB; // アイコン中心からの、パネル全体の範囲(px)
    }

    private sealed class Layout
    {
        public LEntry[] Entries = Array.Empty<LEntry>();
        public double AnimEndMs;
    }

    // ---- ウィンドウ ----
    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX cls);
    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    private const uint WM_SETCURSOR = 0x20, WM_MOUSEACTIVATE = 0x21, WM_MOUSEMOVE = 0x200;
    private const uint WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, WM_XBUTTONDOWN = 0x20B;
    private static WndProcDelegate? _proc;
    private static bool _classRegistered;

    private readonly IntPtr _arrow = LoadCursorW(IntPtr.Zero, new IntPtr(32512));
    private readonly IntPtr _hand = LoadCursorW(IntPtr.Zero, new IntPtr(32649));

    private IntPtr _hwnd;
    private int _w, _h;

    // ---- Direct3D / DirectComposition ----
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _ctx = null!;
    private IDXGISwapChain1 _swap = null!;
    private ID3D11RenderTargetView _rtv = null!;
    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!, _psShadow = null!;
    private ID3D11InputLayout _inputLayout = null!;
    private ID3D11SamplerState _sampler = null!, _samplerBorder = null!;
    private ID3D11RasterizerState _raster = null!;
    private ID3D11BlendState _blend = null!;
    private ID3D11Buffer _ib = null!;
    private IDCompositionDevice? _dcompDevice;
    private IDCompositionTarget? _dcompTarget;
    private IDCompositionVisual? _dcompVisual;

    private readonly object _gpu = new();   // Direct3D のコンテキストは同時に 2 つのスレッドから使えないため
    private readonly Dictionary<object, Tex> _texCache = new();
    private readonly Queue<object> _texOrder = new();

    // ---- 状態 ----
    private readonly Stopwatch _sw = new();
    private volatile Layout? _layout;
    private volatile int _hover = -1;
    private int _pressed = -1;
    private volatile bool _shown, _dirty, _stop;
    private int _session;
    private double _animEndMs;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private bool _disposed;
    private Action<string>? _onActivate;
    private Action<string, TrayButton>? _onTray;   // トレイアイコンを並べているとき
    private Action? _onDismiss;

    public bool IsShown => _shown;

    public FanD3D(int w, int h)
    {
        _w = w;
        _h = h;
        if (_w <= 0 || _h <= 0) throw new InvalidOperationException("size");
        try
        {
            CreateWindow();
            CreateDevice();
            CreateShaders();
            CreateStates();
            CreateComposition();
        }
        catch
        {
            Dispose();
            throw;
        }
        _thread = new Thread(RenderLoop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "DockDockle Fan" };
        _thread.Start();
    }

    // ---------------------------------------------------------------- 初期化

    private void CreateWindow()
    {
        IntPtr instance = NativeMethods.GetModuleHandleW(null);
        if (!_classRegistered)
        {
            _proc = WndProc;
            var cls = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = instance,
                hCursor = _arrow,
                lpszClassName = ClassName,
            };
            RegisterClassExW(ref cls);
            _classRegistered = true;
        }

        // DirectComposition 用に、リダイレクション用ビットマップを持たない素のウィンドウ。
        // クリックを通さない(TRANSPARENT を付けない)ので、画面の外側のクリックも、このウィンドウが受けて閉じる。
        uint ex = NativeMethods.WS_EX_NOREDIRECTIONBITMAP | NativeMethods.WS_EX_TOPMOST
                | (uint)NativeMethods.WS_EX_TOOLWINDOW | (uint)NativeMethods.WS_EX_NOACTIVATE;
        _hwnd = NativeMethods.CreateWindowExW(ex, ClassName, null, NativeMethods.WS_POPUP,
            0, 0, _w, _h, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx");
    }

    private void CreateDevice()
    {
        FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
        if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels,
                out ID3D11Device device, out FeatureLevel _, out ID3D11DeviceContext context).Failure)
            throw new InvalidOperationException("D3D11CreateDevice");
        _device = device;
        _ctx = context;

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = (uint)_w,
            Height = (uint)_h,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 3,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
        };
        _swap = factory.CreateSwapChainForComposition(_device, desc, null);

        using var backBuffer = _swap.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(backBuffer);

        Guid iid = typeof(IDCompositionDevice).GUID;
        int hr = DCompNative.DCompositionCreateDevice(dxgiDevice.NativePointer, ref iid, out IDCompositionDevice dev);
        if (hr < 0) throw new InvalidOperationException("DCompositionCreateDevice " + hr);
        _dcompDevice = dev;
    }

    private void CreateShaders()
    {
        byte[] vsBytes = CompileShader("VS", "vs_4_0");
        _vs = _device.CreateVertexShader(vsBytes);
        _ps = _device.CreatePixelShader(CompileShader("PS", "ps_4_0"));
        _psShadow = _device.CreatePixelShader(CompileShader("PSShadow", "ps_4_0"));
        _inputLayout = _device.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 16, 0),
        }, vsBytes);
    }

    private void CreateStates()
    {
        _sampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxAnisotropy = 1,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });
        // 影用: 絵の外側は透明として扱う(ぼかしが外へにじむ)
        _samplerBorder = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Border,
            AddressV = TextureAddressMode.Border,
            AddressW = TextureAddressMode.Border,
            BorderColor = new Color4(0f, 0f, 0f, 0f),
            MaxAnisotropy = 1,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });
        _raster = _device.CreateRasterizerState(new RasterizerDescription
        {
            CullMode = CullMode.None,
            FillMode = FillMode.Solid,
            DepthClipEnable = true,
        });
        _blend = _device.CreateBlendState(BlendDescription.AlphaBlend);   // 乗算済みアルファ

        uint[] indices = { 0, 1, 2, 1, 3, 2 };   // 四角形 1 枚(左上・右上・左下・右下の頂点)
        var handle = GCHandle.Alloc(indices, GCHandleType.Pinned);
        try
        {
            _ib = _device.CreateBuffer(new BufferDescription((uint)(indices.Length * sizeof(uint)), BindFlags.IndexBuffer),
                new SubresourceData(handle.AddrOfPinnedObject()));
        }
        finally
        {
            handle.Free();
        }
    }

    private void CreateComposition()
    {
        if (_dcompDevice == null) throw new InvalidOperationException("dcomp");
        int hr = _dcompDevice.CreateTargetForHwnd(_hwnd, true, out var target);
        if (hr < 0) throw new InvalidOperationException("CreateTargetForHwnd " + hr);
        _dcompTarget = target;
        hr = _dcompDevice.CreateVisual(out var visual);
        if (hr < 0) throw new InvalidOperationException("CreateVisual " + hr);
        _dcompVisual = visual;
        hr = _dcompVisual.SetContent(_swap.NativePointer);
        if (hr < 0) throw new InvalidOperationException("SetContent " + hr);
        hr = _dcompTarget.SetRoot(_dcompVisual);
        if (hr < 0) throw new InvalidOperationException("SetRoot " + hr);
        hr = _dcompDevice.Commit();
        if (hr < 0) throw new InvalidOperationException("Commit " + hr);
    }

    private static byte[] CompileShader(string entry, string profile)
    {
        byte[] src = System.Text.Encoding.ASCII.GetBytes(Shader);
        int hr = D3DCompiler.D3DCompile(src, (UIntPtr)src.Length, null, IntPtr.Zero, IntPtr.Zero, entry, profile, 0, 0,
            out IntPtr code, out IntPtr errors);
        try
        {
            if (hr < 0 || code == IntPtr.Zero)
            {
                string msg = "";
                if (errors != IntPtr.Zero)
                {
                    var eb = (ID3DBlob)Marshal.GetObjectForIUnknown(errors);
                    msg = Marshal.PtrToStringAnsi(eb.GetBufferPointer(), (int)eb.GetBufferSize()) ?? "";
                    Marshal.ReleaseComObject(eb);
                }
                throw new InvalidOperationException("D3DCompile " + msg);
            }
            var blob = (ID3DBlob)Marshal.GetObjectForIUnknown(code);
            int n = (int)blob.GetBufferSize();
            var bytes = new byte[n];
            Marshal.Copy(blob.GetBufferPointer(), bytes, 0, n);
            Marshal.ReleaseComObject(blob);
            return bytes;
        }
        finally
        {
            if (code != IntPtr.Zero) Marshal.Release(code);
            if (errors != IntPtr.Zero) Marshal.Release(errors);
        }
    }

    // ---------------------------------------------------------------- テクスチャ

    private Tex CreateTex(BitmapSource bmp)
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
            t.Texture = _device.CreateTexture2D(desc, data);
            t.View = _device.CreateShaderResourceView(t.Texture);
            return t;
        }
        finally
        {
            foreach (var hnd in handles) if (hnd.IsAllocated) hnd.Free();
        }
    }

    /// <summary>キー(アイコンの画像そのもの、ラベルの文字列)ごとにテクスチャを覚えておく。</summary>
    private Tex GetTex(object key, Func<BitmapSource> bitmap)
    {
        lock (_gpu)
        {
            if (_texCache.TryGetValue(key, out var hit)) return hit;
        }
        var t = CreateTex(bitmap());   // 重い処理(ロックの外で)
        lock (_gpu)
        {
            if (_texCache.TryGetValue(key, out var other)) { t.Dispose(); return other; }
            _texCache[key] = t;
            _texOrder.Enqueue(key);
            return t;
        }
    }

    private static BitmapSource ToBitmap(ImageSource src)
    {
        if (src is BitmapSource bs) return bs;
        // 画像以外(描画の集まり)は、いったん 128px の画像にする
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawImage(src, new System.Windows.Rect(0, 0, 128, 128));
        var rtb = new RenderTargetBitmap(128, 128, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>多くなりすぎたテクスチャを、使っていないものから捨てる。</summary>
    private void TrimTextures(HashSet<Tex> inUse)
    {
        lock (_gpu)
        {
            int guard = _texOrder.Count;
            while (_texCache.Count > 500 && guard-- > 0 && _texOrder.Count > 0)
            {
                var key = _texOrder.Dequeue();
                if (!_texCache.TryGetValue(key, out var t)) continue;
                if (inUse.Contains(t)) { _texOrder.Enqueue(key); continue; }
                _texCache.Remove(key);
                t.Dispose();
            }
        }
    }

    // ---------------------------------------------------------------- 開く・閉じる

    /// <summary>ファンを開く。座標は DIP、scale は DIP → px の倍率。UI スレッドから呼ぶ。</summary>
    public void Open(NativeMethods.RECT areaPx, double scale, double iconDip, IReadOnlyList<FanItem> items,
        Action<string> onActivate, Action onDismiss, Action<string, TrayButton>? onTray = null)
    {
        int aw = areaPx.Right - areaPx.Left, ah = areaPx.Bottom - areaPx.Top;
        EnsureSize(aw, ah);
        _onActivate = onActivate;
        _onDismiss = onDismiss;
        _onTray = onTray;

        double iconPx = iconDip * scale;
        var entries = new LEntry[items.Count];
        var used = new HashSet<Tex>();
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var iconTex = GetTex(it.Icon, () => ToBitmap(it.Icon));
            var labelTex = GetTex(it.LabelKey, () => it.LabelBitmap);
            used.Add(iconTex);
            used.Add(labelTex);

            double rad = it.Angle * Math.PI / 180;
            var e = new LEntry
            {
                Path = it.Path,
                Icon = iconTex,
                Label = labelTex,
                Cx = it.Cx * scale,
                Cy = it.Cy * scale,
                Cos = Math.Cos(rad),
                Sin = Math.Sin(rad),
                StartDx = it.StartDx * scale,
                StartDy = it.StartDy * scale,
                BeginMs = i * BeginStepMs,
                IconHalf = iconPx / 2,
                // ラベルはビットマップの大きさそのまま(px)で、位置は DIP から換算
                LabelL = (it.LabelLeft - it.IconCx) * scale,
                LabelT = (it.LabelTop - it.IconCy) * scale,
                PanelL = -it.IconCx * scale,
                PanelT = -it.IconCy * scale,
                PanelR = (it.PanelW - it.IconCx) * scale,
                PanelB = (it.PanelH - it.IconCy) * scale,
            };
            e.LabelR = e.LabelL + labelTex.W;
            e.LabelB = e.LabelT + labelTex.H;
            entries[i] = e;
        }

        var layout = new Layout { Entries = entries, AnimEndMs = (items.Count - 1) * BeginStepMs + MoveMs };
        TrimTextures(used);

        // 最初のコマ(まだ何も見えない状態)を描いてから、ウィンドウを出す
        lock (_gpu)
        {
            _layout = layout;
            _hover = -1;
            _pressed = -1;
            _animEndMs = layout.AnimEndMs;
            _session++;
            _sw.Restart();
            RenderFrameLocked(0, 0);
        }
        NativeMethods.SetWindowPos(_hwnd, new IntPtr(-1), areaPx.Left, areaPx.Top, aw, ah,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        _shown = true;
        _dirty = true;
        _wake.Set();
    }

    public void Hide()
    {
        if (!_shown) return;
        _shown = false;
        _hover = -1;
        lock (_gpu)
        {
            try { ClearFrameLocked(); } catch { }
        }
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
    }

    private void EnsureSize(int w, int h)
    {
        if (w == _w && h == _h) return;
        lock (_gpu)
        {
            _ctx.ClearState();
            _ctx.Flush();
            _rtv.Dispose();
            _swap.ResizeBuffers(0, (uint)w, (uint)h, Format.Unknown, SwapChainFlags.None);
            using var backBuffer = _swap.GetBuffer<ID3D11Texture2D>(0);
            _rtv = _device.CreateRenderTargetView(backBuffer);
            _w = w;
            _h = h;
        }
    }

    // ---------------------------------------------------------------- 描画

    private static void Anim(LEntry e, double ms, out double scale, out double mx, out double my, out double opacity)
    {
        double t0 = ms - e.BeginMs;
        double te = Math.Clamp(t0 / MoveMs, 0, 1);
        double ease = 1 - (1 - te) * (1 - te);   // QuadraticEase(EaseOut)
        scale = StartScale + (1 - StartScale) * ease;
        mx = e.StartDx * (1 - ease);
        my = e.StartDy * (1 - ease);
        opacity = Math.Clamp(t0 / FadeMs, 0, 1);
    }

    private void RenderLoop()
    {
        double interval = 1000.0 / 60;
        long prev = Stopwatch.GetTimestamp();
        int frames = 0, late = 0, lastSession = -1;
        double sumDt = 0, maxDt = 0;
        bool logged = true;

        while (!_stop)
        {
            if (!_shown)
            {
                _wake.WaitOne(200);
                prev = Stopwatch.GetTimestamp();
                continue;
            }

            double now = _sw.Elapsed.TotalMilliseconds;
            bool animating = now < _animEndMs + 40;
            if (!animating && !_dirty)
            {
                if (!logged && App.Settings.DebugLog)
                {
                    AppLog.Write($"fan d3d animation: frames={frames} avg={(frames > 1 ? sumDt / (frames - 1) : 0):F1}ms max={maxDt:F1}ms late={late}");
                }
                logged = true;
                _wake.WaitOne(200);
                prev = Stopwatch.GetTimestamp();
                continue;
            }

            _dirty = false;
            NativeMethods.DwmFlush();
            long t = Stopwatch.GetTimestamp();
            double dt = (t - prev) * 1000.0 / Stopwatch.Frequency;
            prev = t;
            if (dt < 1.0) Thread.Sleep(1);

            int session = _session;
            if (session != lastSession)
            {
                lastSession = session;
                frames = late = 0;
                sumDt = maxDt = 0;
                logged = false;
            }
            else if (animating)
            {
                sumDt += dt;
                maxDt = Math.Max(maxDt, dt);
                if (dt > interval * 1.5) late++;
                interval = Math.Clamp(interval * 0.9 + dt * 0.1, 4, 34);
            }
            frames++;

            try
            {
                lock (_gpu)
                {
                    if (_shown) RenderFrameLocked(_sw.Elapsed.TotalMilliseconds + interval, 0);
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("fan d3d render failed: " + ex.Message);
            }
        }
    }

    private readonly List<Vertex> _vertices = new(512);
    private readonly List<(Tex Tex, bool Shadow)> _quads = new(128);

    private void RenderFrameLocked(double ms, uint syncInterval)
    {
        var layout = _layout;
        _vertices.Clear();
        _quads.Clear();
        if (layout != null) BuildQuads(layout, ms, _hover);

        _ctx.OMSetRenderTargets(_rtv);
        _ctx.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 0f));

        if (_quads.Count > 0)
        {
            var verts = _vertices.ToArray();
            var handle = GCHandle.Alloc(verts, GCHandleType.Pinned);
            ID3D11Buffer vb;
            try
            {
                vb = _device.CreateBuffer(new BufferDescription((uint)(verts.Length * VertexStride), BindFlags.VertexBuffer),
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
                _ctx.IASetVertexBuffer(0, vb, VertexStride, 0);
                _ctx.IASetIndexBuffer(_ib, Format.R32_UInt, 0);
                _ctx.VSSetShader(_vs);
                _ctx.PSSetSampler(0, _sampler);
                _ctx.PSSetSampler(1, _samplerBorder);
                for (int q = 0; q < _quads.Count; q++)
                {
                    var (tex, shadow) = _quads[q];
                    _ctx.PSSetShader(shadow ? _psShadow : _ps);
                    _ctx.PSSetShaderResource(0, tex.View);
                    _ctx.DrawIndexed(6, 0, q * 4);
                }
            }
        }
        _swap.Present(syncInterval, PresentFlags.None);
    }

    private void ClearFrameLocked()
    {
        _ctx.OMSetRenderTargets(_rtv);
        _ctx.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 0f));
        _swap.Present(0, PresentFlags.None);
    }

    /// <summary>全項目の四角形(影 → アイコン → ラベル)を、奥から手前の順に作る。</summary>
    private void BuildQuads(Layout layout, double ms, int hover)
    {
        const double ShadowPad = 16, ShadowDy = 3;
        for (int i = 0; i < layout.Entries.Length; i++)
        {
            var e = layout.Entries[i];
            Anim(e, ms, out double sc, out double mx, out double my, out double op);
            if (op <= 0.001) continue;
            double cx = e.Cx + mx, cy = e.Cy + my;
            float a = (float)op;

            double ih = e.IconHalf * (i == hover ? HoverScale : 1);
            double pad = ShadowPad * (e.IconHalf / 32);   // 影のにじみの大きさは、アイコンの大きさに比例させる
            double dy = ShadowDy * (e.IconHalf / 32);

            // 影(同じアイコンのぼかした絵。絵の外側は透明としてにじむ)
            double u0 = -pad / (2 * ih), v0 = u0;
            AddQuad(e.Icon, true, cx, cy, e.Cos, e.Sin, sc,
                -ih - pad, -ih - pad + dy, ih + pad, ih + pad + dy,
                (float)u0, (float)v0, (float)(1 - u0), (float)(1 - v0), 0f, 0f, 0f, a * 0.55f);
            // アイコン
            AddQuad(e.Icon, false, cx, cy, e.Cos, e.Sin, sc, -ih, -ih, ih, ih, 0, 0, 1, 1, a, a, a, a);
            // ラベル
            AddQuad(e.Label, false, cx, cy, e.Cos, e.Sin, sc, e.LabelL, e.LabelT, e.LabelR, e.LabelB, 0, 0, 1, 1, a, a, a, a);
        }
    }

    private void AddQuad(Tex tex, bool shadow, double cx, double cy, double cos, double sin, double scale,
        double l, double t, double r, double b, float u0, float v0, float u1, float v1, float cr, float cg, float cb, float ca)
    {
        void V(double lx, double ly, float u, float v)
        {
            // 縮小・回転(アイコン中心を軸に)したあと、位置へ
            double sx = lx * scale, sy = ly * scale;
            double px = cx + sx * cos - sy * sin, py = cy + sx * sin + sy * cos;
            _vertices.Add(new Vertex
            {
                X = (float)(px / _w * 2 - 1),
                Y = (float)(1 - py / _h * 2),
                U = u, V = v, R = cr, G = cg, B = cb, A = ca,
            });
        }
        V(l, t, u0, v0);
        V(r, t, u1, v0);
        V(l, b, u0, v1);
        V(r, b, u1, v1);
        _quads.Add((tex, shadow));
    }

    // ---------------------------------------------------------------- マウス

    private int HitTest(double x, double y)
    {
        var layout = _layout;
        if (layout == null) return -1;
        double ms = _sw.Elapsed.TotalMilliseconds;
        for (int i = layout.Entries.Length - 1; i >= 0; i--)
        {
            var e = layout.Entries[i];
            Anim(e, ms, out double sc, out double mx, out double my, out double op);
            if (op < 0.3) continue;
            double dx = x - (e.Cx + mx), dy = y - (e.Cy + my);
            double lx = (dx * e.Cos + dy * e.Sin) / sc;
            double ly = (-dx * e.Sin + dy * e.Cos) / sc;
            if (lx >= e.PanelL && lx <= e.PanelR && ly >= e.PanelT && ly <= e.PanelB) return i;
        }
        return -1;
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return new IntPtr(3);   // MA_NOACTIVATE
            case WM_SETCURSOR:
                SetCursor(_hover >= 0 ? _hand : _arrow);
                return new IntPtr(1);
            case WM_MOUSEMOVE:
            {
                int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
                int h = HitTest(x, y);
                if (h != _hover)
                {
                    _hover = h;
                    _dirty = true;
                    _wake.Set();
                }
                return IntPtr.Zero;
            }
            case 0x0205:   // WM_RBUTTONUP
            {
                int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
                int h = HitTest(x, y);
                if (h >= 0 && _onTray != null && _layout is { } l) _onTray(l.Entries[h].Path, TrayButton.Right);
                return IntPtr.Zero;
            }
            case 0x0203:   // WM_LBUTTONDBLCLK
            case WM_LBUTTONDOWN:
            {
                int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
                _hover = HitTest(x, y);
                _pressed = _hover;
                if (_hover < 0) _onDismiss?.Invoke();   // 外側のクリックで閉じる
                else if (_onTray != null && _layout is { } down) _onTray(down.Entries[_hover].Path, TrayButton.Down);
                return IntPtr.Zero;
            }
            case WM_LBUTTONUP:
            {
                int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
                int h = HitTest(x, y);
                int pressed = _pressed;
                _pressed = -1;
                if (h >= 0 && h == pressed)
                {
                    string? path = _layout?.Entries[h].Path;
                    if (path == null) return IntPtr.Zero;
                    if (_onTray != null) _onTray(path, TrayButton.Up);
                    else _onActivate?.Invoke(path);
                }
                return IntPtr.Zero;
            }
            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
            case WM_XBUTTONDOWN:
            {
                int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
                if (HitTest(x, y) < 0) _onDismiss?.Invoke();   // 項目の上以外は、外側のクリックと同じ
                return IntPtr.Zero;
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // ---------------------------------------------------------------- 後始末

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        _shown = false;
        _wake.Set();
        var th = _thread;
        if (th != null && th != Thread.CurrentThread) th.Join(500);

        lock (_gpu)
        {
            foreach (var t in _texCache.Values) t.Dispose();
            _texCache.Clear();
            _ib?.Dispose();
            _blend?.Dispose();
            _raster?.Dispose();
            _samplerBorder?.Dispose();
            _sampler?.Dispose();
            _inputLayout?.Dispose();
            _psShadow?.Dispose();
            _ps?.Dispose();
            _vs?.Dispose();
            _rtv?.Dispose();
            _swap?.Dispose();

            ReleaseCom(ref _dcompVisual);
            ReleaseCom(ref _dcompTarget);
            ReleaseCom(ref _dcompDevice);

            _ctx?.Dispose();
            _device?.Dispose();
        }

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private static void ReleaseCom<T>(ref T? obj) where T : class
    {
        if (obj != null)
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
            obj = null;
        }
    }
}
#endif
