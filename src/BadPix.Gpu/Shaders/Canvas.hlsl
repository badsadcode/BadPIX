// BadPIX canvas shaders: brush dabs, stroke merge, and the canvas display.
//
// Layer tiles live in a shared pool of texture-array "pages"; the composite of all layers lives in a full-grid
// Texture2DArray, one slice per 256x256 tile, slice = ty * tilesX + tx.
// Colours are straight (not premultiplied) alpha, blended on the stored sRGB-encoded values ("Encoded" blend space).
// The brush maths MUST stay identical to BadPix.Core/Brush.cs (BrushMath): tests compare GPU against that CPU reference.

#define TILE 256

// ---------------------------------------------------------------- shared brush maths (mirror of BrushMath)

float Coverage(float dist, float radius, float hardness)
{
    float edge = saturate(radius - dist + 0.5);
    if (edge <= 0) return 0;
    if (hardness >= 0.999) return edge;
    float t = dist / max(radius, 0.5);
    float s = saturate((t - hardness) / (1 - hardness));
    return edge * (1 - s * s * (3 - 2 * s));
}

// Straight-alpha merge of a stroke into a pixel. mode 0 = paint, 1 = erase. lockAlpha keeps the pixel's transparency.
float4 Merge(float4 dst, float strokeAlpha, uint mode, float3 color, bool lockAlpha)
{
    if (strokeAlpha <= 0) return dst;
    if (lockAlpha)
    {
        if (mode == 1 || dst.a <= 0) return dst;
        return float4(dst.rgb + (color - dst.rgb) * strokeAlpha, dst.a);
    }
    if (mode == 1) return float4(dst.rgb, dst.a * (1 - strokeAlpha));
    float outA = strokeAlpha + dst.a * (1 - strokeAlpha);
    if (outA <= 0) return 0;
    float k = dst.a * (1 - strokeAlpha);
    return float4((color * strokeAlpha + dst.rgb * k) / outA, outA);
}

// ---------------------------------------------------------------- blend modes (mirror of BadPix.Core/Blend.cs, W3C)

float HardLightC(float cb, float cs) { return cs <= 0.5 ? cb * 2 * cs : (cb + (2 * cs - 1) - cb * (2 * cs - 1)); }

float SoftLightC(float cb, float cs)
{
    if (cs <= 0.5) return cb - (1 - 2 * cs) * cb * (1 - cb);
    float d = cb <= 0.25 ? ((16 * cb - 12) * cb + 4) * cb : sqrt(cb);
    return cb + (2 * cs - 1) * (d - cb);
}

float BlendC(uint m, float cb, float cs)
{
    switch (m)
    {
        case 1: return cb * cs;                                   // multiply
        case 2: return cb + cs - cb * cs;                         // screen
        case 3: return HardLightC(cs, cb);                        // overlay
        case 4: return min(cb, cs);                               // darken
        case 5: return max(cb, cs);                               // lighten
        case 6: return cb <= 0 ? 0 : (cs >= 1 ? 1 : min(1, cb / (1 - cs)));       // colour dodge
        case 7: return cb >= 1 ? 1 : (cs <= 0 ? 0 : 1 - min(1, (1 - cb) / cs));   // colour burn
        case 8: return HardLightC(cb, cs);                        // hard light
        case 9: return SoftLightC(cb, cs);                        // soft light
        case 10: return abs(cb - cs);                             // difference
        case 11: return cb + cs - 2 * cb * cs;                    // exclusion
        case 12: return min(1, cb + cs);                          // add
        default: return cs;                                       // normal
    }
}

// Source over backdrop, both straight alpha, with blend mode and opacity (BlendMath.Over).
float4 Over(float4 b, float4 s, uint mode, float opacity)
{
    float sa = s.a * opacity;
    if (sa <= 0) return b;
    float3 mixed = float3(BlendC(mode, b.r, s.r), BlendC(mode, b.g, s.g), BlendC(mode, b.b, s.b));
    float3 cs = (1 - b.a) * s.rgb + b.a * mixed;
    float oa = sa + b.a * (1 - sa);
    if (oa <= 0) return 0;
    float k = b.a * (1 - sa);
    return float4((cs * sa + b.rgb * k) / oa, oa);
}

