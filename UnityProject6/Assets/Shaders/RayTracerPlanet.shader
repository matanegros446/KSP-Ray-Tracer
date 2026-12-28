// The planet's ground in the G-buffer, with the same material the rays see. It is drawn before lighting and only where
// Deferred marked terrain (stencil 2), so KSP's Sun and the tracer treat it like any other object.
Shader "Hidden/KSPRayTracer/PlanetSurface"
{
    Properties { _LightSrc ("", Float) = 1 _LightDst ("", Float) = 1 }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            Stencil { Ref 2 ReadMask 35 Comp Equal Pass Keep }
            Blend 0 One Zero
            Blend 1 [_LightSrc] [_LightDst]
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"
            #include "RayTracerPlanetCore.hlsl"

            Texture2D<float> _PlanetDepth;
            Texture2D<float4> _PlanetDry;      // specular and smoothness before EVE's rain
            Texture2D<float4> _PlanetNow;      // the current ones, maybe already wet
            Texture2D<float4> _PlanetNormal;
            float4x4 _PlanetInvVP;             // screen -> position relative to the camera
            float4 _PlanetScreen;              // 1/width, 1/height, reversed z, flip Y
            float _PlanetHDR;                  // own light goes in directly (1) or as a logarithm (0), the way Unity stores it

            struct v2f { float4 pos : SV_POSITION; };
            v2f vert(float4 v : POSITION)
            {
                v2f o; o.pos = float4(v.xy * 2.0, 0.5, 1.0); return o;   // Unity's quad goes from -0.5 to 0.5
            }

            struct Out { float4 surface : SV_Target0; float4 light : SV_Target1; };

            Out frag(v2f i)
            {
                Out o;
                int3 px = int3(i.pos.xy, 0);
                float4 dry = _PlanetDry.Load(px), now = _PlanetNow.Load(px);
                float raw = _PlanetDepth.Load(px);
                o.surface = now; o.light = _PlanetHDR > 0.5 ? 0.0 : 1.0;
                if (_PlanetScreen.z > 0.5 ? raw <= 0.0 : raw >= 1.0) return o;
                float2 uv = i.pos.xy * _PlanetScreen.xy;
                if (_PlanetScreen.w > 0.5) uv.y = 1.0 - uv.y;
                float4 p = mul(_PlanetInvVP, float4(uv * 2.0 - 1.0, raw, 1.0));
                float4 ground; float3 light;
                PlanetMaterial(p.xyz / p.w, normalize(_PlanetNormal.Load(px).xyz * 2.0 - 1.0), ground, light);

                ground.a = saturate(lerp(ground.a, dry.a, _PlanetSlope.w));   // the texture's pattern (cracks, dust) shows a little
                // Where EVE wet the ground, the water wins, whether it runs before or after this
                float wet = saturate((now.a - dry.a) * 20.0);
                o.surface = lerp(ground, max(now, ground), wet);
                o.light = _PlanetHDR > 0.5 ? float4(light, 0.0) : float4(exp2(-light), 1.0);
                return o;
            }
            ENDCG
        }
    }
    Fallback Off
}
