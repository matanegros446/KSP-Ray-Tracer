using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    
    
    /// </summary>
    public sealed class LightProbes
    {
        const int Cascades = 6, Side = 16, PerCascade = Side * Side * Side, Total = Cascades * PerCascade;
        const int RaysPerProbe = 32, DepthTexels = 64, ListHead = 4, MaxBudget = 2048;
        
        static readonly float[] Spacing = { 0.4f, 1.2f, 3.6f, 11f, 33f, 100f };
        
        const double RideSpeed = 30.0;

        static int P(string n) { return Shader.PropertyToID(n); }
        static readonly int ID_Origin = P("_ProbeOrigin"), ID_Base = P("_ProbeBase"), ID_Params = P("_ProbeParams"),
            ID_Light = P("_ProbeLight"), ID_Depth = P("_ProbeDepth"), ID_State = P("_ProbeState"), ID_List = P("_ProbeList"), ID_Rays = P("_ProbeRays"),
            ID_LightRW = P("_ProbeLightRW"), ID_DepthRW = P("_ProbeDepthRW"), ID_StateRW = P("_ProbeStateRW"), ID_ListRW = P("_ProbeListRW"),
            ID_RaysRW = P("_ProbeRaysRW"), ID_Use = P("_ProbeUse");

        ComputeBuffer light, depth, state, list, rays, use;
        int kBegin, kSelect, kTrace, kBlend, budget;
        Vector3d anchor;                                   // world cell 0, relative to the camera
        readonly long[,] cell = new long[Cascades, 3];     // world cell of the first probe of each grid
        readonly bool[] placed = new bool[Cascades];
        readonly Vector4[] origins = new Vector4[Cascades], bases = new Vector4[Cascades];
        Vector4 parameters;
        bool interior;
        
        public int TraceKernel { get { return kTrace; } }
        
        public void Use(ComputeShader cs)
        {
            kBegin = cs.FindKernel("GIProbeBegin"); kSelect = cs.FindKernel("GIProbeSelect");
            kTrace = cs.FindKernel("GIProbeTrace"); kBlend = cs.FindKernel("GIProbeBlend");
        }

        void Allocate()
        {
            if (light != null) return;
            light = New(Total * 6, 8); depth = New(Total * DepthTexels, 4); state = New(Total, 8); use = New(Total, 8);
            list = New(ListHead + MaxBudget, 4); rays = New(MaxBudget * RaysPerProbe * 2, 16);
            for (int c = 0; c < Cascades; c++) placed[c] = false;
        }
        
        static ComputeBuffer New(int count, int stride)
        {
            var buffer = new ComputeBuffer(count, stride);
            buffer.SetData(new uint[count * stride / 4]);
            return buffer;
        }
        
        public void Move(Camera cam, Vector3d worldDelta, Vessel vessel, Vector3 vesselRel, Vector3 previousVesselRel, bool moved, bool sameVessel, bool insideCraft)
        {
            Allocate();
            if (insideCraft != interior) { interior = insideCraft; for (int c = 0; c < Cascades; c++) placed[c] = false; }
            
            bool ride = vessel != null && sameVessel && !vessel.LandedOrSplashed && vessel.srfSpeed > RideSpeed;
            
            if (moved) anchor -= ride ? (Vector3d)(previousVesselRel - vesselRel) : worldDelta;
            if (double.IsNaN(anchor.x + anchor.y + anchor.z) || anchor.sqrMagnitude > 1e18) { anchor = Vector3d.zero; for (int c = 0; c < Cascades; c++) placed[c] = false; }

            Vector3 forward = cam.transform.forward;
            bool nearCraft = vessel != null && !insideCraft && vesselRel.sqrMagnitude < 150f * 150f;
            for (int c = 0; c < Cascades; c++)
            {
                float s = Spacing[c] * (interior ? 0.6f : 1f);
                
                Vector3 focus = nearCraft && c < 3 ? vesselRel : forward * (s * 5f);
                long x = Cell(focus.x - anchor.x, s), y = Cell(focus.y - anchor.y, s), z = Cell(focus.z - anchor.z, s);
                if (!placed[c] || Far(x, cell[c, 0]) || Far(y, cell[c, 1]) || Far(z, cell[c, 2]))
                {
                    cell[c, 0] = x; cell[c, 1] = y; cell[c, 2] = z;
                    placed[c] = true;
                }
                origins[c] = new Vector4((float)(anchor.x + cell[c, 0] * (double)s), (float)(anchor.y + cell[c, 1] * (double)s), (float)(anchor.z + cell[c, 2] * (double)s), s);
                bases[c] = new Vector4(Wrap(cell[c, 0]), Wrap(cell[c, 1]), Wrap(cell[c, 2]), 0f);
            }
        }

        static long Cell(double at, float spacing) { return (long)System.Math.Floor(at / spacing) - Side / 2; }
        static bool Far(long a, long b) { return a - b > 1 || b - a > 1; }   // a little slack, to avoid going back and forth at the edge
        static float Wrap(long v) { return (float)(((v % 1024) + 1024) % 1024); }

        public void SetParameters(ComputeShader cs, bool on, int probesPerFrame, float rayLength)
        {
            Allocate();
            budget = Mathf.Clamp(probesPerFrame, 64, MaxBudget);
            parameters = new Vector4(on ? 1f : 0f, 1f, budget, rayLength);
            cs.SetVectorArray(ID_Origin, origins);
            cs.SetVectorArray(ID_Base, bases);
            cs.SetVector(ID_Params, parameters);
        }
        
        public void BindRead(ComputeShader cs, int kernel)
        {
            cs.SetBuffer(kernel, ID_Light, light); cs.SetBuffer(kernel, ID_Depth, depth); cs.SetBuffer(kernel, ID_State, state);
            cs.SetBuffer(kernel, ID_Use, use);
        }
        
        public void Update(ComputeShader cs)
        {
            
            parameters.y = 2f; cs.SetVector(ID_Params, parameters);
            cs.SetBuffer(kBegin, ID_ListRW, list);
            cs.Dispatch(kBegin, 1, 1, 1);
            cs.SetBuffer(kSelect, ID_Use, use); cs.SetBuffer(kSelect, ID_StateRW, state); cs.SetBuffer(kSelect, ID_ListRW, list);
            cs.Dispatch(kSelect, Total / 64, 1, 1);
            BindRead(cs, kTrace);
            cs.SetBuffer(kTrace, ID_List, list); cs.SetBuffer(kTrace, ID_RaysRW, rays);
            cs.Dispatch(kTrace, budget, 1, 1);
            cs.SetBuffer(kBlend, ID_List, list); cs.SetBuffer(kBlend, ID_State, state); cs.SetBuffer(kBlend, ID_Rays, rays);
            cs.SetBuffer(kBlend, ID_LightRW, light); cs.SetBuffer(kBlend, ID_DepthRW, depth);
            cs.Dispatch(kBlend, budget, 1, 1);
            parameters.y = 1f; cs.SetVector(ID_Params, parameters);
        }

        public void Release()
        {
            foreach (ComputeBuffer b in new[] { light, depth, state, list, rays, use }) if (b != null) b.Release();
            light = depth = state = list = rays = use = null;
        }
    }
}
