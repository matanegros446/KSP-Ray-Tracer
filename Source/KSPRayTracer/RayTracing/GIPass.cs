using KSPRayTracer.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer
{
    /// <summary>
    /// Real-time path tracing (hybrid GI) on top of KSP's normal image.
    /// See RayTracerGI.compute for the details of the rays.
    /// </summary>
    public class GIPass
    {
        // The revision must match: the 1.1 DLL uses textures and kernels that an old bundle doesn't have.
        public static bool Available { get { return ShaderLoader.GICompute != null && ShaderLoader.GICompute.HasKernel(ShaderLoader.Revision) && ShaderLoader.CaptureDepth != null && ShaderLoader.CaptureSurface != null && KSPRayTracer.Core.ShaderLoader.MaterialOverride != null; } }

        readonly RealtimeScene scene = new RealtimeScene();
        ComputeShader cs;
        int kCloudSeen, kCloudMap, kCloudSky;
        readonly CloudScene clouds = new CloudScene();
        int kTrace, kTemporal, kAtrous, kComposite, kEnvironment, kPositions, kFull, kLite;
        readonly LightProbes probes = new LightProbes();

        RenderTexture raw0, raw1, raw2, raw3, raw5, dirA, dirB, accum, diffA, diffB, reflA, reflB, output, environmentLobes, tracePos;
        readonly RenderTexture[] hist0 = new RenderTexture[2], hist1 = new RenderTexture[2], hist2 = new RenderTexture[2],
                                 hist3 = new RenderTexture[2], hist4 = new RenderTexture[2], nrm = new RenderTexture[2];
        int hi;
        int fw, fh, hw, hh, scale;
        float warmStart = -1f;
        bool warm;

        bool historyValid;
        Matrix4x4 prevVP, prevVesselL2W;
        Vector3 prevVesselRel;
        Texture environment;
        Vector3d prevCamPos, pendingShift;
        Vessel prevVessel;
        uint frame;
        int materialRevision = -1;
        readonly DeferredInputs inputs = new DeferredInputs();
        ComputeBuffer statistics;
        readonly uint[] zeroStats = new uint[9];
        bool readbackPending, disposed;
        float nextStats, nextStatusLog;
        readonly Vector4[] localPositions = new Vector4[SceneLights.MaxLocal], localColors = new Vector4[SceneLights.MaxLocal], localDirections = new Vector4[SceneLights.MaxLocal], localSpots = new Vector4[SceneLights.MaxLocal];
        public string Status { get; private set; }
        public void PrepareInputs(Camera cam) { inputs.Prepare(cam); }
        public void SuspendInputs() { inputs.Release(); historyValid = false; }
        void SetStatus(string status)
        {
            Status = status;
            if (Time.realtimeSinceStartup >= nextStatusLog)
            {
                nextStatusLog = Time.realtimeSinceStartup + 5f; Log.Info(BuildInfo.Label + " " + status);
                try
                {
                    string directory = System.IO.Path.Combine(KSPUtil.ApplicationRootPath, "GameData/KSPRayTracer/PluginData");
                    System.IO.Directory.CreateDirectory(directory);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "TraceStatus.txt"), BuildInfo.Label + " " + status);
                }
                catch (System.Exception e) { Log.Warn("Could not save GI4 status: " + e.Message); }
            }
        }

        static bool sunWarned;
        /// <summary>
        /// Commands that mods have attached to the Sun light. A handful is normal. If it keeps growing, something is
        /// leaving them there and EVERY camera that sees the Sun pays for them: that is what dropped the game to 2 fps in version 1.1.
        /// </summary>
        static int SunCommands()
        {
            Light sun = Sun.Instance != null ? Sun.Instance.sunLight : null;
            int commands = sun != null ? sun.commandBufferCount : 0;
            if (commands > 100 && !sunWarned)
            {
                sunWarned = true;
                Log.Warn(BuildInfo.Label + ": the Sun light has " + commands + " commands attached. That lowers the fps of the whole game; please send me this log.");
            }
            return commands;
        }

        public RealtimeScene Scene { get { return scene; } }

        static int P(string n) { return Shader.PropertyToID(n); }
        static readonly int ID_Nodes = P("_Nodes"), ID_Tris = P("_Tris"), ID_Attrs = P("_Attrs"), ID_Materials = P("_Materials"),
            ID_Instances = P("_Instances"), ID_TlasNodes = P("_TlasNodes"), ID_InstanceCount = P("_InstanceCount"),
            ID_AlbedoArray = P("_AlbedoArray"), ID_EnvCube = P("_EnvCube"), ID_InvVP = P("_InvVP"), ID_FrameParams = P("_FrameParams"),
            ID_SunDir = P("_SunDir"), ID_SunColor = P("_SunColor"), ID_SkyColor = P("_SkyColor"), ID_GroundColor = P("_GroundColor"),
            ID_Up = P("_Up"), ID_SkyBody = P("_SkyBody"), ID_PTParams = P("_PTParams"), ID_PTParams2 = P("_PTParams2"), ID_FullSize = P("_FullSize"),
            ID_HalfSize = P("_TraceSize"), ID_Scale = P("_Scale"), ID_GIRays = P("_GIRays"), ID_PrevVP = P("_PrevVP"), ID_VesselReproj = P("_VesselReproj"), ID_WorldDelta = P("_WorldDelta"),
            ID_GIParams = P("_GIParams"), ID_GIParams2 = P("_GIParams2"), ID_GIParams3 = P("_GIParams3"), ID_GIParams4 = P("_GIParams4"),
            ID_AmbientColor = P("_AmbientColor"), ID_DepthTex = P("_DepthTex"), ID_CameraDepthTexture = P("_CameraDepthTexture"),
            ID_RasterTex = P("_RasterTex"), ID_ShadowMask = P("_ShadowMask"),
            ID_Raw0Out = P("_Raw0Out"), ID_Raw1Out = P("_Raw1Out"), ID_Raw2Out = P("_Raw2Out"), ID_Raw3Out = P("_Raw3Out"),
            ID_Raw0 = P("_Raw0"), ID_Raw1 = P("_Raw1"), ID_Raw2 = P("_Raw2"), ID_Raw3 = P("_Raw3"),
            ID_Raw4Out = P("_Raw4Out"), ID_Raw4 = P("_Raw4"), ID_PrevNormal = P("_PrevNormal"),
            ID_HistIn0 = P("_HistIn0"), ID_HistIn1 = P("_HistIn1"), ID_HistIn2 = P("_HistIn2"), ID_HistIn3 = P("_HistIn3"),
            ID_HistOut1 = P("_HistOut1"), ID_HistOut2 = P("_HistOut2"), ID_HistOut3 = P("_HistOut3"), ID_AccumOut = P("_AccumOut"),
            ID_AtrousIn0 = P("_AtrousIn0"), ID_AtrousIn1 = P("_AtrousIn1"), ID_AtrousOut0 = P("_AtrousOut0"), ID_AtrousOut1 = P("_AtrousOut1"),
            ID_AtrousStep = P("_AtrousStep"),
            ID_Final0 = P("_Final0"), ID_Final1 = P("_Final1"), ID_Output = P("_Output"), ID_TileOffsetY = P("_TileOffsetY"),
            ID_TextureParams = P("_TextureParams"),
            ID_DeferredParams = P("_DeferredParams"), ID_CaptureParams = P("_CaptureParams"), ID_CurrentVP = P("_CurrentVP"),
            ID_ReflectionParams = P("_ReflectionParams"), ID_TraceStats = P("_TraceStats"), ID_EnvironmentOut = P("_EnvironmentOut"),
            ID_GBuffer0 = P("_GBuffer0"), ID_GBuffer1 = P("_GBuffer1"), ID_GBuffer2 = P("_GBuffer2"), ID_Emission = P("_Emission"),
            ID_BeforeAmbient = P("_BeforeAmbient"), ID_AfterAmbient = P("_AfterAmbient"), ID_DirectLight = P("_DirectLight"),
            ID_PreLighting = P("_PreLighting"), ID_EnvironmentLobes = P("_EnvironmentLobes"), ID_EnvironmentRotation = P("_EnvironmentRotation"),
            ID_EnvironmentParams = P("_EnvironmentParams"), ID_LocalLightCount = P("_LocalLightCount"), ID_LocalLightPos = P("_LocalLightPos"),
            ID_LocalLightColor = P("_LocalLightColor"), ID_LocalLightDir = P("_LocalLightDir"), ID_LocalLightSpot = P("_LocalLightSpot"),
            ID_GuideNormal = P("_GuideNormal"), ID_GIParams5 = P("_GIParams5"), ID_GIParams6 = P("_GIParams6"),
            ID_Raw5Out = P("_Raw5Out"), ID_Raw5 = P("_Raw5"), ID_HistIn4 = P("_HistIn4"), ID_HistOut4 = P("_HistOut4"), ID_HistOut0 = P("_HistOut0"),
            ID_AtrousIn2 = P("_AtrousIn2"), ID_AtrousOut2 = P("_AtrousOut2"), ID_Final2 = P("_Final2"),
            ID_TracePos = P("_TracePos"), ID_TracePosOut = P("_TracePosOut");

        // GITrace is split into bands so no dispatch is long at high resolutions. Each band takes as long as
        // its thread with the longest ray path (latency), so at a low light resolution the bands only
        // added up that wait one after another with the GPU half empty. One band per ~250k traced pixels,
        // at most 4: 960x540 -> 3, 640x360 or less -> 1. Same pixels, same seeds, same result.
        const int MaxTraceBands = 8;
        const int PixelsPerTraceBand = 250000;

        public void Init()
        {
            UseShader(ShaderLoader.GICompute);
            statistics = new ComputeBuffer(9, sizeof(uint)); statistics.SetData(zeroStats);
            Status = "Waiting for the first frame";
        }

        // The same tracer in two variants. GICompute = software BVH (FXC, Direct3D 11 or 12).
        // GIComputeRT = every ray through the RT cores (DXC + DXR 1.1, Direct3D 12 only), with no BVH on the CPU.
        RTAccelScene rtx;
        static readonly int ID_PTAccel = Shader.PropertyToID("_PTAccel");
        static readonly int ID_HWInst = Shader.PropertyToID("_HWInst"), ID_HWRemap = Shader.PropertyToID("_HWRemap"), ID_HWSlotCount = Shader.PropertyToID("_HWSlotCount");
        public RTAccelScene Hardware { get { return rtx; } }

        void UseShader(ComputeShader shader)
        {
            if (shader == cs) return;
            cs = shader;
            kFull = cs.FindKernel("GITrace"); kLite = cs.FindKernel("GILite");
            probes.Use(cs);
            kCloudSeen = cs.FindKernel("GICloudSeen"); kCloudMap = cs.FindKernel("GICloudMap"); kCloudSky = cs.FindKernel("GICloudSky");
            kTemporal = cs.FindKernel("GITemporal");
            kAtrous = cs.FindKernel("GIAtrous");
            kComposite = cs.FindKernel("GICompositeWorld");
            kEnvironment = cs.FindKernel("GIEnvironment");
            kPositions = cs.FindKernel("GIPositions");
            historyValid = false;
        }

        public void OnFloatingOriginShift(Vector3d offset, Vector3d nonFrame) { pendingShift += offset + nonFrame; }
        public void InvalidateHistory() { historyValid = false; }
        public void MarkDirty(Vessel v) { scene.MarkDirty(v); }

        public void Render(Camera cam, RenderTexture src, RenderTexture dst)
        {
            int qScale; Vector4 rays; bool refl;
            Settings.GIQualityParams(out qScale, out rays, out refl);
            bool scaledView = SceneLights.IsScaled(cam), interiorView = SceneLights.IsInterior(cam);
            
            bool lite = Settings.Mode == Settings.ModeLite;
            float range = scaledView ? 200000f : interiorView ? 100f : Settings.GIRangeKm*1000f;
            if(scaledView)rays=new Vector4(1500f,200000f,1500f,3000f);
            else if(interiorView)rays=new Vector4(25f,100f,25f,45f);
            Allocate(src.width, src.height, qScale);
            if(materialRevision!=MaterialProfiles.Revision){historyValid=false;materialRevision=MaterialProfiles.Revision;}

            Vector3d camPos = cam.transform.position;
            bool useHW = HardwareRT.UseForGI;
            UseShader(useHW ? ShaderLoader.GIComputeRT : ShaderLoader.GICompute);
            kTrace = lite ? kLite : kFull;
            if (useHW && rtx == null) rtx = new RTAccelScene();
            if (!useHW && rtx != null) { rtx.Dispose(); rtx = null; }
            if (rtx != null) rtx.Begin();
            scene.HW = rtx;
            scene.SetCamera(cam);
            scene.Update(camPos, range);
            if (rtx != null) rtx.End((Vector3)camPos);
            if (rtx != null && !rtx.Built)
            {
                // Build() failed: this frame uses the software shader. The flat store has no BVH, so
                // this frame traces no geometry (sky only). If it keeps failing, the hardware path is turned off for the session.
                UseShader(ShaderLoader.GICompute);
                kTrace = lite ? kLite : kFull;
                if (rtx.FailedBuilds >= 30) HardwareRT.DisableForSession("RayTracingAccelerationStructure.Build() failed 30 frames in a row: " + rtx.Error);
            }
            else if (rtx != null)
            {
                
                foreach (int k in new[] { kTrace, probes.TraceKernel })
                {
                cs.SetRayTracingAccelerationStructure(k, ID_PTAccel, rtx.Accel);
                // From the hardware hit to its row in the flat store (normals, UV, material)
                cs.SetBuffer(k, ID_HWInst, scene.HWInstBuffer);
                cs.SetBuffer(k, ID_HWRemap, scene.RemapBuffer);
                }
                cs.SetInt(ID_HWSlotCount, scene.HWSlotCount);
            }
            // The software shader can't traverse a flat store (it has no BVH): to it the scene is empty
            int traceInstances = scene.FlatStore && cs != ShaderLoader.GIComputeRT ? 0 : scene.InstanceCount;
            if (scene.InstanceCount == 0) historyValid = false;

            // No tracing while the initial scene is being built (avoids starting at 1 fps)
            if (!warm)
            {
                if (warmStart < 0f) warmStart = Time.realtimeSinceStartup;
                bool ready = scene.PendingBuilds == 0 && scene.InFlight == 0 && scene.InstanceCount > 0;
                warm = ready || Time.realtimeSinceStartup - warmStart >= 3f;
                historyValid = false;
                if (warm) Log.Info("Real-time path tracing ready: " + scene.InstanceCount + " meshes, " + scene.TriangleCount + " triangles (" + (Time.realtimeSinceStartup - warmStart).ToString("0.0") + " s).");
            }

            // Camera-relative matrices and reprojection (same as phase 1)
            Matrix4x4 proj = GL.GetGPUProjectionMatrix(cam.projectionMatrix, false);
            Matrix4x4 view = cam.worldToCameraMatrix;
            view.m03 = 0f; view.m13 = 0f; view.m23 = 0f;
            Matrix4x4 vp = proj * view;
            Vector3d exactDelta = camPos + pendingShift - prevCamPos;
            Vector3 worldDelta = (Vector3)exactDelta;
            Vessel av = HighLogic.LoadedSceneIsFlight && SceneLights.IsLocalWorld(cam) ? FlightGlobals.ActiveVessel : null;
            Matrix4x4 vesselL2W = av != null ? av.vesselTransform.localToWorldMatrix : Matrix4x4.identity;
            bool canReproject = historyValid && av == prevVessel;
            Matrix4x4 vesselReproj = Matrix4x4.Translate(worldDelta);
            if (canReproject && av != null)
                vesselReproj = Matrix4x4.Translate(-(Vector3)prevCamPos) * prevVesselL2W * vesselL2W.inverse * Matrix4x4.Translate((Vector3)camPos);

            bool gamma = QualitySettings.activeColorSpace == ColorSpace.Gamma;
            bool deferred = inputs.Ready;
            bool traceReflections = refl && Settings.GIReflections > 0f;
            bool sampleStats = !readbackPending && Time.realtimeSinceStartup >= nextStats;
            if (sampleStats) statistics.SetData(zeroStats);
            cs.SetVector(ID_DeferredParams, new Vector4(deferred ? 1 : 0, sampleStats ? 1 : 0, deferred && inputs.NativeDeferred && !inputs.HDR ? 1 : 0, 4));
            cs.SetVector(ID_CaptureParams, new Vector4(deferred && !inputs.NativeDeferred ? 1 : 0, scaledView ? 1 : 0, interiorView ? 1 : 0, 0));
            cs.SetMatrix(ID_InvVP, vp.inverse);
            cs.SetMatrix(ID_CurrentVP, vp);
            cs.SetMatrix(ID_PrevVP, prevVP);
            cs.SetMatrix(ID_VesselReproj, vesselReproj);
            cs.SetVector(ID_WorldDelta, worldDelta);
            cs.SetVector(ID_FrameParams, new Vector4(frame, Settings.FlipY ? 1f : 0f, SystemInfo.usesReversedZBuffer ? 1f : 0f, canReproject ? 1f : 0f));
            cs.SetVector(ID_FullSize, new Vector4(fw, fh, 1f / fw, 1f / fh));
            cs.SetVector(ID_HalfSize, new Vector4(hw, hh, 1f / hw, 1f / hh));
            cs.SetInt(ID_Scale, scale);
            cs.SetVector(ID_GIRays, rays);
            cs.SetVector(ID_PTParams, new Vector4(1f, Settings.GIRayLength, 1f, frame));
            cs.SetVector(ID_PTParams2, new Vector4(1f, gamma ? 1f : 0f, Settings.GIEnvIntensity, 0f));
            float frames = Settings.GITemporalFrames;
            cs.SetVector(ID_GIParams, new Vector4(range, Settings.GISecondBounce, 1f / frames, frames));
            float reflectionDistance = scaledView ? 3000f : interiorView ? 15f : Settings.GIQuality==2 ? 160f : Settings.GIQuality==1 ? 90f : 45f;
            if (!scaledView) reflectionDistance *= Settings.GIReflectionRangeScale;
            
            PlanetPass.SetForRays(cs, PlanetPass.Current(cam), camPos);
            // Smoothness window: below minS only the prefiltered cubemap, above minS + 0.2 the full traced reflection.
            // It used to be 0.3..0.6, and paint (smoothness 0.38) and steel (0.52) only got 25..75 % of the traced reflection.
            float minS = Settings.GIReflectionMinSmoothness;
            cs.SetVector(ID_ReflectionParams,new Vector4(reflectionDistance*.35f,reflectionDistance,minS,minS+.2f));
            cs.SetVector(ID_TextureParams, new Vector4(RealtimeScene.TextureResolution, Mathf.Log(RealtimeScene.TextureResolution, 2f),
                2f * Mathf.Tan(cam.fieldOfView * Mathf.Deg2Rad * 0.5f) / hh, 0f));
            cs.SetVector(ID_GIParams2, new Vector4(Settings.GIStrength, traceReflections ? Settings.GIReflections : 0f, Settings.GIAmbientReplace,
                                                   Settings.TracedShadows ? Settings.GIShadowStrength : 0f));
            cs.SetVector(ID_GIParams3, new Vector4(Settings.Compare ? Mathf.Clamp(Settings.CompareAt, 0.02f, 0.98f) : 0f, 0f, 0f, Settings.TracedShadows && !lite ? 1f : 0f));
            int debugView = Shared.ShowClasses ? 2 : Settings.GIDebug;   // the classes are shown on top of the albedo view
            cs.SetVector(ID_GIParams4, new Vector4(debugView, Settings.GIRayBudget, Settings.GIBounces, 1f));
            cs.SetVector(ID_GIParams5, new Vector4(Settings.GISamples, Settings.GIShadowSamples, Settings.GIReflectionSamples, Settings.GIRelief));
            cs.SetVector(ID_GIParams6, new Vector4(Settings.GIAntiLag, Settings.GIFireflyMax, Settings.GIFilterStrength, Settings.GIBounceCache));
            Texture guideNormal = deferred && inputs.GuideReady ? (Texture)inputs.Guide : Texture2D.blackTexture;
            Color amb = RenderSettings.ambientLight;
            cs.SetVector(ID_AmbientColor, new Vector4(amb.r, amb.g, amb.b, 0f));
            SetLighting(cam);
            
            Vector3 worldCamera = interiorView && InternalSpace.Instance != null ? (Vector3)InternalSpace.InternalToWorld(cam.transform.position) : cam.transform.position;
            bool cloudy = Settings.GIClouds && !lite && !scaledView && (HighLogic.LoadedSceneIsFlight || HighLogic.LoadedScene == GameScenes.SPACECENTER);
            clouds.Prepare(cs, cloudy, interiorView, worldCamera, Sun.Instance != null ? Sun.Instance.sunLight : null);
            clouds.Update(cs, kCloudSeen, kCloudMap, kCloudSky, environment);
            clouds.Bind(cs, kEnvironment, false); clouds.Bind(cs, kComposite, false); clouds.Bind(cs, kTrace, true);
            cs.SetTexture(kEnvironment, ID_EnvironmentOut, environmentLobes);
            cs.Dispatch(kEnvironment, 6, 1, 1);
            cs.SetInt(ID_InstanceCount, traceInstances);

            int gx = (hw + 7) / 8, gy = (hh + 7) / 8;

            // 0. Position of each cell, once per frame (reused by temporal, à-trous and composite)
            BindDepth(kPositions, deferred);
            cs.SetTexture(kPositions, ID_TracePosOut, tracePos);
            cs.Dispatch(kPositions, gx, gy, 1);
            
            bool useProbes = (lite || Settings.GIProbes) && !scaledView && traceInstances > 0;
            Vector3 vesselRel = av != null ? (Vector3)((Vector3d)av.vesselTransform.position - camPos) : Vector3.zero;
            probes.Move(cam, exactDelta, av, vesselRel, prevVesselRel, frame > 0, av == prevVessel, interiorView);
            probes.SetParameters(cs, useProbes, Settings.GIProbeBudget, Mathf.Max(rays.x, 60f));

            RenderTexture h0In = hist0[hi], h1In = hist1[hi], h2In = hist2[hi], h3In = hist3[hi], h4In = hist4[hi], nPrev = nrm[hi];
            RenderTexture h0Out = hist0[1 - hi], h1Out = hist1[1 - hi], h2Out = hist2[1 - hi], h3Out = hist3[1 - hi], h4Out = hist4[1 - hi], nCur = nrm[1 - hi];

            probes.BindRead(cs, kTrace);
            if (useProbes)
            {
                int k = probes.TraceKernel;
                BindScene(k); BindSurfaces(k, deferred, guideNormal); BindDepth(k, deferred);
                cs.SetTexture(k, ID_EnvCube, environment); clouds.Bind(cs, k, true);
                cs.SetTexture(k, ID_HistIn0, h0In); cs.SetTexture(k, ID_HistIn2, h2In); cs.SetTexture(k, ID_PrevNormal, nPrev);
                probes.Update(cs);
            }
            
            BindScene(kTrace);
            cs.SetBuffer(kTrace, ID_TraceStats, statistics);
            BindSurfaces(kTrace, deferred, guideNormal);
            cs.SetTexture(kTrace, ID_EnvironmentLobes, environmentLobes);
            if (lite)
            {
                cs.SetTexture(kTrace, ID_DirectLight, deferred ? (Texture)inputs.Direct : Texture2D.blackTexture);
                cs.SetTexture(kTrace, ID_PreLighting, deferred ? (Texture)inputs.PreLighting : Texture2D.blackTexture);
            }
            BindDepth(kTrace, deferred);
            cs.SetTexture(kTrace, ID_Raw0Out, raw0);
            cs.SetTexture(kTrace, ID_Raw1Out, raw1);
            cs.SetTexture(kTrace, ID_Raw2Out, raw2);
            cs.SetTexture(kTrace, ID_Raw3Out, raw3);
            cs.SetTexture(kTrace, ID_Raw4Out, nCur);
            cs.SetTexture(kTrace, ID_Raw5Out, raw5);
            // Filtered light from the previous frame, for multiple bounces
            cs.SetTexture(kTrace, ID_HistIn0, h0In);
            cs.SetTexture(kTrace, ID_HistIn2, h2In);
            cs.SetTexture(kTrace, ID_PrevNormal, nPrev);
            // In bands: each dispatch is short and the driver can interleave other work between them
            int traceBands = lite ? 1 : Mathf.Clamp((hw * hh * Mathf.Max(Settings.GISamples, Settings.GIReflectionSamples) + PixelsPerTraceBand - 1) / PixelsPerTraceBand, 1, MaxTraceBands);
            int bandGroups = (gy + traceBands - 1) / traceBands;
            for (int b = 0; b * bandGroups < gy; b++)
            {
                cs.SetInt(ID_TileOffsetY, b * bandGroups * 8);
                cs.Dispatch(kTrace, gx, Mathf.Min(bandGroups, gy - b * bandGroups), 1);
            }
            if (sampleStats)
            {
                nextStats = Time.realtimeSinceStartup + 2f;
                if (SystemInfo.supportsAsyncGPUReadback)
                {
                    readbackPending = true;
                    AsyncGPUReadback.Request(statistics, delegate(AsyncGPUReadbackRequest request)
                    {
                        readbackPending = false;
                        if (disposed || request.hasError) return;
                        var values = request.GetData<uint>();
                        if (values[0] == 0) { SetStatus("ERROR: the GI kernel produced no statistics. Check bindings/dispatch in KSP.log."); return; }
                        float total = Mathf.Max(values[1] + values[2] + values[3], 1u);
                        string text = (rtx != null && rtx.Built ? "[RTX] " : "") + (Settings.Mode == Settings.ModeLite ? "[LIGHT] " : "") + string.Format("TRACING {0}x{1}, valid surfaces {2:0.0}%, ray limit {3:0.0}%, no material {4:0.0}%, {5} instances; {6}; secondary hits={7}, escapes={8}, shadows={9}, bounces={10}",
                            hw, hh, values[1] * 100f / total, values[2] * 100f / total, values[3] * 100f / total, scene.InstanceCount,
                            deferred ? "global base + local tracing" : "primary BVH (forward)", values[6], values[7], values[8], Settings.GIBounces);
                        if (Shared.SceneryOn) text += ", relief=" + Shared.Scenery.LastDrawn;
                        if (clouds.Active) text += ", clouds=" + clouds.Names;
                        text += ", commands on the Sun=" + SunCommands();
                        SetStatus(text);
                    });
                }
                else SetStatus("TRACING " + hw + "x" + hh + "; GPU without asynchronous coverage readback");
            }

            // 2. Temporal
            BindDepth(kTemporal, deferred);
            cs.SetTexture(kTemporal, ID_TracePos, tracePos);
            cs.SetTexture(kTemporal, ID_Raw0, raw0);
            cs.SetTexture(kTemporal, ID_Raw1, raw1);
            cs.SetTexture(kTemporal, ID_Raw2, raw2);
            cs.SetTexture(kTemporal, ID_Raw4, nCur);
            cs.SetTexture(kTemporal, ID_PrevNormal, nPrev);
            cs.SetTexture(kTemporal, ID_HistIn0, h0In);
            cs.SetTexture(kTemporal, ID_HistIn1, h1In);
            cs.SetTexture(kTemporal, ID_HistIn2, h2In);
            cs.SetTexture(kTemporal, ID_HistIn3, h3In);
            cs.SetTexture(kTemporal, ID_AccumOut, accum);
            cs.SetTexture(kTemporal, ID_HistOut1, h1Out);
            cs.SetTexture(kTemporal, ID_HistOut2, h2Out);
            cs.SetTexture(kTemporal, ID_HistOut3, h3Out);
            cs.SetTexture(kTemporal, ID_Raw5, raw5);
            cs.SetTexture(kTemporal, ID_HistIn4, h4In);
            cs.SetTexture(kTemporal, ID_HistOut4, h4Out);
            cs.Dispatch(kTemporal, gx, gy, 1);

            // 3. À-trous filter (steps 1, 2, 4, 8, 16). The first pass also writes the history for the next
            //    frame: filtered on new pixels, unfiltered on those that already gathered samples (see the shader).
            BindDepth(kAtrous, deferred);
            cs.SetTexture(kAtrous, ID_TracePos, tracePos);
            cs.SetTexture(kAtrous, ID_Raw4, nCur);
            cs.SetTexture(kAtrous, ID_HistIn3, h3Out);
            cs.SetTexture(kAtrous, ID_HistOut0, h0Out);
            RenderTexture d0 = accum, d1 = h1Out, d2 = h4Out;
            int passes = Settings.GIDenoisePasses;
            for (int i = 0; i < passes; i++)
            {
                RenderTexture o0 = d0 == diffA ? diffB : diffA;
                RenderTexture o1 = d1 == reflA ? reflB : reflA;
                RenderTexture o2 = d2 == dirA ? dirB : dirA;
                cs.SetInt(ID_AtrousStep, 1 << i);
                cs.SetTexture(kAtrous, ID_AtrousIn0, d0);
                cs.SetTexture(kAtrous, ID_AtrousIn1, d1);
                cs.SetTexture(kAtrous, ID_AtrousIn2, d2);
                cs.SetTexture(kAtrous, ID_AtrousOut0, o0);
                cs.SetTexture(kAtrous, ID_AtrousOut1, o1);
                cs.SetTexture(kAtrous, ID_AtrousOut2, o2);
                cs.Dispatch(kAtrous, gx, gy, 1);
                d0 = o0; d1 = o1; d2 = o2;
            }
            // Even with no passes, history must be left for the next frame
            if (passes == 0) Graphics.CopyTexture(accum, h0Out);

            // 4. Composite (full resolution)
            BindDepth(kComposite, deferred);
            cs.SetTexture(kComposite, ID_TracePos, tracePos);
            cs.SetTexture(kComposite, ID_RasterTex, src);
            cs.SetTexture(kComposite, ID_ShadowMask, Texture2D.whiteTexture);
            cs.SetTexture(kComposite, ID_BeforeAmbient, Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_AfterAmbient, Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_GBuffer0, deferred ? (Texture)inputs.Albedo : Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_GBuffer1, deferred ? (Texture)inputs.Specular : Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_GBuffer2, deferred ? (Texture)inputs.Normal : Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_Emission, deferred ? (Texture)inputs.Emission : Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_DirectLight, deferred ? (Texture)inputs.Direct : Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_PreLighting, deferred ? (Texture)inputs.PreLighting : Texture2D.blackTexture);
            cs.SetTexture(kComposite, ID_EnvironmentLobes, environmentLobes);
            cs.SetTexture(kComposite, ID_Final0, d0);
            cs.SetTexture(kComposite, ID_Final1, d1);
            cs.SetTexture(kComposite, ID_Final2, d2);
            cs.SetTexture(kComposite, ID_GuideNormal, guideNormal);
            cs.SetTexture(kComposite, ID_Raw0, raw0);
            cs.SetTexture(kComposite, ID_Raw2, raw2);
            cs.SetTexture(kComposite, ID_Raw3, raw3);
            cs.SetTexture(kComposite, ID_Raw4, nCur);
            cs.SetTexture(kComposite, ID_Output, output);
            cs.Dispatch(kComposite, (fw + 7) / 8, (fh + 7) / 8, 1);

            Graphics.Blit(output, dst);

            prevVP = vp;
            prevCamPos = camPos;
            prevVesselL2W = vesselL2W;
            prevVesselRel = vesselRel;
            prevVessel = av;
            pendingShift = Vector3d.zero;
            hi = 1 - hi;
            historyValid = true;
            frame++;
        }

        void SetLighting(Camera cam)
        {
            Light light = SceneLights.MainLight(cam);
            Vector3 toSun = light != null ? -light.transform.forward : Vector3.up;
            Color sunColor = light != null ? light.color : Color.black;
            cs.SetVector(ID_SunDir, new Vector4(toSun.x, toSun.y, toSun.z, Mathf.Cos(Mathf.Max(0.01f, Settings.SunAngularRadius) * Mathf.Deg2Rad)));
            cs.SetVector(ID_SunColor, new Vector4(sunColor.r, sunColor.g, sunColor.b, light != null ? light.intensity : 0f));
            cs.SetVector(ID_Up, SceneLights.IsLocalWorld(cam) ? SceneLights.Up(cam.transform.position) : Vector3.up);
            
            CelestialBody body = SceneLights.IsLocalWorld(cam) && HighLogic.LoadedScene != GameScenes.EDITOR && FlightGlobals.fetch != null ? FlightGlobals.currentMainBody : null;
            Vector3 center = body != null ? (Vector3)(body.position - (Vector3d)cam.transform.position) : Vector3.zero;
            cs.SetVector(ID_SkyBody, new Vector4(center.x, center.y, center.z, body != null ? (float)body.Radius : 0f));
            if (SceneLights.IsInterior(cam) && FlightGlobals.ActiveVessel != null && FlightGlobals.ActiveVessel.mainBody != null && Planetarium.fetch != null && Planetarium.fetch.Sun != null)
            {
                
                Vessel v = FlightGlobals.ActiveVessel; Vector3d here = v.GetWorldPos3D(), r = here - v.mainBody.position;
                double ratio = v.mainBody.Radius / System.Math.Max(r.magnitude, v.mainBody.Radius);
                float rise = (float)(Vector3d.Dot(r.normalized, (Planetarium.fetch.Sun.position - here).normalized) + System.Math.Sqrt(1.0 - ratio * ratio));
                if (v.mainBody == Planetarium.fetch.Sun) rise = 1f;
                cs.SetVector(ID_SkyBody, new Vector4(0f, 0f, 0f, -Mathf.Lerp(0.02f, 1f, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.14f, 0.02f, rise)))));
                cs.SetVector(ID_SunColor, new Vector4(sunColor.r, sunColor.g, sunColor.b, (light != null ? light.intensity : 0f) * Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.015f, 0.01f, rise))));
            }

            bool hdr;
            Texture env = SceneLights.Environment(cam, out hdr);
            environment = env != null ? env : (Texture)SceneTypes.DummyCube();
            Matrix4x4 environmentRotation = Matrix4x4.identity;
            if (SceneLights.IsInterior(cam) && InternalSpace.Instance != null && FlightGlobals.ActiveVessel != null)
                environmentRotation = Matrix4x4.Rotate(InternalSpace.InternalToWorld(Quaternion.identity));
            cs.SetMatrix(ID_EnvironmentRotation, environmentRotation);
            FlightCamera fc = FlightCamera.fetch;
            Color sky = HighLogic.LoadedSceneIsFlight && fc != null && fc.reflectionProbe != null ? fc.reflectionProbe.GetSkyColor() : RenderSettings.ambientLight;
            if (sky.maxColorComponent < 0.01f) sky = RenderSettings.ambientLight;
            cs.SetVector(ID_SkyColor, new Vector4(sky.r, sky.g, sky.b, env != null ? 1f : 0f));
            Color ground = RenderSettings.ambientLight * 0.5f;
            cs.SetVector(ID_GroundColor, new Vector4(ground.r, ground.g, ground.b, hdr ? 1f : 0f));
            cs.SetTexture(kTrace, ID_EnvCube, env != null ? env : (Texture)SceneTypes.DummyCube());
            cs.SetTexture(kEnvironment, ID_EnvCube, env != null ? env : (Texture)SceneTypes.DummyCube());
            cs.SetTexture(kComposite, ID_EnvCube, env != null ? env : (Texture)SceneTypes.DummyCube());
            cs.SetVector(ID_EnvironmentParams, new Vector4(env != null ? Mathf.Log(Mathf.Max(1, env.width), 2f) : 0f, 0, 0, 0));
            int localCount = SceneLights.LocalLights(cam, localPositions, localColors, localDirections, localSpots);
            cs.SetInt(ID_LocalLightCount, localCount);
            cs.SetVectorArray(ID_LocalLightPos, localPositions); cs.SetVectorArray(ID_LocalLightColor, localColors);
            cs.SetVectorArray(ID_LocalLightDir, localDirections); cs.SetVectorArray(ID_LocalLightSpot, localSpots);
        }

        void BindScene(int kernel)
        {
            cs.SetBuffer(kernel, ID_Nodes, scene.NodeBuffer);
            cs.SetBuffer(kernel, ID_Tris, scene.TriBuffer);
            cs.SetBuffer(kernel, ID_Attrs, scene.AttrBuffer);
            cs.SetBuffer(kernel, ID_Materials, scene.MaterialBuffer);
            cs.SetBuffer(kernel, ID_Instances, scene.InstanceBuffer);
            cs.SetBuffer(kernel, ID_TlasNodes, scene.TlasBuffer);
            cs.SetTexture(kernel, ID_AlbedoArray, scene.AlbedoArray);
        }

        void BindSurfaces(int kernel, bool deferred, Texture guideNormal)
        {
            cs.SetTexture(kernel, ID_GBuffer0, deferred ? (Texture)inputs.Albedo : Texture2D.blackTexture);
            cs.SetTexture(kernel, ID_GBuffer1, deferred ? (Texture)inputs.Specular : Texture2D.blackTexture);
            cs.SetTexture(kernel, ID_GBuffer2, deferred ? (Texture)inputs.Normal : Texture2D.blackTexture);
            cs.SetTexture(kernel, ID_Emission, deferred ? (Texture)inputs.Emission : Texture2D.blackTexture);
            cs.SetTexture(kernel, ID_GuideNormal, guideNormal);
        }

        void BindDepth(int kernel, bool captured)
        {
            if (captured) cs.SetTexture(kernel, ID_DepthTex, inputs.Depth);
            else cs.SetTextureFromGlobal(kernel, ID_DepthTex, ID_CameraDepthTexture);
        }

        void Allocate(int w, int h, int s)
        {
            if (output != null && w == fw && h == fh && s == scale) return;
            Release();
            fw = w; fh = h; scale = s;
            hw = Mathf.Max(1, (w + s - 1) / s);
            hh = Mathf.Max(1, (h + s - 1) / s);
            raw0 = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            raw1 = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            raw2 = RT(hw, hh, RenderTextureFormat.ARGBFloat);
            raw3 = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            accum = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            diffA = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            diffB = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            raw5 = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            dirA = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            dirB = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            reflA = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            reflB = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++)
            {
                hist0[i] = RT(hw, hh, RenderTextureFormat.ARGBHalf);
                hist1[i] = RT(hw, hh, RenderTextureFormat.ARGBHalf);
                hist2[i] = RT(hw, hh, RenderTextureFormat.RFloat);
                hist3[i] = RT(hw, hh, RenderTextureFormat.ARGBHalf);
                hist4[i] = RT(hw, hh, RenderTextureFormat.ARGBHalf);
                nrm[i] = RT(hw, hh, RenderTextureFormat.ARGBHalf);
            }
            output = RT(w, h, RenderTextureFormat.ARGBHalf);
            environmentLobes = RT(6, 1, RenderTextureFormat.ARGBHalf);
            tracePos = RT(hw, hh, RenderTextureFormat.ARGBFloat);   // full float: same positions as reconstructing them
            historyValid = false;
        }

        static RenderTexture RT(int w, int h, RenderTextureFormat f)
        {
            RenderTexture rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
            {
                enableRandomWrite = true, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                useMipMap = false, autoGenerateMips = false, hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
            return rt;
        }

        static void Kill(ref RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            Object.Destroy(rt);
            rt = null;
        }

        void Release()
        {
            Kill(ref raw0); Kill(ref raw1); Kill(ref raw2); Kill(ref raw3);
            Kill(ref raw5); Kill(ref dirA); Kill(ref dirB); Kill(ref accum); Kill(ref diffA); Kill(ref diffB); Kill(ref reflA); Kill(ref reflB); Kill(ref output);
            Kill(ref environmentLobes); Kill(ref tracePos);
            for (int i = 0; i < 2; i++) { Kill(ref hist0[i]); Kill(ref hist1[i]); Kill(ref hist2[i]); Kill(ref hist3[i]); Kill(ref hist4[i]); Kill(ref nrm[i]); }
        }

        public void Dispose()
        {
            disposed = true;
            inputs.Release();
            if (statistics != null) statistics.Release(); statistics = null;
            probes.Release(); clouds.Dispose();
            Release();
            scene.HW = null;
            if (rtx != null) rtx.Dispose(); rtx = null;
            scene.Dispose();
        }
    }
}
