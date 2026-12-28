using UnityEngine;

namespace KSPRayTracer.Core
{
    /// <summary>With DLSS, FSR or a scale other than 100 %, Retooled sets a texture of its own as the target of the world cameras.</summary>
    static class GameTarget
    {
        static RenderTexture known;
        public static bool Is(RenderTexture target)
        {
            if (target == null) return false;
            if (ReferenceEquals(target, known)) return true;
            if (target.name != "Anti-aliasing image") return false;
            known = target; return true;
        }
    }
}
