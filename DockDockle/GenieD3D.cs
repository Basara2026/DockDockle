#if USE_D3D_GENIE
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Color4 = Vortice.Mathematics.Color4;

namespace DockDockle;

/// <summary>
/// Direct3D 11 + DirectComposition によるジーニー効果。
/// ウィンドウの画像をテクスチャにし、細かく分割した網目(メッシュ)を曲げて画面全体の透明な面に描く。
/// 縁は 1.5px 分の透明グラデーションを足してジャギーを消し、縮小時はミップマップで画像の荒れを抑える。
/// </summary>
internal sealed class GenieD3D : IGenieRenderer, IDisposable
{
    // メッシュの分割数(吸い込み方向)。1 マスは三角形 2 枚で描くため、マスが大きいと、
    // 幅が急に変わる部分でウィンドウの中身が 1 マスごとにギザギザ(のこぎり状)に歪む。
    // マスの高さを 2px 前後まで細かくすると、歪みは 1px 未満になって見えなくなる。
    private const int Rows = 960;
    private const float Feather = 1.5f;
    private const int VertexStride = 32;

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
PSIn VS(VSIn i) { PSIn o; o.pos = float4(i.pos, 0, 1); o.uv = i.uv; o.col = i.col; return o; }
float4 PS(PSIn i) : SV_Target { float3 c = tex.Sample(smp, i.uv).rgb; return float4(c, 1) * i.col; }
";

    private readonly double _dpiX, _dpiY;
    private readonly int _w, _h;
    private IntPtr _hwnd;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _ctx = null!;
    private IDXGISwapChain1 _swap = null!;
    private ID3D11RenderTargetView _rtv = null!;
    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!;
    private ID3D11InputLayout _layout = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11RasterizerState _raster = null!;
    private ID3D11Buffer _ib = null!;
    private int _indexCount;
    private ID3D11Texture2D? _tex;
    private ID3D11ShaderResourceView? _srv;

    private IDCompositionDevice? _dcompDevice;
    private IDCompositionTarget? _dcompTarget;
    private IDCompositionVisual? _dcompVisual;

    private readonly Stopwatch _sw = new();
    private readonly Vertex[] _verts = new Vertex[Rows * 4];
    private Rect _from;
    private Func<Point> _target = () => new Point();
    private DockPosition _pos;
    private bool _reverse;
    private double _ms;
    private Action? _done;
    private bool _active;
    private bool _visible;
    private DispatcherTimer? _hideTimer;

    // 描画は専用のスレッドで行う(Dock 本体の処理や WPF の画面更新に左右されず、一定の間隔でコマを出すため)
    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private Thread? _renderThread;
    private volatile bool _stop;
    private bool _disposed;
    private sealed record TargetBox(double X, double Y);
    private volatile TargetBox _targetBox = new(0, 0);   // 吸い込み先(DIP)。UI スレッドが更新し、描画スレッドが読む

    public bool IsPlaying => _active;

    public GenieD3D(double dpiX, double dpiY)
    {
        _dpiX = dpiX;
        _dpiY = dpiY;
        _w = NativeMethods.GetSystemMetrics(0);   // SM_CXSCREEN(物理ピクセル)
        _h = NativeMethods.GetSystemMetrics(1);   // SM_CYSCREEN
        if (_w <= 0 || _h <= 0) throw new InvalidOperationException("screen size");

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
    }

    // ---------------------------------------------------------------- 初期化

    private void CreateWindow()
    {
        // DirectComposition 用に、リダイレクション用ビットマップを持たない素のウィンドウを作る
        // (WPF のウィンドウは WPF 自身が描画面を持つため、DirectComposition とは併用できない)
        uint ex = NativeMethods.WS_EX_NOREDIRECTIONBITMAP | NativeMethods.WS_EX_TOPMOST
                | (uint)NativeMethods.WS_EX_TOOLWINDOW | (uint)NativeMethods.WS_EX_NOACTIVATE | (uint)NativeMethods.WS_EX_TRANSPARENT;
        _hwnd = NativeMethods.CreateWindowExW(ex, "Static", null, NativeMethods.WS_POPUP,
            0, 0, _w, _h, IntPtr.Zero, IntPtr.Zero, NativeMethods.GetModuleHandleW(null), IntPtr.Zero);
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

        // DirectComposition は dxgiDevice から作る
        CreateCompositionDevice(dxgiDevice.NativePointer);
    }

    private void CreateCompositionDevice(IntPtr dxgiDevice)
    {
        Guid iid = typeof(IDCompositionDevice).GUID;
        int hr = DCompNative.DCompositionCreateDevice(dxgiDevice, ref iid, out IDCompositionDevice dev);
        if (hr < 0) throw new InvalidOperationException("DCompositionCreateDevice " + hr);
        _dcompDevice = dev;
    }

