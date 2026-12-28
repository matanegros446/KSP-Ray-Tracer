// RayTracerGICore.hlsl: body of the KSP Ray Tracer tracer, shared by:
//   RayTracerGI.compute    software BVH, compiled with FXC (Direct3D 11 and 12).
//   RayTracerGIRT.compute  defines KSPRT_HWRT; shadows, visibility, GI and reflections use hardware ray tracing
//                          (DXC, Shader Model 6.5, DXR 1.1). Only runs on Direct3D 12.
// The #pragma kernel directives are in each .compute.

#if defined(KSPRT_HWRT)
#include "UnityRayQuery.cginc"
RaytracingAccelerationStructure _PTAccel;
// Instance masks (HardwareRT.cs): 1 craft, 2 terrain / Parallax / KSC ground, 4 water, 8 buildings.
#define PT_MASK_TERRAIN 0x02
#endif


#define STACK_SIZE 64
#define DEFAULT_RAY_BUDGET 1024   // steps per ray (visited nodes + tested triangles) if the DLL sends no other value
#define KIND_STANDARD 0
#define KIND_TERRAIN 1
#define KIND_WATER 2
#define SKY_DIST 60000.0

struct BVHNode  { float3 bmin; int leftFirst; float3 bmax; int count; };
struct Tri      { float3 v0; float3 e1; float3 e2; };
struct TriAttr  { float3 n0; float3 n1; float3 n2; float2 uv0; float2 uv1; float2 uv2; uint c0; uint c1; uint c2; int sub; };
struct Material { float4 color; float4 st; float4 spec; int texSlice; int kind; int pad0; int pad1; };
struct Instance { float4 r0; float4 r1; float4 r2; int nodeOffset; int triOffset; int matOffset; int category; };

StructuredBuffer<BVHNode>  _Nodes;
StructuredBuffer<Tri>      _Tris;
StructuredBuffer<TriAttr>  _Attrs;
StructuredBuffer<Material> _Materials;
StructuredBuffer<Instance> _Instances;
StructuredBuffer<BVHNode>  _TlasNodes;
int _InstanceCount;

Texture2DArray<float4> _AlbedoArray;
SamplerState linear_repeat_sampler;
TextureCube<float4> _EnvCube;
SamplerState linear_clamp_sampler;

float4x4 _InvVP;
float4x4 _CurrentVP;
float4 _FrameParams;     // frame, flipY, reversedZ, valid history
float4 _SunDir;
float4 _SunColor;
float4 _SkyColor;
float4 _GroundColor;
float4 _Up;
float4 _PTParams;        // -, ray length (m), -, -
float4 _PTParams2;       // -, project in gamma space, sky intensity, -

float4 _FullSize;        // w, h, 1/w, 1/h (screen resolution)
float4 _TraceSize;       // w, h, 1/w, 1/h (tracing resolution)
int _Scale;              // screen pixels per traced pixel (2 = half resolution, 4 = quarter)
int _TileOffsetY;        // GITrace is dispatched in several horizontal bands (short dispatches for the driver)
float4 _GIRays;          // ray length: diffuse, shadow, shadow at the bounce, reflection (m)
float4x4 _PrevVP;
float4x4 _VesselReproj;
float4 _WorldDelta;
float4 _GIParams;        // max pixel distance, multiple bounces, minimum temporal alpha, max samples
float4 _GIParams2;       // GI intensity, reflections, ambient replacement, how much direct sunlight the traced shadow removes
float4 _GIParams3;       // half and half compare: where the line goes (0 = off), -, -, traced shadows
float4 _GIParams4;       // debug view (0 normal, 1 indirect light, 2 albedo, 3 shadows, 4 reflections, 5 cost), max steps per ray
float4 _AmbientColor;    // RenderSettings.ambientLight (what KSP adds as flat ambient)
float4 _TextureParams;   // texture size, max mip, angular footprint per traced pixel, -
// x: captured G-buffer, y: sampled diagnostics, z: debug split, w: reserved.
float4 _DeferredParams;
Texture2D<float4> _GBuffer0;
Texture2D<float4> _GBuffer1;
Texture2D<float4> _GBuffer2;
Texture2D<float4> _GuideNormal; // rgb smooth normal (without the KSC's PBR relief), encoded; a = 1 where the detail changed it
float4 _GIParams5;       // diffuse samples, shadow samples, reflection samples, strength of the directional light (relief in bounced light)
float4 _GIParams6;       // anti-lag (0..1), max firefly, -, -
Texture2D<float4> _Emission;
Texture2D<float4> _DirectLight;
Texture2D<float4> _PreLighting;
Texture2D<float4> _EnvironmentLobes;
RWTexture2D<float4> _EnvironmentOut;
float4 _EnvironmentParams; // max cubemap mip
float4 _CaptureParams; // x: owned forward material capture, y: scaled, z: IVA
float4 _ReflectionParams; // detail fade start/end, smoothness start/end
float4x4 _EnvironmentRotation;
Texture2D<float4> _BeforeAmbient;
Texture2D<float4> _AfterAmbient;
RWStructuredBuffer<uint> _TraceStats;
#define MAX_LAMPS 24      // same as SceneLights.MaxLocal
int _LocalLightCount;
float4 _LocalLightPos[MAX_LAMPS];
float4 _LocalLightColor[MAX_LAMPS];
float4 _LocalLightDir[MAX_LAMPS];
float4 _LocalLightSpot[MAX_LAMPS];

Texture2D<float>  _DepthTex;
Texture2D<float4> _RasterTex;
Texture2D<float>  _ShadowMask;

RWTexture2D<float4> _Raw0Out;   // rgb indirect diffuse light, a = 0 invalid; otherwise 1 + lamp light that does arrive (0..1)
RWTexture2D<float4> _Raw1Out;   // rgb reflected light, a = shadow (1 = in sunlight)
RWTexture2D<float4> _Raw2Out;   // rgb albedo, a = distance
RWTexture2D<float4> _Raw3Out;   // rgb specular reflectance, a = cost
RWTexture2D<float4> _Raw4Out;   // rgb normal (world), a = roughness (0 mirror .. 1 matte); 0 = pixel not traced
RWTexture2D<float4> _Raw5Out;   // rgb mean direction of the bounced light (luminance * direction), a = distance to what is reflected (0 = none)
Texture2D<float4> _Raw5;
Texture2D<float4> _Raw0;
Texture2D<float4> _Raw1;
Texture2D<float4> _Raw2;
Texture2D<float4> _Raw3;
Texture2D<float4> _Raw4;
Texture2D<float4> _PrevNormal;  // _Raw4 of the previous frame

Texture2D<float4> _HistIn0;     // rgb diffuse light, already filtered (1st à-trous pass), a = variance
Texture2D<float4> _HistIn1;     // rgb reflection, a = shadow
Texture2D<float>  _HistIn2;     // distance
Texture2D<float4> _HistIn3;     // luminance moments (m1, m2), diffuse samples, reflection samples
Texture2D<float4> _HistIn4;     // direction of the bounced light, already accumulated
RWTexture2D<float4> _HistOut0;   // diffuse light kept for the next frame (written by the first à-trous pass)
RWTexture2D<float4> _HistOut1;
RWTexture2D<float>  _HistOut2;
RWTexture2D<float4> _HistOut3;
RWTexture2D<float4> _HistOut4;
RWTexture2D<float4> _AccumOut;  // rgb accumulated diffuse light, a = variance

Texture2D<float4> _AtrousIn0;   // rgb diffuse, a = variance
Texture2D<float4> _AtrousIn1;   // rgb reflection, a = shadow
Texture2D<float4> _AtrousIn2;   // direction of the bounced light
RWTexture2D<float4> _AtrousOut0;
RWTexture2D<float4> _AtrousOut1;
RWTexture2D<float4> _AtrousOut2;
int _AtrousStep;

Texture2D<float4> _Final0;
Texture2D<float4> _Final1;
Texture2D<float4> _Final2;      // filtered direction of the bounced light
RWTexture2D<float4> _Output;

// Position (relative to the camera) of the screen pixel of each tracing cell, w = distance, or -1 for sky.
// GIPositions computes it once per frame; temporal, à-trous and compositing read it instead of
// rebuilding it from depth (a read + a 4x4 matrix) for every neighbor.
RWTexture2D<float4> _TracePosOut;
Texture2D<float4> _TracePos;

// ------------------------------------------------------------------ utilities

