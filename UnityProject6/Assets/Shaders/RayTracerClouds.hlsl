// RayTracerClouds.hlsl: the volumetric clouds as one more material of the traced scene. Included by RayTracerGICore.hlsl.
//
// It doesn't draw the clouds the camera sees: their own mod still does that (Blackrack's volumetric EVE). Here the rays go through that
// same volume (the mod provides coverage, types, heights, noise and rotation while it runs) and come out with its light, its shadow and
// its own glow: clouds show in reflections, light the scene and block the Sun. How much light they return and whether they glow comes from Clouds.cfg.
//
//   GICloudSeen how much of a layer there is near here, to spend nothing on those not in sight
//   GICloudMap  puts each layer's coverage and type in a square around the camera (so it doesn't matter if the map is flat or a cube)
//   GICloudSky  the whole sky with its clouds in 128x128: read by the diffuse rays, the probes and the ambient light
//   CloudRay    one exact ray: smooth reflections

#define CLOUD_LAYERS 6
#define CLOUD_TYPES 8
#define CLOUD_SKY 128

int _CloudCount;                                 // layers with a body: clouds, fog, rain, dust. They go first in the lists
int _CloudTotal;                                 // plus those that only glow (auroras) after them; 0 = this module does nothing
float4 _CloudShell[CLOUD_LAYERS];                // inner radius, outer radius, how much coverage (0..1), noise erosion
float4 _CloudLook[CLOUD_LAYERS];                 // (free), glow against the light (0..1), density, number of types
float4 _CloudTint[CLOUD_LAYERS];                 // how much of each color returns (0..1)
float4 _CloudLight[CLOUD_LAYERS];                // own light (linear)
float4 _CloudTypes[CLOUD_LAYERS * CLOUD_TYPES];  // density per meter, softness of the edge, 1 / noise size in meters
float4 _CloudOffsets[CLOUD_LAYERS * CLOUD_TYPES];// how far each type's noise has moved
float4x4 _CloudFrame[CLOUD_LAYERS];              // position relative to the camera -> layer frame
float4 _CloudCenter;                             // planet center relative to the camera, w = its radius
float4 _CloudEast, _CloudNorth, _CloudUp;        // axes of the square, w of East = meters to half the image
float4 _CloudSun, _CloudSunColor;                // the world's Sun (inside a cockpit it is in another frame)
float4 _CloudParams;                             // blend with the previous frame, exact rays (0/1), shadow at the bounce (0..1), range (m)

Texture2DArray<float2> _CloudMap;                // coverage, type
Texture2DArray<float2> _CloudCurves;             // by type (x) and height (y): coverage, density
Texture3D<float> _CloudNoise0;
Texture3D<float> _CloudNoise1;
Texture3D<float> _CloudNoise2;
Texture3D<float> _CloudNoise3;
Texture3D<float> _CloudNoise4;
Texture3D<float> _CloudNoise5;
SamplerState trilinear_repeat_sampler;
Texture2D<float4> _CloudSky;                     // rgb light of the clouds, a = how much sky shows behind
Texture2D<float4> _CloudSkyBefore;
RWTexture2D<float4> _CloudSkyOut;

RWTexture2DArray<float2> _CloudMapOut;
RWStructuredBuffer<uint> _CloudSeenOut;          // per layer: the highest coverage (0..1000) and at how many points there is something
Texture2D<float4> _CloudCover2D;
TextureCube<float4> _CloudCoverCube;
Texture2D<float4> _CloudType2D;
TextureCube<float4> _CloudTypeCube;
float4 _CloudCoverMask, _CloudTypeMask;          // which channel to use; all zero = the layer doesn't have that map
float4 _CloudBake;                               // layer, coverage in a cube, type in a cube, side of the square in texels (in GICloudSeen, its place in the list)

static bool gClearSky = false;                   // the sky without clouds: the caller adds them separately with CloudRay

// ------------------------------------------------------------------ coverage square

float2 CloudPlateUV(float3 r)
{
    float up = max(dot(r, _CloudUp.xyz), 1e-3 * length(r));
    float2 q = float2(dot(r, _CloudEast.xyz), dot(r, _CloudNorth.xyz)) / up * (_CloudCenter.w / _CloudEast.w);
    return q / (1.0 + length(q)) * 0.5 + 0.5;   // detail up close and the whole horizon at the edges
}

