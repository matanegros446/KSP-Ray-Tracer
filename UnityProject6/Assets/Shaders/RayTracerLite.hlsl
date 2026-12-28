// RayTracerLite.hlsl: Light mode, the same as GITrace but without rays per pixel. Included by RayTracerGICore.hlsl.
// Bounced light comes from the probes, corners from the screen's depth, and reflections from what is already
// drawn. Direct shadows are KSP's. It writes the same textures, so the rest of the tracer doesn't change.

// Light of a pixel already on screen, to see it in a reflection: its real direct light plus the bounced light of the probes
float3 LiteShade(int2 px, float3 pos, float pick)
{
    Surface s;
    if (!DeferredSurface(px, pos, normalize(pos), s)) return 0.0;
    float scale = _DeferredParams.z;
    float3 lit = _DirectLight.Load(int3(px, 0)).rgb, before = _PreLighting.Load(int3(px, 0)).rgb, glow = _Emission.Load(int3(px, 0)).rgb;
    if (scale > 0.5) { lit = -log2(max(lit, 1e-6)); before = -log2(max(before, 1e-6)); glow = -log2(max(glow, 1e-6)); }
    float3 direct = max(ToLinear(lit) - ToLinear(before), 0.0) + ToLinear(glow);
    if (_CaptureParams.x > .5) direct = ToLinear(glow) + s.albedo * saturate(dot(s.n, _SunDir.xyz)) * ToLinear(_SunColor.rgb) * _SunColor.w;
    return direct + s.albedo * ProbeIrradiance(s, pick) * _GIParams2.x;
}

bool ToScreen(float3 p, out int2 px)
{
    px = 0;
    float4 clip = mul(_CurrentVP, float4(p, 1.0));
    if (clip.w <= 1e-4) return false;
    float2 uv = clip.xy / clip.w * 0.5 + 0.5;
    if (_FrameParams.y > 0.5) uv.y = 1.0 - uv.y;
    if (any(uv < 0.0) || any(uv >= 1.0)) return false;
    px = int2(uv * _FullSize.xy);
    return true;
}

// Screen reflection: longer and longer steps and, on crossing something, four halvings to refine. a = how reliable it is.
float4 LiteReflection(float3 o, float3 n, float3 r, float reach, float jitter, float pick)
{
    const int steps = 20;
    float previous = 0.0, start = max(length(o) * 0.004, 0.02);
    float ratio = pow(max(reach / start, 1.5), 1.0 / (float)steps);
    float t = start * lerp(1.0, ratio, jitter);
    [loop] for (int i = 0; i < steps; i++)
    {
        float3 p = o + r * t;
        int2 px;
        if (!ToScreen(p, px)) return 0.0;
        float3 seen; float depth;
        bool solid = PixelPos(px, seen, depth);
        float distance = length(p);
        if (solid && distance > depth)
        {
            float a = previous, b = t;
            [loop] for (int k = 0; k < 4; k++)
            {
                float m = (a + b) * 0.5;
                float3 q = o + r * m; int2 mx; float3 sq; float sd;
                if (ToScreen(q, mx) && PixelPos(mx, sq, sd) && length(q) > sd) { b = m; px = mx; seen = sq; depth = sd; distance = length(q); }
                else a = m;
            }
            // Thickness: if the ray passed far behind, it went behind the object and didn't touch it
            // And if what it touched is on its own plane, it is the floor itself seen at a grazing angle: keep searching
            bool itself = dot(seen - o, n) < 0.004 * depth + 0.01;
            if (!itself && distance - depth < 0.02 * depth + (b - a) * 1.5 + 0.05)
            {
                float2 edge = min(float2(px), _FullSize.xy - 1.0 - float2(px)) / _FullSize.xy;
                float trust = saturate(min(edge.x, edge.y) * 12.0) * saturate((1.0 - b / reach) * 4.0);
                return float4(LiteShade(px, seen, pick), trust);
            }
        }
        previous = t; t *= ratio;
        if (t > reach) break;
    }
    return 0.0;
}

// Shadow in corners (Alchemy AO): what the probes, because of the distance between them, can't see
float LiteCorners(int2 px, float3 pos, float3 n, float dist, float radius, float turn)
{
    float pixels = radius / max(dist * _TextureParams.z / (float)_Scale, 1e-5);   // screen pixels the radius covers
    if (pixels < 2.0) return 1.0;
    pixels = min(pixels, 160.0);
    const int samples = 8;
    float sum = 0.0;
    [loop] for (int i = 0; i < samples; i++)
    {
        float a = ((float)i + turn) / (float)samples;
        float phi = ((float)i * 2.39996 + turn * 6.28318530718);
        int2 q = px + int2(round(float2(cos(phi), sin(phi)) * pixels * a));
        float3 v; float d;
        if (any(q < 0) || any(q >= int2(_FullSize.xy)) || !PixelPos(q, v, d)) continue;
        v -= pos;
        float v2 = dot(v, v);
        float f = saturate(1.0 - v2 / (radius * radius));
        sum += f * max(0.0, dot(v, n) - 0.0015 * dist) / (v2 + 1e-4 * radius * radius) * sqrt(v2);
    }
    return saturate(1.0 - 1.1 * sum / (float)samples);
}