// ---------------------------------------------------------------- dab: accumulate one dab into the stroke mask

cbuffer DabConstants : register(b0)
{
    float2 DabCenter;
    float  DabRadius;
    float  DabHardness;
    float  DabFlow;
    uint   DabTilesX;
    int2   DabOrigin;     // top-left document pixel of the dab's box
    int2   DabSize;       // box size in pixels
    int2   DabDocSize;    // document size: pixels outside are never touched
    float  DabCos;        // the tip's own frame (BrushMath.DabCoverage)
    float  DabSin;
    float  DabRoundness;
    float  DabLod;        // which tip mip level (BrushTip.LodFor)
    uint   DabUseTip;     // 0 = the procedural round tip, 1 = TipTex
    uint   DabTipSize;
    uint   DabTipLevels;
    uint   DabPad;
};

RWTexture2DArray<float> MaskOut : register(u0);
Texture2D<float> TipTex : register(t0);   // tip image with mips (BrushTip); read by hand, like the CPU

float TipAt(int level, int x, int y)
{
    int n = (int)(DabTipSize >> level);
    return (x < 0 || y < 0 || x >= n || y >= n) ? 0 : TipTex.Load(int3(x, y, level));
}

float TipBilinear(int level, float u, float v)
{
    int n = (int)(DabTipSize >> level);
    float fx = u * n - 0.5, fy = v * n - 0.5;
    int x0 = (int)floor(fx), y0 = (int)floor(fy);
    float tx = fx - x0, ty = fy - y0;
    float top = TipAt(level, x0, y0) + (TipAt(level, x0 + 1, y0) - TipAt(level, x0, y0)) * tx;
    float bottom = TipAt(level, x0, y0 + 1) + (TipAt(level, x0 + 1, y0 + 1) - TipAt(level, x0, y0 + 1)) * tx;
    return top + (bottom - top) * ty;
}

float TipSample(float u, float v, float lod)
{
    if (u <= 0 || v <= 0 || u >= 1 || v >= 1) return 0;
    int l0 = (int)lod, l1 = min(l0 + 1, (int)DabTipLevels - 1);
    float a = TipBilinear(l0, u, v);
    float t = lod - l0;
    return (t <= 0 || l1 == l0) ? a : a + (TipBilinear(l1, u, v) - a) * t;
}

// Mirror of BrushMath.DabCoverage.
float DabCoverage(float2 pt)
{
    float2 d = pt - DabCenter;
    float lx = d.x * DabCos + d.y * DabSin, ly = (d.y * DabCos - d.x * DabSin) / DabRoundness;
    if (DabUseTip == 0) return Coverage(sqrt(lx * lx + ly * ly), DabRadius, DabHardness);
    return TipSample(lx / (2 * DabRadius) + 0.5, ly / (2 * DabRadius) + 0.5, DabLod);
}

[numthreads(8, 8, 1)]
void CSDab(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= DabSize.x || (int)id.y >= DabSize.y) return;
    int2 p = DabOrigin + (int2)id.xy;
    if (p.x < 0 || p.y < 0 || p.x >= DabDocSize.x || p.y >= DabDocSize.y) return;
    float cov = DabCoverage((float2)p + 0.5);
    if (cov <= 0) return;
    uint3 at = uint3((uint2)p % TILE, ((uint)p.y / TILE) * DabTilesX + (uint)p.x / TILE);
    float m = MaskOut[at];
    MaskOut[at] = m + (1 - m) * cov * DabFlow;
}

// ---------------------------------------------------------------- full-screen triangle

struct VSOut { float4 pos : SV_Position; };

