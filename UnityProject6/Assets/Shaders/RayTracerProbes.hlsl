// RayTracerProbes.hlsl: light probes, the cheap part of the tracer. Included by RayTracerGICore.hlsl.
//
// A grid of points (probes) around the craft and the camera, in 6 nested sizes. Each probe stores the light that
// reaches it on its 6 sides and how far away its surroundings are. Each frame only a few are traced, and only those that
// something asked for: this way the cost doesn't depend on the screen resolution and there is no grain to clean.
//   - Light mode: all the bounced light comes from here. It is what runs well on cards without RT cores.
//   - Ray tracing and Path tracing: the last bounce of each ray takes from here the light of what is not on screen.
//
// Same idea as DDGI (Majercik et al. 2019), with an ambient cube instead of octahedral irradiance maps and with
// requests per probe. It uses the same rays as the rest: software BVH or RT cores.

#define PROBE_N 16                 // probes per side in each size
#define PROBE_CASCADES 6
#define PROBE_COUNT 4096           // PROBE_N^3
#define PROBE_RAYS 32
#define PROBE_DEPTH 8              // 8x8 octahedral distance map per probe
#define PROBE_DEPTH_TEXELS 64
#define PROBE_FAR 2.0              // in spacings: farther than this no longer decides whether a probe sees a point of its cell
#define PROBE_LIST_HEAD 4          // [0] chosen, [1] requested, [2] requested in the previous frame

float4 _ProbeOrigin[PROBE_CASCADES];   // xyz: probe (0,0,0) relative to the camera, w: spacing (m)
float4 _ProbeBase[PROBE_CASCADES];     // xyz: world cell of that probe (0..1023)
float4 _ProbeParams;                   // x: on, y: minimum updates before use, z: probes per frame, w: ray length

StructuredBuffer<uint2> _ProbeLight;   // 6 per probe: rgb light on that side, a (side 0) = fraction of rays that hit from behind
StructuredBuffer<uint>  _ProbeDepth;   // 64 per probe: mean distance and its square, in spacings
StructuredBuffer<uint2> _ProbeState;   // world cell that holds the slot, updates so far
StructuredBuffer<uint>  _ProbeList;
StructuredBuffer<float4> _ProbeRays;
RWStructuredBuffer<uint2> _ProbeLightRW;
RWStructuredBuffer<uint>  _ProbeDepthRW;
RWStructuredBuffer<uint2> _ProbeStateRW;
RWStructuredBuffer<uint>  _ProbeListRW;
RWStructuredBuffer<float4> _ProbeRaysRW;   // 2 per ray: light + distance, direction + hits from behind
RWStructuredBuffer<uint2> _ProbeUse;       // requested cell, frame it was requested in

uint2 PackHalf4(float4 v) { return uint2(f32tof16(v.x) | (f32tof16(v.y) << 16), f32tof16(v.z) | (f32tof16(v.w) << 16)); }
float4 UnpackHalf4(uint2 p) { return float4(f16tof32(p.x), f16tof32(p.x >> 16), f16tof32(p.y), f16tof32(p.y >> 16)); }

float2 OctEncode(float3 d)
{
    d /= max(abs(d.x) + abs(d.y) + abs(d.z), 1e-6);
    float2 e = d.xy;
    if (d.z < 0.0) e = (1.0 - abs(d.yx)) * float2(d.x >= 0.0 ? 1.0 : -1.0, d.y >= 0.0 ? 1.0 : -1.0);
    return e * 0.5 + 0.5;
}

float3 OctDecode(float2 uv)
{
    float2 e = uv * 2.0 - 1.0;
    float3 d = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (d.z < 0.0) d.xy = (1.0 - abs(d.yx)) * float2(d.x >= 0.0 ? 1.0 : -1.0, d.y >= 0.0 ? 1.0 : -1.0);
    return normalize(d);
}

// Place of the cell in the buffers: the grid wraps around, so when moving only the probes at the edge are new
uint ProbeSlot(int c, int3 cell, out uint key)
{
    uint3 world = (uint3)((int3)_ProbeBase[c].xyz + cell) & 1023u;
    key = world.x | (world.y << 10) | (world.z << 20) | (1u << 30);
    uint3 w = world & (uint)(PROBE_N - 1);
    return (uint)c * PROBE_COUNT + w.x + w.y * PROBE_N + w.z * PROBE_N * PROBE_N;
}