[numthreads(8, 8, 1)]
void GILite(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)_TraceSize.x || id.y >= (uint)_TraceSize.y) return;
    int2 g = int2(id.xy);
    int2 px = FullPixelOf(g);
    gRaySteps = 0; gRayIncomplete = false; gTerrainTMin = 0.0;
    gSecondaryHits = 0; gEnvironmentMisses = 0; gSunBlocked = 0;
    gGuideNormal = true;

    float3 pos; float dist;
    if (!PixelPos(px, pos, dist)) { WriteInvalid(g, SKY_DIST); CountTrace(g, 4); return; }
    if (dist > _GIParams.x || _InstanceCount <= 0) { WriteInvalid(g, dist); CountTrace(g, 4); return; }
    float3 dir = pos / max(dist, 1e-6);
    Surface s;
    if (_DeferredParams.x < 0.5 || !DeferredSurface(px, pos, dir, s)) { WriteInvalid(g, dist); CountTrace(g, 3); return; }

    uint frameIndex = (uint)_FrameParams.x;
    float2 u = Sample2D(g, 1, frameIndex), w = Sample2D(g, 2, frameIndex);
    float rough = 1.0 - saturate(log2(s.expo) / 11.0);

    float3 light, slope; float spacing;
    gProbeSeed = Pcg(id.x + Pcg(id.y + Pcg(frameIndex)));
    gProbeRays = _ProbeParams.x > 0.5;
    bool found = ProbeLookup(s.p, s.n, -dir, u.x, light, slope, spacing);
    gProbeRays = false;
    SkyAt(s.p);
    if (!found) { light = SkyLight(WorldIrradiance(s.n)); slope = 0.0; }
    float corners = LiteCorners(px, pos, s.n, dist, clamp(spacing * 0.6, 0.4, 4.0), u.y);
    light *= corners;

    // Cockpit (IVA) and menu: there KSP doesn't give the direct light separately, the tracer provides it, and without a shadow ray
    // the Sun would go through the walls. They are small scenes, so it costs little.
    float3 localDiffuse = 0.0, localSpecular = 0.0; float shadow = 1.0;
    if (_CaptureParams.x > .5)
    {
        uint lampSeed = Pcg(id.x + Pcg(id.y + Pcg(frameIndex + 7u)));
        LocalLighting(s, _GIRays.y, lampSeed, localDiffuse, localSpecular);
        light += localDiffuse / max(s.albedo, .01);
        float2 su = Sample2D(g, 0, frameIndex);
        float3 l = SampleCone(_SunDir.xyz, _SunDir.w, su.x, su.y);
        if (dot(s.n, l) > 0.0 && dot(s.ng, l) > 0.0 && OccludedScene(s.p + s.ng * (0.003 + dist * 1e-5), l, _GIRays.y)) shadow = 0.0;
    }

    // Reflection: prefiltered sky, occluded by the probes on that side, and on top what is on screen
    float3 Ls = 0.0; float mirrorT = 0.0;
    if (_GIParams2.y > 0.0)
    {
        float3 r = reflect(dir, s.n), er = r;
        if (_CaptureParams.z > .5) er = mul((float3x3)_EnvironmentRotation, er);
        if (_SkyColor.w > .5)
        {
            float3 cube = _EnvCube.SampleLevel(linear_clamp_sampler, er, rough * _EnvironmentParams.x).rgb;
            Ls = SkyLight((_GroundColor.w > .5 ? cube : ToLinear(cube)) * _PTParams2.z);
        }
        else Ls = Environment(r);
        float3 around, unused; float ignored;
        if (found && ProbeLookup(s.p, r, -dir, u.x, around, unused, ignored))
        {
            // Matte: the light of the probes on that side. Smooth: the sky, darkened if the probes say it doesn't reach there.
            float open = saturate(Lum(around) / max(Lum(WorldIrradiance(r)) * gSkyShare, 1e-4));
            Ls = lerp(Ls * open, around, smoothstep(0.45, 0.9, rough));
        }
        float mirrorLike = smoothstep(0.55, 0.75, 1.0 - rough);
        float detail = max(1.0 - smoothstep(_ReflectionParams.x, _ReflectionParams.y, dist), mirrorLike) * smoothstep(_ReflectionParams.z, _ReflectionParams.w, 1.0 - rough);
        if (detail > .05 && rough < 0.6 && Lum(s.F) > 0.001)
        {
            float alpha = max(rough * rough, 0.0015), a2 = alpha * alpha;
            float cosH = sqrt((1.0 - w.x) / max(1.0 + (a2 - 1.0) * w.x, 1e-6));
            float3 nr = reflect(dir, ToWorldDir(s.n, cosH, 6.28318530718 * w.y));
            if (dot(nr, s.ng) > 0.0)
            {
                float4 screen = LiteReflection(s.p + s.ng * (0.003 + dist * 1e-4), s.ng, nr, _GIRays.w, w.y, u.x);
                // On very smooth surfaces, what the screen can't show is really traced: a mirror has to reflect what
                // is behind the camera. Only these pixels cast a ray.
                if (mirrorLike > 0.5 && screen.a < 0.9)
                {
                    float reach = max(_GIRays.w, _GIParams.x);
                    float3 traced = PathRadiance(s.p + s.ng * (0.003 + dist * 1e-5), nr, reach, gProbeSeed, mirrorT);
                    if (!gRayIncomplete) { screen.rgb = lerp(traced, screen.rgb, screen.a); screen.a = 1.0; }
                    gRayIncomplete = false;
                    mirrorT = mirrorT < reach * 0.999 ? mirrorT : 5000.0;
                }
                Ls = lerp(Ls, ClampLum(screen.rgb, 2.0 * max(_GIParams6.y, 1.0)), screen.a * detail);
            }
        }
        Ls += localSpecular / max(s.F, .001);
    }

    CountTrace(g, 1);
    _Raw0Out[g] = float4(light, 2.0);
    _Raw1Out[g] = float4(Ls, shadow);
    _Raw2Out[g] = float4(s.albedo, dist);
    _Raw3Out[g] = float4(s.F, 0.0);
    _Raw4Out[g] = float4(s.n, rough);
    _Raw5Out[g] = float4(slope * 0.1875, mirrorT);
}