float2 CloudCover(float2 uv)   // coverage and type of the layer being copied
{
    float2 e = uv * 2.0 - 1.0; float k = min(length(e), 0.995);
    e = e / max(length(e), 1e-5) * k / (1.0 - k) * _CloudEast.w / _CloudCenter.w;
    float3 r = normalize(_CloudUp.xyz + _CloudEast.xyz * e.x + _CloudNorth.xyz * e.y);   // from the planet's center
    float3 d = normalize(mul((float3x3)_CloudFrame[(int)_CloudBake.x], r));
    uv = float2(0.5 + atan2(d.x, d.z) * 0.15915494, acos(clamp(d.y, -1.0, 1.0)) * 0.31830989);
    float cover = 1.0, type = 0.0;
    if (dot(_CloudCoverMask, 1.0) > 0.0)
        cover = dot(_CloudBake.y > 0.5 ? _CloudCoverCube.SampleLevel(linear_clamp_sampler, d, 0.0) : _CloudCover2D.SampleLevel(linear_repeat_sampler, uv, 0.0), _CloudCoverMask);
    if (dot(_CloudTypeMask, 1.0) > 0.0)
        type = dot(_CloudBake.z > 0.5 ? _CloudTypeCube.SampleLevel(linear_clamp_sampler, d, 0.0) : _CloudType2D.SampleLevel(linear_repeat_sampler, uv, 0.0), _CloudTypeMask);
    return saturate(float2(cover, type));
}

[numthreads(64, 1, 1)]
void GICloudSeen(uint3 id : SV_DispatchThreadID)
{
    uint cover = (uint)(CloudCover((float2(id.x % 64, id.x / 64) + 0.5) / 64.0).x * 1000.0), slot = (uint)_CloudBake.w * 2;
    InterlockedMax(_CloudSeenOut[slot], cover);
    InterlockedAdd(_CloudSeenOut[slot + 1], cover > 30 ? 1u : 0u);
}

[numthreads(8, 8, 1)]
void GICloudMap(uint3 id : SV_DispatchThreadID)
{
    _CloudMapOut[uint3(id.xy, (uint)_CloudBake.x)] = CloudCover((float2(id.xy) + 0.5) / _CloudBake.w);
}

// ------------------------------------------------------------------ the volume

float CloudNoise(int layer, float3 p, float lod)
{
    float n = 0.5;
    [branch] if (layer == 0) n = _CloudNoise0.SampleLevel(trilinear_repeat_sampler, p, lod);
    else if (layer == 1) n = _CloudNoise1.SampleLevel(trilinear_repeat_sampler, p, lod);
    else if (layer == 2) n = _CloudNoise2.SampleLevel(trilinear_repeat_sampler, p, lod);
    else if (layer == 3) n = _CloudNoise3.SampleLevel(trilinear_repeat_sampler, p, lod);
    else if (layer == 4) n = _CloudNoise4.SampleLevel(trilinear_repeat_sampler, p, lod);
    else n = _CloudNoise5.SampleLevel(trilinear_repeat_sampler, p, lod);
    return n;
}

// Extinction per meter of a layer at 'p' (relative to the camera). lod < 0: without the fine noise, for light and shadows.
float CloudDensity(int layer, float3 p, float lod)
{
    float3 r = p - _CloudCenter.xyz;
    float2 shell = _CloudShell[layer].xy;
    float height = (length(r) - shell.x) / (shell.y - shell.x);
    if (height <= 0.0 || height >= 1.0) return 0.0;
    float2 map = _CloudMap.SampleLevel(linear_clamp_sampler, float3(CloudPlateUV(r), layer), 0.0);
    float2 curve = _CloudCurves.SampleLevel(linear_clamp_sampler, float3(map.y, height, layer), 0.0);
    float body = saturate(map.x * _CloudShell[layer].z + curve.x - 1.0);
    if (body <= 0.0) return 0.0;
    float t = map.y * (_CloudLook[layer].w - 1.0); int a = (int)t, b = min(a + 1, (int)_CloudLook[layer].w - 1);
    float2 type = lerp(_CloudTypes[layer * CLOUD_TYPES + a].xy, _CloudTypes[layer * CLOUD_TYPES + b].xy, t - (float)a);
    float noise = 0.5;
    if (lod >= 0.0)
    {
        // Between two types with noise of different size, both are blended
        float3 q = mul(_CloudFrame[layer], float4(p, 1.0)).xyz; float mixed = t - (float)a;
        a += layer * CLOUD_TYPES; b += layer * CLOUD_TYPES;
        bool same = abs(_CloudTypes[a].z - _CloudTypes[b].z) < 1e-7;
        int only = !same && mixed > 0.95 ? b : a;
        noise = CloudNoise(layer, q * _CloudTypes[only].z - _CloudOffsets[only].xyz, lod);
        [branch] if (!same && mixed > 0.05 && mixed <= 0.95) noise = lerp(noise, CloudNoise(layer, q * _CloudTypes[b].z - _CloudOffsets[b].xyz, lod), mixed);
    }
    return saturate((body - noise * _CloudShell[layer].w) / max(type.y, 0.12)) * curve.y * type.x * _CloudLook[layer].z;
}

