// Pattern adapted from BadCUT (github.com/badsadcode/BadCUT, src/BadCut.Gpu/GpuDevice.cs @ 0f7e5bb), Bad Ideas Works.
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace BadPix.Gpu;

/// <summary>
/// The Direct3D 11 device BadPIX renders with: the real GPU, or WARP (Windows' software rasteriser) when there is none,
/// e.g. on CI machines. BADPIX_GPU=warp forces WARP (tests, diagnosing drivers). The status bar shows which one is used.
/// One device context = one thread at a time.
/// </summary>
public sealed class GpuDevice : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    /// <summary>"NVIDIA GeForce RTX 3080" or "Microsoft Basic Render Driver (WARP, software)".</summary>
    public string Description { get; }
    public bool IsSoftware { get; }

    private GpuDevice(ID3D11Device device, ID3D11DeviceContext context, string description, bool software)
    {
        Device = device;
        Context = context;
        Description = description;
        IsSoftware = software;
    }

    /// <summary>Creates the device, or returns null with the reason.</summary>
    public static GpuDevice? TryCreate(out string reason, bool forceWarp = false)
    {
        if (!OperatingSystem.IsWindows()) { reason = "Direct3D 11 needs Windows"; return null; }
        forceWarp |= string.Equals(Environment.GetEnvironmentVariable("BADPIX_GPU"), "warp", StringComparison.OrdinalIgnoreCase);
        var drivers = forceWarp ? new[] { DriverType.Warp } : new[] { DriverType.Hardware, DriverType.Warp };
        reason = "";
        foreach (var driver in drivers)
        {
            var hr = D3D11.D3D11CreateDevice(null, driver, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
                out ID3D11Device? device, out ID3D11DeviceContext? context);
            if (hr.Failure || device == null || context == null) { reason += $"{driver}: 0x{hr.Code:X8}. "; continue; }
            string name;
            using (var dxgi = device.QueryInterface<IDXGIDevice>())
            using (var adapter = dxgi.GetAdapter())
                name = adapter.Description.Description;
            bool software = driver == DriverType.Warp;
            reason = software ? (forceWarp ? "WARP forced" : "no hardware Direct3D 11 device: " + reason) : "";
            return new GpuDevice(device, context, software ? $"{name} (WARP, software)" : name, software);
        }
        reason = "Direct3D 11 unavailable: " + reason;
        return null;
    }

    public void Dispose()
    {
        Context.ClearState();
        Context.Dispose();
        Device.Dispose();
    }
}