float3 ProbePosition(int c, int3 cell) { return _ProbeOrigin[c].xyz + float3(cell) * _ProbeOrigin[c].w; }

// 0 outside this grid size .. 1 well inside
float ProbeFade(int c, float3 p)
{
    float3 g = (p - _ProbeOrigin[c].xyz) / _ProbeOrigin[c].w;
    float3 e = min(g, (float)(PROBE_N - 1) - g);
    return saturate((min(e.x, min(e.y, e.z)) - 0.3) / 1.7);
}

// Mean distance and its square towards 'd', with a bilinear filter inside the probe's map
float2 ProbeDistance(uint slot, float3 d)
{
    float2 t = clamp(OctEncode(d) * PROBE_DEPTH - 0.5, 0.0, PROBE_DEPTH - 1.001);
    int2 b = int2(t);
    float2 f = t - float2(b);
    uint base = slot * PROBE_DEPTH_TEXELS + (uint)(b.y * PROBE_DEPTH + b.x);
    uint a00 = _ProbeDepth[base], a10 = _ProbeDepth[base + 1u], a01 = _ProbeDepth[base + PROBE_DEPTH], a11 = _ProbeDepth[base + PROBE_DEPTH + 1u];
    float2 x0 = lerp(float2(f16tof32(a00), f16tof32(a00 >> 16)), float2(f16tof32(a10), f16tof32(a10 >> 16)), f.x);
    float2 x1 = lerp(float2(f16tof32(a01), f16tof32(a01 >> 16)), float2(f16tof32(a11), f16tof32(a11 >> 16)), f.x);
    return lerp(x0, x1, f.y);
}

void AddProbe(uint slot, float3 n, float w, inout float3 light, inout float3 slope)
{
    uint first = slot * 6u;
    float3 xp = UnpackHalf4(_ProbeLight[first]).rgb, xn = UnpackHalf4(_ProbeLight[first + 1u]).rgb;
    float3 yp = UnpackHalf4(_ProbeLight[first + 2u]).rgb, yn = UnpackHalf4(_ProbeLight[first + 3u]).rgb;
    float3 zp = UnpackHalf4(_ProbeLight[first + 4u]).rgb, zn = UnpackHalf4(_ProbeLight[first + 5u]).rgb;
    float3 n2 = n * n;
    light += w * ((n.x >= 0.0 ? xp : xn) * n2.x + (n.y >= 0.0 ? yp : yn) * n2.y + (n.z >= 0.0 ? zp : zn) * n2.z);
    slope += w * float3(Lum(xp) - Lum(xn), Lum(yp) - Lum(yn), Lum(zp) - Lum(zn));
}

static bool gProbeRays = false;   // Light mode: check doubtful probes with a short ray
static uint gProbeSeed = 0u;

