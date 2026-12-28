Shader "Hidden/KSPRayTracer/MaterialOverride"
{
    Properties { _PTSpecular("F0",Color)=(.04,.04,.04,1) _PTSurface("Smoothness Metallic Gamma",Vector)=(.3,0,0,0) }
    SubShader { Pass { Cull Back ZWrite Off ZTest Equal
        CGPROGRAM
        #pragma target 4.5
        #pragma vertex vert
        #pragma fragment frag
        #include "UnityCG.cginc"
        sampler2D _PTOriginalAlbedo,_PTOriginalSpecular;
        float4 _PTSpecular,_PTSurface;
        struct v2f { float4 pos:SV_POSITION; };
        v2f vert(appdata_base v){v2f o;o.pos=UnityObjectToClipPos(v.vertex);return o;}
        struct output { float4 diffuse:SV_Target0;float4 specular:SV_Target1; };
        output frag(v2f i)
        {
            float2 uv=i.pos.xy/_ScreenParams.xy;
            float4 old=tex2D(_PTOriginalAlbedo,uv);float3 oldSpec=tex2D(_PTOriginalSpecular,uv).rgb;
            float oldReflectance=max(oldSpec.r,max(oldSpec.g,oldSpec.b));
            float reflectance=max(_PTSpecular.r,max(_PTSpecular.g,_PTSpecular.b));
            float factor=(1-saturate(_PTSurface.y))*(1-reflectance)/max(1-oldReflectance,.01);
            output o;
            // _PTSurface.z = 1: the game runs in gamma space (set by the DLL)
            o.diffuse=float4(_PTSurface.z>0.5?LinearToGammaSpace(GammaToLinearSpace(old.rgb)*factor):old.rgb*factor,old.a);
            o.specular=float4(saturate(_PTSpecular.rgb),saturate(_PTSurface.x));return o;
        }
        ENDCG
    } }
    Fallback Off
}
