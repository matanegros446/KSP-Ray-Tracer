// RayTracerPlanetCore.hlsl: what a planet's ground is made of at a point. Used both by the pass that writes it to the
// G-buffer (RayTracerPlanet.shader) and by the rays when they hit the terrain (RayTracerGICore.hlsl): it is the same material in both.
float4 _PlanetCenter;       // planet center relative to the camera, radius (0 = no planet)
float4 _PlanetGround[4];    // low, mid, high, steep: head-on reflectance rgb, smoothness
float4 _PlanetLight[4];     // own light of each one, linear rgb
float4 _PlanetBlend;        // heights where low turns to mid and mid to high (m)
float4 _PlanetSlope;        // power, midpoint and contrast of the slopes; how much of the texture is kept

float PlanetBetween(float a, float b, float x)
{
    float d = b - a;
    return d < 1e-3 ? step(a, x) : saturate((x - a) / d);   // Parallax turns a blend off by placing the end before the start
}

// p: relative to the camera. ground: head-on reflectance rgb and smoothness. The same blends as Parallax.
void PlanetMaterial(float3 p, float3 n, out float4 ground, out float3 light)
{
    float3 fromCenter = p - _PlanetCenter.xyz;
    float far = length(fromCenter), altitude = far - _PlanetCenter.w;
    float3 up = fromCenter / max(far, 1.0);
    float a = PlanetBetween(_PlanetBlend.x, _PlanetBlend.y, altitude), b = PlanetBetween(_PlanetBlend.z, _PlanetBlend.w, altitude);
    float level = pow(max(saturate(dot(n, up)), 1e-3), _PlanetSlope.x);
    level = saturate((level - _PlanetSlope.y) * _PlanetSlope.z + _PlanetSlope.y);
    ground = lerp(_PlanetGround[3], lerp(lerp(_PlanetGround[0], _PlanetGround[1], a), _PlanetGround[2], b), level);
    light = lerp(_PlanetLight[3], lerp(lerp(_PlanetLight[0], _PlanetLight[1], a), _PlanetLight[2], b), level).rgb;
}