// Light that reaches a point with normal n from the 8 probes around it. Returns the weight (0 = none is usable).
float ProbeGather(int c, float3 p, float3 n, float3 view, out float3 light, out float3 slope)
{
    light = 0.0; slope = 0.0;
    float spacing = _ProbeOrigin[c].w;
    float3 q = p + (n * 0.25 + view * 0.1) * spacing;   // move away from the surface so as not to read the shadow of the wall itself
    float3 g = (q - _ProbeOrigin[c].xyz) / spacing;
    int3 b = int3(floor(g));
    float3 f = g - float3(b);
    float wsum = 0.0;
    float doubt = 0.0, doubtSeen = 0.0; uint doubtSlot = 0u; float3 doubtAt = 0.0;   // probes that may or may not see the point
    [loop] for (int k = 0; k < 8; k++)
    {
        int3 o = int3(k & 1, (k >> 1) & 1, k >> 2);
        int3 cell = b + o;
        if (any(cell < 0) || any(cell >= PROBE_N)) continue;
        float3 t = lerp(1.0 - f, f, float3(o));
        float w = t.x * t.y * t.z;
        if (w < 0.004) continue;
        uint key, slot = ProbeSlot(c, cell, key);
        _ProbeUse[slot] = uint2(key, (uint)_FrameParams.x);   // request it: it is kept up to date while something uses it
        uint2 state = _ProbeState[slot];
        if (state.x != key || (float)state.y < _ProbeParams.y) continue;
        if (UnpackHalf4(_ProbeLight[slot * 6u]).a > 0.25) continue;   // stuck inside a wall or under the terrain
        float3 pp = ProbePosition(c, cell);
        float3 toProbe = normalize(pp - p);
        float facing = dot(toProbe, n) * 0.5 + 0.5;
        w *= facing * facing + 0.05;
        // Is there anything between the probe and the point? (Chebyshev, as in variance shadow maps)
        float3 r = q - pp;
        float dist = length(r) / spacing;
        float2 m = ProbeDistance(slot, r);
        float variance = max(abs(m.y - m.x * m.x), 0.0004), gap = dist - m.x;
        float seen = gap > 0.02 ? variance / (variance + gap * gap) : 1.0;
        // Wall seen almost edge-on: the distances come out mixed and there is no way to know. One of the doubtful ones is drawn at
        // random and a short ray decides; over the frames all of them come up.
        if (gProbeRays && w > 0.01 && gap * gap < 9.0 * variance && gap > -2.0 * sqrt(variance) && variance > 0.001)
        {
            doubt += w;
            if (Rand(gProbeSeed) * doubt < w) { doubtSlot = slot; doubtAt = pp; doubtSeen = max(w * seen * seen * seen, 1e-6); }
        }
        w *= seen * seen * seen;
        if (w < 1e-6) continue;
        AddProbe(slot, n, w, light, slope);
        wsum += w;
    }
    if (doubt > 0.0)
    {
        float3 o = p + n * (0.01 + 0.01 * spacing), d = doubtAt - o;
        float far = length(d);
        gTerrainTMin = _GIParams4.w;
        bool blocked = OccludedScene(o, d / max(far, 1e-4), far);
        gTerrainTMin = 0.0;
        // The doubtful ones already went in with what their map says. Blocked: the drawn one's share is removed. In sight: it speaks
        // for all the doubtful ones.
        float w = blocked ? (wsum > doubtSeen * 1.05 ? -doubtSeen : 0.0) : doubt;
        AddProbe(doubtSlot, n, w, light, slope);
        wsum += w;
        light = max(light, 0.0);
    }
    if (wsum > 1e-6) { light /= wsum; slope /= wsum; }
    return wsum;
}

// Searches from the finest size to the largest. 'pick' (0..1 per pixel) spreads the change between sizes so the line doesn't show.
bool ProbeLookup(float3 p, float3 n, float3 view, float pick, out float3 light, out float3 slope, out float spacing)
{
    light = 0.0; slope = 0.0; spacing = _ProbeOrigin[PROBE_CASCADES - 1].w;
    if (_ProbeParams.x < 0.5) return false;
    [loop] for (int c = 0; c < PROBE_CASCADES; c++)
    {
        if (ProbeFade(c, p) <= pick) continue;
        if (ProbeGather(c, p, n, view, light, slope) > 1e-4) { spacing = _ProbeOrigin[c].w; return true; }
    }
    return false;
}

float3 ProbeIrradiance(Surface s, float pick)
{
    float3 light, slope; float spacing;
    return ProbeLookup(s.p, s.n, s.wo, pick, light, slope, spacing) ? light : 0.0;
}

// Last point of a path on metal: metal has no diffuse light, so without this it came out black inside another reflection.
// It gets the light that arrives from the side it reflects towards.
float3 LastShine(Surface s, float3 d, float pick)
{
    if (Lum(s.F) < 0.15) return 0.0;
    float3 r = reflect(d, s.n), light, slope; float spacing;
    return s.F * (ProbeLookup(s.p, r, s.wo, pick, light, slope, spacing) ? light : Environment(r));
}

// ------------------------------------------------------------------ update

[numthreads(1, 1, 1)]
void GIProbeBegin(uint3 id : SV_DispatchThreadID)
{
    _ProbeListRW[2] = _ProbeListRW[1];
    _ProbeListRW[0] = 0u;
    _ProbeListRW[1] = 0u;
}

// Cell within the current grid of the probe that holds a slot. False if it was left behind.
bool ProbeCell(uint slot, uint key, out int c, out int3 cell)
{
    c = (int)(slot / PROBE_COUNT);
    uint3 world = uint3(key, key >> 10, key >> 20) & 1023u;
    cell = (int3)((world - (uint3)_ProbeBase[c].xyz) & 1023u);
    return all(cell < PROBE_N);
}

