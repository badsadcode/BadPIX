// BadPIX canvas shaders: brush dabs, stroke merge, and the canvas display.
//
// Layer pixels live in a Texture2DArray, one slice per 256x256 tile, slice = ty * tilesX + tx.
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

// Straight-alpha merge of a stroke into a pixel. mode 0 = paint, 1 = erase.
float4 Merge(float4 dst, float strokeAlpha, uint mode, float3 color)
{
    if (strokeAlpha <= 0) return dst;
    if (mode == 1) return float4(dst.rgb, dst.a * (1 - strokeAlpha));
    float outA = strokeAlpha + dst.a * (1 - strokeAlpha);
    if (outA <= 0) return 0;
    float k = dst.a * (1 - strokeAlpha);
    return float4((color * strokeAlpha + dst.rgb * k) / outA, outA);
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
};

RWTexture2DArray<float> MaskOut : register(u0);

[numthreads(8, 8, 1)]
void CSDab(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= DabSize.x || (int)id.y >= DabSize.y) return;
    int2 p = DabOrigin + (int2)id.xy;
    if (p.x < 0 || p.y < 0 || p.x >= DabDocSize.x || p.y >= DabDocSize.y) return;
    float2 d = (float2)p + 0.5 - DabCenter;
    float cov = Coverage(sqrt(dot(d, d)), DabRadius, DabHardness);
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
    uint   MergeSlice;
    uint   MergeMode;
    uint2  MergePad;
};

Texture2D<float4>      OldTile  : register(t0);
Texture2DArray<float>  MaskIn   : register(t1);

float4 PSMerge(VSOut i) : SV_Target
{
    int2 p = (int2)i.pos.xy;
    float4 dst = OldTile.Load(int3(p, 0));
    float sa = MaskIn.Load(int4(p, MergeSlice, 0)) * MergeColor.a;
    return Merge(dst, sa, MergeMode, MergeColor.rgb);
}

// ---------------------------------------------------------------- display: document -> window

cbuffer DisplayConstants : register(b0)
{
    float4 ScreenToDocA;  // M11 M12 M21 M22 (System.Numerics row-vector convention)
    float4 ScreenToDocB;  // M31 M32, zoom, mip level for zoomed-out views
    float4 StrokeColor;   // rgb, a = stroke opacity
    uint   TilesX;
    uint   TilesY;
    int    DocW;
    int    DocH;
    uint   StrokeActive;
    uint   StrokeMode;
    uint   Nearest;       // 1 = crisp pixels (high zoom)
    uint   DispPad;
    float4 Cursor;        // x, y (window pixels), radius (window pixels), visible
    float4 Workspace;     // colour around the canvas
};

Texture2DArray<float4> Layer      : register(t0);
Texture2DArray<float>  StrokeMask : register(t1);
SamplerState           Trilinear  : register(s0);

uint SliceOf(int2 p) { return ((uint)p.y / TILE) * TilesX + (uint)p.x / TILE; }

// One document texel with the live stroke merged in, premultiplied for filtering.
float4 Texel(int2 p)
{
    p = clamp(p, int2(0, 0), int2(DocW - 1, DocH - 1));
    uint slice = SliceOf(p);
    int2 local = p % TILE;
    float4 c = Layer.Load(int4(local, slice, 0));
    if (StrokeActive != 0)
        c = Merge(c, StrokeMask.Load(int4(local, slice, 0)) * StrokeColor.a, StrokeMode, StrokeColor.rgb);
    return float4(c.rgb * c.a, c.a);
}

float4 PSDisplay(VSOut i) : SV_Target
{
    float2 s = i.pos.xy;
    float2 doc = float2(s.x * ScreenToDocA.x + s.y * ScreenToDocA.z + ScreenToDocB.x,
                        s.x * ScreenToDocA.y + s.y * ScreenToDocA.w + ScreenToDocB.y);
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
            // Zoomed out: the tile's mipmaps (the live stroke is shown at full resolution until it is committed).
            int2 p = (int2)floor(doc);
            uint slice = SliceOf(p);
            float2 uv = (doc - (float2)(p / TILE * TILE)) / TILE;
            float4 c = Layer.SampleLevel(Trilinear, float3(uv, slice), ScreenToDocB.w);
            if (StrokeActive != 0)
                c = Merge(c, StrokeMask.Load(int4(p % TILE, slice, 0)) * StrokeColor.a, StrokeMode, StrokeColor.rgb);
            pm = float4(c.rgb * c.a, c.a);
        }
        rgb = pm.rgb + checker * (1 - pm.a);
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
