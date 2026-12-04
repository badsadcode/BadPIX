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

/// <summary>The GPU has no room for more layer tiles (see <see cref="DocumentGpu.MaxSlots"/>).</summary>
public sealed class GpuTileBudgetException(string message) : Exception(message);

/// <summary>
/// A document's pixels on the GPU (docs/ARCHITECTURE.md §5):
///
/// * every layer tile that has pixels occupies a "slot" in a shared pool of texture-array pages (empty tiles take nothing);
/// * one lookup table per layer maps tile → slot;
/// * a compute shader blends all visible layers of a tile into the full-grid composite (only for tiles that changed),
///   and the display pass shows the composite;
/// * a brush stroke accumulates into a stroke mask, is merged into the composite live, and into the layer's tiles when
///   the stroke ends; then only the touched tiles are read back, so the CPU copy (undo, save, export) stays the truth.
///
/// Limits today: BGRA8; the composite needs one slice per canvas tile (≤ <see cref="MaxCanvasTiles"/>); all layers
/// together ≤ <see cref="MaxSlots"/> tiles with pixels. Not thread-safe: use from the thread that owns the device context.
/// </summary>
public sealed class DocumentGpu : IDisposable
{
    public const int MaxCanvasTiles = 2048;
    public const int PageSlots = 512, MaxPages = 8, MaxSlots = PageSlots * MaxPages;
    private const int Mips = 9; // 256 → 1

    private readonly CanvasRenderer _r;
    private readonly Document _doc;
    private readonly int _tileCount;

    // composite (full grid, mipmapped) and stroke mask (full grid)
    private readonly ID3D11Texture2D _composite, _mask, _scratch;
    private readonly ID3D11ShaderResourceView _compositeSrv, _maskSrv, _scratchSrv;
    private readonly ID3D11UnorderedAccessView _compositeUav, _maskUav;
    private readonly ID3D11ShaderResourceView?[] _compositeSliceSrv;

    // the layer tile pool
    private readonly List<(ID3D11Texture2D Tex, ID3D11ShaderResourceView Srv, ID3D11RenderTargetView?[] Rtv)> _pages = [];
    private readonly Stack<int> _freeSlots = new();
    private int _nextSlot;
    private readonly Dictionary<Layer, int[]> _slots = [];   // per layer: tile index → slot, −1 = none

    // buffers describing the stack to the composite shader
    private ID3D11Buffer? _indirect, _layerInfo, _tileList;
    private ID3D11ShaderResourceView? _indirectSrv, _layerInfoSrv, _tileListSrv;
    private int _indirectCapacity, _layerInfoCapacity;
    private bool _stackDirty = true;
    private readonly HashSet<int> _dirtyTiles = [];

    private ID3D11Texture2D? _staging;
    private int _stagingSlices;
    private Format _stagingFormat;

    // the stroke in progress
    private readonly HashSet<TileKey> _strokeTiles = [];
    private BrushSettings? _strokeBrush;
    private Layer? _strokeLayer;

    private ID3D11Device Device => _r.Gpu.Device;
    private ID3D11DeviceContext Ctx => _r.Gpu.Context;

