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
    internal ID3D11ComputeShader CompositeShader { get; }
    internal ID3D11VertexShader FullScreen { get; }
    internal ID3D11PixelShader MergeShader { get; }
    internal ID3D11PixelShader DisplayShader { get; }
    internal ID3D11VertexShader LineVs { get; }
    internal ID3D11PixelShader LinePs { get; }
    internal ID3D11InputLayout LineLayout { get; }
    internal ID3D11Buffer LineConstants { get; }
    internal ID3D11SamplerState Trilinear { get; }
    internal ID3D11Buffer DabConstants { get; }
    internal ID3D11Buffer MergeConstants { get; }
    internal ID3D11Buffer DisplayConstants { get; }
    internal ID3D11Buffer CompositeConstants { get; }
    internal ID3D11ComputeShader MipShader { get; }
    internal ID3D11Buffer MipConstants { get; }

    public CanvasRenderer(GpuDevice gpu)
    {
        Gpu = gpu;
        string src = LoadShaderSource();
        var d = gpu.Device;
        DabShader = d.CreateComputeShader(Compile(src, "CSDab", "cs_5_0"));
        CompositeShader = d.CreateComputeShader(Compile(src, "CSComposite", "cs_5_0"));
        FullScreen = d.CreateVertexShader(Compile(src, "VSFull", "vs_5_0"));
        MergeShader = d.CreatePixelShader(Compile(src, "PSMerge", "ps_5_0"));
        DisplayShader = d.CreatePixelShader(Compile(src, "PSDisplay", "ps_5_0"));
        var lineVs = Compile(src, "VSLine", "vs_5_0").ToArray();
        LineVs = d.CreateVertexShader(lineVs);
        LinePs = d.CreatePixelShader(Compile(src, "PSLine", "ps_5_0"));
        LineLayout = d.CreateInputLayout([new InputElementDescription("POSITION", 0, Vortice.DXGI.Format.R32G32_Float, 0, 0)], lineVs);
        LineConstants = d.CreateBuffer(new BufferDescription(32, BindFlags.ConstantBuffer));
        Trilinear = d.CreateSamplerState(SamplerDescription.LinearClamp);
        DabConstants = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DabCB>(), BindFlags.ConstantBuffer));
        MergeConstants = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<MergeCB>(), BindFlags.ConstantBuffer));
        DisplayConstants = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<DisplayCB>(), BindFlags.ConstantBuffer));
        CompositeConstants = d.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<CompositeCB>(), BindFlags.ConstantBuffer));
        MipShader = d.CreateComputeShader(Compile(src, "CSMip", "cs_5_0"));
        MipConstants = d.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer));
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
        MipShader.Dispose(); MipConstants.Dispose();
        DabShader.Dispose(); CompositeShader.Dispose(); CompositeConstants.Dispose(); FullScreen.Dispose(); MergeShader.Dispose(); DisplayShader.Dispose();
        LineVs.Dispose(); LinePs.Dispose(); LineLayout.Dispose(); LineConstants.Dispose();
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
    public float Cos, Sin, Roundness, Lod;           // tip frame (BrushMath.DabCoverage)
    public uint UseTip, TipSize, TipLevels, Pad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MipCB
{
    public uint Size, Pad0, Pad1, Pad2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MergeCB
{
    public float R, G, B, Opacity;
    public uint MaskSlice, Mode, LockAlpha, UseSel;
    public float GrainScale, GrainStrength; public uint GrainOn; public int TileX0;   // paper grain; tile origin in document pixels
    public int TileY0, Pad1, Pad2, Pad3;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CompositeCB
{
    public uint TilesX; public int DocW, DocH; public uint OpCount;
    public uint StrokeMode; public float StrokeOpacity; public uint UseSel, TilesY;
    public float StrokeR, StrokeG, StrokeB, StrokeA;
    public float GrainScale, GrainStrength; public uint GrainOn, Pad2;
}

/// <summary>Matches struct Op in the shader: one step of the flattened layer tree.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OpGpu
{
    public const uint Layer = 0, Begin = 1, End = 2, Adjust = 3, NoTable = 0xFFFFFFFF;
    public const uint FlagLockAlpha = 1, FlagPassThrough = 2, FlagStrokePixels = 4, FlagStrokeMask = 8, FlagTransformed = 16, FlagHueSat = 32;
    public uint Kind, Ind, MaskInd; public float Opacity; public uint Blend, Flags, Pad0, Pad1;
    public float I0, I1, I2, I3, I4, I5, I6, I7, I8, I9, I10, I11;   // inverse transform rows (xyz used)
}

[StructLayout(LayoutKind.Sequential)]
internal struct LineCB
{
    public float W, H; public uint Phase, Solid;
    public float R, G, B, A;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DisplayCB
{
    public float M11, M12, M21, M22;
    public float M31, M32, Zoom, Lod;
    public uint TilesX, TilesY; public int DocW, DocH;
    public uint Nearest, HasSel, AntPhase, ColorManaged;
    public float CursorX, CursorY, CursorRadius, CursorVisible;
    public float WorkR, WorkG, WorkB, WorkA;
    public float CropX0, CropY0, CropX1, CropY1;
    public float C00, C01, C02, C0w, C10, C11, C12, C1w, C20, C21, C22, C2w;   // picture → monitor matrix (linear light)
}