uint Pcg(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float Rand(inout uint s)
{
    s = Pcg(s);
    return (float)s * (1.0 / 4294967296.0);
}

// Interleaved gradient noise: neighbors get well spread values (almost "blue" noise).
float IGN(float2 p)
{
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

// Pair of numbers per pixel for the main decisions (direction of the bounce, of the reflection, point on the
// Sun's disc). On screen, neighbors are well spread (IGN), and over time each pixel walks the R2 sequence,
// which never repeats: each frame falls in the largest gap left by the previous ones. There used to be only 64
// patterns that then repeated, so the accumulation never finished cleaning up.
// 'index' is the sample number (frame * samples per pixel + sample); integer arithmetic, to keep precision.
float2 Sample2D(int2 g, int dim, uint index)
{
    float2 p = float2(g);
    float2 start = float2(IGN(p + float2(dim * 17.0, dim * 31.0)), IGN(p.yx + float2(dim * 41.0 + 7.0, dim * 23.0 + 3.0)));
    uint2 r2 = uint2(3242174889u, 2447445414u) * index;
    return frac(start + float2(r2) * (1.0 / 4294967296.0));
}

// Clamps very bright samples (fireflies) without changing their color
float3 ClampLum(float3 c, float maxL)
{
    float l = dot(c, float3(0.2126, 0.7152, 0.0722));
    return l > maxL ? c * (maxL / l) : c;
}

void Onb(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float c = n.x * n.y * a;
    t = float3(1.0 + s * n.x * n.x * a, s * c, -s * n.x);
    b = float3(c, s + n.y * n.y * a, -n.y);
}

float3 ToWorldDir(float3 axis, float cosT, float phi)
{
    float sinT = sqrt(max(0.0, 1.0 - cosT * cosT));
    float3 t, b;
    Onb(axis, t, b);
    return normalize(t * (sinT * cos(phi)) + b * (sinT * sin(phi)) + axis * cosT);
}

float3 CosineHemisphere(float3 n, float u1, float u2)
{
    return ToWorldDir(n, sqrt(max(0.0, 1.0 - u1)), 6.28318530718 * u2);
}

float3 SampleCone(float3 axis, float cosMax, float u1, float u2)
{
    return ToWorldDir(axis, lerp(1.0, cosMax, u1), 6.28318530718 * u2);
}

float3 SamplePhong(float3 r, float expo, float u1, float u2)
{
    return ToWorldDir(r, pow(max(u1, 1e-6), 1.0 / (expo + 1.0)), 6.28318530718 * u2);
}

float3 SafeInv(float3 d)
{
    float3 sgn = float3(d.x >= 0.0 ? 1.0 : -1.0, d.y >= 0.0 ? 1.0 : -1.0, d.z >= 0.0 ? 1.0 : -1.0);
    // Per component: a ?: with a vector condition does not compile in DXC with HLSL 2021 (same result in FXC)
    return 1.0 / float3(abs(d.x) > 1e-9 ? d.x : sgn.x * 1e-9, abs(d.y) > 1e-9 ? d.y : sgn.y * 1e-9, abs(d.z) > 1e-9 ? d.z : sgn.z * 1e-9);
}

float Lum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float3 ToLinear(float3 c)
{
    return _PTParams2.y > 0.5 ? pow(max(c, 0.0), 2.2) : max(c, 0.0);
}

float3 ToOutput(float3 c)
{
    c = max(c, 0.0);
    return _PTParams2.y > 0.5 ? pow(c, 1.0 / 2.2) : c;
}

float4 UnpackColor(uint c)
{
    return float4(c & 0xFFu, (c >> 8) & 0xFFu, (c >> 16) & 0xFFu, (c >> 24) & 0xFFu) * (1.0 / 255.0);
}

bool IsSky(float raw)
{
    return _FrameParams.z > 0.5 ? raw <= 0.0 : raw >= 1.0;
}

float3 Unproject(float2 uv, float raw)
{
    if (_FrameParams.y > 0.5) uv.y = 1.0 - uv.y;
    float4 p = mul(_InvVP, float4(uv * 2.0 - 1.0, raw, 1.0));
    return p.xyz / p.w;
}

// x^8 and x^32 by repeated squaring (pow() compiles to exp2(log2) for each neighbor)
// Difference per channel, not of luminance: a green or red bounce can have the same luminance as the gray next to it
float MaxAbs(float3 c) { c = abs(c); return max(c.r, max(c.g, c.b)); }
float Pow8(float x) { x *= x; x *= x; return x * x; }
float Pow32(float x) { x = Pow8(x); x *= x; return x * x; }

// ------------------------------------------------------------------ tracing

struct Hit
{
    float t;
    float u;
    float v;
    int inst;
    int tri;
};

bool SlabHit(float3 o, float3 invD, float3 bmin, float3 bmax, float tMax)
{
    float3 t0 = (bmin - o) * invD;
    float3 t1 = (bmax - o) * invD;
    float3 tn3 = min(t0, t1);
    float3 tf3 = max(t0, t1);
    float tn = max(max(tn3.x, tn3.y), max(tn3.z, 0.0));
    float tf = min(min(tf3.x, tf3.y), min(tf3.z, tMax));
    return tn <= tf;
}

bool TriIntersect(float3 o, float3 d, Tri tr, float tMax, out float t, out float u, out float v)
{
    t = 0.0; u = 0.0; v = 0.0;
    float3 p = cross(d, tr.e2);
    float det = dot(tr.e1, p);
    if (abs(det) < 1e-30) return false;
    float inv = 1.0 / det;
    float3 s = o - tr.v0;
    u = dot(s, p) * inv;
    if (u < 0.0 || u > 1.0) return false;
    float3 q = cross(s, tr.e1);
    v = dot(d, q) * inv;
    if (v < 0.0 || u + v > 1.0) return false;
    t = dot(tr.e2, q) * inv;
    return t > 0.0 && t < tMax;
}

float3 ToObjectPoint(Instance inst, float3 p)
{
    float4 p4 = float4(p, 1.0);
    return float3(dot(inst.r0, p4), dot(inst.r1, p4), dot(inst.r2, p4));
}

float3 ToObjectDir(Instance inst, float3 d)
{
    return float3(dot(inst.r0.xyz, d), dot(inst.r1.xyz, d), dot(inst.r2.xyz, d));
}

// Object normal -> world: transpose of the inverse = transpose of (world->object)
float3 ToWorldNormal(Instance inst, float3 n)
{
    return normalize(inst.r0.xyz * n.x + inst.r1.xyz * n.y + inst.r2.xyz * n.z);
}

// Two-level traversal (TLAS -> BLAS) with ONE shared stack.
// Fewer registers per thread = more active threads on the GPU. For the closest hit, the nearest child is
// visited first, and branches already behind the best hit are dropped.
//
// Each ray has a step budget (one visited node or tested triangle = 1 step), shared between the TLAS and
// all the BLAS. If a ray falls into pathological geometry (huge leaves, giant boxes, corrupt data) it is
// cut there instead of hanging the GPU: a single stuck thread blocks its whole warp and
// Windows resets the driver (DXGI_ERROR_DEVICE_HUNG).

#define BIG_T 1e30

static uint gRaySteps;   // steps spent by the current pixel (debug view 5)
static bool gRayIncomplete;
static float gTerrainTMin;
static uint gSecondaryHits, gEnvironmentMisses, gSunBlocked;

// One stack for every traversal: ClosestScene and OccludedSteps are never active at the same time.
// If each (inlined) call had its own array, FXC would reserve one per call and register use would
// shoot up (warning X4714) => fewer active threads on the GPU.
static int gStack[STACK_SIZE];

int RayBudget()
{
    return _GIParams4.y >= 1.0 ? (int)_GIParams4.y : DEFAULT_RAY_BUDGET;
}

// FXC removes isnan()/isinf() (it assumes math without NaN), so the exponent bits are checked instead:
// exponent all ones = infinity or NaN.
bool NotFinite(float3 v)
{
    return any((asuint(v) & 0x7F800000u) == 0x7F800000u);
}

bool BadRay(float3 o, float3 d)
{
    return NotFinite(o) || NotFinite(d) || dot(d, d) < 1e-20;
}

float SlabT(float3 o, float3 invD, float3 bmin, float3 bmax, float tMax)
{
    float3 t0 = (bmin - o) * invD;
    float3 t1 = (bmax - o) * invD;
    float3 tn3 = min(t0, t1);
    float3 tf3 = max(t0, t1);
    float tn = max(max(tn3.x, tn3.y), max(tn3.z, 0.0));
    float tf = min(min(tf3.x, tf3.y), min(tf3.z, tMax));
    return tn <= tf ? tn : BIG_T;
}

#if defined(KSPRT_HWRT)
// ------------------------------------------------------------------ closest hit in hardware
// The RT core finds the triangle. With hardware RT the DLL keeps each mesh's triangles in their original
// order (flat store, no BVH on the CPU), so (RTAS slot, submesh, triangle) points straight to its
// row: submesh start + triangle. The rest of the shading (normals, UV, material, textures) is the usual one.
// If that renderer has no attributes yet (unreadable or just arrived mesh), the hit is NOT ignored: it is
// shaded as an opaque object with an approximate albedo for its kind (HW_FALLBACK_INST), so light doesn't leak through.
struct HWInst { int inst; int remapOffset; int subCount; int triCount; int mask; };
#define HW_FALLBACK_INST 0x40000000
StructuredBuffer<HWInst> _HWInst;
StructuredBuffer<int> _HWRemap;
int _HWSlotCount;

struct HWQ { bool hit; float t; float2 bary; uint slot; uint geom; uint prim; };

HWQ HWClosest(float3 o, float3 d, float tMin, float tMax, uint mask)
{
    HWQ r;
    r.hit = false; r.t = tMax; r.bary = float2(0.0, 0.0); r.slot = 0u; r.geom = 0u; r.prim = 0u;
    if (!(tMax > tMin)) return r;
    RayDesc ray;
    ray.Origin = o;
    ray.Direction = d;   // not normalized, like the BVH: t in the same units
    ray.TMin = tMin;
    ray.TMax = tMax;
    UnityRayQuery<RAY_FLAG_FORCE_OPAQUE> q;
    q.TraceRayInline(_PTAccel, RAY_FLAG_FORCE_OPAQUE, mask, ray);
    q.Proceed();
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        r.hit = true;
        r.t = q.CommittedRayT();
        r.bary = q.CommittedTriangleBarycentrics();   // x = weight of v1, y = weight of v2 (same u, v as Möller–Trumbore)
        r.slot = q.CommittedInstanceID();             // the slot the DLL passed to AddInstance
        r.geom = q.CommittedGeometryIndex();          // submesh
        r.prim = q.CommittedPrimitiveIndex();         // triangle within the submesh
    }
    return r;
}

Hit ClosestHW(float3 o, float3 d, float tMax)
{
    Hit h;
    h.t = tMax; h.u = 0.0; h.v = 0.0; h.inst = -1; h.tri = -1;
    if (_InstanceCount <= 0 || BadRay(o, d) || !(tMax > 0.0)) return h;
    gRaySteps += 8u;   // symbolic cost for debug view 5

    HWQ a;
    if (gTerrainTMin > 0.0)
    {
        // Same rule as the BVH: closer than gTerrainTMin, the terrain (and Parallax / KSC ground) doesn't count
        a = HWClosest(o, d, 0.0, tMax, 0xFFu & ~(uint)PT_MASK_TERRAIN);
        HWQ b = HWClosest(o, d, gTerrainTMin, a.t, (uint)PT_MASK_TERRAIN);
        if (b.hit) a = b;
    }
    else a = HWClosest(o, d, 0.0, tMax, 0xFFu);
    if (!a.hit) return h;

    h.t = a.t;
    h.u = a.bary.x;
    h.v = a.bary.y;
    // No attributes for this hit: opaque fallback object. h.tri keeps the mask, to choose its albedo.
    h.inst = HW_FALLBACK_INST;
    h.tri = 0;
    if (a.slot >= (uint)max(_HWSlotCount, 0)) return h;

    HWInst hi = _HWInst[a.slot];
    h.tri = hi.mask;
    if (hi.inst < 0 || hi.inst >= _InstanceCount || (int)a.geom >= hi.subCount) return h;
    int first = _HWRemap[hi.remapOffset + (int)a.geom];
    if (first < 0) return h;
    int original = first + (int)a.prim;
    if (original >= hi.triCount) return h;

    h.inst = hi.inst;
    h.tri = _Instances[hi.inst].triOffset + original;   // flat store: the triangle is at its original position
    return h;
}
#endif

Hit ClosestScene(float3 o, float3 d, float tMax)
{
#if defined(KSPRT_HWRT)
    return ClosestHW(o, d, tMax);
#else
    Hit h;
    h.t = tMax; h.u = 0.0; h.v = 0.0; h.inst = -1; h.tri = -1;
    if (_InstanceCount <= 0 || BadRay(o, d)) return h;

    float3 invD = SafeInv(d);
    int sp = 0;
    int idx = 0;
    int steps = RayBudget();
    bool alive = SlabT(o, invD, _TlasNodes[0].bmin, _TlasNodes[0].bmax, h.t) < BIG_T;

    [loop]
    while (alive && steps > 0)
    {
        steps--;
        BVHNode n = _TlasNodes[idx];
        if (n.count > 0)
        {
            [loop]
            for (int i = 0; i < n.count && steps > 0; i++)
            {
                int ii = n.leftFirst + i;
                Instance inst = _Instances[ii];
                float3 lo = ToObjectPoint(inst, o);
                float3 ld = ToObjectDir(inst, d);
                float3 linv = SafeInv(ld);
                BVHNode root = _Nodes[inst.nodeOffset];
                steps--;
                if (SlabT(lo, linv, root.bmin, root.bmax, h.t) >= BIG_T) continue;

                int base = sp;
                int bi = 0;
                [loop]
                while (steps > 0)
                {
                    steps--;
                    BVHNode bn = _Nodes[inst.nodeOffset + bi];
                    bool descend = false;
                    if (bn.count > 0)
                    {
                        int cnt = min(bn.count, steps);
                        steps -= cnt;
                        [loop]
                        for (int k = 0; k < cnt; k++)
                        {
                            int ti = inst.triOffset + bn.leftFirst + k;
                            float t, u, v;
                            if (TriIntersect(lo, ld, _Tris[ti], h.t, t, u, v))
                            {
                                if (gTerrainTMin > 0.0 && t < gTerrainTMin)
                                {
                                    Material nearMaterial = _Materials[inst.matOffset + _Attrs[ti].sub];
                                    if (nearMaterial.kind == KIND_TERRAIN || (nearMaterial.pad0 & 2) != 0) continue;
                                }
                                h.t = t; h.u = u; h.v = v; h.inst = ii; h.tri = ti;
                            }
                        }
                    }
                    else
                    {
                        int l = bn.leftFirst;
                        BVHNode cl = _Nodes[inst.nodeOffset + l];
                        BVHNode cr = _Nodes[inst.nodeOffset + l + 1];
                        float tl = SlabT(lo, linv, cl.bmin, cl.bmax, h.t);
                        float tr = SlabT(lo, linv, cr.bmin, cr.bmax, h.t);
                        if (tl < BIG_T && tr < BIG_T)
                        {
                            bool leftFirst = tl <= tr;
                            if (sp < STACK_SIZE) gStack[sp++] = leftFirst ? l + 1 : l;
                            bi = leftFirst ? l : l + 1;
                            descend = true;
                        }
                        else if (tl < BIG_T) { bi = l; descend = true; }
                        else if (tr < BIG_T) { bi = l + 1; descend = true; }
                    }
                    if (descend) continue;

                    // Pop the next branch that can still hold something closer
                    bool found = false;
                    [loop]
                    while (sp > base && !found)
                    {
                        int cand = gStack[--sp];
                        BVHNode cn = _Nodes[inst.nodeOffset + cand];
                        if (SlabT(lo, linv, cn.bmin, cn.bmax, h.t) < BIG_T) { bi = cand; found = true; }
                    }
                    if (!found) break;
                }
                sp = base;
            }
        }
        else
        {
            int l = n.leftFirst;
            BVHNode cl = _TlasNodes[l];
            BVHNode cr = _TlasNodes[l + 1];
            float tl = SlabT(o, invD, cl.bmin, cl.bmax, h.t);
            float tr = SlabT(o, invD, cr.bmin, cr.bmax, h.t);
            if (tl < BIG_T && tr < BIG_T)
            {
                bool leftFirst = tl <= tr;
                if (sp < STACK_SIZE) gStack[sp++] = leftFirst ? l + 1 : l;
                idx = leftFirst ? l : l + 1;
                continue;
            }
            if (tl < BIG_T) { idx = l; continue; }
            if (tr < BIG_T) { idx = l + 1; continue; }
        }

        bool next = false;
        [loop]
        while (sp > 0 && !next)
        {
            int cand = gStack[--sp];
            BVHNode cn = _TlasNodes[cand];
            if (SlabT(o, invD, cn.bmin, cn.bmax, h.t) < BIG_T) { idx = cand; next = true; }
        }
        if (!next) break;
    }
    gRaySteps += (uint)(RayBudget() - max(steps, 0));
    if (steps <= 0) gRayIncomplete = true;
    return h;
#endif
}

bool OccludedSteps(float3 o, float3 d, float tMax, inout int steps)
{
    if (_InstanceCount <= 0 || BadRay(o, d)) return false;
    float3 invD = SafeInv(d);
    int sp = 0;
    int idx = 0;
    if (SlabT(o, invD, _TlasNodes[0].bmin, _TlasNodes[0].bmax, tMax) >= BIG_T) return false;

    [loop]
    while (steps > 0)
    {
        steps--;
        BVHNode n = _TlasNodes[idx];
        if (n.count > 0)
        {
            [loop]
            for (int i = 0; i < n.count && steps > 0; i++)
            {
                Instance inst = _Instances[n.leftFirst + i];
                float3 lo = ToObjectPoint(inst, o);
                float3 ld = ToObjectDir(inst, d);
                float3 linv = SafeInv(ld);
                int base = sp;
                int bi = 0;
                [loop]
                while (steps > 0)
                {
                    steps--;
                    BVHNode bn = _Nodes[inst.nodeOffset + bi];
                    if (SlabT(lo, linv, bn.bmin, bn.bmax, tMax) < BIG_T)
                    {
                        if (bn.count > 0)
                        {
                            int cnt = min(bn.count, steps);
                            steps -= cnt;
                            [loop]
                            for (int k = 0; k < cnt; k++)
                            {
                                float t, u, v;
                                int ti = inst.triOffset + bn.leftFirst + k;
                                if (TriIntersect(lo, ld, _Tris[ti], tMax, t, u, v))
                                {
                                    if (gTerrainTMin > 0.0 && t < gTerrainTMin)
                                    {
                                        Material nearMaterial = _Materials[inst.matOffset + _Attrs[ti].sub];
                                        if (nearMaterial.kind == KIND_TERRAIN || (nearMaterial.pad0 & 2) != 0) continue;
                                    }
                                    return true;
                                }
                            }
                        }
                        else
                        {
                            if (sp < STACK_SIZE) gStack[sp++] = bn.leftFirst + 1;
                            bi = bn.leftFirst;
                            continue;
                        }
                    }
                    if (sp == base) break;
                    bi = gStack[--sp];
                }
                sp = base;
            }
        }
        else
        {
            int l = n.leftFirst;
            BVHNode cl = _TlasNodes[l];
            BVHNode cr = _TlasNodes[l + 1];
            bool hl = SlabT(o, invD, cl.bmin, cl.bmax, tMax) < BIG_T;
            bool hr = SlabT(o, invD, cr.bmin, cr.bmax, tMax) < BIG_T;
            if (hl && hr)
            {
                if (sp < STACK_SIZE) gStack[sp++] = l + 1;
                idx = l;
                continue;
            }
            if (hl) { idx = l; continue; }
            if (hr) { idx = l + 1; continue; }
        }
        if (sp == 0) break;
        idx = gStack[--sp];
    }
    return false;
}

#if defined(KSPRT_HWRT)
// ------------------------------------------------------------------ hardware ray tracing (DXR 1.1)
// The DLL builds the RTAS from the same renderers as the software BVH, relative to the camera
// (BuildSettings.relativeOrigin = camera position), so the rays use the same coordinates.

bool OccludedHW(float3 o, float3 d, float tMax)
{
    RayDesc ray;
    ray.Origin = o;
    ray.Direction = d;   // not normalized, as in the BVH: t is in the same units
    ray.TMin = 0.0;
    ray.TMax = tMax;

    // Everything is opaque (transparent things don't enter the RTAS) and the first hit is enough.
    UnityRayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_FORCE_OPAQUE> q;

    // Software BVH rule: closer than gTerrainTMin to the origin, the terrain doesn't occlude
    // (Parallax's undisplaced PQS quad must not shade the ground KSP already drew).
    uint firstMask = gTerrainTMin > 0.0 ? (0xFFu & ~(uint)PT_MASK_TERRAIN) : 0xFFu;
    q.TraceRayInline(_PTAccel, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_FORCE_OPAQUE, firstMask, ray);
    q.Proceed();
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT) return true;

    if (gTerrainTMin > 0.0 && gTerrainTMin < tMax)
    {
        ray.TMin = gTerrainTMin;
        UnityRayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_FORCE_OPAQUE> qt;
        qt.TraceRayInline(_PTAccel, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_FORCE_OPAQUE, PT_MASK_TERRAIN, ray);
        qt.Proceed();
        if (qt.CommittedStatus() == COMMITTED_TRIANGLE_HIT) return true;
    }
    return false;
}
#endif