float CloudHG(float c, float g) { float g2 = g * g; return (1.0 - g2) / pow(max(1.0 + g2 - 2.0 * g * c, 1e-4), 1.5); }   // 1 = even

float2 CloudSphere(float3 o, float3 d, float radius)   // entry and exit; x > y if it misses
{
    float3 r = o - _CloudCenter.xyz; float b = dot(r, d), len = length(r), k = b * b - (len - radius) * (len + radius);
    if (k < 0.0) return float2(1.0, -1.0);
    k = sqrt(k); return float2(-b - k, -b + k);
}

// The stretch of the ray inside those layers, from the lowest to the highest
bool CloudSpan(float3 o, float3 d, float reach, int first, int last, float most, out float near, out float far)
{
    float inner = 1e30, outer = 0.0;
    [loop] for (int i = first; i < last; i++) { inner = min(inner, _CloudShell[i].x); outer = max(outer, _CloudShell[i].y); }
    near = 0.0; far = 0.0;
    float2 big = CloudSphere(o, d, outer);
    if (big.x > big.y || big.y <= 0.0) return false;
    float2 small = CloudSphere(o, d, inner), ground = CloudSphere(o, d, _CloudCenter.w);
    near = max(big.x, 0.0); far = big.y;
    if (small.x < small.y && small.y > 0.0) { if (small.x > 0.0) far = small.x; else near = small.y; }
    if (ground.x < ground.y && ground.x > 0.0 && near > ground.x) return false;   // on the other side of the planet
    far = min(far, reach);
    if (near > most) return false;
    far = min(far, near + most);
    return far > near;
}

// How much sunlight reaches a point (0..1) through the clouds
float CloudShadow(float3 p)
{
    if (_CloudCount <= 0 || _CloudParams.z <= 0.0) return 1.0;
    float near, far; if (!CloudSpan(p, _CloudSun.xyz, 1e9, 0, _CloudCount, _CloudParams.w, near, far)) return 1.0;
    float step = (far - near) / 6.0, depth = 0.0;
    [loop] for (int i = 0; i < 6; i++)
        [loop] for (int l = 0; l < _CloudCount; l++) depth += CloudDensity(l, p + _CloudSun.xyz * (near + ((float)i + 0.5) * step), -1.0) * step;
    return lerp(1.0, max(exp(-depth), 0.06), _CloudParams.z);
}

float3 CloudCube(float3 d, float lod)
{
    float3 c = _EnvCube.SampleLevel(linear_clamp_sampler, d, lod).rgb;
    return (_GroundColor.w > 0.5 ? c : ToLinear(c)) * _PTParams2.z;
}

// A ray through the clouds. rgb: the light they send to the origin; a: how much shows of what is behind.
float4 CloudBody(float3 o, float3 d, float reach, int steps, float jitter)
{
    float near, far;
    if (_CloudCount <= 0 || !CloudSpan(o, d, reach, 0, _CloudCount, _CloudParams.w, near, far)) return float4(0.0, 0.0, 0.0, 1.0);
    float3 above, below;
    if (_SkyColor.w > 0.5) { float blur = max(_EnvironmentParams.x - 2.0, 0.0); above = CloudCube(_CloudUp.xyz, blur); below = CloudCube(-_CloudUp.xyz, blur); }
    else { above = ToLinear(_SkyColor.rgb) * _PTParams2.z; below = ToLinear(_GroundColor.rgb) * _PTParams2.z; }
    float3 sun = ToLinear(_CloudSunColor.rgb) * _CloudSunColor.w;
    // With the Sun low, the cloud takes the color of the sky on that side; this way it works for any atmosphere
    float3 dusk = sun;
    if (_SkyColor.w > 0.5) { dusk = CloudCube(_CloudSun.xyz, max(_EnvironmentParams.x - 4.0, 0.0)); dusk = sun * dusk / max(max(dusk.r, max(dusk.g, dusk.b)), 1e-4); }
    float toSun = dot(d, _CloudSun.xyz);
    float3 light = 0.0; float through = 1.0;
    float previous = near;
    [loop] for (int i = 0; i < steps; i++)
    {
        // Steps that grow with distance: detail up close, far away the overall shape is enough
        float u = ((float)i + 1.0) / (float)steps, next = lerp(near, far, lerp(u, u * u, 0.6)), step = next - previous;
        float3 p = o + d * lerp(previous, next, jitter);
        float lod = clamp(log2(step / 60.0), 0.0, 4.0);
        previous = next;
        [loop] for (int l = 0; l < _CloudCount; l++)
        {
            float density = CloudDensity(l, p, lod);
            if (density <= 0.0) continue;
            // Sunlight that reaches this point: four samples, farther and farther apart
            float depth = 0.0, at = 0.0;
            [loop] for (int k = 0; k < 4; k++)
            {
                float s = 60.0 * pow(2.6, (float)k);
                [loop] for (int m = 0; m < _CloudCount; m++) depth += CloudDensity(m, p + _CloudSun.xyz * (at + s * 0.5), -1.0) * s;
                at += s;
            }
            float shine = _CloudLook[l].y;
            float ahead = lerp(1.0, 0.75 * CloudHG(toSun, 0.8 * shine) + 0.25 * CloudHG(toSun, -0.25), shine);
            float3 r = p - _CloudCenter.xyz; float len = length(r);
            float rise = dot(r, _CloudSun.xyz) / len + sqrt(max(1.0 - _CloudCenter.w * _CloudCenter.w / (len * len), 0.0));   // height of the Sun over the horizon
            float3 beam = lerp(dusk, sun, smoothstep(0.02, 0.25, rise)) * smoothstep(-0.02, 0.03, rise);
            // Multiple scattering in three orders: each one loses strength, goes deeper and spreads more evenly
            float3 lit = beam * 0.68 * (exp(-depth) * min(ahead, 6.0) + 0.6 * exp(-0.35 * depth) * lerp(1.0, min(ahead, 6.0), 0.35) + 0.36 * exp(-0.12 * depth));
            float height = saturate((len - _CloudShell[l].x) / (_CloudShell[l].y - _CloudShell[l].x));
            lit += lerp(below, above, 0.35 + 0.65 * height) * lerp(0.55, 1.0, height);
            float kept = exp(-density * step);
            light += through * (1.0 - kept) * (lit * _CloudTint[l].rgb + _CloudLight[l].rgb);
            through *= kept;
        }
        if (through < 0.01) { through = 0.0; break; }
    }
    return float4(light, through);
}

