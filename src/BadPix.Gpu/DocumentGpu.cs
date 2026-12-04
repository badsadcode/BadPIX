using System.Numerics;
using System.Runtime.InteropServices;
using BadPix.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace BadPix.Gpu;

/// <summary>What the display pass needs besides the document: the view and the brush outline.</summary>
public readonly record struct DisplayState(
    ViewTransform View, int Width, int Height,
    Vector2? Cursor, float CursorRadius,
    (float R, float G, float B) Workspace);

/// <summary>
/// A document's pixels on the GPU (docs/ARCHITECTURE.md §5.2): one texture-array slice per tile, plus a stroke mask the
/// brush dabs accumulate into. A stroke is shown live by the display shader and merged into the tiles only when it
/// ends; then the touched tiles are read back once, so the CPU copy (undo, export, device loss) stays the truth.
///
/// Increment-1 limits: BGRA8 only, at most <see cref="MaxTiles"/> tiles (2048 = Direct3D 11's array limit; about
/// 11500×11500 pixels). Bigger canvases need several arrays or tile streaming: planned, not done.
/// Not thread-safe: use from the thread that owns the device context.
/// </summary>
public sealed class DocumentGpu : IDisposable
{
    public const int MaxTiles = 2048;
    private const int Mips = 9; // 256 → 1

    private readonly CanvasRenderer _r;
    private readonly Document _doc;
    private readonly ID3D11Texture2D _color, _mask, _scratch;
    private readonly ID3D11ShaderResourceView _colorSrv, _maskSrv, _scratchSrv;
    private readonly ID3D11UnorderedAccessView _maskUav;
    private readonly ID3D11ShaderResourceView?[] _sliceSrv;   // per-slice views for GenerateMips
    private readonly ID3D11RenderTargetView?[] _sliceRtv;     // per-slice mip-0 render targets for merging
    private ID3D11Texture2D? _staging;
    private int _stagingSlices;
    private readonly HashSet<TileKey> _strokeTiles = [];
    private BrushSettings? _strokeBrush;

    private ID3D11Device Device => _r.Gpu.Device;
    private ID3D11DeviceContext Ctx => _r.Gpu.Context;