bool OccludedScene(float3 o, float3 d, float tMax)
{
#if defined(KSPRT_HWRT)
    if (BadRay(o, d) || !(tMax > 0.0)) return false;
    gRaySteps += 8u;   // symbolic cost for debug view 5
    return OccludedHW(o, d, tMax);
#else
    int steps = RayBudget();
    bool hit = OccludedSteps(o, d, tMax, steps);
    if (!hit && steps <= 0) gRayIncomplete = true;
    gRaySteps += (uint)(RayBudget() - max(steps, 0));
    return hit;
#endif
}


// ------------------------------------------------------------------ materials

#include "RayTracerPlanetCore.hlsl"

struct Surface
{
    float3 f0, wo, emission;
    float3 p;
    float3 n;       // shading normal (interpolated)
    float3 ng;      // geometric normal, on the ray's side
    float3 albedo;  // diffuse (already without the specular energy)
    float3 F;       // specular reflectance (Fresnel)
    float expo;     // Blinn-Phong / Phong exponent
    float pSpec;
    bool rasterMaterial;
};

#if defined(KSPRT_HWRT)
// Object the RT cores do see but that has no attributes yet: opaque, normal towards the ray and an approximate
// albedo by kind (terrain, water, craft/building). It only lasts a few frames per mesh, or with unreadable meshes.
Surface FallbackSurface(Hit h, float3 o, float3 d)
{
    Surface s;
    uint mask = (uint)h.tri;
    float3 albedo = (mask & 4u) != 0u ? float3(0.03, 0.04, 0.05) : (mask & (uint)PT_MASK_TERRAIN) != 0u ? float3(0.14, 0.13, 0.10) : float3(0.25, 0.25, 0.25);
    s.rasterMaterial = false;
    s.emission = 0.0;
    s.wo = -d;
    s.p = o + d * h.t;
    s.ng = normalize(-d);
    s.n = s.ng;
    s.f0 = float3(0.04, 0.04, 0.04);
    s.expo = 16.0;
    s.F = s.f0;
    s.albedo = albedo * (1.0 - Lum(s.F));
    float ls = Lum(s.F), ld = Lum(s.albedo);
    s.pSpec = clamp(ls / max(ls + ld, 1e-4), 0.05, 0.95);
    return s;
}
#endif

Surface GetSurface(Hit h, float3 o, float3 d)
{
#if defined(KSPRT_HWRT)
    if (h.inst == HW_FALLBACK_INST) return FallbackSurface(h, o, d);
#endif
    Surface s;
    Instance inst = _Instances[h.inst];
    Tri tr = _Tris[h.tri];
    TriAttr a = _Attrs[h.tri];
    Material m = _Materials[inst.matOffset + a.sub];
    s.rasterMaterial = (m.pad0 & 1) != 0;
    uint packedEmission=asuint(m.pad1);
    float emissionScale=exp2((float)(packedEmission>>24)-128.0)/255.0;
    s.emission=ToLinear(float3(packedEmission&255u,(packedEmission>>8)&255u,(packedEmission>>16)&255u)*emissionScale);
    s.wo=-d;

    float w = 1.0 - h.u - h.v;
    s.p = o + d * h.t;

    float3 ng = ToWorldNormal(inst, cross(tr.e1, tr.e2));
    if (dot(ng, d) > 0.0) ng = -ng;
    float3 nObj = a.n0 * w + a.n1 * h.u + a.n2 * h.v;
    float3 n = dot(nObj, nObj) > 1e-12 ? ToWorldNormal(inst, nObj) : ng;
    if (dot(n, ng) < 0.0) n = -n;
    if (dot(n, -d) <= 0.0) n = ng;   // avoids interpolated normals that face backwards
    s.n = n;
    s.ng = ng;

    float3 albedo = m.color.rgb;
    float4 spec = m.spec;
    if (m.kind == KIND_TERRAIN)
    {
        // The planet's ground reflects and glows by its kind of terrain, the same as when it is on screen
        if (_PlanetCenter.w > 0.0)
        {
            float4 ground; float3 light;
            PlanetMaterial(s.p, n, ground, light);
            spec = float4(ground.rgb, exp2(ground.a * 11.0));
            s.emission += light;
        }
        float4 c = UnpackColor(a.c0) * w + UnpackColor(a.c1) * h.u + UnpackColor(a.c2) * h.v;
        albedo = c.rgb;
    }
    else if (m.texSlice >= 0)
    {
        float2 uv = a.uv0 * w + a.uv1 * h.u + a.uv2 * h.v;
        uv = uv * m.st.xy + m.st.zw;
        // Compute has no fragment derivatives: estimate the footprint from the pixel's cone and
        // the triangle's UV density. It avoids always sampling the finest detail when zooming in.
        float2 du1 = (a.uv1 - a.uv0) * m.st.xy;
        float2 du2 = (a.uv2 - a.uv0) * m.st.xy;
        float uvArea = abs(du1.x * du2.y - du1.y * du2.x);
        float objArea = max(length(cross(tr.e1, tr.e2)), 1e-12);
        float density = _TextureParams.x * sqrt(uvArea / objArea);
        float objectScale = max(length(inst.r0.xyz), max(length(inst.r1.xyz), length(inst.r2.xyz)));
        float footprint = max(length(s.p) * _TextureParams.z, 1e-4);
        float grazing = max(abs(dot(s.n, -d)), 0.15);
        float lod = clamp(log2(max(density * objectScale * footprint / grazing, 1.0)), 0.0, _TextureParams.y);
        albedo *= _AlbedoArray.SampleLevel(linear_repeat_sampler, float3(uv, (float)m.texSlice), lod).rgb;
    }
    albedo = saturate(ToLinear(albedo));

    float3 f0 = saturate(spec.rgb);
    s.f0=f0;
    s.expo = max(spec.w, 1.0);
    float cosV = saturate(dot(n, -d));
    float smooth = saturate(log2(s.expo) / 11.0);
    float fres = pow(1.0 - cosV, 5.0) * smooth;
    s.F = f0 + (1.0 - f0) * fres;
    s.albedo = albedo * (1.0 - Lum(s.F));
    float ls = Lum(s.F), ld = Lum(s.albedo);
    s.pSpec = clamp(ls / max(ls + ld, 1e-4), 0.05, 0.95);
    return s;
}

