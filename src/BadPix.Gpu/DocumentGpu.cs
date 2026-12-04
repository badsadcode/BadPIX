using System.Numerics;
using System.Runtime.InteropServices;
using BadPix.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace BadPix.Gpu;

/// <summary>
/// What the display pass needs besides the document: the view, the brush outline, the marching-ants animation step and
/// any outlines being drawn right now (screen pixels: a rectangle or lasso while dragging).
/// </summary>
public readonly record struct DisplayState(
    ViewTransform View, int Width, int Height,
    Vector2? Cursor, float CursorRadius,
    (float R, float G, float B) Workspace,
    uint AntPhase = 0,
    IReadOnlyList<IReadOnlyList<Vector2>>? Outlines = null,
    bool CloseOutlines = true,
    (float X0, float Y0, float X1, float Y1)? Crop = null,
    IReadOnlyList<Vector2>? Highlight = null,
    ColorTransform? Color = null);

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
/// Limits today: RGBA16 tiles (R16G16B16A16_UNorm) and composite; the composite needs one slice per canvas tile (≤ <see cref="MaxCanvasTiles"/>); all layers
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
    // Layer/mask lookup tables cover the document's reach (Document.Reach): 3 × 3 canvases of tiles.
    private readonly int _tableW, _tableCount;

    // composite (full grid, mipmapped) and stroke mask (full grid)
    private readonly ID3D11Texture2D _composite, _mask, _scratch;
    private readonly ID3D11ShaderResourceView _compositeSrv, _maskSrv, _scratchSrv;
    private readonly ID3D11UnorderedAccessView _compositeUav, _maskUav;
    private readonly ID3D11ShaderResourceView[] _mipSrc;     // level L of the composite, all slices (read when making L + 1)
    private readonly ID3D11UnorderedAccessView[] _mipDst;    // level L, all slices (written); index 0 unused

    // the layer tile pool
    private readonly List<(ID3D11Texture2D Tex, ID3D11ShaderResourceView Srv, ID3D11RenderTargetView?[] Rtv)> _pages = [];
    private readonly Stack<int> _freeSlots = new();
    private int _nextSlot;
    // per layer pixels and per mask: tile index → slot, −1 = none (the default: transparent pixels, white mask)
    private readonly Dictionary<(Layer Layer, bool Mask), int[]> _slots = [];

    // buffers describing the tree to the composite shader
    private ID3D11Buffer? _indirect, _ops, _tileList, _luts;
    private ID3D11ShaderResourceView? _indirectSrv, _opsSrv, _tileListSrv, _lutsSrv;
    private int _indirectCapacity, _opsCapacity, _opCount, _lutsCapacity;
    private bool _stackDirty = true;
    private readonly HashSet<int> _dirtyTiles = [];

    // the selection, as one 8-bit value per pixel (full grid)
    private readonly ID3D11Texture2D _sel;
    private readonly ID3D11ShaderResourceView _selSrv;
    private Selection? _selShown;

    // display colour management: the picture → monitor tables (uploaded when the transform changes)
    private ID3D11Buffer? _dispLut;
    private ID3D11ShaderResourceView? _dispLutSrv;
    private ColorTransform? _dispLutFor;
    private float[] _dispMatrix = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    // overlay outlines
    private ID3D11Buffer? _lineVb;
    private int _lineVbCapacity;

    private ID3D11Texture2D? _staging;
    private int _stagingSlices;
    private Format _stagingFormat;

    // brush tips and paper grains on the GPU (made once per kind, R32_Float, tips with their mips)
    private readonly Dictionary<string, (ID3D11Texture2D Tex, ID3D11ShaderResourceView Srv)> _brushTextures = [];
    private ID3D11ShaderResourceView? _tipSrv, _grainSrv;
    private BrushTip? _strokeTip;
    private Grain? _strokeGrain;

    // the stroke in progress
    private readonly HashSet<TileKey> _strokeTiles = [];
    private BrushSettings? _strokeBrush;
    private Layer? _strokeLayer;
    private bool _strokeOnMask;

    // the live move / transform preview
    private HashSet<Layer> _previewLayers = [];
    private Homography _previewInverse = Homography.Identity;

    private ID3D11Device Device => _r.Gpu.Device;
    private ID3D11DeviceContext Ctx => _r.Gpu.Context;

    public DocumentGpu(CanvasRenderer renderer, Document doc)
    {
        _r = renderer;
        _doc = doc;
        _tileCount = doc.TilesX * doc.TilesY;
        _tableW = 3 * doc.TilesX;
        _tableCount = 9 * _tileCount;
        Size = (doc.Width, doc.Height);
        if (_tileCount > MaxCanvasTiles)
            throw new NotSupportedException($"This canvas needs {_tileCount} tiles; this version of BadPIX handles up to {MaxCanvasTiles} " +
                "(roughly 11500×11500 pixels). Bigger canvases are planned.");

        _composite = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = Mips, ArraySize = (uint)_tileCount,
            Format = Format.R16G16B16A16_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
        });
        _compositeSrv = Device.CreateShaderResourceView(_composite);
        _compositeUav = Device.CreateUnorderedAccessView(_composite,
            new UnorderedAccessViewDescription(_composite, UnorderedAccessViewDimension.Texture2DArray, Format.R16G16B16A16_UNorm, 0, 0, (uint)_tileCount));
        _mipSrc = new ID3D11ShaderResourceView[Mips];
        _mipDst = new ID3D11UnorderedAccessView[Mips];
        for (int l = 0; l < Mips; l++)
        {
            _mipSrc[l] = Device.CreateShaderResourceView(_composite,
                new ShaderResourceViewDescription(_composite, ShaderResourceViewDimension.Texture2DArray, Format.R16G16B16A16_UNorm, (uint)l, 1, 0, (uint)_tileCount));
            _mipDst[l] = Device.CreateUnorderedAccessView(_composite,
                new UnorderedAccessViewDescription(_composite, UnorderedAccessViewDimension.Texture2DArray, Format.R16G16B16A16_UNorm, (uint)l, 0, (uint)_tileCount));
        }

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
            Format = Format.R16G16B16A16_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        _scratchSrv = Device.CreateShaderResourceView(_scratch);
        _sel = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Tile.Size, Height = Tile.Size, MipLevels = 1, ArraySize = (uint)_tileCount,
            Format = Format.R8_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        _selSrv = Device.CreateShaderResourceView(_sel);
        UploadSelection(null);
        _tileList = Device.CreateBuffer(new BufferDescription((uint)(_tileCount * 4), BindFlags.ShaderResource, ResourceUsage.Default,
            CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
        _tileListSrv = Device.CreateShaderResourceView(_tileList);

        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));
        SyncLayers();
    }

    public bool StrokeActive => _strokeBrush != null;
    /// <summary>The canvas size this GPU copy was made for (a crop or resize needs a new one).</summary>
    public (int Width, int Height) Size { get; private set; }
    /// <summary>Layer tiles currently on the GPU (all layers), for diagnostics.</summary>
    public int UsedSlots => _nextSlot - _freeSlots.Count;

    /// <summary>A canvas tile's slice in the full-grid textures (composite, stroke mask, selection).</summary>
    private int TileIndex(TileKey k) => k.Y * _doc.TilesX + k.X;
    /// <summary>A tile's entry in a layer's lookup table (any tile within reach).</summary>
    private int TableIndex(TileKey k) => (k.Y + _doc.TilesY) * _tableW + k.X + _doc.TilesX;

    // ------------------------------------------------------------------ the layer stack

    /// <summary>
    /// Brings the GPU copy in line with the document's layer stack: uploads layers it hasn't seen (new, duplicated, or
    /// back from undo), frees the tiles of layers that are gone, and refreshes order and properties. Cheap when nothing
    /// changed; call after every structure or property change.
    /// </summary>
    public void SyncLayers()
    {
        var wanted = new HashSet<(Layer, bool)>();
        foreach (var l in _doc.AllLayers())
        {
            if (l.HasPixels) wanted.Add((l, false));
            if (l.Mask != null) wanted.Add((l, true));
        }
        foreach (var gone in _slots.Keys.Where(k => !wanted.Contains(k)).ToList())
        {
            foreach (var s in _slots[gone]) if (s >= 0) _freeSlots.Push(s);
            _slots.Remove(gone);
        }
        foreach (var key in wanted)
        {
            if (_slots.ContainsKey(key)) continue;
            var table = new int[_tableCount];
            Array.Fill(table, -1);
            _slots[key] = table;
            var tiles = key.Item2 ? key.Item1.Mask!.Tiles : key.Item1.Tiles;
            foreach (var (k, t) in tiles.Tiles) if (_doc.InReach(k)) Upload(key.Item1, k, t, key.Item2);
        }
        _stackDirty = true;
        InvalidateAll();
    }

    /// <summary>
    /// Copies a tile of a layer's pixels (or of its mask) to the GPU; null = the default (transparent / white), which
    /// frees the slot.
    /// </summary>
    public unsafe void Upload(Layer layer, TileKey key, TileData? tile, bool mask = false)
    {
        if (!_slots.TryGetValue((layer, mask), out var table)) return; // not in the tree (yet): SyncLayers uploads it
        // The document changed size (undoing a crop puts the old size back before its tiles): this copy is about to be
        // replaced by one of the right size, which uploads everything. Its tables can't hold these tiles.
        if (Size != (_doc.Width, _doc.Height)) return;
        if (!_doc.InReach(key)) return;
        int ti = TableIndex(key);
        if (tile == null)
        {
            if (table[ti] >= 0) { _freeSlots.Push(table[ti]); table[ti] = -1; _stackDirty = true; }
        }
        else
        {
            int slot = EnsureSlot(table, ti);
            fixed (byte* p = tile.Bytes)
                Ctx.UpdateSubresource(Page(slot).Tex, (uint)(slot % PageSlots), null, (nint)p, Tile.RowBytes, 0);
        }
        if (_doc.Contains(key)) _dirtyTiles.Add(TileIndex(key));
        else _stackDirty = true;  // off the canvas: nothing to re-blend, but a transform preview may show it
    }

    /// <summary>
    /// Shows <paramref name="layers"/> moved/transformed by <paramref name="transform"/> (source → document) without
    /// touching their pixels: the live preview of the move tool and free transform. Null ends the preview.
    /// </summary>
    public void SetPreviewTransform(IEnumerable<Layer>? layers, Homography transform)
    {
        _previewLayers = layers == null ? [] : [.. layers];
        _previewInverse = layers == null ? Homography.Identity : transform.Inverse();
        _stackDirty = true;
        InvalidateAll();
    }

    /// <summary>Shows <paramref name="selection"/> (marching ants) and clips painting to it. Cheap when unchanged.</summary>
    public void SetSelection(Selection? selection)
    {
        if (selection == _selShown) return;
        UploadSelection(selection);
    }

    private unsafe void UploadSelection(Selection? selection)
    {
        var zero = new byte[Tile.Size * Tile.Size];
        for (int ty = 0; ty < _doc.TilesY; ty++)
        for (int tx = 0; tx < _doc.TilesX; tx++)
        {
            var k = new TileKey(tx, ty);
            bool had = _selShown?.Get(k) != null, has = selection?.Get(k) != null;
            if (!had && !has && _selShown != null) continue; // stays empty
            var v = has ? selection!.Values(k) : zero;
            fixed (byte* p = v) Ctx.UpdateSubresource(_sel, (uint)TileIndex(k), null, (nint)p, Tile.Size, 0);
        }
        _selShown = selection;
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
            Format = Format.R16G16B16A16_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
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
            new RenderTargetViewDescription(page.Tex, RenderTargetViewDimension.Texture2DArray, Format.R16G16B16A16_UNorm, 0, (uint)s, 1));
    }

    /// <summary>Remakes the composite's smaller levels for the tiles in the tile list (Shaders/Canvas.hlsl, CSMip).</summary>
    private void MakeMips(int tileCount)
    {
        Ctx.CSSetShader(_r.MipShader);
        Ctx.CSSetConstantBuffer(0, _r.MipConstants);
        Ctx.CSSetShaderResource(0, _tileListSrv!);
        for (int l = 1; l < Mips; l++)
        {
            uint size = (uint)(Tile.Size >> l);
            var cb = new MipCB { Size = size };
            Ctx.UpdateSubresource(in cb, _r.MipConstants);
            Ctx.CSSetShaderResource(1, _mipSrc[l - 1]);
            Ctx.CSSetUnorderedAccessView(0, _mipDst[l]);
            Ctx.Dispatch((size + 7) / 8, (size + 7) / 8, (uint)tileCount);
            Ctx.CSSetUnorderedAccessView(0, null!);
            Ctx.CSSetShaderResource(1, null!);
        }
        Ctx.CSSetShaderResource(0, null!);
    }


    /// <summary>
    /// Rebuilds what the composite shader reads: all lookup tables in one buffer, and the visible layer tree flattened
    /// into ops (layer / begin group / end group). Hidden layers and groups are simply left out.
    /// </summary>
    private void UpdateStackBuffers()
    {
        var offsets = new Dictionary<(Layer, bool), uint>();
        var ind = new uint[Math.Max(1, _slots.Count) * _tableCount];
        int n = 0;
        foreach (var (key, table) in _slots)
        {
            offsets[key] = (uint)(n * _tableCount);
            for (int t = 0; t < _tableCount; t++) ind[n * _tableCount + t] = (uint)(table[t] + 1);
            n++;
        }
        var ops = new List<OpGpu>();
        var luts = new List<Vector4>();                       // adjustment lookup tables, one after another
        var lutAt = new Dictionary<Adjustment, uint>(ReferenceEqualityComparer.Instance);
        void Emit(IReadOnlyList<Layer> layers)
        {
            foreach (var l in layers)
            {
                if (!l.Visible) continue;
                uint maskInd = l.HasActiveMask ? offsets[(l, true)] : OpGpu.NoTable;
                uint strokeFlags = _strokeBrush != null && _strokeLayer == l ? (_strokeOnMask ? OpGpu.FlagStrokeMask : OpGpu.FlagStrokePixels) : 0;
                if (strokeFlags == OpGpu.FlagStrokeMask && maskInd == OpGpu.NoTable) maskInd = offsets[(l, true)]; // painting a disabled mask: show it while painting
                if (l.Adjustment is { } adj)
                {
                    var op = new OpGpu { Kind = OpGpu.Adjust, MaskInd = maskInd, Opacity = l.Opacity, Blend = (uint)l.Blend, Flags = strokeFlags };
                    if (adj is HueSaturationAdjustment hs)
                    {
                        op.Flags |= OpGpu.FlagHueSat;
                        (op.I0, op.I1, op.I2) = (hs.Hue / 360f, hs.Saturation, hs.Lightness);
                    }
                    else
                    {
                        if (!lutAt.TryGetValue(adj, out var at))
                        {
                            lutAt[adj] = at = (uint)luts.Count;
                            var lut = AdjustmentMath.Lut(adj)!;
                            for (int i = 0; i < AdjustmentMath.LutSize; i++) luts.Add(new Vector4(lut[i * 3], lut[i * 3 + 1], lut[i * 3 + 2], 0));
                        }
                        op.Ind = at;
                    }
                    ops.Add(op);
                }
                else if (l.IsGroup)
                {
                    uint pass = l.Blend == BlendMode.PassThrough ? OpGpu.FlagPassThrough : 0;
                    ops.Add(new OpGpu { Kind = OpGpu.Begin, Flags = pass, MaskInd = OpGpu.NoTable });
                    Emit(l.Children);
                    ops.Add(new OpGpu { Kind = OpGpu.End, MaskInd = maskInd, Opacity = l.Opacity, Blend = (uint)l.Blend, Flags = pass | strokeFlags });
                }
                else
                {
                    var op = new OpGpu
                    {
                        Kind = OpGpu.Layer, Ind = offsets[(l, false)], MaskInd = maskInd, Opacity = l.Opacity, Blend = (uint)l.Blend,
                        Flags = (l.LockAlpha ? OpGpu.FlagLockAlpha : 0) | strokeFlags,
                    };
                    if (_previewLayers.Contains(l))
                    {
                        var m = _previewInverse;
                        op.Flags |= OpGpu.FlagTransformed;
                        (op.I0, op.I1, op.I2) = ((float)m.A, (float)m.B, (float)m.C);
                        (op.I4, op.I5, op.I6) = ((float)m.D, (float)m.E, (float)m.F);
                        (op.I8, op.I9, op.I10) = ((float)m.G, (float)m.H, (float)m.I);
                    }
                    ops.Add(op);
                }
            }
        }
        Emit(_doc.Layers);
        _opCount = ops.Count;
        var opArray = ops.Count > 0 ? ops.ToArray() : [new OpGpu()];

        if (_indirect == null || _indirectCapacity < ind.Length)
        {
            _indirectSrv?.Dispose(); _indirect?.Dispose();
            _indirectCapacity = Math.Max(ind.Length, _tableCount * 8);
            _indirect = Device.CreateBuffer(new BufferDescription((uint)(_indirectCapacity * 4), BindFlags.ShaderResource, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
            _indirectSrv = Device.CreateShaderResourceView(_indirect);
        }
        if (_ops == null || _opsCapacity < opArray.Length)
        {
            _opsSrv?.Dispose(); _ops?.Dispose();
            _opsCapacity = Math.Max(opArray.Length, 64);
            int stride = Marshal.SizeOf<OpGpu>();
            _ops = Device.CreateBuffer(new BufferDescription((uint)(_opsCapacity * stride), BindFlags.ShaderResource, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, (uint)stride));
            _opsSrv = Device.CreateShaderResourceView(_ops);
        }
        var lutArray = luts.Count > 0 ? luts.ToArray() : [Vector4.Zero];
        if (_luts == null || _lutsCapacity < lutArray.Length)
        {
            _lutsSrv?.Dispose(); _luts?.Dispose();
            _lutsCapacity = Math.Max(lutArray.Length, AdjustmentMath.LutSize);
            _luts = Device.CreateBuffer(new BufferDescription((uint)(_lutsCapacity * 16), BindFlags.ShaderResource, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 16));
            _lutsSrv = Device.CreateShaderResourceView(_luts);
        }
        UpdateBuffer(_indirect, ind);
        UpdateBuffer(_ops, opArray);
        UpdateBuffer(_luts, lutArray);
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
        var cb = new CompositeCB
        {
            TilesX = (uint)_doc.TilesX, DocW = _doc.Width, DocH = _doc.Height, OpCount = (uint)_opCount,
            StrokeMode = brush?.Mode == BrushMode.Erase ? 1u : 0u, StrokeOpacity = brush?.Opacity ?? 0,
            UseSel = _selShown != null ? 1u : 0u, TilesY = (uint)_doc.TilesY,
            GrainOn = brush != null && _grainSrv != null ? 1u : 0u, GrainScale = brush?.GrainScale ?? 1, GrainStrength = brush?.GrainStrength ?? 0,
            StrokeR = (brush?.Color.R ?? 0) / 255f, StrokeG = (brush?.Color.G ?? 0) / 255f, StrokeB = (brush?.Color.B ?? 0) / 255f, StrokeA = 1,
        };
        Ctx.UpdateSubresource(in cb, _r.CompositeConstants);
        Ctx.CSSetShader(_r.CompositeShader);
        Ctx.CSSetConstantBuffer(0, _r.CompositeConstants);
        Ctx.CSSetShaderResource(0, _tileListSrv!);
        Ctx.CSSetShaderResource(1, _indirectSrv!);
        Ctx.CSSetShaderResource(2, _opsSrv!);
        Ctx.CSSetShaderResource(3, _maskSrv);
        for (int p = 0; p < MaxPages; p++) Ctx.CSSetShaderResource((uint)(4 + p), p < _pages.Count ? _pages[p].Srv : null!);
        Ctx.CSSetShaderResource(12, _selSrv);
        Ctx.CSSetShaderResource(13, _lutsSrv!);
        Ctx.CSSetShaderResource(14, _grainSrv!);
        Ctx.CSSetUnorderedAccessView(0, _compositeUav);
        // One dispatch, at most 65535 tiles in Z (we have ≤ 2048).
        Ctx.Dispatch(Tile.Size / 8, Tile.Size / 8, (uint)tiles.Length);
        Ctx.CSSetUnorderedAccessView(0, null!);
        for (uint i = 0; i < 15; i++) Ctx.CSSetShaderResource(i, null!);
        MakeMips(tiles.Length);
    }

    /// <summary>
    /// A small copy of the composite for panels (navigator, histogram): read from the composite's mipmaps, so it costs a
    /// few hundred pixels, not the whole image. The largest level whose width fits <paramref name="maxWidth"/>.
    /// Returns 8-bit BGRA straight alpha and its size.
    /// </summary>
    public (byte[] Bgra, int Width, int Height) ReadPreview(int maxWidth)
    {
        FlushComposite();
        int level = 0;
        while (level < Mips - 1 && ((long)_doc.Width >> level) > maxWidth) level++;
        int tileW = Tile.Size >> level;
        int w = Math.Max(1, _doc.Width >> level), h = Math.Max(1, _doc.Height >> level);
        using var staging = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)tileW, Height = (uint)tileW, MipLevels = 1, ArraySize = (uint)_tileCount, Format = Format.R16G16B16A16_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
        });
        for (int t = 0; t < _tileCount; t++)
            Ctx.CopySubresourceRegion(staging, D3D11.CalculateSubResourceIndex(0, (uint)t, 1), 0, 0, 0,
                _composite, D3D11.CalculateSubResourceIndex((uint)level, (uint)t, Mips));
        var dst = new byte[w * h * 4];
        var row = new short[tileW * 4];
        for (int t = 0; t < _tileCount; t++)
        {
            int x0 = t % _doc.TilesX * tileW, y0 = t / _doc.TilesX * tileW;
            int cw = Math.Min(tileW, w - x0), ch = Math.Min(tileW, h - y0);
            if (cw <= 0 || ch <= 0) continue;
            uint sub = D3D11.CalculateSubResourceIndex(0, (uint)t, 1);
            var map = Ctx.Map(staging, sub, MapMode.Read);
            try
            {
                for (int y = 0; y < ch; y++)
                {
                    Marshal.Copy(map.DataPointer + y * (nint)map.RowPitch, row, 0, cw * 4);
                    int o = ((y0 + y) * w + x0) * 4;
                    for (int x = 0; x < cw; x++)
                    {   // RGBA16 → BGRA8
                        dst[o + x * 4] = Px.To8((ushort)row[x * 4 + 2]); dst[o + x * 4 + 1] = Px.To8((ushort)row[x * 4 + 1]);
                        dst[o + x * 4 + 2] = Px.To8((ushort)row[x * 4]); dst[o + x * 4 + 3] = Px.To8((ushort)row[x * 4 + 3]);
                    }
                }
            }
            finally { Ctx.Unmap(staging, sub); }
        }
        return (dst, w, h);
    }

    /// <summary>The composited image (what you see, without the checkerboard) as 8-bit BGRA straight alpha.</summary>
    public byte[] ReadComposite() => ReferenceCompositor.ToBgra8(ReadComposite16());

    /// <summary>The composited image as 16-bit RGBA straight alpha: for export, flatten, copy merged.</summary>
    public ushort[] ReadComposite16()
    {
        InvalidateAll();
        FlushComposite();
        var dst = new ushort[(long)_doc.Width * _doc.Height * 4 <= int.MaxValue ? _doc.Width * _doc.Height * 4 : throw new InvalidOperationException("Image too large to export in one piece.")];
        const int batch = 64;
        for (int start = 0; start < _tileCount; start += batch)
        {
            int n = Math.Min(batch, _tileCount - start);
            EnsureStaging(Format.R16G16B16A16_UNorm, n);
            for (int i = 0; i < n; i++)
                Ctx.CopySubresourceRegion(_staging!, D3D11.CalculateSubResourceIndex(0, (uint)i, 1), 0, 0, 0,
                    _composite, D3D11.CalculateSubResourceIndex(0, (uint)(start + i), Mips));
            var row = new short[Tile.RowValues];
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
                        for (int x = 0; x < w * 4; x++) dst[o + x] = (ushort)row[x];
                    }
                }
                finally { Ctx.Unmap(_staging!, sub); }
            }
        }
        return dst;
    }

    // ------------------------------------------------------------------ strokes

    /// <param name="mask">Paint into the layer's mask (the brush should be grey, mode Paint).</param>
    public void BeginStroke(BrushSettings brush, Layer layer, bool mask = false)
    {
        if (_strokeBrush != null) CancelStroke();
        _strokeBrush = brush;
        _strokeLayer = layer;
        _strokeOnMask = mask;
        _strokeTip = BrushTip.Get(brush.Tip);
        _strokeGrain = brush.GrainStrength > 0 ? Grain.Get(brush.Grain) : null;
        _tipSrv = _strokeTip != null ? TipTexture(_strokeTip) : null;
        _grainSrv = _strokeGrain != null ? GrainTexture(_strokeGrain) : null;
        _strokeTiles.Clear();
        _stackDirty = true; // the op list marks where the live stroke goes
    }

    /// <summary>Accumulates dabs into the stroke mask, in order. Returns the dirty area in document pixels.</summary>
    public (int X0, int Y0, int X1, int Y1)? AddDabs(IReadOnlyList<Dab> dabs)
    {
        if (_strokeBrush == null || dabs.Count == 0) return null;
        int dx0 = int.MaxValue, dy0 = int.MaxValue, dx1 = int.MinValue, dy1 = int.MinValue;
        Ctx.CSSetShader(_r.DabShader);
        Ctx.CSSetConstantBuffer(0, _r.DabConstants);
        Ctx.CSSetUnorderedAccessView(0, _maskUav);
        Ctx.CSSetShaderResource(0, _tipSrv!);
        var tip = _strokeTip;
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
                Cos = MathF.Cos(d.Angle), Sin = MathF.Sin(d.Angle), Roundness = d.Roundness, Lod = tip?.LodFor(d.Radius) ?? 0,
                UseTip = tip != null ? 1u : 0u, TipSize = (uint)(tip?.Size ?? 1), TipLevels = (uint)(tip?.Levels.Count ?? 1),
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
        Ctx.CSSetShaderResource(0, null!);
        return dx0 == int.MaxValue ? null : (dx0, dy0, dx1, dy1);
    }

    /// <summary>A brush tip as a texture with its mip levels (made once per tip).</summary>
    private unsafe ID3D11ShaderResourceView TipTexture(BrushTip tip)
    {
        string key = "tip:" + tip.Id;
        if (_brushTextures.TryGetValue(key, out var t)) return t.Srv;
        var tex = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)tip.Size, Height = (uint)tip.Size, MipLevels = (uint)tip.Levels.Count, ArraySize = 1, Format = Format.R32_Float,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        for (int l = 0; l < tip.Levels.Count; l++)
            fixed (float* p = tip.Levels[l]) Ctx.UpdateSubresource(tex, (uint)l, null, (nint)p, (uint)((tip.Size >> l) * 4), 0);
        var srv = Device.CreateShaderResourceView(tex);
        _brushTextures[key] = (tex, srv);
        return srv;
    }

    /// <summary>A paper grain as a texture (made once per grain).</summary>
    private unsafe ID3D11ShaderResourceView GrainTexture(Grain grain)
    {
        string key = "grain:" + grain.Id;
        if (_brushTextures.TryGetValue(key, out var t)) return t.Srv;
        var tex = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Grain.Size, Height = Grain.Size, MipLevels = 1, ArraySize = 1, Format = Format.R32_Float,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        fixed (float* p = grain.Values) Ctx.UpdateSubresource(tex, 0, null, (nint)p, Grain.Size * 4, 0);
        var srv = Device.CreateShaderResourceView(tex);
        _brushTextures[key] = (tex, srv);
        return srv;
    }

    /// <summary>Throws the stroke away (Esc while painting).</summary>
    public void CancelStroke()
    {
        foreach (var k in _strokeTiles) _dirtyTiles.Add(TileIndex(k));
        _strokeBrush = null;
        _strokeLayer = null;
        _strokeTiles.Clear();
        _stackDirty = true;
        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));
    }

    /// <summary>
    /// Merges the stroke into the layer's tiles (or its mask's) and reads the touched tiles back. Returns the layer,
    /// whether it was the mask, and the new pixels of every touched tile; the caller turns them into
    /// <see cref="TileData"/> and an undo step (and calls <see cref="Upload"/> for tiles that ended up as the default,
    /// which frees their GPU slot).
    /// </summary>
    public (Layer? Layer, bool Mask, Dictionary<TileKey, byte[]> Tiles) CommitStroke()
    {
        var result = new Dictionary<TileKey, byte[]>();
        var layer = _strokeLayer;
        bool mask = _strokeOnMask;
        if (_strokeBrush is not { } brush || layer == null || !_slots.TryGetValue((layer, mask), out var table))
        {
            CancelStroke();
            return (layer, mask, result);
        }
        var keys = _strokeTiles.ToList();
        _strokeBrush = null;
        _strokeLayer = null;
        _strokeTiles.Clear();
        _stackDirty = true;
        if (keys.Count == 0) return (layer, mask, result);

        var cb = new MergeCB
        {
            R = brush.Color.R / 255f, G = brush.Color.G / 255f, B = brush.Color.B / 255f, Opacity = brush.Opacity,
            Mode = brush.Mode == BrushMode.Erase ? 1u : 0u, LockAlpha = !mask && layer.LockAlpha ? 1u : 0u,
            UseSel = _selShown != null ? 1u : 0u,
            GrainOn = _grainSrv != null ? 1u : 0u, GrainScale = brush.GrainScale, GrainStrength = brush.GrainStrength,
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
            bool fresh = table[TableIndex(keys[i])] < 0;
            int slot = slots[i] = EnsureSlot(table, TableIndex(keys[i]));
            var rtv = SlotRtv(slot);
            if (fresh) Ctx.ClearRenderTargetView(rtv, mask ? new Color4(1, 1, 1, 1) : new Color4(0, 0, 0, 0)); // the default: white mask, transparent pixels
            Ctx.CopySubresourceRegion(_scratch, 0, 0, 0, 0, Page(slot).Tex, (uint)(slot % PageSlots));
            cb.MaskSlice = (uint)ti;
            cb.TileX0 = keys[i].X * Tile.Size;
            cb.TileY0 = keys[i].Y * Tile.Size;
            Ctx.UpdateSubresource(in cb, _r.MergeConstants);
            Ctx.OMSetRenderTargets(rtv);
            Ctx.PSSetShaderResource(0, _scratchSrv);
            Ctx.PSSetShaderResource(1, _maskSrv);
            Ctx.PSSetShaderResource(2, _selSrv);
            Ctx.PSSetShaderResource(3, _grainSrv!);
            Ctx.Draw(3, 0);
            Ctx.PSSetShaderResource(0, null!);
            Ctx.PSSetShaderResource(1, null!);
            Ctx.PSSetShaderResource(2, null!);
            Ctx.PSSetShaderResource(3, null!);
            Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
            _dirtyTiles.Add(ti);
        }
        Ctx.ClearUnorderedAccessView(_maskUav, new Color4(0, 0, 0, 0));

        // Read back: copy the touched tiles to one staging array, then map them (one wait for the GPU, not one per tile).
        EnsureStaging(Format.R16G16B16A16_UNorm, keys.Count);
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
                    Marshal.Copy(map.DataPointer + y * (nint)map.RowPitch, px, y * Tile.RowBytes, Tile.RowBytes);
                result[keys[i]] = px;   // raw RGBA16 (TileData.FromBytes)
            }
            finally { Ctx.Unmap(_staging!, sub); }
        }
        return (layer, mask, result);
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
        bool managed = s.Color is { IsIdentity: false } color && UploadDisplayColor(color);
        var inv = s.View.ScreenToDoc;
        double zoom = s.View.Zoom;
        var cb = new DisplayCB
        {
            M11 = inv.M11, M12 = inv.M12, M21 = inv.M21, M22 = inv.M22, M31 = inv.M31, M32 = inv.M32,
            Zoom = (float)zoom, Lod = zoom < 1 ? (float)Math.Min(Mips - 1, Math.Log2(1 / zoom)) : 0,
            TilesX = (uint)_doc.TilesX, TilesY = (uint)_doc.TilesY, DocW = _doc.Width, DocH = _doc.Height,
            Nearest = zoom >= 3 ? 1u : 0u, HasSel = _selShown != null ? 1u : 0u, AntPhase = s.AntPhase,
            CursorX = s.Cursor?.X ?? 0, CursorY = s.Cursor?.Y ?? 0, CursorRadius = s.CursorRadius, CursorVisible = s.Cursor != null ? 1 : 0,
            WorkR = s.Workspace.R, WorkG = s.Workspace.G, WorkB = s.Workspace.B, WorkA = 1,
            CropX0 = s.Crop?.X0 ?? 0, CropY0 = s.Crop?.Y0 ?? 0, CropX1 = s.Crop?.X1 ?? -1, CropY1 = s.Crop?.Y1 ?? -1,
            ColorManaged = managed ? 1u : 0u,
            C00 = _dispMatrix[0], C01 = _dispMatrix[1], C02 = _dispMatrix[2],
            C10 = _dispMatrix[3], C11 = _dispMatrix[4], C12 = _dispMatrix[5],
            C20 = _dispMatrix[6], C21 = _dispMatrix[7], C22 = _dispMatrix[8],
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
        Ctx.PSSetShaderResource(1, _selSrv);
        Ctx.PSSetShaderResource(2, managed ? _dispLutSrv! : null!);
        Ctx.Draw(3, 0);
        Ctx.PSSetShaderResource(0, null!);
        Ctx.PSSetShaderResource(1, null!);
        Ctx.PSSetShaderResource(2, null!);
        if (s.Highlight is { Count: > 1 } hl) DrawOutlines([hl], true, s.Width, s.Height, 0, HighlightColor);
        if (s.Outlines is { Count: > 0 } outlines) DrawOutlines(outlines, s.CloseOutlines, s.Width, s.Height, s.AntPhase);
        Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// <summary>Puts the display transform's tables on the GPU (once per transform). True when there is one to use.</summary>
    private unsafe bool UploadDisplayColor(ColorTransform t)
    {
        if (ReferenceEquals(t, _dispLutFor)) return _dispLutSrv != null;
        var (table, matrix) = t.GpuTables();
        int entries = table.Length / 4;
        if (_dispLut == null)
        {
            _dispLut = Device.CreateBuffer(new BufferDescription((uint)(entries * 16), BindFlags.ShaderResource, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 16));
            _dispLutSrv = Device.CreateShaderResourceView(_dispLut);
        }
        fixed (float* p = table) Ctx.UpdateSubresource(_dispLut, 0, null, (nint)p, 0, 0);
        _dispMatrix = matrix;
        _dispLutFor = t;
        return true;
    }

    /// <summary>The outline of the layer the move tool would pick (the accent colour; the app sets it).</summary>
    public static Vector4 HighlightColor { get; set; } = new(0xE8 / 255f, 0x34 / 255f, 0x3A / 255f, 1);

    /// <summary>
    /// Lines in screen pixels: dashed black-and-white (shapes and lasso paths being drawn), or one solid colour (the
    /// move tool's hover outline).
    /// </summary>
    private unsafe void DrawOutlines(IReadOnlyList<IReadOnlyList<Vector2>> outlines, bool close, int w, int h, uint phase, Vector4? solid = null)
    {
        var verts = new List<Vector2>();
        foreach (var o in outlines)
        {
            for (int i = 0; i + 1 < o.Count; i++) { verts.Add(o[i] + new Vector2(0.5f)); verts.Add(o[i + 1] + new Vector2(0.5f)); }
            if (close && o.Count > 2) { verts.Add(o[^1] + new Vector2(0.5f)); verts.Add(o[0] + new Vector2(0.5f)); }
        }
        if (verts.Count == 0) return;
        if (_lineVb == null || _lineVbCapacity < verts.Count)
        {
            _lineVb?.Dispose();
            _lineVbCapacity = Math.Max(verts.Count, 1024);
            _lineVb = Device.CreateBuffer(new BufferDescription((uint)(_lineVbCapacity * 8), BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        }
        var map = Ctx.Map(_lineVb, 0, MapMode.WriteDiscard);
        var span = new Span<Vector2>((void*)map.DataPointer, verts.Count);
        for (int i = 0; i < verts.Count; i++) span[i] = verts[i];
        Ctx.Unmap(_lineVb, 0);
        var cb = new LineCB
        {
            W = w, H = h, Phase = phase, Solid = solid != null ? 1u : 0u,
            R = solid?.X ?? 0, G = solid?.Y ?? 0, B = solid?.Z ?? 0, A = solid?.W ?? 0,
        };
        Ctx.UpdateSubresource(in cb, _r.LineConstants);
        Ctx.IASetInputLayout(_r.LineLayout);
        Ctx.IASetPrimitiveTopology(PrimitiveTopology.LineList);
        Ctx.IASetVertexBuffer(0, _lineVb, 8, 0);
        Ctx.VSSetShader(_r.LineVs);
        Ctx.VSSetConstantBuffer(0, _r.LineConstants);
        Ctx.PSSetShader(_r.LinePs);
        Ctx.PSSetConstantBuffer(0, _r.LineConstants);
        Ctx.Draw((uint)verts.Count, 0);
        Ctx.IASetInputLayout(null);
    }

    public void Dispose()
    {
        foreach (var v in _mipSrc) v.Dispose();
        foreach (var v in _mipDst) v.Dispose();
        foreach (var p in _pages) { foreach (var v in p.Rtv) v?.Dispose(); p.Srv.Dispose(); p.Tex.Dispose(); }
        _staging?.Dispose();
        _indirectSrv?.Dispose(); _indirect?.Dispose(); _opsSrv?.Dispose(); _ops?.Dispose(); _tileListSrv?.Dispose(); _tileList?.Dispose(); _lutsSrv?.Dispose(); _luts?.Dispose();
        _dispLutSrv?.Dispose(); _dispLut?.Dispose();
        foreach (var (tex, srv) in _brushTextures.Values) { srv.Dispose(); tex.Dispose(); }
        _maskUav.Dispose(); _maskSrv.Dispose(); _mask.Dispose();
        _compositeUav.Dispose(); _compositeSrv.Dispose(); _composite.Dispose();
        _scratchSrv.Dispose(); _scratch.Dispose();
        _selSrv.Dispose(); _sel.Dispose();
        _lineVb?.Dispose();
    }
}
