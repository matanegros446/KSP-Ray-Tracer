using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    /// Earlier versions of this mod (KSPPathTracer, KSPVisuals, KSPReborn) hook the same cameras and capture the same G-buffer, so
    /// together they would apply everything twice. If one is loaded, this mod does nothing and says so on screen and in KSP.log.
    /// </summary>
    public static class Conflicts
    {
        static bool checkedOnce, warned;
        static string other;

        public static bool Loaded { get { return Other != null; } }

        /// <summary>The GameData folder of another mod that does the same thing, or null.</summary>
        public static string Other
        {
            get
            {
                if (!checkedOnce)
                {
                    checkedOnce = true;
                    foreach (AssemblyLoader.LoadedAssembly a in AssemblyLoader.loadedAssemblies)
                        {
                            string name = a.assembly.GetName().Name;
                            if (name == "KSPPathTracer" || name == "KSPReborn" || name == "KSPVisuals") other = name;
                        }
                }
                return other;
            }
        }

        /// <summary>true if the mod must stay idle. It warns the first time.</summary>
        public static bool Blocked()
        {
            if (!Loaded) return false;
            if (!warned)
            {
                warned = true;
                Log.Error(Other + " is also installed and does the same thing: remove GameData\\" + Other + ". Until then KSP Ray Tracer stays OFF.");
            }
            ScreenMessages.PostScreenMessage("KSP Ray Tracer is off: remove GameData\\" + Other + ", which does the same thing.", 8f, ScreenMessageStyle.UPPER_CENTER);
            return true;
        }
    }
}