// Auroras: high, almost transparent curtains that only give light. They go behind the clouds.
float3 CloudGlow(float3 o, float3 d, float reach, float jitter)
{
    float near, far; float3 light = 0.0;
    if (_CloudTotal <= _CloudCount || !CloudSpan(o, d, reach, _CloudCount, _CloudTotal, 900000.0, near, far)) return 0.0;
    float step = (far - near) / 12.0;
    [loop] for (int i = 0; i < 12; i++)
        [loop] for (int l = _CloudCount; l < _CloudTotal; l++)
            light += _CloudLight[l].rgb * (1.0 - exp(-CloudDensity(l, o + d * (near + ((float)i + jitter) * step), 3.0) * step));
    return light;
}

float4 CloudRay(float3 o, float3 d, float reach, int steps, float jitter)
{
    if (_CloudTotal <= 0) return float4(0.0, 0.0, 0.0, 1.0);
    float4 c = CloudBody(o, d, reach, steps, jitter);
    if (c.a > 0.01) c.rgb += c.a * CloudGlow(o, d, reach, jitter);
    return c;
}

// ------------------------------------------------------------------ the sky with clouds

float2 CloudSkyUV(float3 d)
{
    d /= max(abs(d.x) + abs(d.y) + abs(d.z), 1e-6);
    float2 e = d.xz;
    if (d.y < 0.0) e = (1.0 - abs(d.zx)) * float2(d.x >= 0.0 ? 1.0 : -1.0, d.z >= 0.0 ? 1.0 : -1.0);
    return e * 0.5 + 0.5;
}

float3 CloudSkyDir(float2 uv)
{
    float2 e = uv * 2.0 - 1.0;
    float3 d = float3(e.x, 1.0 - abs(e.x) - abs(e.y), e.y);
    if (d.y < 0.0) d.xz = (1.0 - abs(d.zx)) * float2(d.x >= 0.0 ? 1.0 : -1.0, d.z >= 0.0 ? 1.0 : -1.0);
    return normalize(d);
}

[numthreads(8, 8, 1)]
void GICloudSky(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= CLOUD_SKY)) return;
    uint seed = Pcg(id.x + Pcg(id.y + Pcg((uint)_FrameParams.x)));
    float2 wiggle = float2(Rand(seed), Rand(seed));
    float4 now = CloudRay(0.0, CloudSkyDir((float2(id.xy) + wiggle) / CLOUD_SKY), 1e9, 28, Rand(seed));
    _CloudSkyOut[id.xy] = lerp(_CloudSkyBefore.Load(int3(id.xy, 0)), now, _CloudParams.x);
}

// Puts the clouds on the sky light that comes from 'd' (world direction)
float3 WithClouds(float3 d, float3 sky)
{
    if (_CloudTotal <= 0 || gClearSky) return sky;
    float4 c = _CloudSky.SampleLevel(linear_clamp_sampler, clamp(CloudSkyUV(d), 0.5 / CLOUD_SKY, 1.0 - 0.5 / CLOUD_SKY), 0.0);
    return c.rgb + sky * c.a;
}