    public DocumentGpu(CanvasRenderer renderer, Document doc)
    {
        _r = renderer;
        _doc = doc;
        _tileCount = doc.TilesX * doc.TilesY;
        if (_tileCount > MaxCanvasTiles)
            throw new NotSupportedException($"This canvas needs {_tileCount} tiles; this version of BadPIX handles up to {MaxCanvasTiles} " +
                "(roughly 11500×11500 pixels). Bigger canvases are planned.");

        _composite = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = Mips, ArraySize = (uint)_tileCount,
            Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget | BindFlags.UnorderedAccess, MiscFlags = ResourceOptionFlags.GenerateMips,
        });
        _compositeSrv = Device.CreateShaderResourceView(_composite);
        _compositeUav = Device.CreateUnorderedAccessView(_composite,
            new UnorderedAccessViewDescription(_composite, UnorderedAccessViewDimension.Texture2DArray, Format.R8G8B8A8_UNorm, 0, 0, (uint)_tileCount));
        _compositeSliceSrv = new ID3D11ShaderResourceView?[_tileCount];

        _mask = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = 1, ArraySize = (uint)_tileCount,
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
        _tileList = Device.CreateBuffer(new BufferDescription((uint)(_tileCount * 4), BindFlags.ShaderResource, ResourceUsage.Default,
            CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
        _tileListSrv = Device.CreateShaderResourceView(_tileList);

        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));
        SyncLayers();
    }

    public bool StrokeActive => _strokeBrush != null;
    /// <summary>Layer tiles currently on the GPU (all layers), for diagnostics.</summary>
    public int UsedSlots => _nextSlot - _freeSlots.Count;

    private int TileIndex(TileKey k) => k.Y * _doc.TilesX + k.X;

    // ------------------------------------------------------------------ the layer stack

    /// <summary>
    /// Brings the GPU copy in line with the document's layer stack: uploads layers it hasn't seen (new, duplicated, or
    /// back from undo), frees the tiles of layers that are gone, and refreshes order and properties. Cheap when nothing
    /// changed; call after every structure or property change.
    /// </summary>
    public void SyncLayers()
    {
        var present = new HashSet<Layer>(_doc.Layers);
        foreach (var gone in _slots.Keys.Where(l => !present.Contains(l)).ToList())
        {
            foreach (var s in _slots[gone]) if (s >= 0) _freeSlots.Push(s);
            _slots.Remove(gone);
        }
        foreach (var layer in _doc.Layers)
        {
            if (_slots.ContainsKey(layer)) continue;
            var table = new int[_tileCount];
            Array.Fill(table, -1);
            _slots[layer] = table;
            foreach (var (k, t) in layer.Tiles.Tiles) if (_doc.Contains(k)) Upload(layer, k, t);
        }
        _stackDirty = true;
        InvalidateAll();
    }

    /// <summary>Copies a layer tile's pixels to the GPU (null = transparent).</summary>
    public unsafe void Upload(Layer layer, TileKey key, TileData? tile)
    {
        if (!_slots.TryGetValue(layer, out var table)) return; // not in the stack (yet): SyncLayers uploads it
        int ti = TileIndex(key);
        if (tile == null)
        {
            if (table[ti] >= 0) { _freeSlots.Push(table[ti]); table[ti] = -1; _stackDirty = true; }
        }
        else
        {
            int slot = EnsureSlot(table, ti);
            fixed (byte* p = tile.Pixels)
                Ctx.UpdateSubresource(Page(slot).Tex, (uint)(slot % PageSlots), null, (nint)p, Tile.Stride, 0);
        }
        _dirtyTiles.Add(ti);
    }

    public void InvalidateAll()
    {
        for (int i = 0; i < _tileCount; i++) _dirtyTiles.Add(i);
    }

    private int EnsureSlot(int[] table, int ti)
    {
        if (table[ti] >= 0) return table[ti];
        int slot;
        if (_freeSlots.Count > 0) slot = _freeSlots.Pop();
        else
        {
            if (_nextSlot >= MaxSlots)
                throw new GpuTileBudgetException($"The graphics card holds up to {MaxSlots} layer tiles in this version, and they're all in use. " +
                    "Merge or delete some layers to make room.");
            slot = _nextSlot++;
            if (slot / PageSlots >= _pages.Count) AddPage();
        }
        table[ti] = slot;
        _stackDirty = true;
        return slot;
    }

    private void AddPage()
    {
        var tex = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = 1, ArraySize = PageSlots,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
        });
        _pages.Add((tex, Device.CreateShaderResourceView(tex), new ID3D11RenderTargetView?[PageSlots]));
    }

    private (ID3D11Texture2D Tex, ID3D11ShaderResourceView Srv, ID3D11RenderTargetView?[] Rtv) Page(int slot) => _pages[slot / PageSlots];

    private ID3D11RenderTargetView SlotRtv(int slot)
    {
        var page = Page(slot);
        int s = slot % PageSlots;
        return page.Rtv[s] ??= Device.CreateRenderTargetView(page.Tex,
            new RenderTargetViewDescription(page.Tex, RenderTargetViewDimension.Texture2DArray, Format.B8G8R8A8_UNorm, 0, (uint)s, 1));
    }

    private ID3D11ShaderResourceView CompositeSliceSrv(int slice) =>
        _compositeSliceSrv[slice] ??= Device.CreateShaderResourceView(_composite,
            new ShaderResourceViewDescription(_composite, ShaderResourceViewDimension.Texture2DArray, Format.R8G8B8A8_UNorm, 0, Mips, (uint)slice, 1));

    private void UpdateStackBuffers()
    {
        var layers = _doc.Layers;
        int indSize = Math.Max(1, layers.Count) * _tileCount;
        var ind = new uint[indSize];
        var infos = new LayerInfoGpu[Math.Max(1, layers.Count)];
        for (int i = 0; i < layers.Count; i++)
        {
            var l = layers[i];
            var table = _slots[l];
            int off = i * _tileCount;
            for (int t = 0; t < _tileCount; t++) ind[off + t] = (uint)(table[t] + 1);
            infos[i] = new LayerInfoGpu
            {
                IndOffset = (uint)off, Opacity = l.Opacity, Blend = (uint)l.Blend,
                Flags = (l.Visible ? 1u : 0u) | (l.LockAlpha ? 2u : 0u),
            };
        }
        if (_indirect == null || _indirectCapacity < indSize)
        {
            _indirectSrv?.Dispose(); _indirect?.Dispose();
            _indirectCapacity = Math.Max(indSize, _tileCount * 8);
            _indirect = Device.CreateBuffer(new BufferDescription((uint)(_indirectCapacity * 4), BindFlags.ShaderResource, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
            _indirectSrv = Device.CreateShaderResourceView(_indirect);
        }
        if (_layerInfo == null || _layerInfoCapacity < infos.Length)
        {
            _layerInfoSrv?.Dispose(); _layerInfo?.Dispose();
            _layerInfoCapacity = Math.Max(infos.Length, 32);
            int stride = Marshal.SizeOf<LayerInfoGpu>();
            _layerInfo = Device.CreateBuffer(new BufferDescription((uint)(_layerInfoCapacity * stride), BindFlags.ShaderResource, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, (uint)stride));
            _layerInfoSrv = Device.CreateShaderResourceView(_layerInfo);
        }
        UpdateBuffer(_indirect, ind);
        UpdateBuffer(_layerInfo, infos);
        _stackDirty = false;
    }

    /// <summary>
    /// Writes <paramref name="data"/> to the start of a buffer that may be bigger: the box limits the copy, so the GPU
    /// never reads past the end of the array.
    /// </summary>
    private unsafe void UpdateBuffer<T>(ID3D11Buffer buffer, T[] data) where T : unmanaged
    {
        fixed (T* p = data)
            Ctx.UpdateSubresource(buffer, 0, new Box(0, 0, 0, data.Length * sizeof(T), 1, 1), (nint)p, 0, 0);
    }

    // ------------------------------------------------------------------ compositing

    /// <summary>Re-blends the tiles that changed since last time (all layers + the live stroke) and rebuilds their mipmaps.</summary>
    public void FlushComposite()
    {
        if (_dirtyTiles.Count == 0) return;
        if (_stackDirty) UpdateStackBuffers();
        var tiles = _dirtyTiles.Select(t => (uint)t).ToArray();
        _dirtyTiles.Clear();
        UpdateBuffer(_tileList!, tiles);

        var brush = _strokeBrush;
        int strokeIndex = _strokeLayer != null ? _doc.IndexOf(_strokeLayer) : -1;
        var cb = new CompositeCB
        {
            TilesX = (uint)_doc.TilesX, DocW = _doc.Width, DocH = _doc.Height, LayerCount = (uint)_doc.Layers.Count,
            StrokeLayer = brush != null && strokeIndex >= 0 ? (uint)strokeIndex : 0xFFFFFFFF,
            StrokeMode = brush?.Mode == BrushMode.Erase ? 1u : 0u, StrokeOpacity = brush?.Opacity ?? 0,
            StrokeR = (brush?.Color.R ?? 0) / 255f, StrokeG = (brush?.Color.G ?? 0) / 255f, StrokeB = (brush?.Color.B ?? 0) / 255f, StrokeA = 1,
        };
        Ctx.UpdateSubresource(in cb, _r.CompositeConstants);
        Ctx.CSSetShader(_r.CompositeShader);
        Ctx.CSSetConstantBuffer(0, _r.CompositeConstants);
        Ctx.CSSetShaderResource(0, _tileListSrv!);
        Ctx.CSSetShaderResource(1, _indirectSrv!);
        Ctx.CSSetShaderResource(2, _layerInfoSrv!);
        Ctx.CSSetShaderResource(3, _maskSrv);
        for (int p = 0; p < MaxPages; p++) Ctx.CSSetShaderResource((uint)(4 + p), p < _pages.Count ? _pages[p].Srv : null!);
        Ctx.CSSetUnorderedAccessView(0, _compositeUav);
        // One dispatch, at most 65535 tiles in Z (we have ≤ 2048).
        Ctx.Dispatch(Tile.Size / 8, Tile.Size / 8, (uint)tiles.Length);
        Ctx.CSSetUnorderedAccessView(0, null!);
        for (uint i = 0; i < 4 + MaxPages; i++) Ctx.CSSetShaderResource(i, null!);
        foreach (var t in tiles) Ctx.GenerateMips(CompositeSliceSrv((int)t));
    }

    /// <summary>The composited image (what you see, without the checkerboard) as BGRA8 straight alpha: for export.</summary>
    public byte[] ReadComposite()
    {
        InvalidateAll();
        FlushComposite();
        var dst = new byte[(long)_doc.Width * _doc.Height * 4 <= int.MaxValue ? _doc.Width * _doc.Height * 4 : throw new InvalidOperationException("Image too large to export in one piece.")];
        const int batch = 64;
        for (int start = 0; start < _tileCount; start += batch)
        {
            int n = Math.Min(batch, _tileCount - start);
            EnsureStaging(Format.R8G8B8A8_UNorm, n);
            for (int i = 0; i < n; i++)
                Ctx.CopySubresourceRegion(_staging!, D3D11.CalculateSubResourceIndex(0, (uint)i, 1), 0, 0, 0,
                    _composite, D3D11.CalculateSubResourceIndex(0, (uint)(start + i), Mips));
            var row = new byte[Tile.Stride];
            for (int i = 0; i < n; i++)
            {
                int t = start + i, x0 = t % _doc.TilesX * Tile.Size, y0 = t / _doc.TilesX * Tile.Size;
                int w = Math.Min(Tile.Size, _doc.Width - x0), h = Math.Min(Tile.Size, _doc.Height - y0);
                uint sub = D3D11.CalculateSubResourceIndex(0, (uint)i, 1);
                var map = Ctx.Map(_staging!, sub, MapMode.Read);
                try
                {
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(map.DataPointer + y * (nint)map.RowPitch, row, 0, w * 4);
                        int o = ((y0 + y) * _doc.Width + x0) * 4;
                        for (int x = 0; x < w * 4; x += 4)
                        {   // RGBA → BGRA
                            dst[o + x] = row[x + 2]; dst[o + x + 1] = row[x + 1]; dst[o + x + 2] = row[x]; dst[o + x + 3] = row[x + 3];
                        }
                    }
                }
                finally { Ctx.Unmap(_staging!, sub); }
            }
        }
        return dst;
    }

    // ------------------------------------------------------------------ strokes

    public void BeginStroke(BrushSettings brush, Layer layer)
    {
        if (_strokeBrush != null) CancelStroke();
        _strokeBrush = brush;
        _strokeLayer = layer;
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
            {
                var k = new TileKey(tx, ty);
                _strokeTiles.Add(k);
                _dirtyTiles.Add(TileIndex(k));
            }
            dx0 = Math.Min(dx0, x0); dy0 = Math.Min(dy0, y0); dx1 = Math.Max(dx1, x1); dy1 = Math.Max(dy1, y1);
        }
        Ctx.CSSetUnorderedAccessView(0, null!);
        return dx0 == int.MaxValue ? null : (dx0, dy0, dx1, dy1);
    }

    /// <summary>Throws the stroke away (Esc while painting).</summary>
    public void CancelStroke()
    {
        foreach (var k in _strokeTiles) _dirtyTiles.Add(TileIndex(k));
        _strokeBrush = null;
        _strokeLayer = null;
        _strokeTiles.Clear();
        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));
    }

    /// <summary>
    /// Merges the stroke into the layer's tiles and reads the touched tiles back. Returns the layer and the new pixels of
    /// every touched tile; the caller turns them into <see cref="TileData"/> and an undo step (and calls
    /// <see cref="Upload"/> for tiles that ended up empty, which frees their GPU slot).
    /// </summary>
    public (Layer? Layer, Dictionary<TileKey, byte[]> Tiles) CommitStroke()
    {
        var result = new Dictionary<TileKey, byte[]>();
        var layer = _strokeLayer;
        if (_strokeBrush is not { } brush || layer == null || !_slots.TryGetValue(layer, out var table))
        {
            CancelStroke();
            return (layer, result);
        }
        var keys = _strokeTiles.ToList();
        _strokeBrush = null;
        _strokeLayer = null;
        _strokeTiles.Clear();
        if (keys.Count == 0) return (layer, result);

        var cb = new MergeCB
        {
            R = brush.Color.R / 255f, G = brush.Color.G / 255f, B = brush.Color.B / 255f, Opacity = brush.Opacity,
            Mode = brush.Mode == BrushMode.Erase ? 1u : 0u, LockAlpha = layer.LockAlpha ? 1u : 0u,
        };
        Ctx.VSSetShader(_r.FullScreen);
        Ctx.PSSetShader(_r.MergeShader);
        Ctx.PSSetConstantBuffer(0, _r.MergeConstants);
        Ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Ctx.IASetInputLayout(null);
        Ctx.RSSetViewport(new Viewport(Tile.Size, Tile.Size));
        Ctx.OMSetBlendState(null);
        var slots = new int[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            int ti = TileIndex(keys[i]);
            bool fresh = table[ti] < 0;
            int slot = slots[i] = EnsureSlot(table, ti);
            var rtv = SlotRtv(slot);
            if (fresh) Ctx.ClearRenderTargetView(rtv, new Color4(0, 0, 0, 0));
            Ctx.CopySubresourceRegion(_scratch, 0, 0, 0, 0, Page(slot).Tex, (uint)(slot % PageSlots));
            cb.MaskSlice = (uint)ti;
            Ctx.UpdateSubresource(in cb, _r.MergeConstants);
            Ctx.OMSetRenderTargets(rtv);
            Ctx.PSSetShaderResource(0, _scratchSrv);
            Ctx.PSSetShaderResource(1, _maskSrv);
            Ctx.Draw(3, 0);
            Ctx.PSSetShaderResource(0, null!);
            Ctx.PSSetShaderResource(1, null!);
            Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
            _dirtyTiles.Add(ti);
        }
        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));

        // Read back: copy the touched tiles to one staging array, then map them (one wait for the GPU, not one per tile).
        EnsureStaging(Format.B8G8R8A8_UNorm, keys.Count);
        for (int i = 0; i < keys.Count; i++)
            Ctx.CopySubresourceRegion(_staging!, D3D11.CalculateSubResourceIndex(0, (uint)i, 1), 0, 0, 0,
                Page(slots[i]).Tex, (uint)(slots[i] % PageSlots));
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
        return (layer, result);
    }

    private void EnsureStaging(Format format, int slices)
    {
        if (_staging != null && _stagingFormat == format && _stagingSlices >= slices) return;
        _staging?.Dispose();
        _stagingFormat = format;
        _stagingSlices = Math.Max(slices, Math.Max(16, _stagingSlices * 2));
        _staging = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = 1, ArraySize = (uint)_stagingSlices,
            Format = format, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read,
        });
    }

    // ------------------------------------------------------------------ display

    /// <summary>Re-composites what changed, then draws the canvas and the brush outline into <paramref name="target"/>.</summary>
    public void Render(ID3D11RenderTargetView target, in DisplayState s)
    {
        FlushComposite();
        var inv = s.View.ScreenToDoc;
        double zoom = s.View.Zoom;
        var cb = new DisplayCB
        {
            M11 = inv.M11, M12 = inv.M12, M21 = inv.M21, M22 = inv.M22, M31 = inv.M31, M32 = inv.M32,
            Zoom = (float)zoom, Lod = zoom < 1 ? (float)Math.Min(Mips - 1, Math.Log2(1 / zoom)) : 0,
            TilesX = (uint)_doc.TilesX, TilesY = (uint)_doc.TilesY, DocW = _doc.Width, DocH = _doc.Height,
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
        Ctx.PSSetShaderResource(0, _compositeSrv);
        Ctx.Draw(3, 0);
        Ctx.PSSetShaderResource(0, null!);
        Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    public void Dispose()
    {
        foreach (var v in _compositeSliceSrv) v?.Dispose();
        foreach (var p in _pages) { foreach (var v in p.Rtv) v?.Dispose(); p.Srv.Dispose(); p.Tex.Dispose(); }
        _staging?.Dispose();
        _indirectSrv?.Dispose(); _indirect?.Dispose(); _layerInfoSrv?.Dispose(); _layerInfo?.Dispose(); _tileListSrv?.Dispose(); _tileList?.Dispose();
        _maskUav.Dispose(); _maskSrv.Dispose(); _mask.Dispose();
        _compositeUav.Dispose(); _compositeSrv.Dispose(); _composite.Dispose();
        _scratchSrv.Dispose(); _scratch.Dispose();
    }
}
