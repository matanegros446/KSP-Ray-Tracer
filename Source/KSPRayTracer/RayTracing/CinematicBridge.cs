using KSPRayTracer.Core;
using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
namespace KSPRayTracer
{
    // Optional TUFX integration: profiles are data, focus follows the current subject.
    // No dependency on TUFX is required to load the ray tracer without it.
    public sealed class CinematicBridge
    {
        const BindingFlags Flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
        Type loaderType,utilsType;object loader,profile;
        object originalProfile,appliedProfile,appliedScene;
        string sceneApplied;
        float nextCheck,nextFocus;bool failureLogged;
        // TUFX members resolved once per type (they used to be looked up by reflection 10 times per second)
        Type cachedProfileType,cachedEffectType,cachedParameterType;
        PropertyInfo profileNameProperty;FieldInfo settingsField,focusField,valueField,overrideField;
        public void Update()
        {
            try
            {
                if(!Settings.CinematicEnabled||!Settings.Enabled)
                {
                    if(loader!=null&&originalProfile!=null&&ReferenceEquals(loaderType.GetProperty("CurrentProfile",Flags).GetValue(loader,null),appliedProfile))
                        loaderType.GetMethod("ApplyProfile",Flags).Invoke(loader,new[]{originalProfile,appliedScene});
                    sceneApplied=null;profile=null;originalProfile=null;return;
                }
                if(Time.realtimeSinceStartup>=nextCheck)
                {
                    nextCheck=Time.realtimeSinceStartup+1;
                    if(loaderType==null){loaderType=Type.GetType("TUFX.TexturesUnlimitedFXLoader, TUFX");utilsType=Type.GetType("TUFX.Utils, TUFX");}
                    if(loaderType==null||utilsType==null)return;
                    loader=loaderType.GetField("INSTANCE",Flags).GetValue(null);if(loader==null)return;
                    object scene=utilsType.GetMethod("GetCurrentScene",Flags).Invoke(null,null);string name=scene.ToString();
                    if(sceneApplied!=name)
                    {
                        string target=name=="Editor"?"KSP-Cinema-Editor":name=="Internal"?"KSP-Cinema-IVA":name=="MainMenu"?"KSP-Cinema-Menu":name=="Map"||name=="TrackingStation"?"KSP-Cinema-Map":"KSP-Cinema-World";
                        IDictionary profiles=loaderType.GetProperty("Profiles",Flags).GetValue(loader,null) as IDictionary;
                        if(profiles==null||!profiles.Contains(target))return;
                        originalProfile=loaderType.GetProperty("CurrentProfile",Flags).GetValue(loader,null);appliedProfile=profiles[target];appliedScene=scene;
                        loaderType.GetMethod("ApplyProfile",Flags).Invoke(loader,new[]{appliedProfile,scene});
                        sceneApplied=name;Log.Info("Cinematic camera: "+target+" / "+name);
                    }
                    profile=loaderType.GetProperty("CurrentProfile",Flags).GetValue(loader,null);
                }
                if(profile==null||Time.realtimeSinceStartup<nextFocus)return;nextFocus=Time.realtimeSinceStartup+.1f;
                Type profileType=profile.GetType();
                if(profileType!=cachedProfileType){cachedProfileType=profileType;profileNameProperty=profileType.GetProperty("ProfileName",Flags);settingsField=profileType.GetField("Settings",Flags);}
                string profileName=profileNameProperty.GetValue(profile,null) as string;
                if(profileName==null||!profileName.StartsWith("KSP-Cinema-",StringComparison.Ordinal))return;
                IEnumerable settings=settingsField.GetValue(profile) as IEnumerable;if(settings==null)return;
                Camera camera=Camera.main;
                if(HighLogic.LoadedSceneIsFlight && CameraManager.Instance!=null &&
                    (CameraManager.Instance.currentCameraMode==CameraManager.CameraMode.IVA||CameraManager.Instance.currentCameraMode==CameraManager.CameraMode.Internal))
                    foreach(Camera candidate in Camera.allCameras)if(SceneLights.IsInterior(candidate)&&candidate.enabled){camera=candidate;break;}
                if(camera==null)return;
                float focus=30;
                if(SceneLights.IsInterior(camera))focus=1.8f;
                else if(HighLogic.LoadedSceneIsFlight&&FlightGlobals.ActiveVessel!=null&&!SceneLights.IsScaled(camera))
                    focus=Mathf.Max(2,Vector3.Dot(FlightGlobals.ActiveVessel.CoM-camera.transform.position,camera.transform.forward));
                else if(HighLogic.LoadedScene==GameScenes.EDITOR&&EditorLogic.RootPart!=null)
                    focus=Mathf.Max(2,Vector3.Dot(EditorLogic.RootPart.transform.position-camera.transform.position,camera.transform.forward));
                foreach(object effect in settings)
                {
                    Type effectType=effect.GetType();
                    if(effectType.Name!="DepthOfField")continue;
                    if(effectType!=cachedEffectType){cachedEffectType=effectType;focusField=effectType.GetField("focusDistance",Flags);cachedParameterType=null;}
                    object parameter=focusField.GetValue(effect);
                    Type parameterType=parameter.GetType();
                    if(parameterType!=cachedParameterType){cachedParameterType=parameterType;valueField=parameterType.GetField("value",Flags);overrideField=parameterType.GetField("overrideState",Flags);}
                    float current=(float)valueField.GetValue(parameter);
                    valueField.SetValue(parameter,Mathf.Lerp(current,focus,.35f));
                    overrideField.SetValue(parameter,true);
                }
            }
            catch(Exception e){if(!failureLogged){failureLogged=true;Log.Warn("TUFX cinematic integration: "+e.GetBaseException().Message);}}
        }
    }
}