VSOut VSFull(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

// ---------------------------------------------------------------- merge: old tile + stroke mask -> new tile

cbuffer MergeConstants : register(b0)
{
    float4 MergeColor;    // rgb = brush colour, a = stroke opacity
    uint   MergeMaskSlice; // the tile's index in the full-grid stroke mask
    uint   MergeMode;
    uint   MergeLockAlpha;
    uint   MergeUseSel;    // 1 = the stroke is clipped by the selection
    float  MergeGrainScale;
    float  MergeGrainStrength;
    uint   MergeGrainOn;
    int    MergeTileX0;    // the tile's position in document pixels (for the grain)
    int    MergeTileY0;
    int3   MergePad;
};

// Paper grain, tiling 256² (mirror of BadPix.Core Grain.Sample / Grain.Factor): read by hand, wrapping.
#define GRAIN 256
float GrainAt(Texture2D<float> g, int x, int y) { return g.Load(int3(x & (GRAIN - 1), y & (GRAIN - 1), 0)); }
float GrainFactorOf(Texture2D<float> g, float2 pos, float scale, float strength)
{
    float fx = pos.x / scale - 0.5, fy = pos.y / scale - 0.5;
    int x0 = (int)floor(fx), y0 = (int)floor(fy);
    float tx = fx - x0, ty = fy - y0;
    float top = GrainAt(g, x0, y0) + (GrainAt(g, x0 + 1, y0) - GrainAt(g, x0, y0)) * tx;
    float bottom = GrainAt(g, x0, y0 + 1) + (GrainAt(g, x0 + 1, y0 + 1) - GrainAt(g, x0, y0 + 1)) * tx;
    return 1 - strength * (1 - (top + (bottom - top) * ty));
}

Texture2D<float4>      OldTile  : register(t0);
Texture2DArray<float>  MaskIn   : register(t1);
Texture2DArray<float>  SelIn    : register(t2);
Texture2D<float>       MergeGrain : register(t3);

float4 PSMerge(VSOut i) : SV_Target
{
    int2 p = (int2)i.pos.xy;
    float4 dst = OldTile.Load(int3(p, 0));
    float sa = MaskIn.Load(int4(p, MergeMaskSlice, 0)) * MergeColor.a;
    if (MergeUseSel != 0) sa *= SelIn.Load(int4(p, MergeMaskSlice, 0));
    if (MergeGrainOn != 0) sa *= GrainFactorOf(MergeGrain, float2(MergeTileX0 + p.x + 0.5, MergeTileY0 + p.y + 0.5), MergeGrainScale, MergeGrainStrength);
    return Merge(dst, sa, MergeMode, MergeColor.rgb, MergeLockAlpha != 0);
}

// ---------------------------------------------------------------- composite: the layer tree of a tile -> composite tile
//
// Layer and mask tiles live in "pages" (texture arrays of PAGE slots). Every layer/mask has an indirection table
// (tile -> slot + 1, 0 = empty) inside one buffer. Tables cover the document's "reach": the canvas plus one canvas
// size on every side (layers keep pixels moved off the canvas), so a table is 3 x 3 canvases of tiles. The CPU flattens the visible layer tree into a list of ops
// (layer / begin group / end group / adjustment); one thread per pixel runs the list with a small stack for groups.
// Mirror of BadPix.Core/ReferenceCompositor.cs.

#define PAGE 512
#define OP_LAYER 0
#define OP_BEGIN 1
#define OP_END 2
#define OP_ADJUST 3
#define LUT_SIZE 1024
#define NO_TABLE 0xFFFFFFFF
#define MAX_DEPTH 8

struct Op
{
    uint  Kind;
    uint  Ind;       // pixel table (layers)
    uint  MaskInd;   // mask table, or NO_TABLE
    float Opacity;
    uint  Blend;
    uint  Flags;     // 1 = alpha locked, 2 = pass-through group, 4 = live stroke on pixels, 8 = live stroke on mask,
                     // 16 = shown through a transform (move / free transform preview),
                     // 32 = adjustment is hue/saturation (parameters in InvRow0.xyz), else a lookup table at Ind
    uint2 Pad;
    float4 InvRow0;  // document -> source transform rows (projective), used with flag 16
    float4 InvRow1;
    float4 InvRow2;
};

cbuffer CompositeConstants : register(b0)
{
    uint   CTilesX;
    int    CDocW;
    int    CDocH;
    uint   COpCount;
    uint   CStrokeMode;     // 0 paint, 1 erase
    float  CStrokeOpacity;
    uint   CUseSel;         // 1 = the live stroke is clipped by the selection
    uint   CTilesY;
    float4 CStrokeColor;
    float  CGrainScale;
    float  CGrainStrength;
    uint   CGrainOn;
    uint   CPad2;
};

StructuredBuffer<uint> TileList : register(t0);
StructuredBuffer<uint> Indirect : register(t1);
StructuredBuffer<Op>   Ops      : register(t2);
Texture2DArray<float>  CMask    : register(t3);
Texture2DArray<float4> Page0 : register(t4);
Texture2DArray<float4> Page1 : register(t5);
Texture2DArray<float4> Page2 : register(t6);
Texture2DArray<float4> Page3 : register(t7);
Texture2DArray<float4> Page4 : register(t8);
Texture2DArray<float4> Page5 : register(t9);
Texture2DArray<float4> Page6 : register(t10);
Texture2DArray<float4> Page7 : register(t11);
Texture2DArray<float>  CSel  : register(t12);
StructuredBuffer<float4> Luts : register(t13);   // adjustment lookup tables, LUT_SIZE entries each, rgb per entry
Texture2D<float> CGrain : register(t14);         // the live stroke's paper grain
RWTexture2DArray<unorm float4> CompositeOut : register(u0);

float StrokeAlpha(uint tile, int2 local)
{
    float a = CMask.Load(int4(local, tile, 0)) * CStrokeOpacity;
    if (CUseSel != 0) a *= CSel.Load(int4(local, tile, 0));
    if (CGrainOn != 0)
    {
        float2 pos = float2((tile % CTilesX) * TILE + local.x + 0.5, (tile / CTilesX) * TILE + local.y + 0.5);
        a *= GrainFactorOf(CGrain, pos, CGrainScale, CGrainStrength);
    }
    return a;
}

float4 LoadSlot(uint slot, int2 p)
{
    int4 at = int4(p, slot % PAGE, 0);
    switch (slot / PAGE)
    {
        case 0: return Page0.Load(at);
        case 1: return Page1.Load(at);
        case 2: return Page2.Load(at);
        case 3: return Page3.Load(at);
        case 4: return Page4.Load(at);
        case 5: return Page5.Load(at);
        case 6: return Page6.Load(at);
        case 7: return Page7.Load(at);
    }
    return 0;
}

// Pass-through groups: fade from the plain backdrop to the backdrop-with-children by t (BlendMath.LerpPremul).
float4 LerpPremul(float4 a, float4 b, float t)
{
    float pa = a.a + (b.a - a.a) * t;
    if (pa <= 0) return 0;
    float3 rgb = (a.rgb * a.a + (b.rgb * b.a - a.rgb * a.a) * t) / pa;
    return float4(rgb, pa);
}

// Where a canvas tile's entry is in a (reach-sized) table.
uint TableOf(uint tile)
{
    return (tile / CTilesX + CTilesY) * (3 * CTilesX) + tile % CTilesX + CTilesX;
}

// A layer/mask pixel at document coordinates, across tiles, also beyond the canvas (within reach); outside the reach:
// transparent (pixels) or white (masks).
float4 LoadDoc(uint ind, int2 p, bool white)
{
    float4 def = white ? float4(1, 1, 1, 1) : float4(0, 0, 0, 0);
    int2 q = p + int2(CTilesX, CTilesY) * TILE;   // shifted so the reach starts at 0
    if (q.x < 0 || q.y < 0 || q.x >= (int)(3 * CTilesX * TILE) || q.y >= (int)(3 * CTilesY * TILE)) return def;
    uint t = ((uint)q.y / TILE) * (3 * CTilesX) + (uint)q.x / TILE;
    uint slot = Indirect[ind + t];
    return slot != 0 ? LoadSlot(slot - 1, q % TILE) : def;
}

// Bilinear on premultiplied values at a document point (pixel centres at +0.5): mirror of BadPix.Core Resample.Bilinear.
float4 SampleDoc(uint ind, float2 q, bool white)
{
    float2 f = q - 0.5;
    int2 b = (int2)floor(f);
    float2 t = f - b;
    float4 c00 = LoadDoc(ind, b, white), c10 = LoadDoc(ind, b + int2(1, 0), white);
    float4 c01 = LoadDoc(ind, b + int2(0, 1), white), c11 = LoadDoc(ind, b + int2(1, 1), white);
    float4 p = float4(c00.rgb * c00.a, c00.a) * (1 - t.x) * (1 - t.y) + float4(c10.rgb * c10.a, c10.a) * t.x * (1 - t.y)
             + float4(c01.rgb * c01.a, c01.a) * (1 - t.x) * t.y + float4(c11.rgb * c11.a, c11.a) * t.x * t.y;
    return p.a > 0 ? float4(p.rgb / p.a, p.a) : float4(0, 0, 0, 0);
}

float2 SourcePoint(Op op, float2 d)
{
    float3 h = float3(d, 1);
    float w = dot(op.InvRow2.xyz, h);
    return float2(dot(op.InvRow0.xyz, h), dot(op.InvRow1.xyz, h)) / w;
}

float MaskValue(Op op, uint tile, int2 local)
{
    if (op.MaskInd == NO_TABLE) return 1;
    uint slot = Indirect[op.MaskInd + TableOf(tile)];
    float v = slot != 0 ? LoadSlot(slot - 1, local).r : 1;
    if ((op.Flags & 8) != 0)   // the live stroke paints into this mask (always "paint", in grey)
        v = Merge(float4(v, v, v, 1), StrokeAlpha(tile, local), 0, CStrokeColor.rgb, false).r;
    return v;
}

// ---- adjustments (mirror of BadPix.Core/Adjustments.cs, AdjustmentMath)

// A lookup table read with linear interpolation (AdjustmentMath.Sample).
float LutAt(uint start, uint ch, float v)
{
    float x = saturate(v) * (LUT_SIZE - 1);
    uint i = min((uint)x, LUT_SIZE - 2);
    float t = x - i;
    float a = Luts[start + i][ch], b = Luts[start + i + 1][ch];
    return a + (b - a) * t;
}

float3 RgbToHsl(float3 c)
{
    float mx = max(c.r, max(c.g, c.b)), mn = min(c.r, min(c.g, c.b));
    float l = (mx + mn) / 2, d = mx - mn;
    if (d <= 1e-6) return float3(0, 0, l);
    float s = d / (1 - abs(2 * l - 1));
    float h = mx == c.r ? (c.g - c.b) / d : (mx == c.g ? (c.b - c.r) / d + 2 : (c.r - c.g) / d + 4);
    h /= 6;
    if (h < 0) h += 1;
    return float3(h, saturate(s), l);
}

float HslCh(float n, float3 hsl)
{
    float c = (1 - abs(2 * hsl.z - 1)) * hsl.y;
    float k = fmod(n + hsl.x * 12, 12);
    return hsl.z - c / 2 * max(-1, min(min(k - 3, 9 - k), 1));
}

// p = hue / 360, saturation, lightness (AdjustmentMath.HueSat)
float3 HueSat(float3 c, float3 p)
{
    float3 hsl = RgbToHsl(c);
    hsl.x += p.x;
    hsl.x -= floor(hsl.x);
    hsl.y = saturate(hsl.y * (1 + p.y));
    float3 r = float3(HslCh(0, hsl), HslCh(8, hsl), HslCh(4, hsl));
    if (p.z > 0) r += (1 - r) * p.z;
    else if (p.z < 0) r *= 1 + p.z;
    return saturate(r);
}

// An adjustment layer over the backdrop: alpha unchanged (AdjustmentMath.Composite).
float4 Adjust(float4 acc, Op op, float t)
{
    if (acc.a <= 0 || t <= 0) return acc;
    float3 a = (op.Flags & 32) != 0 ? HueSat(acc.rgb, op.InvRow0.xyz)
                                    : float3(LutAt(op.Ind, 0, acc.r), LutAt(op.Ind, 1, acc.g), LutAt(op.Ind, 2, acc.b));
    float3 mixed = float3(BlendC(op.Blend, acc.r, a.r), BlendC(op.Blend, acc.g, a.g), BlendC(op.Blend, acc.b, a.b));
    return float4(acc.rgb + (mixed - acc.rgb) * t, acc.a);
}

[numthreads(8, 8, 1)]
void CSComposite(uint3 id : SV_DispatchThreadID)
{
    uint tile = TileList[id.z];
    int2 local = (int2)id.xy;
    int2 p = int2(tile % CTilesX, tile / CTilesX) * TILE + local;
    float4 acc = 0;
    if (p.x < CDocW && p.y < CDocH)
    {
        float4 stack[MAX_DEPTH];
        uint sp = 0;
        for (uint i = 0; i < COpCount; i++)
        {
            Op op = Ops[i];
            if (op.Kind == OP_LAYER && (op.Flags & 16) != 0)
            {
                // Previewing a move / transform: sample the layer (and its mask) through the inverse transform.
                float2 q = SourcePoint(op, (float2)p + 0.5);
                float4 c = SampleDoc(op.Ind, q, false);
                float m = op.MaskInd == NO_TABLE ? 1 : SampleDoc(op.MaskInd, q, true).r;
                if (c.a > 0) acc = Over(acc, c, op.Blend, op.Opacity * m);
            }
            else if (op.Kind == OP_LAYER)
            {
                uint slot = Indirect[op.Ind + TableOf(tile)];
                float4 c = slot != 0 ? LoadSlot(slot - 1, local) : float4(0, 0, 0, 0);
                if ((op.Flags & 4) != 0)
                    c = Merge(c, StrokeAlpha(tile, local), CStrokeMode, CStrokeColor.rgb, (op.Flags & 1) != 0);
                if (c.a > 0) acc = Over(acc, c, op.Blend, op.Opacity * MaskValue(op, tile, local));
            }
            else if (op.Kind == OP_ADJUST)
            {
                acc = Adjust(acc, op, op.Opacity * MaskValue(op, tile, local));
            }
            else if (op.Kind == OP_BEGIN)
            {
                stack[min(sp, MAX_DEPTH - 1)] = acc;
                sp++;
                if ((op.Flags & 2) == 0) acc = 0;   // isolated group: children start from transparent
            }
            else
            {
                sp--;
                float4 backdrop = stack[min(sp, MAX_DEPTH - 1)];
                float t = op.Opacity * MaskValue(op, tile, local);
                acc = (op.Flags & 2) != 0 ? LerpPremul(backdrop, acc, t) : Over(backdrop, acc, op.Blend, t);
            }
        }
    }
    CompositeOut[uint3(local, tile)] = acc;
}

// ---------------------------------------------------------------- mipmaps of the composite (zoomed-out views, previews)
//
// Made here rather than with GenerateMips: Windows' software renderer (WARP) only made them for the first array slice,
// and here the average can be weighted by alpha, so transparent pixels don't darken their neighbours' colour.

cbuffer MipConstants : register(b0)
{
    uint MipSize;     // edge of the level being made
    uint3 MipPad;
};

StructuredBuffer<uint> MipTiles : register(t0);   // which tiles (array slices) to update
Texture2DArray<float4> MipSrc   : register(t1);   // the level above (one mip, all slices)
RWTexture2DArray<unorm float4> MipDst : register(u0);

[numthreads(8, 8, 1)]
void CSMip(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= MipSize || id.y >= MipSize) return;
    uint t = MipTiles[id.z];
    int2 p = (int2)id.xy * 2;
    float4 a = MipSrc.Load(int4(p, t, 0)), b = MipSrc.Load(int4(p + int2(1, 0), t, 0));
    float4 c = MipSrc.Load(int4(p + int2(0, 1), t, 0)), d = MipSrc.Load(int4(p + int2(1, 1), t, 0));
    float A = a.a + b.a + c.a + d.a;
    float3 rgb = A > 0 ? (a.rgb * a.a + b.rgb * b.a + c.rgb * c.a + d.rgb * d.a) / A : 0;
    MipDst[uint3(id.xy, t)] = float4(rgb, A / 4);
}

