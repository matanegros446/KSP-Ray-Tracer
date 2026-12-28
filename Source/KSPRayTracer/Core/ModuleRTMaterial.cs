using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
namespace KSPRayTracer.Core
{
    public sealed class ModuleRTMaterial : PartModule
    {
        [KSPField(isPersistant=true,guiActive=true,guiActiveEditor=true,guiName="Surface",groupName="KSPRTMaterial",groupDisplayName="Physical material",groupStartCollapsed=true)]
        [UI_ChooseOption(affectSymCounterparts=UI_Scene.All)] public string targetMaterial="*";
        [KSPField(isPersistant=true,guiActive=true,guiActiveEditor=true,guiName="Preset",groupName="KSPRTMaterial")]
        [UI_ChooseOption(affectSymCounterparts=UI_Scene.All)] public string materialPreset="Automatic";
        [KSPField(isPersistant=true,guiActive=true,guiActiveEditor=true,guiName="Roughness (%)",guiFormat="F0",groupName="KSPRTMaterial")]
        [UI_FloatRange(minValue=5,maxValue=100,stepIncrement=1,affectSymCounterparts=UI_Scene.All)] public float roughness=65;
        [KSPField(isPersistant=true,guiActive=true,guiActiveEditor=true,guiName="Reflectance (%)",guiFormat="F1",groupName="KSPRTMaterial")]
        [UI_FloatRange(minValue=0,maxValue=98,stepIncrement=.5f,affectSymCounterparts=UI_Scene.All)] public float reflectance=4;
        [KSPField(isPersistant=true,guiActive=true,guiActiveEditor=true,guiName="Metal (%)",guiFormat="F0",groupName="KSPRTMaterial")]
        [UI_FloatRange(minValue=0,maxValue=100,stepIncrement=1,affectSymCounterparts=UI_Scene.All)] public float metallic=0;
        readonly Dictionary<string,SurfacePreset> custom = new Dictionary<string,SurfacePreset>(StringComparer.OrdinalIgnoreCase);
        string previousTarget, previousPreset; float previousRoughness,previousReflectance,previousMetallic;
        bool started;
        static string Clean(string name) { return (name??"").Replace(" (Instance)","").Trim(); }
        public SurfacePreset GetOverride(string material)
        {
            SurfacePreset profile;
            if(custom.TryGetValue(Clean(material),out profile)||custom.TryGetValue("*",out profile)) return profile;
            return null;
        }
        static void Options(BaseField field,string[] names,string[] labels)
        {
            UI_ChooseOption editor=field.uiControlEditor as UI_ChooseOption, flight=field.uiControlFlight as UI_ChooseOption;
            if(editor!=null){editor.options=names;editor.display=labels;}
            if(flight!=null){flight.options=names;flight.display=labels;}
        }
        public override void OnStart(StartState state)
        {
            base.OnStart(state);
            var names=new List<string>{"*"}; var labels=new List<string>{"All materials"};
            foreach(Renderer renderer in part.FindModelComponents<Renderer>()) foreach(Material material in renderer.sharedMaterials)
                if(material!=null&&!names.Contains(Clean(material.name))){names.Add(Clean(material.name));labels.Add(Clean(material.name));}
            Options(Fields["targetMaterial"],names.ToArray(),labels.ToArray());
            var presetNames=new List<string>(MaterialProfiles.Names); presetNames.Add("Custom");
            var presetLabels=new List<string>(); foreach(string name in presetNames){SurfacePreset p=MaterialProfiles.Find(name);presetLabels.Add(name=="Automatic"?"Automatic":name=="Custom"?"Custom":p!=null?p.Label:name);}
            Options(Fields["materialPreset"],presetNames.ToArray(),presetLabels.ToArray());
            foreach(string fieldName in new[]{"targetMaterial","materialPreset","roughness","reflectance","metallic"})
            {
                if(Fields[fieldName].uiControlEditor!=null)Fields[fieldName].uiControlEditor.onFieldChanged=delegate(BaseField field,object oldValue){OnUpdate();};
                if(Fields[fieldName].uiControlFlight!=null)Fields[fieldName].uiControlFlight.onFieldChanged=delegate(BaseField field,object oldValue){OnUpdate();};
            }
            if(!names.Contains(targetMaterial))targetMaterial="*";
            previousTarget=targetMaterial;
            SurfacePreset saved; if(custom.TryGetValue(targetMaterial,out saved))LoadControls(saved);else LoadAutomatic();
            previousPreset=materialPreset; Snapshot();started=true;MaterialProfiles.Changed();
        }
        void Snapshot(){previousRoughness=roughness;previousReflectance=reflectance;previousMetallic=metallic;}
        void LoadControls(SurfacePreset profile)
        {materialPreset=profile.Name;roughness=(1-profile.Smoothness)*100;reflectance=profile.Reflectance*100;metallic=profile.Metallic*100;}
        void LoadAutomatic()
        {
            foreach(Renderer renderer in part.FindModelComponents<Renderer>())foreach(Material material in renderer.sharedMaterials)
                if(material!=null&&(targetMaterial=="*"||Clean(material.name)==targetMaterial))
                {SurfacePreset preset=MaterialProfiles.Automatic(material);if(preset!=null)LoadControls(preset);materialPreset="Automatic";return;}
            materialPreset="Automatic";
        }
        public override void OnUpdate()
        {
            base.OnUpdate(); if(!started)return;
            if(previousTarget!=targetMaterial)
            {
                previousTarget=targetMaterial; SurfacePreset existing;
                if(custom.TryGetValue(targetMaterial,out existing))LoadControls(existing);
                else LoadAutomatic();
                previousPreset=materialPreset;Snapshot();return;
            }
            bool changed=false;
            if(previousPreset!=materialPreset)
            {
                SurfacePreset selected=MaterialProfiles.Find(materialPreset);
                if(selected!=null)LoadControls(selected);
                if(materialPreset=="Automatic"){custom.Remove(targetMaterial);LoadAutomatic();}
                else SaveControls();
                previousPreset=materialPreset;Snapshot();changed=true;
            }
            if(roughness!=previousRoughness||reflectance!=previousReflectance||metallic!=previousMetallic)
            {
                materialPreset="Custom";previousPreset=materialPreset;SaveControls();Snapshot();changed=true;
            }
            if(changed)MaterialProfiles.Changed();
        }
        void SaveControls()
        {
            float f0=Mathf.Clamp01(reflectance*.01f);
            custom[targetMaterial]=new SurfacePreset{Name=materialPreset,Label=materialPreset,Specular=new Color(f0,f0,f0,1),Smoothness=1-Mathf.Clamp01(roughness*.01f),Metallic=Mathf.Clamp01(metallic*.01f)};
        }
        [KSPEvent(guiActive=true,guiActiveEditor=true,guiName="Reset this surface",groupName="KSPRTMaterial")]
        public void ResetSurface()
        {custom.Remove(targetMaterial);LoadAutomatic();previousPreset=materialPreset;Snapshot();MaterialProfiles.Changed();}
        public override void OnSave(ConfigNode node)
        {
            base.OnSave(node);node.RemoveNodes("MATERIAL");
            foreach(var pair in custom)
            {
                ConfigNode child=node.AddNode("MATERIAL");child.AddValue("target",pair.Key);child.AddValue("preset",pair.Value.Name);
                child.AddValue("roughness",(1-pair.Value.Smoothness).ToString("R",CultureInfo.InvariantCulture));
                child.AddValue("reflectance",pair.Value.Reflectance.ToString("R",CultureInfo.InvariantCulture));child.AddValue("metallic",pair.Value.Metallic.ToString("R",CultureInfo.InvariantCulture));
            }
        }
        public override void OnLoad(ConfigNode node)
        {
            base.OnLoad(node);custom.Clear();
            foreach(ConfigNode child in node.GetNodes("MATERIAL"))
            {
                string target=child.GetValue("target");if(string.IsNullOrEmpty(target))continue;
                float r=SavedNumber(child,"roughness",.65f),f=SavedNumber(child,"reflectance",.04f),m=SavedNumber(child,"metallic",0);
                custom[target]=new SurfacePreset{Name=child.GetValue("preset")??"Custom",Specular=new Color(Mathf.Clamp01(f),Mathf.Clamp01(f),Mathf.Clamp01(f),1),Smoothness=1-Mathf.Clamp01(r),Metallic=Mathf.Clamp01(m)};
            }
        }
        static float SavedNumber(ConfigNode node,string key,float fallback)
        {float value;return float.TryParse(node.GetValue(key),NumberStyles.Float,CultureInfo.InvariantCulture,out value)&&!float.IsNaN(value)&&!float.IsInfinity(value)?value:fallback;}
        public override string GetInfo(){return "Physical presets and per-surface roughness, reflectance and metal settings from the right-click menu, in the editor and in flight.";}
    }
}
