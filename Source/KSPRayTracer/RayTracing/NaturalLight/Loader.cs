using System;
using KSPRayTracer.NaturalLight.Keystone;
using UnityEngine;

namespace KSPRayTracer.NaturalLight
{
    /// <summary>
    /// Start-up of what is used from Natural Light (by Ishiaki, CC BY 4.0): the film look, the light from windows and the red lamps on
    /// buildings. Only if the original mod isn't installed: together they would add everything twice.
    /// </summary>
    public static class Loader
    {
        /// <summary>The shader that removes invalid pixels.</summary>
        public static string Folder => KSPUtil.ApplicationRootPath + "GameData/KSPRayTracer/PluginData/NaturalLight/";

        static bool looked, standalone;

        /// <summary>The original Natural Light is loaded: the integrated part stays quiet.</summary>
        public static bool Standalone
        {
            get
            {
                if (!looked)
                {
                    looked = true;
                    foreach (AssemblyLoader.LoadedAssembly a in AssemblyLoader.loadedAssemblies)
                        if (a.assembly.GetName().Name == "NaturalLight") standalone = true;
                    if (standalone) Log.Warn("GameData\\NaturalLight is installed: the integrated film look and KSC lights stay off so that they are not added twice. Remove that folder to use the integrated ones.");
                }
                return standalone;
            }
        }

        public static bool Allowed => !Standalone && !Conflicts.Loaded;

        static readonly Type[] World = { typeof(Daylight), typeof(FilmLook), typeof(WindowLight), typeof(Beacons) };
        static readonly Type[] Editor = { typeof(EditorFilm) };

        internal static void Create(Type[] parts)
        {
            if (!Allowed) return;
            foreach (Type part in parts)
            {
                try { new GameObject("KSPRayTracer " + part.Name).AddComponent(part); }
                catch (Exception e) { Log.Error("Film look and lights, " + part.Name + ": " + e); }
            }
        }

        [KSPAddon(KSPAddon.Startup.Instantly, true)]
        public sealed class AtStart : MonoBehaviour
        {
            void Awake()
            {
                if (Allowed)
                {
                    DontDestroyOnLoad(new GameObject("KSPRayTracer NaturalLight engine").AddComponent<Engine>().gameObject);
                    Daylight.Setup();
                }
                Destroy(gameObject);
            }
        }

        [KSPAddon(KSPAddon.Startup.Flight, false)]
        public sealed class InFlight : MonoBehaviour { void Awake() { Loader.Create(World); Destroy(gameObject); } }
        [KSPAddon(KSPAddon.Startup.SpaceCentre, false)]
        public sealed class AtSpaceCentre : MonoBehaviour { void Awake() { Loader.Create(World); Destroy(gameObject); } }
        [KSPAddon(KSPAddon.Startup.EditorAny, false)]
        public sealed class InEditor : MonoBehaviour { void Awake() { Loader.Create(Editor); Destroy(gameObject); } }

        /// <summary>What Keystone's window did every frame: save the settings that changed and hand the film look to TUFX.</summary>
        sealed class Engine : MonoBehaviour
        {
            int filmed = -1;
            void Awake() { Camera.onPreCull += BeforeDrawing; }
            void OnDestroy() { Camera.onPreCull -= BeforeDrawing; Save(true); }
            void OnApplicationQuit() { Save(true); }
            void Update() { Save(false); }
            void BeforeDrawing(Camera cam)
            {
                if (filmed == Time.frameCount) return;
                filmed = Time.frameCount;
                Film.Apply();
            }
        }

        public static void Save(bool now) { for (int i = 0; i < Kit.Mods.Count; i++) Kit.Mods[i].SaveIfDue(now); }
    }
}