// ---------------------------------------------------------------- display: document -> window

cbuffer DisplayConstants : register(b0)
{
    float4 ScreenToDocA;  // M11 M12 M21 M22 (System.Numerics row-vector convention)
    float4 ScreenToDocB;  // M31 M32, zoom, mip level for zoomed-out views
    uint   TilesX;
    uint   TilesY;
    int    DocW;
    int    DocH;
    uint   Nearest;       // 1 = crisp pixels (high zoom)
    uint   HasSel;        // 1 = draw marching ants along the selection edge
    uint   AntPhase;      // animates the ants
    uint   ColorManaged;  // 1 = convert the picture's colours to the monitor's (DispLut + DispMatrix)
    float4 Cursor;        // x, y (window pixels), radius (window pixels), visible
    float4 Workspace;     // colour around the canvas
    float4 CropRect;      // document rectangle kept by the crop tool (x0, y0, x1, y1); x1 < x0 = no crop shown
    float4 DispMatrix[3]; // picture linear RGB → monitor linear RGB (rows; w unused)
};

Texture2DArray<float4> Composite : register(t0);
Texture2DArray<float>  Sel       : register(t1);
StructuredBuffer<float4> DispLut : register(t2);   // ColorTransform.GpuTables: 1024 decode entries, then 4096 encode
SamplerState           Trilinear : register(s0);

