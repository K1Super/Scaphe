using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D9;
using Vortice.DXGI;
using Vortice.Mathematics;
using D3D9Format = Vortice.Direct3D9.Format;
using D3D9Pool = Vortice.Direct3D9.Pool;
using D3D9Usage = Vortice.Direct3D9.Usage;
using D3D9PresentParameters = Vortice.Direct3D9.PresentParameters;
using D3D9SwapEffect = Vortice.Direct3D9.SwapEffect;

namespace Scaphe;

/// <summary>
/// GPU 玻璃底：DXGI Desktop Duplication 持续抓取整个显示器，D3D11 只把窗口当前所在的
/// 区域复制进与 D3D9Ex 共享的纹理，再由 D3DImage 交给 WPF 合成。
/// 缓存整帧是为了让窗口移动时不必等待新帧，直接按新位置重新裁切，避免拖动时背景滞后或颤动。
/// 全程没有 CPU 像素回读，也不依赖 Windows SDK 的 WinRT 投影。
/// </summary>
internal sealed class GpuGlass : IDisposable
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint WdaExcludeFromCapture = 0x11;
    private const int TrackIntervalMilliseconds = 16;

    private readonly Dispatcher _dispatcher;
    private readonly IntPtr _windowHandle;
    private readonly object _gpuGate = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly List<IDisposable> _retired = new();

    private ID3D11Device? _device11;
    private ID3D11DeviceContext? _context11;
    private IDXGIOutputDuplication? _duplication;

    private ID3D11Texture2D? _monitorCache;
    private int _monitorCacheWidth;
    private int _monitorCacheHeight;
    private volatile bool _cacheReady;

    private Vortice.Direct3D9.IDirect3D9Ex? _d3d9;
    private Vortice.Direct3D9.IDirect3DDevice9Ex? _device9;
    private Vortice.Direct3D9.IDirect3DTexture9? _texture9;
    private Vortice.Direct3D9.IDirect3DSurface9? _surface9;
    private ID3D11Texture2D? _shared11;
    private int _targetWidth;
    private int _targetHeight;
    private int _targetVersion;

    private D3DImage? _image;
    private int _imageVersion = -1;
    private IntPtr _imageSurface;

    private IntPtr _monitorHandle;
    private RECT _monitorRect;
    private int _frameVersion;

    private Thread? _worker;
    private bool _hasCrop;
    private RECT _lastCrop;
    private int _lastCropVersion = -1;
    private int _dirtyScheduled;
    private volatile bool _disposed;

    private GpuGlass(Dispatcher dispatcher, IntPtr windowHandle)
    {
        _dispatcher = dispatcher;
        _windowHandle = windowHandle;
    }

    public ImageSource? Image => _image;

    /// <summary>GPU 图像已经包含真实桌面像素，可以替换掉启动时的静态底板。</summary>
    public event EventHandler? ImageChanged;

    public static GpuGlass? TryCreate(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        var glass = new GpuGlass(window.Dispatcher, handle);
        try
        {
            glass.Initialize();
            return glass;
        }
        catch (Exception ex)
        {
            Log("init failed: " + ex);
            glass.Dispose();
            return null;
        }
    }

    private void Initialize()
    {
        IntPtr monitor = MonitorFromWindow(_windowHandle, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            throw new InvalidOperationException("GetMonitorInfo failed.");
        }

        var clientOrigin = new POINT();
        if (!ClientToScreen(_windowHandle, ref clientOrigin) ||
            !GetClientRect(_windowHandle, out RECT clientRect))
        {
            throw new InvalidOperationException("GetClientRect failed.");
        }

        int width = clientRect.Right - clientRect.Left;
        int height = clientRect.Bottom - clientRect.Top;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException("Window rect is empty.");
        }

        _monitorHandle = monitor;
        _monitorRect = info.rcMonitor;

        _device11 = D3D11.D3D11CreateDevice(
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 });
        _context11 = _device11.ImmediateContext;

        _d3d9 = D3D9.Direct3DCreate9Ex();
        var present = new D3D9PresentParameters
        {
            Windowed = true,
            SwapEffect = D3D9SwapEffect.Discard,
            DeviceWindowHandle = _windowHandle,
            BackBufferWidth = 1,
            BackBufferHeight = 1,
            BackBufferFormat = D3D9Format.Unknown,
            PresentationInterval = PresentInterval.Immediate
        };
        _device9 = _d3d9.CreateDeviceEx(
            0,
            DeviceType.Hardware,
            _windowHandle,
            CreateFlags.HardwareVertexProcessing | CreateFlags.Multithreaded | CreateFlags.FpuPreserve,
            present);

        CreateTarget(width, height);

        // 必须在建立桌面复制会话之前排除自身，否则玻璃首帧会抓到时钟自己形成镜像。
        ExcludeFromCapture(_windowHandle);
        if (!IsExcludedFromCapture(_windowHandle))
        {
            throw new InvalidOperationException("WDA_EXCLUDEFROMCAPTURE did not take effect.");
        }

        StartDuplication(_monitorHandle);

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "Scaphe.Glass"
        };
        _worker.Start();
    }

    /// <summary>窗口移动时立即唤醒裁切线程，避免等下一次轮询。</summary>
    public void NotifyMoved() => _wake.Set();

    /// <summary>把窗口从所有屏幕捕获路径中彻底移除，避免玻璃抓到自己。</summary>
    public static void ExcludeFromCapture(IntPtr handle)
    {
        if (!SetWindowDisplayAffinity(handle, WdaExcludeFromCapture))
        {
            throw new InvalidOperationException(
                "SetWindowDisplayAffinity failed: " + Marshal.GetLastWin32Error());
        }
    }

    private static bool IsExcludedFromCapture(IntPtr handle) =>
        GetWindowDisplayAffinity(handle, out uint affinity) && affinity == WdaExcludeFromCapture;

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            _wake.Wait(TrackIntervalMilliseconds);
            _wake.Reset();
            if (_disposed)
            {
                return;
            }

            try
            {
                CaptureFrame();
                Update();
            }
            catch (Exception ex)
            {
                Log("update failed: " + ex.Message);
            }
        }
    }

    /// <summary>窗口位置和显示器都可能变化；这里按当前状态重新裁切，不依赖新帧到达。</summary>
    private void Update()
    {
        IntPtr monitor = MonitorFromWindow(_windowHandle, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero && monitor != _monitorHandle)
        {
            RebuildSession(monitor);
            return;
        }

        if (!GetWindowRect(_windowHandle, out RECT rect))
        {
            return;
        }

        var origin = new POINT();
        if (!ClientToScreen(_windowHandle, ref origin) || !GetClientRect(_windowHandle, out RECT clientRect))
        {
            return;
        }

        int width = clientRect.Right - clientRect.Left;
        int height = clientRect.Bottom - clientRect.Top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (width != _targetWidth || height != _targetHeight)
        {
            RebuildTarget(width, height);
            return;
        }

        if (!_cacheReady)
        {
            return;
        }

        var client = new RECT
        {
            Left = origin.X,
            Top = origin.Y,
            Right = origin.X + width,
            Bottom = origin.Y + height
        };

        int version = Volatile.Read(ref _frameVersion);
        if (_hasCrop && version == _lastCropVersion && Equal(client, _lastCrop))
        {
            return;
        }

        if (!CopyCrop(client, width, height))
        {
            return;
        }

        _lastCrop = client;
        _lastCropVersion = version;
        _hasCrop = true;
        ScheduleDirty();
    }

    private static bool Equal(RECT a, RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private bool CopyCrop(RECT clientRect, int width, int height)
    {
        int sourceX = Math.Max(0, clientRect.Left - _monitorRect.Left);
        int sourceY = Math.Max(0, clientRect.Top - _monitorRect.Top);
        int sourceWidth = Math.Min(width, _monitorCacheWidth - sourceX);
        int sourceHeight = Math.Min(height, _monitorCacheHeight - sourceY);
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return false;
        }

        lock (_gpuGate)
        {
            if (_context11 is null || _shared11 is null || _monitorCache is null)
            {
                return false;
            }

            _context11.CopySubresourceRegion(
                _shared11,
                0,
                0,
                0,
                0,
                _monitorCache,
                0,
                new Box(sourceX, sourceY, 0, sourceX + sourceWidth, sourceY + sourceHeight, 1));
            _context11.Flush();
        }

        return true;
    }

    /// <summary>非阻塞取一帧桌面图像；没有更新时保留上一帧缓存。</summary>
    private void CaptureFrame()
    {
        IDXGIOutputDuplication? duplication = _duplication;
        if (_disposed || duplication is null || _context11 is null)
        {
            return;
        }

        var result = duplication.AcquireNextFrame(0, out _, out IDXGIResource? resource);
        if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
        {
            return;
        }

        if (result.Failure)
        {
            if (result.Code == Vortice.DXGI.ResultCode.AccessLost.Code)
            {
                Log("access lost");
                RebuildSession(MonitorFromWindow(_windowHandle, MonitorDefaultToNearest));
            }

            return;
        }

        if (resource is null)
        {
            duplication.ReleaseFrame();
            return;
        }

        try
        {
            using ID3D11Texture2D texture = resource.QueryInterface<ID3D11Texture2D>();
            Texture2DDescription description = texture.Description;
            int width = (int)description.Width;
            int height = (int)description.Height;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            lock (_gpuGate)
            {
                if (_context11 is null)
                {
                    return;
                }

                if (_monitorCache is null || _monitorCacheWidth != width || _monitorCacheHeight != height)
                {
                    _monitorCache?.Dispose();
                    _monitorCache = CreateMonitorTexture(width, height);
                    _monitorCacheWidth = width;
                    _monitorCacheHeight = height;
                }

                _context11.CopyResource(_monitorCache, texture);
                _context11.Flush();
                _cacheReady = true;
            }

            Interlocked.Increment(ref _frameVersion);
            _wake.Set();
        }
        catch (Exception ex)
        {
            Log("frame failed: " + ex.GetType().Name);
        }
        finally
        {
            resource.Dispose();
            duplication.ReleaseFrame();
        }
    }

    /// <summary>共享纹理或窗口物理尺寸变化时重建呈现目标，新目标写入首帧后才切换 D3DImage。</summary>
    private void RebuildTarget(int width, int height)
    {
        lock (_gpuGate)
        {
            if (_shared11 is not null)
            {
                _retired.Add(_shared11);
                _shared11 = null;
            }

            if (_surface9 is not null)
            {
                _retired.Add(_surface9);
                _surface9 = null;
            }

            if (_texture9 is not null)
            {
                _retired.Add(_texture9);
                _texture9 = null;
            }

            CreateTarget(width, height);
        }

        _hasCrop = false;
    }

    private void CreateTarget(int width, int height)
    {
        IntPtr sharedHandle = IntPtr.Zero;
        var texture = _device9!.CreateTexture(
            (uint)width,
            (uint)height,
            1,
            D3D9Usage.RenderTarget,
            D3D9Format.A8R8G8B8,
            D3D9Pool.Default,
            ref sharedHandle);
        var surface = texture.GetSurfaceLevel(0);
        var shared = _device11!.OpenSharedResource<ID3D11Texture2D>(sharedHandle);
        CloseHandle(sharedHandle);

        _texture9 = texture;
        _surface9 = surface;
        _shared11 = shared;
        _targetWidth = width;
        _targetHeight = height;
        _targetVersion++;
    }

    private ID3D11Texture2D CreateMonitorTexture(int width, int height)
    {
        var description = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        return _device11!.CreateTexture2D(description);
    }

    private void ScheduleDirty()
    {
        if (_disposed || Interlocked.Exchange(ref _dirtyScheduled, 1) == 1)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            Volatile.Write(ref _dirtyScheduled, 0);
            if (_disposed)
            {
                return;
            }

            IntPtr surface;
            int version;
            int width;
            int height;
            lock (_gpuGate)
            {
                surface = _surface9?.NativePointer ?? IntPtr.Zero;
                version = _targetVersion;
                width = _targetWidth;
                height = _targetHeight;
            }

            CommitImage(version, surface, width, height);
        }, DispatcherPriority.Render);
    }

    /// <summary>只在 UI 线程执行：切换或标脏 D3DImage 的后缓冲。</summary>
    private void CommitImage(int version, IntPtr surface, int width, int height)
    {
        if (surface == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return;
        }

        if (_image is null || _imageVersion != version)
        {
            var image = new D3DImage();
            image.Lock();
            image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface);
            image.AddDirtyRect(new Int32Rect(0, 0, width, height));
            image.Unlock();

            image.IsFrontBufferAvailableChanged += OnFrontBufferAvailableChanged;
            _image = image;
            _imageVersion = version;
            _imageSurface = surface;
            Log("gpu image ready: " + width + "x" + height);
            ImageChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!_image.IsFrontBufferAvailable)
        {
            return;
        }

        _image.Lock();
        _image.AddDirtyRect(new Int32Rect(0, 0, width, height));
        _image.Unlock();
    }

    private void OnFrontBufferAvailableChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (_image is null)
        {
            return;
        }

        IntPtr surface = _image.IsFrontBufferAvailable ? _imageSurface : IntPtr.Zero;
        _image.Lock();
        _image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface);
        _image.Unlock();
    }

    /// <summary>找到当前显示器对应的 DXGI 输出并建立桌面复制会话。</summary>
    private void StartDuplication(IntPtr monitor)
    {
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint adapterIndex = 0; ; adapterIndex++)
        {
            var adapterResult = factory.EnumAdapters1(adapterIndex, out IDXGIAdapter1 adapter);
            if (adapterResult.Failure)
            {
                break;
            }

            try
            {
                for (uint outputIndex = 0; ; outputIndex++)
                {
                    var outputResult = adapter.EnumOutputs(outputIndex, out IDXGIOutput output);
                    if (outputResult.Failure)
                    {
                        break;
                    }

                    try
                    {
                        if (output.Description.Monitor != monitor)
                        {
                            continue;
                        }

                        using IDXGIOutput1 output1 = output.QueryInterface<IDXGIOutput1>();
                        _duplication?.Dispose();
                        _duplication = output1.DuplicateOutput(_device11!);
                        Log("duplication started");
                        return;
                    }
                    finally
                    {
                        output.Dispose();
                    }
                }
            }
            finally
            {
                adapter.Dispose();
            }
        }

        throw new InvalidOperationException("No DXGI output for monitor.");
    }

    /// <summary>窗口被拖到另一台显示器时重建桌面复制会话，缓存尺寸随显示器变化。</summary>
    private void RebuildSession(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        lock (_gpuGate)
        {
            _duplication?.Dispose();
            _duplication = null;
            _monitorCache?.Dispose();
            _monitorCache = null;
            _monitorCacheWidth = 0;
            _monitorCacheHeight = 0;
            _cacheReady = false;
        }

        _monitorHandle = monitor;
        _monitorRect = info.rcMonitor;
        _hasCrop = false;

        try
        {
            StartDuplication(monitor);
        }
        catch (Exception ex)
        {
            Log("session failed: " + ex.Message);
            return;
        }

        Interlocked.Increment(ref _frameVersion);
        _wake.Set();
    }

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "china-clock-gpu.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
        }
        catch (Exception)
        {
            // 诊断日志不可写时不影响主流程。
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _wake.Set();
        _worker?.Join(500);

        if (_image is not null)
        {
            _image.IsFrontBufferAvailableChanged -= OnFrontBufferAvailableChanged;
        }

        lock (_gpuGate)
        {
            _duplication?.Dispose();
            _duplication = null;
            _shared11?.Dispose();
            foreach (IDisposable retired in _retired)
            {
                retired.Dispose();
            }

            _retired.Clear();
            _monitorCache?.Dispose();
            _monitorCache = null;
            _surface9?.Dispose();
            _texture9?.Dispose();
            _image = null;
        }

        _device9?.Dispose();
        _d3d9?.Dispose();
        _context11?.Dispose();
        _device11?.Dispose();
        _wake.Dispose();

        SetWindowDisplayAffinity(_windowHandle, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
