using System.Runtime.InteropServices;
using UnityEngine;

namespace KSPRayTracer
{
    [StructLayout(LayoutKind.Sequential)]
    public struct GpuTriAttr          // 76 bytes, same order as the GpuTri triangles
    {
        public Vector3 n0, n1, n2;    // vertex normals (object space)
        public Vector2 uv0, uv1, uv2;
        public uint c0, c1, c2;       // packed RGBA8 vertex color
        public int sub;               // submesh index -> material
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GpuMaterial         // 64 bytes
    {
        public Vector4 color;         // _Color
        public Vector4 st;            // xy scale, zw offset of _MainTex
        public Vector4 spec;          // rgb specular color, a = Blinn-Phong exponent
        public int texSlice;          // -1 = no texture
        public int kind;              // 0 standard, 1 terrain (vertex color), 2 water
        public int pad0, pad1;
    }

    /// <summary>Surface types and object categories shared by the traced scene and the RTAS.</summary>
    public static class SceneTypes
    {
        public const int KindStandard = 0, KindTerrain = 1, KindWater = 2;
        public const int CatVessel = 0, CatTerrain = 1, CatWater = 2, CatScenery = 3;

        static Cubemap dummyCube;

        /// <summary>1-pixel black cubemap for when the scene has no environment reflection.</summary>
        public static Cubemap DummyCube()
        {
            if (dummyCube == null)
            {
                dummyCube = new Cubemap(1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                for (int f = 0; f < 6; f++) dummyCube.SetPixel((CubemapFace)f, 0, 0, Color.black);
                dummyCube.Apply();
            }
            return dummyCube;
        }
    }
}
