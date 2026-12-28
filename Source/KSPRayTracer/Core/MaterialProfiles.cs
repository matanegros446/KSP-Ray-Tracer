using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer.Core
{
    // Defaults are data-driven; a part module can override one material slot without
    // making its glass, rubber and painted shell share the same response.
    public static class MaterialProfiles
    {
        public sealed class Entry
        {
            public Renderer Renderer; public Material Source; public int Slot; public SurfacePreset Preset; public bool Parallax;
            public bool Foreign;   // another mod already had a block per slot: start from its own
            public bool Near; public Material Detail; public string DetailPreset;   // PBR relief material already built (see KSPPBR)
            // Override material already resolved and the values it was resolved with (avoids building the key every frame)
            public Material Override; public string OverrideName; public float OverrideSmoothness, OverrideReflectance, OverrideMetallic;
        }
        sealed class Rule { public string Shader, Material, Texture, Preset; public int Priority; }
        static readonly Dictionary<string,SurfacePreset> presets = new Dictionary<string,SurfacePreset>(StringComparer.OrdinalIgnoreCase);
        static readonly List<Rule> rules = new List<Rule>();
        // Surfaces registered by the last full scan, and the one being built (they are swapped at the end).
        // overrideEntries is the subset that may need the PBR pass: the only thing walked every frame.
        static List<Entry> entries = new List<Entry>(), pendingEntries = new List<Entry>();
        static List<Entry> overrideEntries = new List<Entry>(), pendingOverrides = new List<Entry>();
        static List<Entry> detailEntries = new List<Entry>(), pendingDetails = new List<Entry>();
        /// <summary>Buildings and floors with PBR relief, from the last full scan.</summary>
        public static List<Entry> DetailEntries { get { return detailEntries; } }
        public static int DetailRevision { get; private set; }
        static readonly Dictionary<long,Entry> entryCache = new Dictionary<long,Entry>();
        struct CachedPreset { public SurfacePreset Preset; public int Source; }
        static readonly Dictionary<long,CachedPreset> lookup = new Dictionary<long,CachedPreset>();
        // Anything derived from strings (shader and material names) or from walking the hierarchy doesn't change over
        // time: it is computed once per material, shader or renderer instead of on every scan.
        sealed class MaterialInfo { public int Shader; public bool Excluded, GlassLike, Parallax; }
        static readonly Dictionary<int,MaterialInfo> materialInfo = new Dictionary<int,MaterialInfo>();
        static readonly Dictionary<int,bool> underCanvas = new Dictionary<int,bool>();
        static readonly Dictionary<int,ModuleRTMaterial> moduleCache = new Dictionary<int,ModuleRTMaterial>();
        static Renderer[] scanList; static int scanIndex; static bool forceFullScan;
        const int RenderersPerFrame = 300;
        
        
        const int Untouched = 1<<5|1<<8|1<<9|1<<10|1<<11|1<<12|1<<13|1<<14|1<<18|1<<22|1<<24|1<<25|1<<31;
        
        const int SyncsPerFrame = 120; static int syncIndex;
        static readonly MaterialPropertyBlock gameBlock = new MaterialPropertyBlock();
        public const int SceneryLayer = 15;   // Local Scenery: buildings, floors and terrain
        static int P(string name) { return Shader.PropertyToID(name); }
        static readonly int ID_MainTex=P("_MainTex"),ID_PTMaterialOverride=P("_PTMaterialOverride"),ID_PTSpecular=P("_PTSpecular"),ID_PTSurface=P("_PTSurface"),
            ID_SpecColor=P("_SpecColor"),ID_Shininess=P("_Shininess"),ID_Glossiness=P("_Glossiness"),ID_Smoothness=P("_Smoothness"),ID_Metallic=P("_Metallic"),
            ID_SpecularIntensity=P("_SpecularIntensity"),ID_SpecularPower=P("_SpecularPower"),ID_EnvironmentMapFactor=P("_EnvironmentMapFactor"),
            ID_PTOriginalAlbedo=P("_PTOriginalAlbedo"),ID_PTOriginalSpecular=P("_PTOriginalSpecular");
        static readonly int[] AlbedoCandidateIds = {P("_BaseMap"),P("_ColorMap"),P("_SurfaceTexture"),P("_MainTexLow"),P("_MainTexMid"),P("_MainTexHigh")};
        static readonly Dictionary<string,Material> overrides = new Dictionary<string,Material>();
        static readonly Dictionary<int,SurfacePreset> automaticCache = new Dictionary<int,SurfacePreset>();
        static readonly Plane[] frustum = new Plane[6];
        static readonly MaterialPropertyBlock propertyBlock = new MaterialPropertyBlock();
        static readonly List<Material> sharedMaterials = new List<Material>(8);
        static readonly RenderTargetIdentifier[] GBufferTargets = {BuiltinRenderTextureType.GBuffer0,BuiltinRenderTextureType.GBuffer1};
        static float nextScan;
        // The color space is passed to the shader at run time: that of the project the bundle was built with may differ
        static float GammaFlag { get { return QualitySettings.activeColorSpace==ColorSpace.Gamma ? 1f : 0f; } }
        static bool loaded;
        // Which surfaces it handles: vessels with ray tracing, buildings and ground with the KSC PBR
        static bool ships,scenery;
        public static int Revision { get; private set; }
        public static string[] Names { get { Load(); var names = new List<string>{"Automatic"}; names.AddRange(presets.Keys); return names.ToArray(); } }
        static float Number(ConfigNode node,string key,float fallback)
        { float value; return float.TryParse(node.GetValue(key),NumberStyles.Float,CultureInfo.InvariantCulture,out value) ? value : fallback; }
        public static void Load()
        {
            if (loaded || GameDatabase.Instance == null) return; loaded = true;
            foreach(ConfigNode node in GameDatabase.Instance.GetConfigNodes("KSPRT_MATERIAL_PRESET"))
            {
                string name=node.GetValue("name"); if(string.IsNullOrEmpty(name)) continue;
                float reflectance=Mathf.Clamp01(Number(node,"reflectance",.04f));
                var p=new SurfacePreset{Name=name,Label=node.GetValue("label") ?? name,Specular=new Color(reflectance,reflectance,reflectance,1),
                    Smoothness=1f-Mathf.Clamp01(Number(node,"roughness",.7f)),Metallic=Mathf.Clamp01(Number(node,"metallic",0))};
                
                string[] tint=(node.GetValue("tint")??"").Split(','); float tr,tg,tb;
                if(tint.Length==3&&float.TryParse(tint[0],NumberStyles.Float,CultureInfo.InvariantCulture,out tr)&&float.TryParse(tint[1],NumberStyles.Float,CultureInfo.InvariantCulture,out tg)&&float.TryParse(tint[2],NumberStyles.Float,CultureInfo.InvariantCulture,out tb))
                    p.Specular=new Color(reflectance*Mathf.Clamp01(tr),reflectance*Mathf.Clamp01(tg),reflectance*Mathf.Clamp01(tb),1);
                p.KscMaterial=node.GetValue("kscMaterial");
                p.Relief=Mathf.Clamp(Number(node,"relief",p.Relief),0f,.3f);
                bool flag; if(bool.TryParse(node.GetValue("grass"),out flag))p.Grass=flag;
                if(bool.TryParse(node.GetValue("keepTexture"),out flag))p.KeepTexture=flag;
                string[] tiles=(node.GetValue("uvTiles")??"").Split(','); float tx,ty;
                if(tiles.Length==2&&float.TryParse(tiles[0],NumberStyles.Float,CultureInfo.InvariantCulture,out tx)&&float.TryParse(tiles[1],NumberStyles.Float,CultureInfo.InvariantCulture,out ty))p.UvTiles=new Vector2(Mathf.Clamp(tx,0f,64f),Mathf.Clamp(ty,0f,64f));
                presets[name]=p;
            }
            if(presets.Count==0) presets["Paint"]=new SurfacePreset{Name="Paint",Label="Paint"};
            foreach(ConfigNode node in GameDatabase.Instance.GetConfigNodes("KSPRT_SURFACE_RULE"))
                rules.Add(new Rule{Shader=node.GetValue("shaderContains"),Material=node.GetValue("materialContains"),Texture=node.GetValue("textureContains"),Preset=node.GetValue("preset"),Priority=(int)Number(node,"priority",0)});
            rules.Sort((a,b)=>b.Priority.CompareTo(a.Priority));
            Log.Info("Physical materials: "+presets.Count+" presets, "+rules.Count+" surface rules.");
        }
        public static SurfacePreset Find(string name) { Load(); SurfacePreset p; return name!=null && presets.TryGetValue(name,out p) ? p : null; }
        static bool Contains(string value,string pattern) { return string.IsNullOrEmpty(pattern) || (value ?? "").IndexOf(pattern,StringComparison.OrdinalIgnoreCase)>=0; }
        public static SurfacePreset Automatic(Material material)
        {
            Load(); if(material==null) return Find("Paint");
            SurfacePreset cached;
            if(automaticCache.TryGetValue(material.GetInstanceID(),out cached))return cached;
            string shader=material.shader!=null?material.shader.name:"";
            foreach(Rule r in rules)
            {
                SurfacePreset preset=Find(r.Preset); if(preset==null||(preset.HasDetail&&!Shared.SceneryOn)) continue;   // the KSC classes only count with PBR on
                if(!Contains(shader,r.Shader)||!Contains(material.name,r.Material)) continue;
                if(!string.IsNullOrEmpty(r.Texture))
                {
                    bool match=false;
                    foreach(string property in material.GetTexturePropertyNames()) { Texture texture=material.GetTexture(property); if(texture!=null&&Contains(texture.name,r.Texture)){match=true;break;} }
                    if(!match) continue;
                }
                automaticCache[material.GetInstanceID()]=preset;return preset;
            }
            SurfacePreset fallback=Find("Paint");automaticCache[material.GetInstanceID()]=fallback;return fallback;
        }
        /// <summary>
        /// Preset of a material slot. It is stored per renderer and slot along with the material that produced it:
        /// if the material changes (variants, other mods) it is recomputed, and Changed() clears the table.
        /// </summary>
        public static SurfacePreset Get(Renderer renderer,int slot,Material source)
        {
            if(renderer==null)return Automatic(source);
            int rendererId=renderer.GetInstanceID(),sourceId=source!=null?source.GetInstanceID():0;
            long key=((long)rendererId<<32)|(uint)slot;
            CachedPreset cached;
            if(lookup.TryGetValue(key,out cached)&&cached.Source==sourceId)return cached.Preset;
            ModuleRTMaterial module;
            if(!moduleCache.TryGetValue(rendererId,out module))
            {
                Part part=renderer.GetComponentInParent<Part>();
                module=part!=null?part.FindModuleImplementing<ModuleRTMaterial>():null;
                moduleCache[rendererId]=module;
            }
            SurfacePreset custom=module!=null?module.GetOverride(source!=null?source.name:""):null;
            SurfacePreset result=custom ?? Automatic(source);
            lookup[key]=new CachedPreset{Preset=result,Source=sourceId};
            return result;
        }
        // An explicit change (part panel, variant) is fully applied on the next frame, as before.
        public static void Changed() { Revision++; nextScan=0; automaticCache.Clear(); lookup.Clear(); scanList=null; forceFullScan=true; }

        /// <summary>The materials look different even though they are the same ones: it only lets others know.</summary>
        public static void Touch() { Revision++; }

        /// <summary>
        /// Registers surfaces and applies their property blocks every 2 s. The periodic refresh is spread over
        /// several frames (RenderersPerFrame) instead of walking every renderer at once: it used to stutter
        /// every 2 s. The first scan of a scene and those forced by Changed() are still complete.
        /// </summary>
        public static void Tick()
        {
            // Really off: KSP's materials are given back, to compare against the normal game
            if(ships!=Shared.ShipMaterials||scenery!=Shared.SceneryOn)
            {
                // A module was switched on or off: everything goes back to KSP and in the same frame whatever is still on is applied again
                ships=Shared.ShipMaterials;scenery=Shared.SceneryOn;
                if(entryCache.Count>0) RestoreGame();
                Changed();
            }
            if(!ships&&!scenery) return;
            Load(); if(!loaded) return;
            SyncWithGame();
            float now=Time.realtimeSinceStartup;
            if(scanList==null)
            {
                if(now<nextScan) return;
                scanList=UnityEngine.Object.FindObjectsOfType<Renderer>(); scanIndex=0;
                pendingEntries.Clear(); pendingOverrides.Clear();
                pendingDetails.Clear();
                if(entries.Count==0) forceFullScan=true;
                if(entryCache.Count>200000) entryCache.Clear();
                if(lookup.Count>200000) lookup.Clear();
            }
            int end=forceFullScan ? scanList.Length : Math.Min(scanList.Length,scanIndex+RenderersPerFrame);
            for(;scanIndex<end;scanIndex++) Scan(scanList[scanIndex]);
            if(scanIndex<scanList.Length) return;
            List<Entry> swap=entries; entries=pendingEntries; pendingEntries=swap;
            swap=overrideEntries; overrideEntries=pendingOverrides; pendingOverrides=swap;
            swap=detailEntries; detailEntries=pendingDetails; pendingDetails=swap; DetailRevision++;
            scanList=null; forceFullScan=false; nextScan=now+2f;
        }

        /// <summary>Removes the physical properties the mod gave each surface.</summary>
        static void RestoreGame()
        {
            foreach(Entry e in entryCache.Values)
            {
                if(e.Renderer==null) continue;
                e.Renderer.GetSharedMaterials(sharedMaterials);
                if(e.Slot<sharedMaterials.Count) e.Renderer.SetPropertyBlock(null,e.Slot);
            }
            ResetScene(); Revision++;
        }

        static MaterialInfo Info(Material material,Shader shader)
        {
            int id=material.GetInstanceID(),shaderId=shader.GetInstanceID();
            MaterialInfo info;
            if(materialInfo.TryGetValue(id,out info)&&info.Shader==shaderId) return info;
            string shaderName=shader.name,materialName=material.name;
            info=new MaterialInfo
            {
                Shader=shaderId,
                GlassLike=Contains(shaderName,"Glass")||Contains(materialName,"glass")||Contains(materialName,"window"),
                Excluded=Contains(shaderName,"Invisible")||Contains(shaderName,"DepthMask")||Contains(shaderName,"Skybox")||Contains(shaderName,"Particle")||Contains(shaderName,"GUI"),
                Parallax=shaderName.IndexOf("Parallax",StringComparison.OrdinalIgnoreCase)>=0
            };
            materialInfo[id]=info;
            return info;
        }

        /// <summary>
        
        
        /// </summary>
        static void Start(MaterialPropertyBlock block,Renderer renderer,int slot,Entry e)
        {
            renderer.GetPropertyBlock(block,slot);
            if(!block.isEmpty&&block.GetFloat(ID_PTMaterialOverride)<.5f) e.Foreign=true;
            if(!e.Foreign) renderer.GetPropertyBlock(block);
        }

        static void Fill(MaterialPropertyBlock block,Material material,SurfacePreset preset,bool parallax)
        {
            block.SetFloat(ID_PTMaterialOverride,1); block.SetColor(ID_PTSpecular,preset.Specular);
            if(!material.HasProperty(ID_MainTex)||material.GetTexture(ID_MainTex)==null)
                foreach(int candidate in AlbedoCandidateIds)
                    if(material.HasProperty(candidate)){Texture texture=material.GetTexture(candidate);if(texture!=null){block.SetTexture(ID_MainTex,texture);break;}}
            block.SetVector(ID_PTSurface,new Vector4(preset.Smoothness,preset.Metallic,GammaFlag,0));
            block.SetColor(ID_SpecColor,new Color(Mathf.Clamp01(preset.Specular.r*Mathf.PI),Mathf.Clamp01(preset.Specular.g*Mathf.PI),Mathf.Clamp01(preset.Specular.b*Mathf.PI),1));
            block.SetFloat(ID_Shininess,preset.LegacyShininess); block.SetFloat(ID_Glossiness,preset.Smoothness); block.SetFloat(ID_Smoothness,preset.Smoothness); block.SetFloat(ID_Metallic,preset.Metallic);
            if(parallax)
            {
                // Preserve displacement, texture blending and normals owned by Parallax.
                // These are its documented lighting parameters, applied per renderer.
                block.SetFloat(ID_SpecularIntensity,preset.Reflectance*Mathf.PI);
                block.SetFloat(ID_SpecularPower,Mathf.Max(2,Mathf.Pow(2,preset.Smoothness*9)));
                block.SetFloat(ID_EnvironmentMapFactor,preset.Reflectance);
            }
        }

        
        static void SyncWithGame()
        {
            int count=entries.Count; if(count==0) return;
            for(int n=Mathf.Min(SyncsPerFrame,count);n>0;n--)
            {
                if(++syncIndex>=count) syncIndex=0;
                Entry e=entries[syncIndex];
                if(e.Renderer==null||e.Source==null||e.Parallax||e.Foreign||!e.Renderer.isVisible) continue;
                e.Renderer.GetPropertyBlock(gameBlock);
                if(gameBlock.isEmpty) continue;
                Fill(gameBlock,e.Source,e.Preset,false);
                e.Renderer.SetPropertyBlock(gameBlock,e.Slot);
            }
        }

        static void Scan(Renderer renderer)
        {
            if(renderer==null) return;   // destroyed while the scan was spread out
            if(!(renderer is MeshRenderer)&&!(renderer is SkinnedMeshRenderer)) return;
            int layer=renderer.gameObject.layer;
            if((Untouched&(1<<layer))!=0) return;
            if(layer==SceneryLayer ? !scenery : !ships) return;
            int rendererId=renderer.GetInstanceID();
            bool canvas;
            if(!underCanvas.TryGetValue(rendererId,out canvas)){canvas=renderer.GetComponentInParent<Canvas>()!=null;underCanvas[rendererId]=canvas;}
            if(canvas) return;
            renderer.GetSharedMaterials(sharedMaterials);
            for(int i=0;i<sharedMaterials.Count;i++)
            {
                Material material=sharedMaterials[i]; if(material==null) continue;
                Shader shader=material.shader; if(shader==null) continue;
                MaterialInfo info=Info(material,shader);
                if(material.renderQueue>2450&&!info.GlassLike)continue;
                if(info.Excluded) continue;
                SurfacePreset preset=Get(renderer,i,material); if(preset==null) continue;
                var block=propertyBlock;
                long key=((long)rendererId<<32)|(uint)i;
                Entry e;
                if(!entryCache.TryGetValue(key,out e)){e=new Entry();entryCache[key]=e;}
                Start(block,renderer,i,e);
                Fill(block,material,preset,info.Parallax);
                renderer.SetPropertyBlock(block,i);
                e.Renderer=renderer;e.Source=material;e.Slot=i;e.Preset=preset;e.Parallax=info.Parallax;
                pendingEntries.Add(e);
                // Near the camera the relief pass draws it (e.Near), and it already sets F0, smoothness and metal; far away, the flat PBR pass
                if(!info.Parallax&&preset.HasDetail&&renderer.gameObject.layer==SceneryLayer&&scenery) pendingDetails.Add(e); else e.Near=false;
                if(!info.Parallax&&preset.RequiresPbrOverride) pendingOverrides.Add(e);
            }
        }

        /// <summary>There are surfaces that may need the PBR pass (avoids copying the G-buffer for nothing).</summary>
        public static bool HasOverrides { get { return overrideEntries.Count>0; } }

        public static bool AppendOverrides(CommandBuffer command,Camera camera,Texture originalAlbedo,Texture originalSpecular)
        {
            if(ShaderLoader.MaterialOverride==null) return false;
            GeometryUtility.CalculateFrustumPlanes(camera,frustum);
            if(scenery&&Shared.Scenery!=null) Shared.Scenery.Prepare(camera);
            bool drew=false;
            // Only the surfaces that may need the PBR pass; the remaining conditions are checked per frame
            foreach(Entry e in overrideEntries)
            {
                if(e.Near) continue;
                if(e.Parallax||e.Source==null||e.Source.renderQueue>2450||!e.Preset.RequiresPbrOverride||e.Renderer==null||!e.Renderer.enabled||!e.Renderer.gameObject.activeInHierarchy||(camera.cullingMask&(1<<e.Renderer.gameObject.layer))==0||!GeometryUtility.TestPlanesAABB(frustum,e.Renderer.bounds)) continue;
                if(!drew)
                {
                    drew=true;
                    command.SetGlobalTexture(ID_PTOriginalAlbedo,originalAlbedo); command.SetGlobalTexture(ID_PTOriginalSpecular,originalSpecular);
                    command.SetRenderTarget(GBufferTargets,BuiltinRenderTextureType.CameraTarget);
                    command.SetViewProjectionMatrices(camera.worldToCameraMatrix,camera.projectionMatrix);
                }
                float smoothness=e.Preset.Smoothness,reflectance=e.Preset.Reflectance,metallic=e.Preset.Metallic;
                Material material=e.Override;
                if(material==null||e.OverrideName!=e.Preset.Name||e.OverrideSmoothness!=smoothness||e.OverrideReflectance!=reflectance||e.OverrideMetallic!=metallic)
                {
                    string key=e.Preset.Name+"/"+smoothness.ToString("F3",CultureInfo.InvariantCulture)+"/"+reflectance.ToString("F3",CultureInfo.InvariantCulture)+"/"+metallic.ToString("F3",CultureInfo.InvariantCulture);
                    if(!overrides.TryGetValue(key,out material))
                    {
                        material=new Material(ShaderLoader.MaterialOverride){hideFlags=HideFlags.HideAndDontSave};
                        material.SetColor(ID_PTSpecular,e.Preset.Specular); material.SetVector(ID_PTSurface,new Vector4(smoothness,metallic,GammaFlag,0)); overrides[key]=material;
                    }
                    e.Override=material;e.OverrideName=e.Preset.Name;e.OverrideSmoothness=smoothness;e.OverrideReflectance=reflectance;e.OverrideMetallic=metallic;
                }
                command.DrawRenderer(e.Renderer,material,e.Slot,0);
            }
            return drew;
        }
        public static void ResetScene()
        {
            foreach(Material material in overrides.Values) if(material!=null) UnityEngine.Object.Destroy(material);
            overrides.Clear(); entries.Clear();syncIndex=0;pendingEntries.Clear();overrideEntries.Clear();pendingOverrides.Clear();entryCache.Clear();
            detailEntries.Clear();pendingDetails.Clear();if(Shared.Scenery!=null)Shared.Scenery.ResetScene();
            lookup.Clear(); automaticCache.Clear(); materialInfo.Clear(); underCanvas.Clear(); moduleCache.Clear();
            scanList=null; forceFullScan=false; nextScan=0;
        }
    }
}