// Chooses which probes are traced in this frame: first the newly requested ones, and the rest in turns
[numthreads(64, 1, 1)]
void GIProbeSelect(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= PROBE_CASCADES * PROBE_COUNT) return;
    uint slot = PROBE_CASCADES * PROBE_COUNT - 1u - id.x;   // coarse grids first: they are few, and the fine ones fall back on them while starting up
    uint2 use = _ProbeUse[slot];
    uint frame = (uint)_FrameParams.x;
    if (use.x == 0u || frame - use.y > 12u) return;
    int c; int3 cell;
    if (!ProbeCell(slot, use.x, c, cell)) return;
    uint2 state = _ProbeStateRW[slot];
    if (state.x != use.x) state = uint2(use.x, 0u);
    uint total;
    InterlockedAdd(_ProbeListRW[1], 1u, total);
    uint budget = max((uint)_ProbeParams.z, 1u);
    uint turns = max((_ProbeListRW[2] + budget - 1u) / budget, 1u);
    // Starting all of them comes before refining: those with few updates go at twice the pace of the rest
    if (state.y > 0u && (Pcg(slot) + frame) % (state.y < 6u ? (turns + 1u) / 2u : turns) != 0u) return;
    uint place;
    InterlockedAdd(_ProbeListRW[0], 1u, place);
    if (place >= budget) return;   // no room: its turn comes back in another frame
    state.y = min(state.y + 1u, 1000u);
    _ProbeStateRW[slot] = state;
    _ProbeListRW[PROBE_LIST_HEAD + place] = slot;
}

float3 ProbeRayDirection(uint i, uint seed)
{
    // Randomly rotated Fibonacci spiral: the 32 rays are even over the sphere and land somewhere else each time
    float a = Rand(seed) * 6.28318530718, z0 = Rand(seed) * 2.0 - 1.0, b = Rand(seed) * 6.28318530718;
    float cz = 1.0 - (2.0 * (float)i + 1.0) / (float)PROBE_RAYS;
    float sz = sqrt(saturate(1.0 - cz * cz)), phi = (float)i * 2.39996322973 + b;
    float s0 = sqrt(saturate(1.0 - z0 * z0));
    float3 axis = float3(s0 * cos(a), s0 * sin(a), z0), t, u;
    Onb(axis, t, u);
    return normalize(t * (sz * cos(phi)) + u * (sz * sin(phi)) + axis * cz);
}

bool HitFromBehind(Hit h, float3 d)
{
#if defined(KSPRT_HWRT)
    if (h.inst == HW_FALLBACK_INST) return false;
#endif
    Tri tr = _Tris[h.tri];
    return dot(ToWorldNormal(_Instances[h.inst], cross(tr.e1, tr.e2)), d) > 0.0;
}

[numthreads(PROBE_RAYS, 1, 1)]
void GIProbeTrace(uint3 id : SV_DispatchThreadID, uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    uint place = group.x;
    if (place >= min(_ProbeList[0], (uint)_ProbeParams.z)) return;
    uint slot = _ProbeList[PROBE_LIST_HEAD + place];
    int c; int3 cell;
    ProbeCell(slot, _ProbeState[slot].x, c, cell);
    gRaySteps = 0; gRayIncomplete = false; gTerrainTMin = 0.0;
    gSecondaryHits = 0; gEnvironmentMisses = 0; gSunBlocked = 0;
    float spacing = _ProbeOrigin[c].w;
    float3 o = ProbePosition(c, cell);
    uint frameSeed = Pcg(slot + Pcg((uint)_FrameParams.x));
    float3 d = ProbeRayDirection(local.x, frameSeed);
    uint seed = Pcg(frameSeed + local.x + 1u);

    float far = PROBE_FAR;
    float reach = max(_ProbeParams.w, spacing * 4.0);
    float3 light = 0.0; float t = far, behind = 0.0;
    gSoftSky = true; SkyAt(o);
    Hit h = ClosestScene(o, d, reach);
    if (gRayIncomplete) behind = -1.0;             // interrupted ray: it says nothing
    else if (h.inst < 0) light = Environment(d);
    else
    {
        t = min(h.t / spacing, far);
        if (HitFromBehind(h, d)) { behind = 1.0; t *= 0.2; }
        else
        {
            Surface s = GetSurface(h, o, d);
            RefineSecondary(s, d);
            light = s.emission + SunLight(s, -d, seed, max(_GIRays.z, spacing * 2.0), 0.0) + LocalLight(s, _GIRays.z, seed);
            light += s.albedo * ProbeIrradiance(s, Rand(seed)) * _GIParams.y + LastShine(s, d, Rand(seed));
        }
    }
    uint first = (place * PROBE_RAYS + local.x) * 2u;
    _ProbeRaysRW[first] = float4(max(light, 0.0), t);
    _ProbeRaysRW[first + 1u] = float4(d, behind);
}