#include "RayTracerClouds.hlsl"

// At night there is no light that doesn't come from a source. The sky is known from a single cubemap, taken at the camera, and the sunset
// at the planet's edge gets into it: that light doesn't reach ground where the Sun is already down. Only starlight is left there.
float4 _SkyBody;   // planet center relative to the camera, radius. 0 = no planet; negative = how much sky there is, already computed (cockpit)
static float gSkyShare = 1.0, gSkyFar = 0.0;
float SunRise(float3 p)   // height of the Sun over that point's horizon (sine); from very high up the horizon sits lower
{
    float3 r = p - _SkyBody.xyz; float len = length(r);
    return dot(r, _SunDir.xyz) / len + sqrt(max(1.0 - _SkyBody.w * _SkyBody.w / (len * len), 0.0));
}
// From high above, the camera's cubemap holds the glow of the whole edge of the planet, which is not the sky of the ground below: it gave
// the night side a light reddish tint. 0 = the point is about as high as the camera .. 1 = far below it: no tint, and nothing at night.
float SkyFar(float3 p)
{
    return _SkyBody.w > 0.0 ? smoothstep(0.005, 0.033, (length(_SkyBody.xyz) - length(p - _SkyBody.xyz)) / _SkyBody.w) : 0.0;
}
float SkyShare(float3 p)
{
    if (_SkyBody.w <= 0.0) return _SkyBody.w < 0.0 ? -_SkyBody.w : 1.0;
    float rise = SunRise(p);
    return lerp(lerp(0.02, 1.0, smoothstep(-0.14, 0.02, rise)), smoothstep(-0.05, 0.10, rise), SkyFar(p));
}
void SkyAt(float3 p) { gSkyFar = SkyFar(p); gSkyShare = SkyShare(p); }
float3 SkyLight(float3 c) { return lerp(c, Lum(c).xxx, gSkyFar) * gSkyShare; }
// The planet blocks the Sun. Shadow rays are a few hundred meters long: just after sunset they passed above the ground without touching it.
float SunAbove(float3 p) { return _SkyBody.w <= 0.0 ? 1.0 : smoothstep(-0.015, 0.01, SunRise(p)); }

// Rays that go everywhere don't need the sharp sky: with it, a lamp or a distant window a few pixels wide is found by
// one ray in a thousand, and that pixel jumps. At night that was the grain. Only the direct reflection reads it in full.
static bool gSoftSky = false;
float SkyLod() { return gSoftSky ? max(_EnvironmentParams.x - 4.0, 0.0) : 0.0; }

float3 Environment(float3 d)
{
    if (_CaptureParams.z > .5) d = mul((float3x3)_EnvironmentRotation, d);
    float3 c;
    if (_SkyColor.w > 0.5) c = _EnvCube.SampleLevel(linear_clamp_sampler, d, SkyLod()).rgb;
    else c = lerp(_GroundColor.rgb, _SkyColor.rgb, saturate(dot(d, _Up.xyz) * 2.0 + 0.5));
    return SkyLight(WithClouds(d, (_GroundColor.w > 0.5 && _SkyColor.w > 0.5 ? c : ToLinear(c)) * _PTParams2.z));
}

float GgxG1(float nv,float a2);
float3 MicrofacetSpecular(float3 normal,float3 view,float3 light,float3 f0,float rough)
{
    float nl=saturate(dot(normal,light)),nv=saturate(dot(normal,view));
    if(nl<=0||nv<=0)return 0;
    float3 h=normalize(view+light);float nh=saturate(dot(normal,h)),vh=saturate(dot(view,h));
    float a=max(rough*rough,.025),a2=a*a,den=nh*nh*(a2-1)+1;
    float3 F=f0+(1-f0)*pow(1-vh,5);
    return F*(a2/max(den*den,1e-6))*GgxG1(nv,a2)*GgxG1(nl,a2)/max(4*nv,1e-5);
}
// What light i leaves at a point, without shadow: which way it is, how far and how strong.
bool Lamp(int i, float3 p, float3 n, out float3 l, out float distance, out float power)
{
    l = 0.0; distance = 0.0; power = 0.0;
    float3 delta = _LocalLightPos[i].xyz - p;
    float distance2 = dot(delta, delta), range = _LocalLightPos[i].w;
    if (distance2 >= range * range || distance2 < 1e-6) return false;
    distance = sqrt(distance2); l = delta / distance;
    float cone = _LocalLightSpot[i].x < -0.5 ? 1.0 :
        saturate((dot(-l, _LocalLightDir[i].xyz) - _LocalLightSpot[i].x) / max(_LocalLightSpot[i].y - _LocalLightSpot[i].x, 0.001));
    if (saturate(dot(n, l)) * cone < 0.001) return false;
    float d2 = distance2 / (range * range);
    power = _LocalLightColor[i].w * cone * saturate(1.0 - d2 * d2) / (1.0 + 25.0 * d2);
    return power > 0.0;
}
// How many lights reach this point and how much they add up to. If they are few, all get their shadow ray. If they are many (the KSC at
// night), the strong ones always get it and the weak ones take turns, standing in for those left out: the cost doesn't grow with the lamps.
float LampTotal(Surface s, float least, out int near)
{
    float total = 0.0; near = 0;
    [loop] for (int i = 0; i < _LocalLightCount; i++)
    {
        float3 l; float distance, power;
        if (!Lamp(i, s.p, s.n, l, distance, power)) continue;
        power *= Lum(_LocalLightColor[i].rgb) * saturate(dot(s.n, l));
        if (power < least) continue;
        total += power; near++;
    }
    return total;
}
float LampChance(float power, float total, int near, int rays)
{
    return near <= rays ? 1.0 : saturate((float)rays * power / max(total, 1e-9));
}
void LocalLighting(Surface s, float maxDist, inout uint seed, out float3 diffuse, out float3 specular)
{
    diffuse = 0; specular = 0;
    int near; float total = LampTotal(s, 0.0, near);
    if (near == 0) return;
    [loop] for (int i = 0; i < _LocalLightCount; i++)
    {
        float3 l; float distance, power;
        if (!Lamp(i, s.p, s.n, l, distance, power)) continue;
        float nl = saturate(dot(s.n, l));
        float chance = LampChance(power * Lum(_LocalLightColor[i].rgb) * nl, total, near, 4);
        if (chance <= 0.0 || (chance < 1.0 && Rand(seed) >= chance)) continue;
        float3 incoming = ToLinear(_LocalLightColor[i].rgb) * power / chance;
        if (maxDist > 0.0 && distance < maxDist && OccludedScene(s.p + s.ng * (0.005 + length(s.p) * 1e-5), l, max(distance - 0.01, 0.001))) continue;
        diffuse += s.albedo * incoming * nl;
        if (_DeferredParams.w > 3.5)
        {
            float rough = 1.0 - saturate(log2(s.expo) / 11.0);
            rough = max(rough, sqrt(max(_LocalLightSpot[i].z, 0.0) / distance) * .5);
            specular += MicrofacetSpecular(s.n, s.wo, l, s.f0, rough) * incoming;
        }
    }
}
// Shadow of the craft's lights, the lamps and the helmets on what the camera sees: how much of their light does arrive (0..1).
// KSP draws them without shadow; compositing removes from KSP's image what turns out blocked here.
float LocalVisibility(Surface s, float3 o, float maxDist, inout uint seed)
{
    int near; float total = LampTotal(s, 0.002, near), lit = 0.0;
    if (near == 0) return 1.0;
    [loop] for (int i = 0; i < _LocalLightCount; i++)
    {
        float3 l; float distance, power;
        if (!Lamp(i, s.p, s.n, l, distance, power)) continue;
        power *= Lum(_LocalLightColor[i].rgb) * saturate(dot(s.n, l));
        if (power < 0.002) continue;
        float chance = LampChance(power, total, near, 4);
        if (chance < 1.0 && Rand(seed) >= chance) continue;
        // The bulb has a size: the edge of the shadow widens with distance
        float3 ball = SampleCone(l, 0.0, Rand(seed), Rand(seed)) * _LocalLightSpot[i].z * 2.0;
        float3 to = l * distance + ball; float len = length(to); to /= max(len, 1e-4);
        // The search stops before arriving: the bulb usually sits inside the glass or the housing of its own lamp
        float reach = min(len - 0.4, maxDist);
        if (dot(s.ng, to) <= 0.0 || (reach > 0.01 && OccludedScene(o, to, reach))) continue;
        lit += power / chance;
    }
    return lit / total;
}
float3 LocalLight(Surface s,float maxDist,inout uint seed){float3 d,r;LocalLighting(s,maxDist,seed,d,r);return d+r;}

// Direct sunlight (soft disc) with a shadow ray.
// specMax limits the specular brightness: at bounce points, a high-exponent highlight (up to x250)
// seen by a single ray is exactly the "flickering pixel" of the grain.
float3 SunLight(Surface s, float3 wo, inout uint seed, float maxDist, float specMax)
{
    float u1 = Rand(seed);
    float u2 = Rand(seed);
    float3 l = SampleCone(_SunDir.xyz, _SunDir.w, u1, u2);
    float nl = dot(s.n, l);
    float above = SunAbove(s.p);
    if (nl <= 0.0 || dot(s.ng, l) <= 0.0 || above <= 0.0) return 0.0;
    float3 o = s.p + s.ng * (0.003 + length(s.p) * 1e-5);
    if (OccludedScene(o, l, maxDist)) return 0.0;

    float3 hv = normalize(l + wo);
    float nh = saturate(dot(s.n, hv));
    float3 spec = min(s.F * ((s.expo + 8.0) / 8.0) * pow(nh, s.expo), specMax);
    float3 sun = ToLinear(_SunColor.rgb) * _SunColor.w * above * CloudShadow(o);
    return (s.albedo + spec) * sun * nl;
}


// ------------------------------------------------------------------ GI kernels

int2 FullPixelOf(int2 g)
{
    return min(g * _Scale + (_Scale >> 1), int2(_FullSize.xy) - 1);
}

bool PixelPos(int2 px, out float3 pos, out float dist)
{
    px = clamp(px, int2(0, 0), int2(_FullSize.xy) - 1);
    float raw = _DepthTex.Load(int3(px, 0));
    float2 uv = (float2(px) + 0.5) * _FullSize.zw;
    pos = Unproject(uv, raw);
    dist = length(pos);
    return !IsSky(raw);
}

// Screen pixel (uv of the previous frame) -> continuous tracing coordinate (inverse of FullPixelOf)
float2 TraceCoordOf(float2 uv)
{
    return (uv * _FullSize.xy - 0.5 - (float)(_Scale >> 1)) / (float)_Scale;
}

bool PrevUV(float3 prevRel, out float2 uv)
{
    uv = 0.0;
    float4 c = mul(_PrevVP, float4(prevRel, 1.0));
    if (c.w <= 1e-6) return false;
    uv = (c.xy / c.w) * 0.5 + 0.5;
    if (_FrameParams.y > 0.5) uv.y = 1.0 - uv.y;
    return all(uv >= 0.0) && all(uv < 1.0);
}

void WriteInvalid(int2 g, float dist)
{
    _Raw0Out[g] = 0.0;
    _Raw1Out[g] = float4(0.0, 0.0, 0.0, 1.0);
    _Raw2Out[g] = float4(0.0, 0.0, 0.0, dist);
    _Raw3Out[g] = 0.0;
    _Raw4Out[g] = 0.0;
    _Raw5Out[g] = 0.0;
}

