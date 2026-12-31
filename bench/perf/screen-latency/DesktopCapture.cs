using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

/// <summary>
/// DXGI Desktop Duplication of the output under a window (fallback, <c>--dd</c>): sees what is on
/// screen, so it only measures the app when nothing covers its window. Stamps frames with the
/// desktop's LastPresentTime (QPC).
/// </summary>
sealed class DesktopCapture : CaptureBase
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _dup;
    private readonly ID3D11Texture2D _staging;
    private readonly int _left, _top, _width, _height;
    private readonly Thread _thread;
    private volatile bool _stop;

    public DesktopCapture(Native.RECT rect)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIOutput1? output = null;
        IDXGIAdapter1? adapter = null;
        for (uint a = 0; factory.EnumAdapters1(a, out var ad).Success && output == null; a++)
        {
            for (uint o = 0; ad.EnumOutputs(o, out var op).Success; o++)
            {
                var d = op.Description.DesktopCoordinates;
                int cx = (rect.Left + rect.Right) / 2, cy = (rect.Top + rect.Bottom) / 2;
                if (cx >= d.Left && cx < d.Right && cy >= d.Top && cy < d.Bottom)
                {
                    output = op.QueryInterface<IDXGIOutput1>();
                    adapter = ad;
                    // Only the part of the window on this output: a copy box outside the desktop
                    // texture is silently ignored (the hash would never change).
                    _left = Math.Max(0, rect.Left - d.Left);
                    _top = Math.Max(0, rect.Top - d.Top);
                    _width = Math.Min(rect.Right, d.Right) - Math.Max(rect.Left, d.Left);
                    _height = Math.Min(rect.Bottom, d.Bottom) - Math.Max(rect.Top, d.Top);
                    break;
                }
                op.Dispose();
            }
            if (output == null) ad.Dispose();
        }
        if (output == null || adapter == null)
            throw new Exception("no output under the window");
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None, [FeatureLevel.Level_11_0], out _device!, out _context!).CheckError();
        _dup = output.DuplicateOutput(_device);
        _staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width, Height = (uint)_height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
        });
        _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.Highest };
    }

    public override void Start() => _thread.Start();

    private void Loop()
    {
        while (!_stop)
        {
            var hr = _dup.AcquireNextFrame(100, out var info, out var resource);
            if (hr.Failure)
                continue;
            try
            {
                if (info.LastPresentTime == 0)
                    continue; // pointer-only update
                using var tex = resource.QueryInterface<ID3D11Texture2D>();
                _context.CopySubresourceRegion(_staging, 0, 0, 0, 0, tex, 0, new Vortice.Mathematics.Box(_left, _top, 0, _left + _width, _top + _height, 1));
                var map = _context.Map(_staging, 0, MapMode.Read);
                try
                {
                    Record(info.LastPresentTime, Hash(map.DataPointer, (int)map.RowPitch, _width, _height));
                }
                finally
                {
                    _context.Unmap(_staging, 0);
                }
            }
            finally
            {
                resource?.Dispose();
                _dup.ReleaseFrame();
            }
        }
    }

    public override void Dispose()
    {
        _stop = true;
        _thread.Join(1000);
        _staging.Dispose();
        _dup.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
