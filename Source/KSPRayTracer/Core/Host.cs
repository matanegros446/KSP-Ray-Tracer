using UnityEngine;

namespace KSPRayTracer.Core
{
    /// <summary>The menu: a single button on KSP's toolbar, alive for the whole game.</summary>
    [KSPAddon(KSPAddon.Startup.MainMenu, true)]
    public sealed class MenuHost : MonoBehaviour
    {
        Panel panel;
        void Awake() { DontDestroyOnLoad(gameObject); panel = new Panel(); panel.Start(); }
        void OnGUI() { if (panel != null) panel.OnGUI(); }
        void OnDestroy() { if (panel != null) panel.Destroy(); }
    }

    /// <summary>What PBR and ray tracing share in each scene: which physical material each surface gets.</summary>
    public class SceneHost : MonoBehaviour
    {
        void Start() { GameEvents.onVariantApplied.Add(OnVariantApplied); }
        void Update() { if (SceneLights.IsSupportedScene(HighLogic.LoadedScene)) MaterialProfiles.Tick(); }
        void OnVariantApplied(Part p, PartVariant variant) { MaterialProfiles.Changed(); }
        void OnDestroy() { GameEvents.onVariantApplied.Remove(OnVariantApplied); MaterialProfiles.ResetScene(); }
    }
    // AllGameScenes doesn't include the main menu, despite its name
    [KSPAddon(KSPAddon.Startup.AllGameScenes, false)] public sealed class SceneHostGame : SceneHost { }
    [KSPAddon(KSPAddon.Startup.MainMenu, false)] public sealed class SceneHostMenu : SceneHost { }
}