// Filtered indirect light of the previous frame at a bounce point. If that point was not seen (off screen or hidden)
// it returns false, and the light is then taken from the probes (RayTracerProbes.hlsl).
bool CachedIrradiance(Surface s, out float3 light)
{
    light = 0.0;
    if (_FrameParams.w < 0.5) return false;
    float3 prevRel = s.p + _WorldDelta.xyz;
    float2 uv;
    if (!PrevUV(prevRel, uv)) return false;
    int2 hp = clamp(int2(TraceCoordOf(uv) + 0.5), int2(0, 0), int2(_TraceSize.xy) - 1);
    float expected = length(prevRel);
    if (abs(_HistIn2.Load(int3(hp, 0)) - expected) > expected * 0.02 + 0.1) return false;
    if (dot(_PrevNormal.Load(int3(hp, 0)).xyz, s.n) < 0.7) return false;
    light = ClampLum(_HistIn0.Load(int3(hp, 0)).rgb, max(_GIParams6.y, 1.0));
    return true;
}

static bool gGuideNormal = false;   // GITrace: use the smooth normal (no relief) so the rays and the filter add no noise

bool DeferredSurface(int2 px, float3 pos, float3 dir, out Surface s)
{
    s = (Surface)0;
    float4 gb0 = _GBuffer0.Load(int3(px, 0));
    float4 gb1 = _GBuffer1.Load(int3(px, 0));
    float3 n = _GBuffer2.Load(int3(px, 0)).xyz * 2.0 - 1.0;
    if (gGuideNormal)
    {
        float4 guide = _GuideNormal.Load(int3(px, 0));
        if (guide.a > 0.5) n = guide.xyz * 2.0 - 1.0;
    }
    float n2 = dot(n, n);
    // Cleared targets and depth-only masks do not contain a unit world normal.
    if (n2 < 0.6 || n2 > 1.4) return false;
    n = normalize(n);
    if (dot(n, -dir) <= 0.0) n = -n;
    float3 pX, pY; float dX, dY;
    bool vx = PixelPos(px + int2(1, 0), pX, dX);
    bool vy = PixelPos(px + int2(0, 1), pY, dY);
    float3 ng = cross(pY - pos, pX - pos);
    if (!vx || !vy || dot(ng, ng) < 1e-12 || abs(dX - length(pos)) > 0.1 + length(pos) * 0.01 || abs(dY - length(pos)) > 0.1 + length(pos) * 0.01) ng = n;
    else ng = normalize(ng);
    if (dot(ng, -dir) < 0.0) ng = -ng;
    if (dot(ng, n) < 0.1) ng = n;
    float smooth = saturate(gb1.a);
    s.p = pos; s.n = n; s.ng = ng;
    // G-buffer diffuse already includes the specular energy split. Do not apply it twice.
    s.albedo = saturate(ToLinear(gb0.rgb));
    float3 f0 = saturate(gb1.rgb);
    s.f0=f0;s.wo=-dir;
    s.F = f0 + (1.0 - f0) * pow(1.0 - saturate(dot(n, -dir)), 5.0) * smooth;
    s.expo = max(exp2(smooth * 11.0), 1.0);
    s.pSpec = 0.5; s.rasterMaterial = false;
    return true;
}

// GGX microfacet BRDF and importance sampling. Roughness comes from the actual G-buffer.
float GgxG1(float nv, float a2)
{
    return 2.0 * nv / max(nv + sqrt(a2 + (1.0 - a2) * nv * nv), 1e-5);
}

float3 PrimarySunSpecular(Surface s, float3 view, float3 f0, float smooth)
{
    float3 l = _SunDir.xyz;
    float nl = saturate(dot(s.n, l)), nv = saturate(dot(s.n, view));
    if (nl <= 0.0 || nv <= 0.0) return 0.0;
    float3 h = normalize(view + l);
    float nh = saturate(dot(s.n, h)), vh = saturate(dot(view, h));
    float a = max((1.0 - smooth) * (1.0 - smooth), 0.02), a2 = a * a;
    float den = nh * nh * (a2 - 1.0) + 1.0;
    float Dpi = a2 / max(den * den, 1e-6);
    float3 F = f0 + (1.0 - f0) * pow(1.0 - vh, 5.0);
    return F * Dpi * GgxG1(nv, a2) * GgxG1(nl, a2) / max(4.0 * nv, 1e-5);
}

void RefineSecondary(inout Surface s, float3 d)
{
    if (_DeferredParams.x < 0.5) return;
    float4 clip = mul(_CurrentVP, float4(s.p, 1));
    if (clip.w <= 0.0) return;
    float2 uv = clip.xy / clip.w * 0.5 + 0.5;
    if (_FrameParams.y > 0.5) uv.y = 1.0 - uv.y;
    if (any(uv < 0.0) || any(uv >= 1.0)) return;
    int2 px = int2(uv * _FullSize.xy);
    float3 visible; float distance;
    if (!PixelPos(px, visible, distance) || length(visible - s.p) > 0.03 + distance * 0.001) return;
    Surface screen;
    if (!DeferredSurface(px, s.p, d, screen) || dot(screen.n, s.n) < 0.5) return;
    s.albedo = screen.albedo; s.F = screen.F; s.expo = screen.expo; s.n = screen.n;
    s.f0=screen.f0;
    if(_DeferredParams.w>3.5)
    {
        float3 emission=_Emission.Load(int3(px,0)).rgb;
        s.emission=ToLinear(_DeferredParams.z>.5 ? -log2(max(emission,1e-6)):emission);
    }
    float ls = Lum(s.F), ld = Lum(s.albedo);
    s.pSpec = clamp(ls / max(ls + ld, 1e-4), 0.05, 0.95);
}

#include "RayTracerProbes.hlsl"

// Bounce path through the world, including surfaces off screen. Each bounce has its own ray.
float3 PathRadiance(float3 o, float3 d, float rayLength, inout uint seed, out float firstHit)
{
    firstHit = rayLength;
    float3 radiance = 0.0, throughput = 1.0;
    int bounces = clamp((int)_GIParams4.z, 1, 4);
    [loop] for (int bounce = 0; bounce < bounces; bounce++)
    {
        // Only the first ray starts on a GPU-displaced surface. Subsequent vertices
        // lie on the BVH itself. Buildings/parts are never excluded by this tolerance.
        gTerrainTMin = bounce == 0 && _DeferredParams.w > 2.5 ? _GIParams4.w : 0.0;
        Hit h = ClosestScene(o, d, rayLength);
        gTerrainTMin = 0.0;
        if (gRayIncomplete) break;
        if (h.inst < 0) { radiance += throughput * Environment(d); gEnvironmentMisses++; break; }
        gSecondaryHits++;
        gClearSky = false;   // whatever bounces from here already sees the sky with its clouds
        gSoftSky = true;
        if (bounce == 0) firstHit = h.t;
        Surface s = GetSurface(h, o, d);
        if (_SkyBody.w > 0.0) SkyAt(s.p);
        RefineSecondary(s, d);
        radiance += throughput * (s.emission + SunLight(s, -d, seed, _GIRays.z, 4.0) + LocalLight(s, _GIRays.z, seed));
        if (bounce + 1 == bounces)
        {
            // Last point of the path: instead of cutting the light there, add the indirect light that point already had stored
            // from the previous frame if it was on screen, or the probes' if not. It amounts to more bounces without more rays.
            if (_GIParams6.w > 0.0)
            {
                float3 stored;
                if (!CachedIrradiance(s, stored)) stored = ProbeIrradiance(s, Rand(seed));
                radiance += throughput * (s.albedo * stored + LastShine(s, d, Rand(seed))) * _GIParams6.w;
            }
            break;
        }
        o = s.p + s.ng * (0.003 + length(s.p) * 1e-5);
        float3 outgoing;
        if (Rand(seed) < s.pSpec)
        {
            outgoing = SamplePhong(reflect(d, s.n), s.expo, Rand(seed), Rand(seed));
            throughput *= s.F / s.pSpec;
        }
        else
        {
            outgoing = CosineHemisphere(s.n, Rand(seed), Rand(seed));
            throughput *= s.albedo / (1.0 - s.pSpec);
        }
        if (dot(outgoing, s.ng) <= 0.0) break;
        throughput *= saturate(_GIParams.y);
        d = outgoing;
    }
    return max(radiance, 0.0);
}

void CountTrace(int2 g, int status)
{
    if (_DeferredParams.y < 0.5 || (g.x & 7) != 0 || (g.y & 7) != 0) return;
    InterlockedAdd(_TraceStats[0], 1);
    InterlockedAdd(_TraceStats[status], 1);
    InterlockedAdd(_TraceStats[5], gRaySteps);
    if (_DeferredParams.w > 1.5)
    {
        InterlockedAdd(_TraceStats[6], gSecondaryHits);
        InterlockedAdd(_TraceStats[7], gEnvironmentMisses);
        InterlockedAdd(_TraceStats[8], gSunBlocked);
    }
}