// Colour management for the display (mirror of BadPix.Core ColorTransform): the picture's tone curves to linear light,
// the matrix to the monitor's primaries, the monitor's inverse curves (sampled on a cube-root scale).
#define DEC_N 1024
#define ENC_N 4096
float DecodeC(uint ch, float v)
{
    float x = saturate(v) * (DEC_N - 1);
    uint i = min((uint)x, DEC_N - 2);
    return lerp(DispLut[i][ch], DispLut[i + 1][ch], x - i);
}
float EncodeC(uint ch, float y)
{
    float x = pow(saturate(y), 1.0 / 3.0) * (ENC_N - 1);
    uint i = min((uint)x, ENC_N - 2);
    return lerp(DispLut[DEC_N + i][ch], DispLut[DEC_N + i + 1][ch], x - i);
}
float3 ToMonitor(float3 c)
{
    float3 lin = float3(DecodeC(0, c.r), DecodeC(1, c.g), DecodeC(2, c.b));
    float3 m = float3(dot(DispMatrix[0].xyz, lin), dot(DispMatrix[1].xyz, lin), dot(DispMatrix[2].xyz, lin));
    return float3(EncodeC(0, m.r), EncodeC(1, m.g), EncodeC(2, m.b));
}

uint SliceOf(int2 p) { return ((uint)p.y / TILE) * TilesX + (uint)p.x / TILE; }

