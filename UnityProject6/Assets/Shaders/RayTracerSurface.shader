Shader "Hidden/KSPRayTracer/CaptureSurface"
{
    Properties
    {
        _MainTex("Albedo",2D)="white"{}
        _Color("Tint",Color)=(1,1,1,1)
        _SpecColor("Specular",Color)=(.04,.04,.04,1)
        _Shininess("Shininess",Float)=.1
        _Glossiness("Smoothness",Float)=0
        _Metallic("Metallic",Float)=0
        _Cutoff("Cutout",Float)=.5
        _Emissive("Emission",2D)="black"{}
        _EmissiveColor("Emission tint",Color)=(0,0,0,0)
        _EmissionColor("PBR emission",Color)=(0,0,0,0)
        _PTMaterialOverride("Profile active",Float)=0
        _PTSpecular("Profile F0",Color)=(.04,.04,.04,1)
        _PTSurface("Profile response",Vector)=(.3,0,0,0)
    }
    CGINCLUDE
    #include "UnityCG.cginc"
    sampler2D _MainTex, _Emissive;
    float4 _MainTex_ST, _Color, _SpecColor, _EmissiveColor, _EmissionColor;
    float _Shininess, _Glossiness, _Metallic, _Cutoff;
    float _PTMaterialOverride;float4 _PTSpecular,_PTSurface;
    struct v2f { float4 pos:SV_POSITION; float2 uv:TEXCOORD0; float3 normal:TEXCOORD1; float2 clipZW:TEXCOORD2; };
    v2f vert(appdata_full v)
    {
        v2f o; o.pos=UnityObjectToClipPos(v.vertex); o.clipZW=o.pos.zw;
        o.uv=TRANSFORM_TEX(v.texcoord,_MainTex); o.normal=UnityObjectToWorldNormal(v.normal); return o;
    }
    struct Targets { float4 albedo:SV_Target0; float4 specular:SV_Target1; float4 normal:SV_Target2; float depth:SV_Target3; float4 emission:SV_Target4; };
    Targets Capture(v2f i,bool cutout)
    {
        float4 tex=tex2D(_MainTex,i.uv); float4 color=tex*_Color;
        if(cutout) clip(color.a-_Cutoff);
        float3 f0=lerp(saturate(_SpecColor.rgb)/3.14159265,color.rgb,saturate(_Metallic));
        float smooth=_Glossiness>0 ? _Glossiness : pow(max(_Shininess,.0001),.215)*tex.a*sqrt(length(saturate(_SpecColor.rgb)));
        float metallic=_Metallic;
        if(_PTMaterialOverride>.5){f0=_PTSpecular.rgb;smooth=_PTSurface.x;metallic=_PTSurface.y;}
        Targets o; o.albedo=float4(color.rgb*(1-saturate(metallic))*(1-max(f0.r,max(f0.g,f0.b))),1);
        o.specular=float4(f0,saturate(smooth)); o.normal=float4(normalize(i.normal)*.5+.5,1);
        o.depth=i.clipZW.x/i.clipZW.y;
        o.emission=float4(_EmissionColor.rgb+tex2D(_Emissive,i.uv).rgb*_EmissiveColor.rgb*_EmissiveColor.a,1); return o;
    }
    Targets fragOpaque(v2f i){return Capture(i,false);}
    Targets fragCutout(v2f i){return Capture(i,true);}
    ENDCG
    // Pass 0 = opaque, pass 1 = cutout. The DLL chooses the pass and draws with a CommandBuffer (see DeferredInputs.CaptureForward)
    SubShader { Pass { Cull Back ZWrite On ZTest LEqual
        CGPROGRAM
        #pragma target 4.5
        #pragma vertex vert
        #pragma fragment fragOpaque
        ENDCG
    } Pass { Cull Off ZWrite On ZTest LEqual
        CGPROGRAM
        #pragma target 4.5
        #pragma vertex vert
        #pragma fragment fragCutout
        ENDCG
    } }
    Fallback Off
}
