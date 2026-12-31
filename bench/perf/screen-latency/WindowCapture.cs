using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

/// <summary>Window pixel hashes per captured frame, with the frame's QPC timestamp.</summary>
interface ICapture : IDisposable
{
    ulong LatestHash { get; }
    int FrameCount { get; }
    int ChangeCount { get; }
    void Start();
    void WaitForQuiet(int quietMs, int timeoutMs);
    long? WaitForChange(ulong baseline, long after, int timeoutMs);
}

/// <summary>Shared bookkeeping: hashes and their timestamps, quiet/change waits.</summary>
abstract class CaptureBase : ICapture
{
    private readonly object _lock = new();
    private ulong _latestHash;
    private long _lastChangeTs;
    private readonly List<(long Ts, ulong Hash)> _frames = [];
    public int FrameCount { get; private set; }
    public int ChangeCount { get; private set; }

    public ulong LatestHash { get { lock (_lock) return _latestHash; } }

    protected void Record(long ts, ulong hash)
    {
        lock (_lock)
        {
            FrameCount++;
            if (hash != _latestHash)
            {
                _lastChangeTs = Stopwatch.GetTimestamp();
                ChangeCount++;
            }
            _latestHash = hash;
            _frames.Add((ts, hash));
            if (_frames.Count > 512) _frames.RemoveRange(0, 256);
        }
    }

    public void WaitForQuiet(int quietMs, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            long last;
            lock (_lock) last = _lastChangeTs;
            if (Stopwatch.GetElapsedTime(last).TotalMilliseconds >= quietMs)
                return;
            Thread.Sleep(5);
        }
    }

    public long? WaitForChange(ulong baseline, long after, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            lock (_lock)
                foreach (var (ts, hash) in _frames)
                    if (ts > after && hash != baseline)
                        return ts;
            Thread.Sleep(1);
        }
        return null;
    }

    protected static unsafe ulong Hash(nint data, int rowPitch, int width, int height)
    {
        ulong h = 1469598103934665603UL;
        byte* p = (byte*)data;
        for (int y = 0; y < height; y++)
        {
            ulong* row = (ulong*)(p + y * rowPitch);
            for (int x = 0; x < width / 2; x++)
                h = (h ^ row[x]) * 1099511628211UL;
        }
        return h;
    }

    public abstract void Start();
    public abstract void Dispose();
}

/// <summary>
/// Windows.Graphics.Capture of one window: frames arrive when that window's content changes, even
/// when other windows cover it, stamped with the QPC time DWM composed them (SystemRelativeTime).
/// The capture border is turned off where the OS allows it.
/// </summary>
sealed class WindowCapture : CaptureBase
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private ID3D11Texture2D? _staging;
    private int _stagingW, _stagingH;

    public WindowCapture(nint hwnd)
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0], out _device!, out _context!).CheckError();
        using var dxgi = _device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(Native.CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var inspectable));
        var winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        Marshal.Release(inspectable);

        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        Marshal.QueryInterface(factory.ThisPtr, typeof(IGraphicsCaptureItemInterop).GUID, out var interopPtr);
        var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(interopPtr);
        Marshal.Release(interopPtr);
        var itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem
        var itemPtr = interop.CreateForWindow(hwnd, ref itemIid);
        _item = GraphicsCaptureItem.FromAbi(itemPtr);
        Marshal.Release(itemPtr);

        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _item.Size);
        _pool.FrameArrived += OnFrame;
        _session = _pool.CreateCaptureSession(_item);
        try { _session.IsCursorCaptureEnabled = false; } catch { }
        try { _session.IsBorderRequired = false; } catch { }
    }

    public override void Start() => _session.StartCapture();

    private void OnFrame(Direct3D11CaptureFramePool pool, object args)
    {
        using var frame = pool.TryGetNextFrame();
        if (frame == null)
            return;
        // SystemRelativeTime is QPC-based, in 100 ns units.
        long ts = (long)(frame.SystemRelativeTime.Ticks * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond);
        var surfacePtr = MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);
        try
        {
            Marshal.QueryInterface(surfacePtr, typeof(IDirect3DDxgiInterfaceAccess).GUID, out var accessPtr);
            var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(accessPtr);
            Marshal.Release(accessPtr);
            var texIid = typeof(ID3D11Texture2D).GUID;
            using var tex = new ID3D11Texture2D(access.GetInterface(ref texIid));
            var desc = tex.Description;
            int w = (int)Math.Min(desc.Width, (uint)frame.ContentSize.Width), h = (int)Math.Min(desc.Height, (uint)frame.ContentSize.Height);
            if (w <= 0 || h <= 0)
                return;
            if (_staging == null || _stagingW != w || _stagingH != h)
            {
                _staging?.Dispose();
                _staging = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
                });
                (_stagingW, _stagingH) = (w, h);
            }
            _context.CopySubresourceRegion(_staging, 0, 0, 0, 0, tex, 0, new Vortice.Mathematics.Box(0, 0, 0, w, h, 1));
            var map = _context.Map(_staging, 0, MapMode.Read);
            try
            {
                Record(ts, Hash(map.DataPointer, (int)map.RowPitch, w, h));
            }
            finally
            {
                _context.Unmap(_staging, 0);
            }
        }
        finally
        {
            Marshal.Release(surfacePtr);
        }
    }

    public override void Dispose()
    {
        _session.Dispose();
        _pool.Dispose();
        _staging?.Dispose();
        _context.Dispose();
        _device.Dispose();
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, ref Guid iid);
        nint CreateForMonitor(nint monitor, ref Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(ref Guid iid);
    }

    private static class Native
    {
        [DllImport("d3d11.dll")]
        public static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
    }
}