[numthreads(8, 8, 1)]
void GITrace(uint3 id : SV_DispatchThreadID)
{
    id.y += (uint)_TileOffsetY;
    if (id.x >= (uint)_TraceSize.x || id.y >= (uint)_TraceSize.y) return;
    int2 g = int2(id.xy);
    int2 px = FullPixelOf(g);
    gRaySteps = 0;
    gRayIncomplete = false;
    gTerrainTMin = 0.0;
    gSecondaryHits = 0; gEnvironmentMisses = 0; gSunBlocked = 0;
    gGuideNormal = true;

    float3 pos;
    float dist;
    bool geo = PixelPos(px, pos, dist);
    if (!geo) { WriteInvalid(g, SKY_DIST); CountTrace(g, 4); return; }
    if (dist > _GIParams.x || _InstanceCount <= 0) { WriteInvalid(g, dist); CountTrace(g, 4); return; }

    // Short primary ray: only search around the point KSP already drew (depth buffer),
    // so the whole scene between the camera and the pixel isn't traversed.
    float3 dir = pos / max(dist, 1e-6);
    // The visible depth must match the traced surface: 3% let in
    // walls up to 30 meters in front of the pixel in a view of the KSC from 1 km.
    Surface s;
    if (_DeferredParams.x > 0.5)
    {
        if (!DeferredSurface(px, pos, dir, s)) { WriteInvalid(g, dist); CountTrace(g, 3); return; }
    }
    else
    {
        float margin = max(0.1, dist * 0.0001);
        float startT = max(dist - margin, 0.0);
        float3 ro = dir * startT;
        Hit h = ClosestScene(ro, dir, dist + margin - startT);
        if (h.inst < 0 || gRayIncomplete) { WriteInvalid(g, dist); CountTrace(g, gRayIncomplete ? 2 : 3); return; }
        s = GetSurface(h, ro, dir);
    }
    SkyAt(s.p); float share = gSkyShare, away = gSkyFar;
    float3 o = s.p + s.ng * (0.003 + length(s.p) * 1e-5);
    uint frameIndex = (uint)_FrameParams.x;
    uint seed = Pcg(id.x + Pcg(id.y + Pcg(frameIndex)));
    float rough = 1.0 - saturate(log2(s.expo) / 11.0);

    // Traced shadow towards the Sun's disc
    float shadow = 1.0;
    // Native direct light already includes Parallax/PQS terrain shadows. Recasting
    // its undisplaced CPU proxy adds false shadows. Still trace buildings and parts.
    gTerrainTMin = _DeferredParams.w > 2.5 && _CaptureParams.x < .5 ? _GIRays.y + 1.0 : _DeferredParams.w > 3.5 ? _GIParams4.w : 0.0;
    if (_GIParams3.w > 0.5)
    {
        int shadowSamples = clamp((int)_GIParams5.y, 1, 8);
        float lit = 0.0;
        [loop] for (int si = 0; si < shadowSamples; si++)
        {
            float2 u = Sample2D(g, 0, frameIndex * (uint)shadowSamples + (uint)si);
            float3 l = SampleCone(_SunDir.xyz, _SunDir.w, u.x, u.y);
            bool blocked = false;
            if (dot(s.n, l) > 0.0 && dot(s.ng, l) > 0.0) blocked = OccludedScene(o, l, _GIRays.y);
            if (blocked) gSunBlocked++;
            lit += blocked ? 0.0 : 1.0;
        }
        shadow = lit / (float)shadowSamples;
    }
    // In the cockpit and the menu, the tracer provides the lights in full, already with their shadow (below)
    float localLit = _GIParams3.w > 0.5 && _CaptureParams.x < .5 ? LocalVisibility(s, o, _GIRays.y, seed) : 1.0;

    // Indirect diffuse light: several samples per pixel if the mode asks for it. Besides the color, it keeps where the light
    // comes from (L1), so that fine relief responds to bounced light in the compositing.
    float3 primaryLocalDiffuse=0,primaryLocalSpecular=0;
    if(_CaptureParams.x>.5)LocalLighting(s,_GIRays.y,seed,primaryLocalDiffuse,primaryLocalSpecular);
    float maxLum = max(_GIParams6.y, 1.0);
    int diffuseSamples = clamp((int)_GIParams5.x, 1, 16);
    float3 Ld = 0.0;
    float4 Ldir = 0.0;
    [loop] for (int di = 0; di < diffuseSamples; di++)
    {
        float2 u = Sample2D(g, 1, frameIndex * (uint)diffuseSamples + (uint)di);
        float3 nd = CosineHemisphere(s.n, u.x, u.y);
        if (dot(nd, s.ng) <= 0.0) nd = CosineHemisphere(s.ng, u.x, u.y);
        float hitT;
        gSoftSky = true; gSkyShare = share; gSkyFar = away;
        float3 Li = ClampLum(PathRadiance(o, nd, _GIRays.x, seed, hitT), maxLum);
        Ld += Li;
        Ldir += float4(nd * Lum(Li), hitT);
    }
    Ld /= (float)diffuseSamples;
    Ldir /= (float)diffuseSamples;
    // Local direct lighting is demodulated before temporal/spatial filtering.
    if(_CaptureParams.x>.5)Ld+=primaryLocalDiffuse/max(s.albedo,.01);

    // Reflection. Ldir.a stores how far the reflected thing is, to follow it when the camera moves (GITemporal).
    float3 Ls = 0.0;
    Ldir.a = 0.0;
    // Smooth things (a mirror, ice, still water) are traced at any distance and with rays as long as the scene, whether craft,
    // building or ground. Rough things, only up close: from afar they can't be told apart from the blurred sky.
    float mirrorLike = smoothstep(0.55, 0.75, 1.0 - rough);
    float reflectionReach = lerp(_GIRays.w, max(_GIRays.w, _GIParams.x), mirrorLike);
    float detailWeight = max(1-smoothstep(_ReflectionParams.x,_ReflectionParams.y,dist), mirrorLike)*smoothstep(_ReflectionParams.z,_ReflectionParams.w,1-rough);
    if (_GIParams2.y > 0.0 && Lum(s.F) > 0.001 && rough < 0.8 && detailWeight > .05)
    {
        int reflectionSamples = clamp((int)_GIParams5.z, 1, 8);
        float alpha = max(rough * rough, 0.0015), a2 = alpha * alpha;
        float3 v = -dir;
        float nv = saturate(dot(s.n, v));
        [loop] for (int ri = 0; ri < reflectionSamples; ri++)
        {
            float2 u = Sample2D(g, 2, frameIndex * (uint)reflectionSamples + (uint)ri);
            float cosH = sqrt((1.0 - u.x) / max(1.0 + (a2 - 1.0) * u.x, 1e-6));
            float3 h = ToWorldDir(s.n, cosH, 6.28318530718 * u.y);
            float3 nr = reflect(dir, h);
            if (dot(nr, s.ng) <= 0.0) continue;
            float nl = saturate(dot(s.n, nr));
            float reflectionWeight = GgxG1(nv, a2) * GgxG1(nl, a2) * saturate(dot(v, h)) / max(nv * cosH, 1e-5);
            float reflT = 0.0;
            // With traced clouds and a smooth surface, the ray really crosses the volume; rough things use the precomputed sky
            bool cloudy = _CloudTotal > 0 && _CloudParams.y > 0.5 && rough < 0.4;
            gClearSky = cloudy;
            gSoftSky = rough > 0.5;
            // A mirror repeats the same sky seen on screen; everything else only gets the light that really arrives there
            gSkyFar = away; gSkyShare = lerp(lerp(1.0, share, away), share, smoothstep(0.1, 0.3, rough));
            float3 seen = PathRadiance(o, nr, reflectionReach, seed, reflT);
            gClearSky = false;
            [branch] if (cloudy) { float4 cloud = CloudRay(o, nr, reflT < reflectionReach * 0.999 ? reflT : 1e9, 40, Rand(seed)); seen = cloud.rgb + seen * cloud.a; }
            Ls += ClampLum(seen * reflectionWeight, 2.0 * maxLum);
            if (ri == 0) Ldir.a = reflT < reflectionReach * 0.999 ? reflT : 5000.0;
        }
        Ls /= (float)reflectionSamples;
        gSkyShare = share; gSkyFar = away;
        if(detailWeight<1)
        {
            float3 envDirection=reflect(dir,s.n);
            if(_CaptureParams.z>.5)envDirection=mul((float3x3)_EnvironmentRotation,envDirection);
            float3 approximation=_SkyColor.w>.5 ? _EnvCube.SampleLevel(linear_clamp_sampler,envDirection,rough*_EnvironmentParams.x).rgb : 0;
            approximation=SkyLight(WithClouds(envDirection,(_GroundColor.w>.5?approximation:ToLinear(approximation))*_PTParams2.z));
            if(_SkyColor.w<.5)approximation=Environment(reflect(dir,s.n));
            Ls=lerp(approximation,Ls,detailWeight);
        }
    }
    else if (_GIParams2.y > 0.0)
    {
        // A skipped rough ray must retain its prefiltered environment reflection.
        // GI6 faded that reflection to black near the camera on matte materials.
        float3 nr = reflect(dir,s.n);
        if (_CaptureParams.z > .5) nr = mul((float3x3)_EnvironmentRotation,nr);
        if (_SkyColor.w > .5)
        {
            float3 cube = _EnvCube.SampleLevel(linear_clamp_sampler,nr,rough*_EnvironmentParams.x).rgb;
            Ls = SkyLight(WithClouds(nr, (_GroundColor.w > .5 ? cube : ToLinear(cube)) * _PTParams2.z));
        }
        else Ls = Environment(reflect(dir,s.n));
    }

    // An interrupted traversal proves neither visible sky nor absence of shadow.
    if(_CaptureParams.x>.5)Ls+=primaryLocalSpecular/max(s.F,.001);
    if (gRayIncomplete) { WriteInvalid(g, dist); CountTrace(g, 2); return; }
    CountTrace(g, 1);
    _Raw0Out[g] = float4(Ld, 1.0 + localLit);
    _Raw1Out[g] = float4(Ls, shadow);
    _Raw2Out[g] = float4(s.albedo, dist);
    // a = cost of the pixel in "rays with the whole budget" (debug view 5)
    _Raw3Out[g] = float4(s.F, (float)gRaySteps / (float)RayBudget());
    _Raw4Out[g] = float4(s.n, rough);
    _Raw5Out[g] = Ldir;
}

float3 WorldIrradiance(float3 n)
{
    float3 w = n * n;
    return _EnvironmentLobes.Load(int3(n.x >= 0 ? 0 : 1, 0, 0)).rgb * w.x
         + _EnvironmentLobes.Load(int3(n.y >= 0 ? 2 : 3, 0, 0)).rgb * w.y
         + _EnvironmentLobes.Load(int3(n.z >= 0 ? 4 : 5, 0, 0)).rgb * w.z;
}

#include "RayTracerLite.hlsl"

// Previous frame's history with a bilinear filter: each of the 4 neighbors counts only if it is the same
// surface (expected distance and similar normal). Returns the accepted weight (0 = no history).
// It used to take a single pixel and drop it at a 5 % difference in distance: on surfaces seen at a
// grazing angle (the runway, the ground) that threw the history away almost always and the noise never settled.
float FetchHistory(float3 prevRel, float3 n, float3 v, out float4 h0, out float4 h1, out float4 h3, out float4 h4)
{
    h0 = 0.0; h1 = 0.0; h3 = 0.0; h4 = 0.0;
    float2 uv;
    if (!PrevUV(prevRel, uv)) return 0.0;
    float2 tc = TraceCoordOf(uv);
    int2 b = int2(floor(tc));
    float2 f = tc - float2(b);
    int2 maxG = int2(_TraceSize.xy) - 1;
    float expected = length(prevRel);
    float tol = expected * (0.02 + 0.2 * (1.0 - saturate(abs(dot(n, v))))) + 0.05;
    float wsum = 0.0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        int2 o = int2(k & 1, k >> 1);
        int2 q = b + o;
        if (any(q < 0) || any(q > maxG)) continue;
        float4 t3 = _HistIn3.Load(int3(q, 0));
        if (t3.z < 0.5) continue;
        float hd = _HistIn2.Load(int3(q, 0));
        if (abs(hd - expected) > tol) continue;
        float3 pn = _PrevNormal.Load(int3(q, 0)).xyz;
        if (dot(pn, n) < 0.8) continue;
        float w = max((o.x == 1 ? f.x : 1.0 - f.x) * (o.y == 1 ? f.y : 1.0 - f.y), 1e-3);
        h0 += _HistIn0.Load(int3(q, 0)) * w;
        h1 += _HistIn1.Load(int3(q, 0)) * w;
        h3 += t3 * w;
        h4 += _HistIn4.Load(int3(q, 0)) * w;
        wsum += w;
    }
    if (wsum <= 0.0) return 0.0;
    h0 /= wsum; h1 /= wsum; h3 /= wsum; h4 /= wsum;
    return wsum;
}