    private void CreateShaders()
    {
        byte[] vsBytes = CompileShader("VS", "vs_4_0");
        byte[] psBytes = CompileShader("PS", "ps_4_0");
        _vs = _device.CreateVertexShader(vsBytes);
        _ps = _device.CreatePixelShader(psBytes);
        _layout = _device.CreateInputLayout(new[]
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
        _raster = _device.CreateRasterizerState(new RasterizerDescription
        {
            CullMode = CullMode.None,
            FillMode = FillMode.Solid,
            DepthClipEnable = true,
        });

        // インデックスは固定(行ごとに 3 枚の四角形 = 6 三角形)
        var indices = new List<uint>();
        for (int i = 0; i < Rows - 1; i++)
        {
            uint b0 = (uint)(i * 4), b1 = (uint)((i + 1) * 4);
            for (uint k = 0; k < 3; k++)
            {
                uint a = b0 + k, b = b0 + k + 1, c = b1 + k, d = b1 + k + 1;
                indices.AddRange(new[] { a, b, c, b, d, c });
            }
        }
        _indexCount = indices.Count;
        var arr = indices.ToArray();
        var handle = GCHandle.Alloc(arr, GCHandleType.Pinned);
        try
        {
            _ib = _device.CreateBuffer(new BufferDescription((uint)(arr.Length * sizeof(uint)), BindFlags.IndexBuffer),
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

    // ---------------------------------------------------------------- 再生

    private void ShowOverlay()
    {
        NativeMethods.SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE
            | (_visible ? 0u : NativeMethods.SWP_SHOWWINDOW));
        _visible = true;
    }

    public bool Play(BitmapSource snap, Rect fromDip, Func<Point> target, DockPosition pos, bool reverse, double ms, Action? done)
    {
        if (_active || _disposed) return false;
        try
        {
            _hideTimer?.Stop();
            UploadTexture(snap);
            _from = new Rect(fromDip.X * _dpiX, fromDip.Y * _dpiY, fromDip.Width * _dpiX, fromDip.Height * _dpiY);
            _target = target;
            _pos = pos;
            _reverse = reverse;
            _ms = Math.Max(50, ms);
            _done = done;

            var t = target();
            _targetBox = new TargetBox(t.X, t.Y);
            RenderFrame(reverse ? 1 : 0, 1);
            ShowOverlay();

            _active = true;
            _stop = false;
            _sw.Restart();
            CompositionTarget.Rendering += OnUiTick;   // 吸い込み先の位置を、UI スレッドで毎コマ取り直す

            _renderThread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = "DockDockle Genie",
            };
            _renderThread.Start();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>UI スレッド: 吸い込み先(Dock のアイコン)の最新の位置を、描画スレッドへ渡す。</summary>
    private void OnUiTick(object? sender, EventArgs e)
    {
        if (!_active) return;
        try
        {
            var t = _target();
            _targetBox = new TargetBox(t.X, t.Y);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 描画スレッド: DWM の画面更新(合成)のたびに 1 コマだけ描く。
    /// 更新の直後に目を覚まして「次に画面に出る時刻」の形を作るので、コマの間隔が揃い、動きがなめらかになる。
    /// </summary>
    private void RenderLoop()
    {
        int frames = 0, late = 0;
        double sumDt = 0, maxDt = 0;
        double interval = 1000.0 / 60;   // 画面更新の間隔の推定(実測で更新する)
        long prev = Stopwatch.GetTimestamp();
        try
        {
            while (!_stop)
            {
                NativeMethods.DwmFlush();
                long now = Stopwatch.GetTimestamp();
                double dt = (now - prev) * 1000.0 / Stopwatch.Frequency;
                prev = now;
                if (dt < 1.0) Thread.Sleep(1);   // DwmFlush がすぐ戻ってきたとき(合成が無効など)に空回りしない

                if (frames > 0)
                {
                    sumDt += dt;
                    maxDt = Math.Max(maxDt, dt);
                    if (dt > interval * 1.5) late++;
                    interval = Math.Clamp(interval * 0.9 + dt * 0.1, 4, 34);
                }
                frames++;

                double ms = _sw.Elapsed.TotalMilliseconds + interval;   // 次に表示される時刻
                double p = Math.Min(1, ms / _ms);
                double eased = Smooth(p);   // 全体の動きの出だしと終わりをなめらかにする(戻すときは逆再生)
                RenderFrame(_reverse ? 1 - eased : eased, 0);
                if (p >= 1) break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("genie render failed: " + ex.Message);
        }
        finally
        {
            AppLog.Write($"genie frames={frames} avg={(frames > 1 ? sumDt / (frames - 1) : 0):F1}ms max={maxDt:F1}ms late={late} interval={interval:F1}ms");
            try { _ui.BeginInvoke(DispatcherPriority.Send, new Action(Finish)); } catch { }
        }
    }

    /// <summary>UI スレッド: アニメーションの終了処理。</summary>
    private void Finish()
    {
        CompositionTarget.Rendering -= OnUiTick;
        _renderThread = null;
        if (_disposed || !_active) return;

        _active = false;
        var done = _done;
        _done = null;
        if (_reverse)
        {
            // 実ウィンドウが表示されてから少し待って消す(ちらつき防止)
            done?.Invoke();
            _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _hideTimer.Tick += (_, _) => { _hideTimer?.Stop(); if (!_active) HideWindow(); };
            _hideTimer.Start();
        }
        else
        {
            HideWindow();
            done?.Invoke();
        }
    }

    private void HideWindow()
    {
        try { ClearFrame(); } catch { }
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        _visible = false;
    }

    // ---------------------------------------------------------------- テクスチャ

    private void UploadTexture(BitmapSource snap)
    {
        _srv?.Dispose();
        _tex?.Dispose();
        _srv = null;
        _tex = null;

        // 撮ったときに作っておいたミップマップがあればそれを使う(無ければここで作る)
        int w = snap.PixelWidth, h = snap.PixelHeight;
        if (!MipCache.TryGet(snap, out var cached) || cached == null)
        {
            BitmapSource src = snap.Format == PixelFormats.Bgra32 || snap.Format == PixelFormats.Bgr32
                ? snap
                : new FormatConvertedBitmap(snap, PixelFormats.Bgra32, null, 0);
            var level0 = new byte[w * h * 4];
            src.CopyPixels(level0, w * 4, 0);
            cached = MipCache.Build(level0, w, h);
            MipCache.Attach(snap, cached);
        }
        var mips = cached.Levels;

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
            _tex = _device.CreateTexture2D(desc, data);
            _srv = _device.CreateShaderResourceView(_tex);
        }
        finally
        {
            foreach (var hnd in handles) if (hnd.IsAllocated) hnd.Free();
        }
    }

    // ---------------------------------------------------------------- メッシュと描画

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double Smooth(double x) { x = Math.Clamp(x, 0, 1); return x * x * (3 - 2 * x); }

    private void BuildMesh(double q)
    {
        var tdip = _targetBox;
        double tx = tdip.X * _dpiX, ty = tdip.Y * _dpiY;
        bool horizontal = _pos is DockPosition.Bottom or DockPosition.Top;   // 横帯(上下の Dock)
        double iconHalf = 22 * _dpiX;
        float alpha = q > 0.85 ? (float)Math.Clamp((1 - q) / 0.15, 0, 1) : 1f;

        // ランプ曲線は「ターゲットが下にある」形で書かれている。左右の Dock は縦横を入れ替えて渡す
        GenieLamp.Geo w, icon;
        if (horizontal)
        {
            w = new GenieLamp.Geo(_from.X, _from.Y, _from.Width, _from.Height);
            icon = new GenieLamp.Geo(tx - iconHalf, ty, iconHalf * 2, 1);
        }
        else
        {
            w = new GenieLamp.Geo(_from.Y, _from.X, _from.Height, _from.Width);
            icon = new GenieLamp.Geo(ty - iconHalf, tx, iconHalf * 2, 1);
        }

        for (int i = 0; i < Rows; i++)
        {
            // 画面上の位置(0 = 上 / 左、1 = 下 / 右)。テクスチャの行・列もこれと同じ
            double f = i / (double)(Rows - 1);

            GenieLamp.Vertex(0, f, q, w, icon, out double pL, out double travel);
            GenieLamp.Vertex(1, f, q, w, icon, out double pR, out _);
            if (pR < pL + 0.5) pR = pL + 0.5;

            double u0, v0, u1, v1; // 左(上)端・右(下)端のテクスチャ座標
            if (horizontal) { u0 = 0; u1 = 1; v0 = v1 = f; }
            else { v0 = 0; v1 = 1; u0 = u1 = f; }

            SetVertex(i * 4 + 0, horizontal, pL - Feather, travel, u0, v0, 0f);
            SetVertex(i * 4 + 1, horizontal, pL, travel, u0, v0, alpha);
            SetVertex(i * 4 + 2, horizontal, pR, travel, u1, v1, alpha);
            SetVertex(i * 4 + 3, horizontal, pR + Feather, travel, u1, v1, 0f);
        }
    }

    private void SetVertex(int index, bool bottom, double perp, double travel, double u, double v, float a)
    {
        double x = bottom ? perp : travel;
        double y = bottom ? travel : perp;
        _verts[index] = new Vertex
        {
            X = (float)(x / _w * 2 - 1),
            Y = (float)(1 - y / _h * 2),
            U = (float)u,
            V = (float)v,
            R = a, G = a, B = a, A = a,   // 乗算済みアルファ
        };
    }

    private void RenderFrame(double q, uint syncInterval)
    {
        BuildMesh(q);

        var handle = GCHandle.Alloc(_verts, GCHandleType.Pinned);
        ID3D11Buffer vb;
        try
        {
            vb = _device.CreateBuffer(new BufferDescription((uint)(_verts.Length * VertexStride), BindFlags.VertexBuffer),
                new SubresourceData(handle.AddrOfPinnedObject()));
        }
        finally
        {
            handle.Free();
        }

        using (vb)
        {
            _ctx.OMSetRenderTargets(_rtv);
            _ctx.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 0f));
            _ctx.RSSetViewport(0, 0, _w, _h);
            _ctx.RSSetState(_raster);
            _ctx.IASetInputLayout(_layout);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.IASetVertexBuffer(0, vb, VertexStride, 0);
            _ctx.IASetIndexBuffer(_ib, Format.R32_UInt, 0);
            _ctx.VSSetShader(_vs);
            _ctx.PSSetShader(_ps);
            _ctx.PSSetShaderResource(0, _srv!);
            _ctx.PSSetSampler(0, _sampler);
            _ctx.DrawIndexed((uint)_indexCount, 0, 0);
        }
        _swap.Present(syncInterval, PresentFlags.None);
    }

    private void ClearFrame()
    {
        _ctx.OMSetRenderTargets(_rtv);
        _ctx.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 0f));
        _swap.Present(0, PresentFlags.None);
    }

    // ---------------------------------------------------------------- 後始末

    public void Close() => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        var th = _renderThread;
        if (th != null && th != Thread.CurrentThread) th.Join(500);   // 描画スレッドが止まってから後始末する
        CompositionTarget.Rendering -= OnUiTick;
        _hideTimer?.Stop();
        _active = false;

        _srv?.Dispose(); _srv = null;
        _tex?.Dispose(); _tex = null;
        _ib?.Dispose();
        _raster?.Dispose();
        _sampler?.Dispose();
        _layout?.Dispose();
        _ps?.Dispose();
        _vs?.Dispose();
        _rtv?.Dispose();
        _swap?.Dispose();

        ReleaseCom(ref _dcompVisual);
        ReleaseCom(ref _dcompTarget);
        ReleaseCom(ref _dcompDevice);

        _ctx?.Dispose();
        _device?.Dispose();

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

// ---------------------------------------------------------------------------
// DirectComposition / D3DCompile の最小限の COM 定義(必要なメソッドまでをメソッド表の順に宣言)
// ---------------------------------------------------------------------------

[ComImport, Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDCompositionDevice
{
    [PreserveSig] int Commit();
    [PreserveSig] int WaitForCommitCompletion();
    [PreserveSig] int GetFrameStatistics(IntPtr statistics);
    [PreserveSig] int CreateTargetForHwnd(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IDCompositionTarget target);
    [PreserveSig] int CreateVisual(out IDCompositionVisual visual);
}

[ComImport, Guid("EACDD04C-117E-4E17-88F4-D1B12B0E3D89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDCompositionTarget
{
    [PreserveSig] int SetRoot(IDCompositionVisual visual);
}

[ComImport, Guid("4D93059D-097B-4651-9A60-F0F25116E2F3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDCompositionVisual
{
    [PreserveSig] int SetOffsetX_Animation(IntPtr animation);
    [PreserveSig] int SetOffsetX(float offsetX);
    [PreserveSig] int SetOffsetY_Animation(IntPtr animation);
    [PreserveSig] int SetOffsetY(float offsetY);
    [PreserveSig] int SetTransform_Object(IntPtr transform);
    [PreserveSig] int SetTransform_Matrix(IntPtr matrix);
    [PreserveSig] int SetTransformParent(IntPtr visual);
    [PreserveSig] int SetEffect(IntPtr effect);
    [PreserveSig] int SetBitmapInterpolationMode(int mode);
    [PreserveSig] int SetBorderMode(int mode);
    [PreserveSig] int SetClip_Object(IntPtr clip);
    [PreserveSig] int SetClip_Rect(IntPtr rect);
    [PreserveSig] int SetContent(IntPtr content);
}

internal static class DCompNative
{
    [DllImport("dcomp.dll")]
    public static extern int DCompositionCreateDevice(IntPtr dxgiDevice, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IDCompositionDevice dcompositionDevice);
}

[ComImport, Guid("8BA5FB08-5195-40E2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ID3DBlob
{
    [PreserveSig] IntPtr GetBufferPointer();
    [PreserveSig] UIntPtr GetBufferSize();
}

internal static class D3DCompiler
{
    [DllImport("d3dcompiler_47.dll", EntryPoint = "D3DCompile")]
    public static extern int D3DCompile(byte[] srcData, UIntPtr srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? sourceName, IntPtr defines, IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out IntPtr code, out IntPtr errors);
}
#endif
