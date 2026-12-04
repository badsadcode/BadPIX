using System.Reflection;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;

namespace BadPix.Gpu;

/// <summary>
/// Everything the canvas needs once per GPU device: compiled shaders, samplers, constant buffers. Documents share it.
/// Shaders are compiled at start-up from the embedded HLSL (a few milliseconds); see ARCHITECTURE.md §4 for the plan to
/// precompile them at build time.
/// </summary>
public sealed class CanvasRenderer : IDisposable
{
    public GpuDevice Gpu { get; }
    internal ID3D11ComputeShader DabShader { get; }
    internal ID3D11VertexShader FullScreen { get; }
    internal ID3D11PixelShader MergeShader { get; }
    internal ID3D11PixelShader DisplayShader { get; }
    internal ID3D11SamplerState Trilinear { get; }
    internal ID3D11Buffer DabConstants { get; }
    internal ID3D11Buffer MergeConstants { get; }
    internal ID3D11Buffer DisplayConstants { get; }

    public CanvasRenderer(GpuDevice gpu)
    {
        Gpu = gpu;
        string src = LoadShaderSource();
        var d = gpu.Device;
        DabShader = d.CreateComputeShader(Compile(src, "CSDab", "cs_5_0"));
        FullScreen = d.CreateVertexShader(Compile(src, "VSFull", "vs_5_0"));
        MergeShader = d.CreatePixelShader(Compile(src, "PSMerge", "ps_5_0"));
        DisplayShader = d.CreatePixelShader(Compile(src, "PSDisplay", "ps_5_0"));
        Trilinear = d.CreateSamplerState(SamplerDescription.LinearClamp);
        DabConstants = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DabCB>(), BindFlags.ConstantBuffer));
        MergeConstants = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<MergeCB>(), BindFlags.ConstantBuffer));
        DisplayConstants = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DisplayCB>(), BindFlags.ConstantBuffer));
    }

    private static string LoadShaderSource()
    {
        var asm = Assembly.GetExecutingAssembly();
        string name = asm.GetManifestResourceNames().Single(n => n.EndsWith("Canvas.hlsl", StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    private static ReadOnlySpan<byte> Compile(string src, string entry, string profile) =>
        Compiler.Compile(src, entry, "Canvas.hlsl", profile).Span;

    public void Dispose()
    {
        DabShader.Dispose(); FullScreen.Dispose(); MergeShader.Dispose(); DisplayShader.Dispose();
        Trilinear.Dispose(); DabConstants.Dispose(); MergeConstants.Dispose(); DisplayConstants.Dispose();
    }
}

// Constant buffer layouts: must match the cbuffers in Shaders/Canvas.hlsl (16-byte rows).

[StructLayout(LayoutKind.Sequential)]
internal struct DabCB
{
    public float CenterX, CenterY, Radius, Hardness;
    public float Flow; public uint TilesX; public int OriginX, OriginY;
    public int SizeX, SizeY, DocW, DocH;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MergeCB
{
    public float R, G, B, Opacity;
    public uint Slice, Mode, Pad0, Pad1;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DisplayCB
{
    public float M11, M12, M21, M22;
    public float M31, M32, Zoom, Lod;
    public float StrokeR, StrokeG, StrokeB, StrokeOpacity;
    public uint TilesX, TilesY; public int DocW, DocH;
    public uint StrokeActive, StrokeMode, Nearest, Pad;
    public float CursorX, CursorY, CursorRadius, CursorVisible;
    public float WorkR, WorkG, WorkB, WorkA;
}