[numthreads(8, 8, 1)]
void GITemporal(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)_TraceSize.x || id.y >= (uint)_TraceSize.y) return;
    int2 g = int2(id.xy);
    float4 c0 = _Raw0.Load(int3(g, 0));
    float4 c1 = _Raw1.Load(int3(g, 0));
    float4 nr = _Raw4.Load(int3(g, 0));
    _HistOut2[g] = _Raw2.Load(int3(g, 0)).a;
    if (c0.a < 0.5)
    {
        _AccumOut[g] = 0.0;
        _HistOut1[g] = float4(0.0, 0.0, 0.0, 1.0);
        _HistOut3[g] = 0.0;
        _HistOut4[g] = 0.0;
        return;
    }

    // 3x3 neighborhood of the new samples: spatial variance (for a pixel's first frames)
    // and color box of the reflection (to clamp the history so it leaves no trails)
    int2 maxG = int2(_TraceSize.xy) - 1;
    float m1s = 0.0, m2s = 0.0, ns = 0.0;
    float3 rMean = 0.0, rSq = 0.0;
    float most = 0.0, mostR = 0.0, others = 0.0;
    [unroll]
    for (int yy = -1; yy <= 1; yy++)
    {
        [unroll]
        for (int xx = -1; xx <= 1; xx++)
        {
            int2 q = clamp(g + int2(xx, yy), int2(0, 0), maxG);
            float4 a0 = _Raw0.Load(int3(q, 0));
            if (a0.a < 0.5) continue;
            float l = Lum(a0.rgb);
            m1s += l; m2s += l * l; ns += 1.0;
            float3 r = _Raw1.Load(int3(q, 0)).rgb;
            if (xx != 0 || yy != 0) { most = max(most, l); mostR = max(mostR, Lum(r)); others += 1.0; }
            rMean += r; rSq += r * r;
        }
    }
    ns = max(ns, 1.0);
    m1s /= ns; m2s /= ns; rMean /= ns; rSq /= ns;
    float spatialVar = max(m2s - m1s * m1s, 0.0);
    float3 rSigma = sqrt(max(rSq - rMean * rMean, 0.0));

    // Lone sparkle: a sample brighter than its eight neighbors is lowered to the brightest of them. The fixed cap is meant
    // for daytime; at night it lets through samples hundreds of times brighter than the scene.
    if (others > 5.0)
    {
        c0.rgb = ClampLum(c0.rgb, max(6.0 * most, 1e-4));
        if (nr.w > 0.3) c1.rgb = ClampLum(c1.rgb, max(6.0 * mostR, 1e-4));
    }
    float lum = Lum(c0.rgb);
    float3 diff = c0.rgb;
    float var = spatialVar;
    float m1 = lum, m2 = lum * lum;
    float count = 1.0, rCount = 1.0;
    float4 refl = c1;
    float4 dirL = float4(_Raw5.Load(int3(g, 0)).rgb, c0.a - 1.0);   // from here on, a = lamp light that does arrive

    if (_FrameParams.w > 0.5)
    {
        float4 tracePos = _TracePos.Load(int3(g, 0));
        float3 pos = tracePos.xyz;
        float d = tracePos.w;
        float3 v = -pos / max(d, 1e-6);
        float4 a0, a1, a3, a4, b0, b1, b3, b4;
        float wa = FetchHistory(pos + _WorldDelta.xyz, nr.xyz, v, a0, a1, a3, a4);
        float wb = FetchHistory(mul(_VesselReproj, float4(pos, 1.0)).xyz, nr.xyz, v, b0, b1, b3, b4);
        if (max(wa, wb) > 0.0)
        {
            bool useB = wb > wa;
            float4 h0 = useB ? b0 : a0;
            float4 h1 = useB ? b1 : a1;
            float4 h3 = useB ? b3 : a3;
            float4 h4 = useB ? b4 : a4;

            // Anti-lag: if the neighborhood's new light clearly departs from what the history said (a moving shadow,
            // a lamp turning on), the history is shortened so the bounced light doesn't arrive late.
            if (_GIParams6.x > 0.0 && ns > 4.5)
            {
                float noise = sqrt(spatialVar / ns + max(h3.y - h3.x * h3.x, 0.0) / ns) + 0.02 * (m1s + h3.x) + 1e-4;
                float jump = abs(m1s - Lum(h0.rgb)) / noise;
                h3.z = lerp(h3.z, min(h3.z, 4.0), saturate((jump - 3.0) * 0.5) * _GIParams6.x);
            }

            count = min(h3.z + 1.0, _GIParams.w);
            float alpha = max(1.0 / count, _GIParams.z);
            diff = lerp(h0.rgb, c0.rgb, alpha);
            dirL = lerp(h4, dirL, alpha);
            m1 = lerp(h3.x, lum, alpha);
            m2 = lerp(h3.y, lum * lum, alpha);
            float tVar = max(m2 - m1 * m1, 0.0);
            var = count < 4.0 ? max(tVar, spatialVar) : tVar;

            // Reflection: history clamped to the neighborhood's box; matte surfaces can take more history
            float rough = nr.w;
            float k = 1.0 + 3.0 * rough;
            // What is seen in a mirror doesn't move with the surface but with its image, which is on the other side: that point is
            // looked up in the previous frame. Otherwise the reflection smeared or started over with grain when the camera moved.
            float reflT = _Raw5.Load(int3(g, 0)).a;
            float mirror = reflT > 0.0 ? 1.0 - smoothstep(0.2, 0.45, rough) : 0.0;
            if (mirror > 0.0)
            {
                float3 image = pos * (1.0 + reflT / max(d, 1e-3));
                float3 shift = useB ? mul(_VesselReproj, float4(pos, 1.0)).xyz - pos : _WorldDelta.xyz;
                float2 uvm;
                if (PrevUV(image + shift, uvm))
                {
                    int2 m = clamp(int2(TraceCoordOf(uvm) + 0.5), int2(0, 0), maxG);
                    float4 mn = _PrevNormal.Load(int3(m, 0));
                    if (dot(mn.xyz, nr.xyz) > 0.9 && abs(mn.w - rough) < 0.15 && _HistIn3.Load(int3(m, 0)).w > 0.5)
                        h1.rgb = lerp(h1.rgb, _HistIn1.Load(int3(m, 0)).rgb, mirror);
                }
            }
            float3 hr = clamp(h1.rgb, rMean - rSigma * k, rMean + rSigma * k);
            rCount = min(h3.w + 1.0, lerp(8.0, _GIParams.w, rough));
            float ar = max(1.0 / rCount, _GIParams.z);
            refl.rgb = lerp(hr, c1.rgb, ar);
            refl.a = lerp(h1.a, c1.a, alpha);
        }
    }

    // What the filter needs is the noise LEFT in the average, not that of a single sample: with 'count' frames
    // together the variance drops accordingly. It used to take that of one sample, so it blurred the same with 1 frame as
    // with 32 and erased the color things bounce next to them.
    float mean = max(1.0 / count, _GIParams.z);
    var *= mean / (2.0 - mean);
    _AccumOut[g] = float4(diff, var);
    _HistOut1[g] = refl;
    _HistOut3[g] = float4(m1, m2, count, rCount);
    _HistOut4[g] = dirL;
}

// À-trous filter (one pass; dispatched several times with step 1, 2, 4, 8...). 5x5 B-spline kernel.
// It respects edges by: distance to the pixel's plane, normal, and difference in luminance relative to the
// variance (where the image has converged it hardly blurs; where there is noise it blurs more).
// The reflection is only blurred on rough surfaces, and the shadow only in the first two passes.
static const float kAtrous[3] = { 0.375, 0.25, 0.0625 };

[numthreads(8, 8, 1)]
void GIAtrous(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)_TraceSize.x || id.y >= (uint)_TraceSize.y) return;
    int2 g = int2(id.xy);
    float4 c0 = _AtrousIn0.Load(int3(g, 0));
    float4 c1 = _AtrousIn1.Load(int3(g, 0));
    float4 c2 = _AtrousIn2.Load(int3(g, 0));
    float4 nr = _Raw4.Load(int3(g, 0));
    if (dot(nr.xyz, nr.xyz) < 0.25) { _AtrousOut0[g] = c0; _AtrousOut1[g] = c1; _AtrousOut2[g] = c2; return; }

    int step = max(_AtrousStep, 1);
    int2 maxG = int2(_TraceSize.xy) - 1;

    // 3x3 pre-filtered variance: steadier for the luminance test
    float vsum = 0.0, vw = 0.0;
    [unroll]
    for (int vy = -1; vy <= 1; vy++)
    {
        [unroll]
        for (int vx = -1; vx <= 1; vx++)
        {
            int2 q = clamp(g + int2(vx, vy), int2(0, 0), maxG);
            float kv = (vx == 0 ? 2.0 : 1.0) * (vy == 0 ? 2.0 : 1.0);
            vsum += _AtrousIn0.Load(int3(q, 0)).a * kv;
            vw += kv;
        }
    }
    // With few samples together the filter is more tolerant: otherwise it drops exactly the bright samples (darkens) and
    // leaves grain. As it converges it becomes strict and respects the detail of the light.
    float young = 1.0 - saturate((_HistIn3.Load(int3(g, 0)).z - 1.0) / 14.0);
    float sigmaL = _GIParams6.z * (1.0 + 1.5 * young) * sqrt(max(vsum / vw, 0.0)) + 1e-3;

    float4 tracePos = _TracePos.Load(int3(g, 0));
    float3 pos = tracePos.xyz;
    float d = tracePos.w;
    float planeTol = 0.05 + d * 0.0015 * (float)step;
    float rough = nr.w;
    bool doRefl = rough * 24.0 >= (float)step;
    bool doShadow = step <= 2;

    const float wc = 0.140625;   // 0.375²
    float3 s0 = c0.rgb * wc;
    float sv = c0.a * wc * wc;
    float w0 = wc;
    float4 s2 = c2 * wc;
    float3 s1 = c1.rgb * wc;
    float w1 = wc;
    float ssh = c1.a * wc, slamp = c2.a * wc;
    float wsh = wc;

    [unroll]
    for (int yy = -2; yy <= 2; yy++)
    {
        [unroll]
        for (int xx = -2; xx <= 2; xx++)
        {
            if (xx == 0 && yy == 0) continue;
            int2 q = g + int2(xx, yy) * step;
            if (any(q < 0) || any(q > maxG)) continue;
            float4 nq = _Raw4.Load(int3(q, 0));
            if (dot(nq.xyz, nq.xyz) < 0.25) continue;
            float3 pq = _TracePos.Load(int3(q, 0)).xyz;
            float hk = kAtrous[abs(xx)] * kAtrous[abs(yy)];
            float wGeo = hk * exp(-abs(dot(nr.xyz, pq - pos)) / planeTol) * Pow32(saturate(dot(nr.xyz, nq.xyz)));

            float4 t0 = _AtrousIn0.Load(int3(q, 0));
            float w = wGeo * exp(-MaxAbs(t0.rgb - c0.rgb) / sigmaL);
            s0 += t0.rgb * w;
            sv += t0.a * w * w;
            float4 t2 = _AtrousIn2.Load(int3(q, 0));
            s2 += t2 * w;
            w0 += w;

            // Reflection and shadow are only read in the passes that filter them
            if (doRefl || doShadow)
            {
                float4 t1 = _AtrousIn1.Load(int3(q, 0));
                if (doRefl)
                {
                    float wr = wGeo * exp(-abs(nq.w - rough) * 10.0);
                    s1 += t1.rgb * wr;
                    w1 += wr;
                }
                if (doShadow)
                {
                    ssh += t1.a * wGeo; slamp += t2.a * wGeo;
                    wsh += wGeo;
                }
            }
        }
    }

    _AtrousOut0[g] = float4(s0 / w0, sv / (w0 * w0));
    _AtrousOut1[g] = float4(s1 / w1, ssh / wsh);
    _AtrousOut2[g] = float4(s2.rgb / w0, slamp / wsh);
    if (step == 1)
    {
        // History for the next frame. For a newly revealed pixel the filtered version is better (it starts clean),
        // but not later: always storing the filtered one blurs it again every frame, and after 30 frames the contact
        // light and small soft shadows are gone. As it gathers its own samples, it is stored unfiltered.
        float own = saturate((_HistIn3.Load(int3(g, 0)).z - 2.0) / 6.0);
        _HistOut0[g] = lerp(float4(s0 / w0, sv / (w0 * w0)), c0, own);
    }
}

// Six cosine-integrated environment lobes. This inexpensive world lighting base is
// shared by near and distant surfaces; the local ray budget no longer changes grading.
[numthreads(1, 1, 1)]
void GIEnvironment(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 6) return;
    float sign = (id.x & 1) == 0 ? 1.0 : -1.0;
    float3 axis = id.x < 2 ? float3(sign,0,0) : id.x < 4 ? float3(0,sign,0) : float3(0,0,sign);
    float3 sum = 0.0;
    gSoftSky = true;
    [loop] for (uint i = 0; i < 256; i++)
    {
        float u = ((float)i + 0.5) / 256.0;
        float v = (float)reversebits(i) * (1.0 / 4294967296.0);
        sum += Environment(CosineHemisphere(axis, u, v));
    }
    _EnvironmentOut[int2(id.x, 0)] = float4(sum / 256.0, 1);
}

float3 DecodeLighting(float3 color)
{
    return ToLinear(_DeferredParams.z > 0.5 ? -log2(max(color, 1e-6)) : color);
}

// Positive C1 quadratic B-spline. Reconstruct incident light, never albedo or
// the final shaded image. Its support remains smooth when crossing trace cells.
float LightSpline(float x)
{
    x=abs(x);
    return x<.5 ? .75-x*x : .5*max(1.5-x,0)*max(1.5-x,0);
}