[numthreads(PROBE_DEPTH_TEXELS, 1, 1)]
void GIProbeBlend(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    uint place = group.x;
    if (place >= min(_ProbeList[0], (uint)_ProbeParams.z)) return;
    uint slot = _ProbeList[PROBE_LIST_HEAD + place];
    float updates = max((float)_ProbeState[slot].y, 1.0);
    uint first = place * PROBE_RAYS * 2u;
    uint i;

    // Distances: each texel gathers the rays that go more or less its way
    float3 toward = OctDecode((float2(local.x % PROBE_DEPTH, local.x / PROBE_DEPTH) + 0.5) / PROBE_DEPTH);
    float2 depth = 0.0; float dw = 0.0;
    [loop] for (i = 0; i < PROBE_RAYS; i++)
    {
        float4 ray = _ProbeRays[first + i * 2u + 1u];
        if (ray.w < 0.0) continue;
        float w = saturate(dot(toward, ray.xyz));
        w = Pow32(w) * Pow8(w);   // narrow: so that a gap to one side doesn't erase the wall in front
        float t = _ProbeRays[first + i * 2u].w;
        depth += float2(t, t * t) * w; dw += w;
    }
    uint texel = slot * PROBE_DEPTH_TEXELS + local.x;
    if (dw > 1e-3)
    {
        depth /= dw;
        uint old = _ProbeDepthRW[texel];
        if (updates > 1.5) depth = lerp(float2(f16tof32(old), f16tof32(old >> 16)), depth, max(1.0 / updates, 0.05) * saturate(dw * 2.0));
        _ProbeDepthRW[texel] = f32tof16(depth.x) | (f32tof16(depth.y) << 16);
    }
    else if (updates < 1.5) _ProbeDepthRW[texel] = f32tof16(PROBE_FAR) | (f32tof16(PROBE_FAR * PROBE_FAR) << 16);

    // Light: one side of the cube per thread
    if (local.x >= 6u) return;
    float side = (local.x & 1u) == 0u ? 1.0 : -1.0;
    uint axis = local.x >> 1;
    float3 sum = 0.0; float cw = 0.0, behind = 0.0, valid = 0.0;
    [loop] for (i = 0; i < PROBE_RAYS; i++)
    {
        float4 ray = _ProbeRays[first + i * 2u + 1u];
        if (ray.w < 0.0) continue;
        valid += 1.0; behind += ray.w;
        float w = saturate(side * (axis == 0u ? ray.x : axis == 1u ? ray.y : ray.z));
        if (ray.w > 0.5) continue;   // the back face of a wall emits no light: don't count it as black
        sum += _ProbeRays[first + i * 2u].rgb * w; cw += w;
    }
    float4 fresh = float4(cw > 1e-3 ? sum / cw : 0.0, behind / max(valid, 1.0));
    uint lobe = slot * 6u + local.x;
    float4 stored = UnpackHalf4(_ProbeLightRW[lobe]);
    float blend = max(1.0 / updates, 0.06);
    if (updates > 1.5)
    {
        // If the light changed suddenly (an engine, a lamp) it adapts faster
        float change = MaxAbs(fresh.rgb - stored.rgb) / max(MaxAbs(stored.rgb) + 0.02, 1e-4);
        blend = max(blend, saturate((change - 1.0) * 0.25) * 0.4);
        fresh = lerp(stored, fresh, blend);
    }
    _ProbeLightRW[lobe] = PackHalf4(min(fresh, 60000.0));
}