// One composited texel, premultiplied for filtering.
float4 Texel(int2 p)
{
    p = clamp(p, int2(0, 0), int2(DocW - 1, DocH - 1));
    float4 c = Composite.Load(int4(p % TILE, SliceOf(p), 0));
    return float4(c.rgb * c.a, c.a);
}

float2 ToDoc(float2 s)
{
    return float2(s.x * ScreenToDocA.x + s.y * ScreenToDocA.z + ScreenToDocB.x,
                  s.x * ScreenToDocA.y + s.y * ScreenToDocA.w + ScreenToDocB.y);
}

// Is the document point inside the selection (more than half selected)?
bool Selected(float2 doc)
{
    if (doc.x < 0 || doc.y < 0 || doc.x >= DocW || doc.y >= DocH) return false;
    int2 p = (int2)floor(doc);
    return Sel.Load(int4(p % TILE, SliceOf(p), 0)) >= 0.5;
}

float4 PSDisplay(VSOut i) : SV_Target
{
    float2 s = i.pos.xy;
    float2 doc = ToDoc(s);
    float3 rgb = Workspace.rgb;

    if (doc.x >= 0 && doc.y >= 0 && doc.x < DocW && doc.y < DocH)
    {
        // Transparency checkerboard, in window space so it stays calm while zooming.
        int2 cell = (int2)floor(s / 8);
        float3 checker = ((cell.x + cell.y) & 1) ? float3(0.80, 0.80, 0.80) : float3(0.95, 0.95, 0.95);
        float4 pm;
        float zoom = ScreenToDocB.z;
        if (Nearest != 0)
        {
            pm = Texel((int2)floor(doc));
        }
        else if (zoom >= 1)
        {
            // Bilinear by hand across tile edges, so there are no seams between tiles.
            float2 t = doc - 0.5;
            int2 b = (int2)floor(t);
            float2 f = t - b;
            pm = lerp(lerp(Texel(b), Texel(b + int2(1, 0)), f.x), lerp(Texel(b + int2(0, 1)), Texel(b + int2(1, 1)), f.x), f.y);
        }
        else
        {
            // Zoomed out: the composite's mipmaps.
            int2 p = (int2)floor(doc);
            float2 uv = (doc - (float2)(p / TILE * TILE)) / TILE;
            float4 c = Composite.SampleLevel(Trilinear, float3(uv, SliceOf(p)), ScreenToDocB.w);
            pm = float4(c.rgb * c.a, c.a);
        }
        rgb = pm.rgb + checker * (1 - pm.a);
        if (ColorManaged != 0) rgb = ToMonitor(rgb);
    }
    // Crop tool: everything that will be cut away is dimmed.
    if (CropRect.z > CropRect.x && (doc.x < CropRect.x || doc.y < CropRect.y || doc.x >= CropRect.z || doc.y >= CropRect.w))
        rgb *= 0.35;

    // Marching ants: where this screen pixel and its right or lower neighbour fall on different sides of the edge.
    if (HasSel != 0)
    {
        bool here = Selected(doc);
        if (here != Selected(ToDoc(s + float2(1, 0))) || here != Selected(ToDoc(s + float2(0, 1))))
        {
            uint dash = ((uint)(s.x + s.y) / 4 + AntPhase) & 1;
            rgb = dash ? float3(0, 0, 0) : float3(1, 1, 1);
        }
    }

    // Brush outline: a dark ring with a light ring inside, visible on any colour.
    if (Cursor.w > 0)
    {
        float d = abs(length(s - Cursor.xy) - Cursor.z);
        float dark = saturate(1.5 - d);
        float light = saturate(1.0 - abs(length(s - Cursor.xy) - (Cursor.z - 1.5)));
        rgb = lerp(rgb, float3(0.05, 0.05, 0.06), dark * 0.85);
        rgb = lerp(rgb, float3(1, 1, 1), light * 0.7);
    }
    return float4(rgb, 1);
}

// ---------------------------------------------------------------- overlay lines (shapes being drawn, lasso path)

cbuffer LineConstants : register(b0)
{
    float2 LViewSize;
    uint   LPhase;
    uint   LSolid;   // 1 = one solid colour (LColor) instead of black-and-white dashes
    float4 LColor;
};

struct LineOut { float4 pos : SV_Position; };

LineOut VSLine(float2 p : POSITION)
{
    LineOut o;
    o.pos = float4(p.x / LViewSize.x * 2 - 1, 1 - p.y / LViewSize.y * 2, 0, 1);
    return o;
}

float4 PSLine(LineOut i) : SV_Target
{
    if (LSolid != 0) return LColor;
    uint dash = ((uint)(i.pos.x + i.pos.y) / 4 + LPhase) & 1;
    return dash ? float4(0, 0, 0, 1) : float4(1, 1, 1, 1);
}