    public DocumentGpu(CanvasRenderer renderer, Document doc)
    {
        _r = renderer;
        _doc = doc;
        int slices = doc.TilesX * doc.TilesY;
        if (slices > MaxTiles)
            throw new NotSupportedException($"This canvas needs {slices} tiles; this version of BadPIX handles up to {MaxTiles} " +
                $"(roughly 11500×11500 pixels). Bigger canvases are planned.");

        _color = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = Mips, ArraySize = (uint)slices,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget, MiscFlags = ResourceOptionFlags.GenerateMips,
        });
        _colorSrv = Device.CreateShaderResourceView(_color);
        _mask = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = 1, ArraySize = (uint)slices,
            Format = Format.R32_Float, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
        });
        _maskSrv = Device.CreateShaderResourceView(_mask);
        _maskUav = Device.CreateUnorderedAccessView(_mask);
        _scratch = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        _scratchSrv = Device.CreateShaderResourceView(_scratch);
        _sliceSrv = new ID3D11ShaderResourceView?[slices];
        _sliceRtv = new ID3D11RenderTargetView?[slices];

        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));
        for (int ty = 0; ty < doc.TilesY; ty++)
        for (int tx = 0; tx < doc.TilesX; tx++)
            Upload(new TileKey(tx, ty), doc.Layer.Get(new TileKey(tx, ty)));
    }

    public bool StrokeActive => _strokeBrush != null;

    private int SliceOf(TileKey k) => k.Y * _doc.TilesX + k.X;

    /// <summary>Copies a tile's pixels to the GPU (null = transparent) and rebuilds its mipmaps.</summary>
    public unsafe void Upload(TileKey key, TileData? tile)
    {
        int slice = SliceOf(key);
        uint sub = D3D11.CalculateSubResourceIndex(0, (uint)slice, Mips);
        ReadOnlySpan<byte> px = tile != null ? tile.Pixels : Zero;
        fixed (byte* p = px)
            Ctx.UpdateSubresource(_color, sub, null, (nint)p, Tile.Stride, 0);
        Ctx.GenerateMips(SliceSrv(slice));
    }

    private static readonly byte[] Zero = new byte[Tile.ByteCount];

    private ID3D11ShaderResourceView SliceSrv(int slice) =>
        _sliceSrv[slice] ??= Device.CreateShaderResourceView(_color,
            new ShaderResourceViewDescription(_color, ShaderResourceViewDimension.Texture2DArray, Format.B8G8R8A8_UNorm, 0, Mips, (uint)slice, 1));

    private ID3D11RenderTargetView SliceRtv(int slice) =>
        _sliceRtv[slice] ??= Device.CreateRenderTargetView(_color,
            new RenderTargetViewDescription(_color, RenderTargetViewDimension.Texture2DArray, Format.B8G8R8A8_UNorm, 0, (uint)slice, 1));

    // ------------------------------------------------------------------ strokes

    public void BeginStroke(BrushSettings brush)
    {
        if (_strokeBrush != null) CancelStroke();
        _strokeBrush = brush;
        _strokeTiles.Clear();
    }

    /// <summary>Accumulates dabs into the stroke mask, in order. Returns the dirty area in document pixels.</summary>
    public (int X0, int Y0, int X1, int Y1)? AddDabs(IReadOnlyList<Dab> dabs)
    {
        if (_strokeBrush == null || dabs.Count == 0) return null;
        int dx0 = int.MaxValue, dy0 = int.MaxValue, dx1 = int.MinValue, dy1 = int.MinValue;
        Ctx.CSSetShader(_r.DabShader);
        Ctx.CSSetConstantBuffer(0, _r.DabConstants);
        Ctx.CSSetUnorderedAccessView(0, _maskUav);
        foreach (var d in dabs)
        {
            int x0 = Math.Max(0, (int)MathF.Floor(d.X - d.Radius - 1)), x1 = Math.Min(_doc.Width - 1, (int)MathF.Ceiling(d.X + d.Radius + 1));
            int y0 = Math.Max(0, (int)MathF.Floor(d.Y - d.Radius - 1)), y1 = Math.Min(_doc.Height - 1, (int)MathF.Ceiling(d.Y + d.Radius + 1));
            if (x1 < x0 || y1 < y0) continue;
            var cb = new DabCB
            {
                CenterX = d.X, CenterY = d.Y, Radius = d.Radius, Hardness = d.Hardness, Flow = d.Flow,
                TilesX = (uint)_doc.TilesX, OriginX = x0, OriginY = y0, SizeX = x1 - x0 + 1, SizeY = y1 - y0 + 1,
                DocW = _doc.Width, DocH = _doc.Height,
            };
            Ctx.UpdateSubresource(in cb, _r.DabConstants);
            Ctx.Dispatch((uint)(cb.SizeX + 7) / 8, (uint)(cb.SizeY + 7) / 8, 1);
            for (int ty = y0 / Tile.Size; ty <= y1 / Tile.Size; ty++)
            for (int tx = x0 / Tile.Size; tx <= x1 / Tile.Size; tx++)
                _strokeTiles.Add(new TileKey(tx, ty));
            dx0 = Math.Min(dx0, x0); dy0 = Math.Min(dy0, y0); dx1 = Math.Max(dx1, x1); dy1 = Math.Max(dy1, y1);
        }
        Ctx.CSSetUnorderedAccessView(0, null!);
        return dx0 == int.MaxValue ? null : (dx0, dy0, dx1, dy1);
    }

    /// <summary>Throws the stroke away (Esc while painting).</summary>
    public void CancelStroke()
    {
        _strokeBrush = null;
        _strokeTiles.Clear();
        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));
    }

    /// <summary>
    /// Merges the stroke into the tiles, rebuilds their mipmaps and reads the touched tiles back. Returns the new pixels
    /// of every touched tile; the caller turns them into <see cref="TileData"/> and an undo step.
    /// </summary>
    public Dictionary<TileKey, byte[]> CommitStroke()
    {
        var result = new Dictionary<TileKey, byte[]>();
        if (_strokeBrush is not { } brush) return result;
        var keys = _strokeTiles.ToList();
        _strokeBrush = null;
        _strokeTiles.Clear();
        if (keys.Count == 0) return result;

        var cb = new MergeCB
        {
            R = brush.Color.R / 255f, G = brush.Color.G / 255f, B = brush.Color.B / 255f, Opacity = brush.Opacity,
            Mode = brush.Mode == BrushMode.Erase ? 1u : 0u,
        };
        Ctx.VSSetShader(_r.FullScreen);
        Ctx.PSSetShader(_r.MergeShader);
        Ctx.PSSetConstantBuffer(0, _r.MergeConstants);
        Ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Ctx.IASetInputLayout(null);
        Ctx.RSSetViewport(new Viewport(Tile.Size, Tile.Size));
        Ctx.OMSetBlendState(null);
        foreach (var k in keys)
        {
            int slice = SliceOf(k);
            Ctx.CopySubresourceRegion(_scratch, 0, 0, 0, 0, _color, D3D11.CalculateSubResourceIndex(0, (uint)slice, Mips));
            cb.Slice = (uint)slice;
            Ctx.UpdateSubresource(in cb, _r.MergeConstants);
            Ctx.OMSetRenderTargets(SliceRtv(slice));
            Ctx.PSSetShaderResource(0, _scratchSrv);
            Ctx.PSSetShaderResource(1, _maskSrv);
            Ctx.Draw(3, 0);
            Ctx.PSSetShaderResource(0, null!);
            Ctx.PSSetShaderResource(1, null!);
            Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
            Ctx.GenerateMips(SliceSrv(slice));
        }
        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));

        // Read back: copy all touched tiles to one staging array, then map them (one wait for the GPU, not one per tile).
        EnsureStaging(keys.Count);
        for (int i = 0; i < keys.Count; i++)
            Ctx.CopySubresourceRegion(_staging!, D3D11.CalculateSubResourceIndex(0, (uint)i, 1), 0, 0, 0,
                _color, D3D11.CalculateSubResourceIndex(0, (uint)SliceOf(keys[i]), Mips));
        for (int i = 0; i < keys.Count; i++)
        {
            uint sub = D3D11.CalculateSubResourceIndex(0, (uint)i, 1);
            var map = Ctx.Map(_staging!, sub, MapMode.Read);
            try
            {
                var px = new byte[Tile.ByteCount];
                for (int y = 0; y < Tile.Size; y++)
                    Marshal.Copy(map.DataPointer + y * (nint)map.RowPitch, px, y * Tile.Stride, Tile.Stride);
                result[keys[i]] = px;
            }
            finally { Ctx.Unmap(_staging!, sub); }
        }
        return result;
    }

    private void EnsureStaging(int slices)
    {
        if (_staging != null && _stagingSlices >= slices) return;
        _staging?.Dispose();
        _stagingSlices = Math.Max(slices, Math.Max(16, _stagingSlices * 2));
        _staging = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = 1, ArraySize = (uint)_stagingSlices,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read,
        });
    }

    // ------------------------------------------------------------------ display

    /// <summary>Draws the document (with the live stroke) and the brush outline into <paramref name="target"/>.</summary>
    public void Render(ID3D11RenderTargetView target, in DisplayState s)
    {
        var inv = s.View.ScreenToDoc;
        double zoom = s.View.Zoom;
        var brush = _strokeBrush;
        var cb = new DisplayCB
        {
            M11 = inv.M11, M12 = inv.M12, M21 = inv.M21, M22 = inv.M22, M31 = inv.M31, M32 = inv.M32,
            Zoom = (float)zoom, Lod = zoom < 1 ? (float)Math.Min(Mips - 1, Math.Log2(1 / zoom)) : 0,
            StrokeR = (brush?.Color.R ?? 0) / 255f, StrokeG = (brush?.Color.G ?? 0) / 255f, StrokeB = (brush?.Color.B ?? 0) / 255f,
            StrokeOpacity = brush?.Opacity ?? 0,
            TilesX = (uint)_doc.TilesX, TilesY = (uint)_doc.TilesY, DocW = _doc.Width, DocH = _doc.Height,
            StrokeActive = brush != null ? 1u : 0u, StrokeMode = brush?.Mode == BrushMode.Erase ? 1u : 0u,
            Nearest = zoom >= 3 ? 1u : 0u,
            CursorX = s.Cursor?.X ?? 0, CursorY = s.Cursor?.Y ?? 0, CursorRadius = s.CursorRadius, CursorVisible = s.Cursor != null ? 1 : 0,
            WorkR = s.Workspace.R, WorkG = s.Workspace.G, WorkB = s.Workspace.B, WorkA = 1,
        };
        Ctx.UpdateSubresource(in cb, _r.DisplayConstants);
        Ctx.OMSetRenderTargets(target);
        Ctx.OMSetBlendState(null);
        Ctx.RSSetViewport(new Viewport(s.Width, s.Height));
        Ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Ctx.IASetInputLayout(null);
        Ctx.VSSetShader(_r.FullScreen);
        Ctx.PSSetShader(_r.DisplayShader);
        Ctx.PSSetConstantBuffer(0, _r.DisplayConstants);
        Ctx.PSSetSampler(0, _r.Trilinear);
        Ctx.PSSetShaderResource(0, _colorSrv);
        Ctx.PSSetShaderResource(1, _maskSrv);
        Ctx.Draw(3, 0);
        Ctx.PSSetShaderResource(0, null!);
        Ctx.PSSetShaderResource(1, null!);
        Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    public void Dispose()
    {
        foreach (var v in _sliceSrv) v?.Dispose();
        foreach (var v in _sliceRtv) v?.Dispose();
        _staging?.Dispose();
        _maskUav.Dispose(); _maskSrv.Dispose(); _mask.Dispose();
        _colorSrv.Dispose(); _color.Dispose();
        _scratchSrv.Dispose(); _scratch.Dispose();
    }
}