[numthreads(8, 8, 1)]
void GICompositeWorld(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)_FullSize.x || id.y >= (uint)_FullSize.y) return;
    int2 px = int2(id.xy);
    float4 raster = _RasterTex.Load(int3(px, 0));
    int mode = (int)_GIParams4.x;
    // Compare: left of the line, KSP's image as is, with nothing traced
    if (_GIParams3.x > 0.0)
    {
        float cut = floor(_GIParams3.x * _FullSize.x);
        if ((float)px.x < cut - 1.0) { _Output[px] = raster; return; }
        if ((float)px.x < cut + 1.0) { _Output[px] = float4(ToOutput(1.0), raster.a); return; }
    }
    float3 pos; float dist; Surface primary;
    bool valid = PixelPos(px, pos, dist);
    if (!valid || _DeferredParams.x < 0.5 || !DeferredSurface(px, pos, normalize(pos), primary))
    {
        _Output[px] = mode == 7 ? float4(.1, .1, .2, raster.a) : mode > 0 && mode < 6 ? float4(.1, .1, .25, raster.a) : raster;
        return;
    }

    // Smooth normal: the light was traced and filtered with it. The normal with relief (primary.n) is the one seen.
    float4 guide = _GuideNormal.Load(int3(px, 0));
    float3 smoothN = guide.a > 0.5 ? normalize(guide.xyz * 2.0 - 1.0) : primary.n;
    if (dot(smoothN, -normalize(pos)) <= 0.0) smoothN = -smoothN;
    SkyAt(pos);
    float3 baseDiffuse = SkyLight(WorldIrradiance(primary.n));
    float rough = 1.0 - saturate(_GBuffer1.Load(int3(px, 0)).a);
    float3 reflected = reflect(normalize(pos), primary.n);
    if (_CaptureParams.z > .5) reflected = mul((float3x3)_EnvironmentRotation,reflected);
    float3 baseReflection;
    if (_SkyColor.w > .5)
    {
        float3 cube = _EnvCube.SampleLevel(linear_clamp_sampler, reflected, rough * _EnvironmentParams.x).rgb;
        baseReflection = SkyLight(WithClouds(reflected, (_GroundColor.w > .5 ? cube : ToLinear(cube)) * _PTParams2.z));
    }
    else baseReflection = Environment(reflect(normalize(pos),primary.n));

    float3 tracedDiffuse = 0.0, tracedReflection = 0.0;
    float shadow = 0.0, wsum = 0.0, coverage = 0.0, cost = 0.0, reflectionSum = 0.0;
    float4 direction = 0.0;
    if (dist < _GIParams.x)
    {
        float2 coord = TraceCoordOf((float2(px) + .5) * _FullSize.zw);
        int2 b = int2(floor(coord+.5));
        float planeTolerance=.01+dist*.0005;
        [unroll] for (int yy = -1; yy <= 1; yy++)
        {
          [unroll] for (int xx = -1; xx <= 1; xx++)
          {
            int2 sampleCell=b+int2(xx,yy);
            int2 q = clamp(sampleCell, int2(0,0), int2(_TraceSize.xy) - 1);
            float4 n = _Raw4.Load(int3(q, 0));
            if (dot(n.xyz, n.xyz) < .25) continue;
            float4 tracePos = _TracePos.Load(int3(q, 0));
            if (tracePos.w < 0.0) continue;
            float3 samplePosition = tracePos.xyz;
            float wb=LightSpline((float)sampleCell.x-coord.x)*LightSpline((float)sampleCell.y-coord.y);
            float planeError=abs(dot(primary.ng,samplePosition-pos));
            float geometry=exp(-planeError/planeTolerance)*Pow8(saturate(dot(smoothN,n.xyz)));
            float w=wb*geometry;
            float4 light = _Final1.Load(int3(q, 0));
            tracedDiffuse += _Final0.Load(int3(q, 0)).rgb * w;
            direction += _Final2.Load(int3(q, 0)) * w;
            float wr=w*exp(-abs(n.w-rough)*16);
            tracedReflection += light.rgb * wr;reflectionSum+=wr;shadow += light.a * w;
            // Only debug view 5 uses the cost: don't read _Raw3 nine times per pixel in game
            if (mode == 5) cost += _Raw3.Load(int3(q, 0)).a * w;
            // Confidence is a validity test, not a periodic dimmer on the light.
            // Fine normal-map detail still modulates the full-resolution material.
            coverage=max(coverage,geometry);wsum += w;
          }
        }
    }
    if (coverage < .02 && dist < _GIParams.x)
    {
        // Edge with no traced cell of its own face. It used to fall back to unshadowed sky light and a thin bright line
        // showed. Now the best matching traced cell is searched farther away and its light is used.
        int2 nearCell = int2(floor(TraceCoordOf((float2(px) + .5) * _FullSize.zw) + .5));
        float best = 0.0; int2 bestCell = nearCell;
        [unroll] for (int fy = -2; fy <= 2; fy++)
        {
          [unroll] for (int fx = -2; fx <= 2; fx++)
          {
            int2 q = clamp(nearCell + int2(fx, fy), int2(0,0), int2(_TraceSize.xy) - 1);
            float4 n = _Raw4.Load(int3(q, 0));
            float4 tracePos = _TracePos.Load(int3(q, 0));
            if (dot(n.xyz, n.xyz) < .25 || tracePos.w < 0.0) continue;
            float score = (0.05 + saturate(dot(smoothN, n.xyz))) / (0.02 + length(tracePos.xyz - pos) / max(dist, 1e-3));
            if (score > best) { best = score; bestCell = q; }
          }
        }
        if (best > 0.0)
        {
            float4 light = _Final1.Load(int3(bestCell, 0));
            tracedDiffuse = _Final0.Load(int3(bestCell, 0)).rgb; direction = _Final2.Load(int3(bestCell, 0));
            tracedReflection = light.rgb; shadow = light.a; cost = 0.0;
            wsum = 1.0; reflectionSum = 1.0; coverage = 1.0;
        }
    }
    float weight = (1.0 - smoothstep(_GIParams.x * .5, _GIParams.x, dist)) * smoothstep(.001,.05,coverage);
    if (wsum > 1e-4)
    {
        tracedDiffuse /= wsum;tracedReflection=reflectionSum>1e-6?tracedReflection/reflectionSum:baseReflection;shadow /= wsum; cost /= wsum;
        direction /= wsum;
    }
    else { weight = 0.0; shadow = 1.0; }

    // Relief in the bounced light: the light was traced with the smooth normal, and its mean direction tells which side it
    // comes from. With the radiance as L(w) = 1 + b.w, cosine sampling gives b = 4 * (tangent part of the mean direction), and
    // the irradiance when tilting the normal changes by 2/3 b.n. Joints and panels stand out even in the shade.
    if (guide.a > 0.5 && _GIParams5.w > 0.0)
    {
        float3 mean = direction.xyz / max(Lum(tracedDiffuse), 1e-4);
        float3 b = 4.0 * (mean - smoothN * dot(mean, smoothN));
        b *= min(1.0, 1.0 / max(length(b), 1e-4));
        float relief = 1.0 + 0.6667 * dot(b, primary.n) * _GIParams5.w;
        // The side of a joint that faces its own surface sees less sky
        relief *= lerp(1.0, saturate(0.5 + 0.5 * dot(primary.n, smoothN)), saturate(_GIParams5.w));
        tracedDiffuse *= clamp(relief, 0.2, 2.0);
    }

    float3 diffuse = lerp(baseDiffuse, tracedDiffuse, weight);
    float3 reflection = primary.F * lerp(baseReflection, tracedReflection, weight) * _GIParams2.y;
    float3 emission = DecodeLighting(_Emission.Load(int3(px,0)).rgb);
    // Keep the scene's actual direct lighting (cloud/long-range shadows and all local
    // lights). Add traced contact occlusion without shadowing emission or fill lights.
    float3 direct = max(DecodeLighting(_DirectLight.Load(int3(px,0)).rgb) - DecodeLighting(_PreLighting.Load(int3(px,0)).rgb), 0.0) + emission;
    float4 spec = _GBuffer1.Load(int3(px,0));
    float3 analyticSun = (primary.albedo * saturate(dot(primary.n, _SunDir.xyz))
        + PrimarySunSpecular(primary, -normalize(pos), spec.rgb, spec.a)) * ToLinear(_SunColor.rgb) * _SunColor.w;
    if (_CaptureParams.x > .5) direct = emission + analyticSun;
    float3 solarComponent = min(max(direct - emission, 0.0), analyticSun);
    float above = SunAbove(pos);
    direct -= solarComponent * (1.0 - above); solarComponent *= above;
    // Craft lights and lamps: what KSP added with them (in its own color space), minus what turned out blocked
    float3 lampComponent = 0.0;
    if (_GIParams3.w > 0.5 && _CaptureParams.x < .5 && _LocalLightCount > 0)
    {
        // (LocalLighting is not called here: it would drag in the ray scene, which this pass doesn't have bound)
        float3 lampDiffuse = 0.0, lampShine = 0.0, sum = 0.0;
        [loop] for (int i = 0; i < _LocalLightCount; i++)
        {
            float3 delta = _LocalLightPos[i].xyz - primary.p; float x = dot(delta, delta) / (_LocalLightPos[i].w * _LocalLightPos[i].w);
            if (x >= 1.0) continue;
            float3 l = normalize(delta);
            float cone = _LocalLightSpot[i].x < -0.5 ? 1.0 : saturate((dot(-l, _LocalLightDir[i].xyz) - _LocalLightSpot[i].x) / max(_LocalLightSpot[i].y - _LocalLightSpot[i].x, 0.001));
            float power = _LocalLightColor[i].w * cone * saturate(1.0 - x * x) / (1.0 + 25.0 * x), nl = saturate(dot(primary.n, l));
            if (power * nl < 0.001) continue;
            float3 incoming = ToLinear(_LocalLightColor[i].rgb) * power;
            sum += _LocalLightColor[i].rgb * power * nl;
            lampDiffuse += primary.albedo * incoming * nl;
            lampShine += MicrofacetSpecular(primary.n, primary.wo, l, primary.f0, rough) * incoming;
        }
        lampComponent = min(max(direct - emission - solarComponent, 0.0), max(ToLinear(ToOutput(primary.albedo) * sum), lampDiffuse) + lampShine);
    }
    direct = max(direct - (solarComponent * (1.0 - shadow) + lampComponent * (1.0 - saturate(direction.a))) * weight * _GIParams2.w, emission);
    float3 indirect = primary.albedo * diffuse * _GIParams2.x;
    float3 color = direct + indirect + reflection;

    if (mode == 1) color = indirect;
    else if (mode == 2) color = primary.albedo;
    else if (mode == 3) color = lerp(1.0, shadow, weight);
    else if (mode == 4) color = reflection;
    else if (mode == 5) color = float3(saturate(cost / 3.0), saturate(cost), 0);
    else if (mode == 6)
    {
        if (px.x < (int)(_FullSize.x*.5)) { _Output[px]=raster; return; }
        if (px.x == (int)(_FullSize.x*.5)) { _Output[px]=float4(0,1,0,raster.a); return; }
    }
    else if (mode == 7) { _Output[px]=float4(weight, 1.0-weight, 0, raster.a); return; }
    _Output[px] = float4(ToOutput(color), raster.a);
}


// The DLL checks this kernel to know that the bundle is of its own version.
[numthreads(1, 1, 1)]
void KRTRevision162(uint3 id : SV_DispatchThreadID) { }

[numthreads(8, 8, 1)]
void GIPositions(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)_TraceSize.x || id.y >= (uint)_TraceSize.y) return;
    int2 g = int2(id.xy);
    float3 pos;
    float dist;
    bool geo = PixelPos(FullPixelOf(g), pos, dist);
    _TracePosOut[g] = float4(pos, geo ? dist : -1.0);
}
