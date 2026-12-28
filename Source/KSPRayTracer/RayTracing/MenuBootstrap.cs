using UnityEngine;
namespace KSPRayTracer
{
    // KSP's AllGameScenes excludes MainMenu, despite its name.
    [KSPAddon(KSPAddon.Startup.MainMenu, false)]
    public sealed class MenuBootstrap : MonoBehaviour
    {
        void Start() { gameObject.AddComponent<RayTracerAddon>(); Destroy(this); }
    }
}
