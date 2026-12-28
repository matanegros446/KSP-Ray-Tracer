// From Natural Light 0.15.0 by Ishiaki, licensed CC BY 4.0: https://github.com/IshiakiZ/ksp-natural-light
// Changed for KSPRayTracer: namespaces, settings and start-up (see NaturalLight/Loader.cs); only the windows' light is kept from Floodlights.cs.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace KSPRayTracer.NaturalLight
{
    /// <summary>
    /// (KSPRayTracer) The part of Natural Light's Floodlights.cs that lights the ground in front of the lit windows of the space
    /// centre's buildings. The launch sites' floodlights are left out.
    /// </summary>
    public sealed class WindowLight : MonoBehaviour
    {
        /// <summary>A building of the space centre whose windows are lit, and the light they throw on the ground round it.</summary>
        sealed class Building
        {
            public string Name;
            public Transform At;
            public readonly List<Material> Lit = new List<Material>();      // its materials that glow by night
            public readonly List<KeyValuePair<Renderer, int>> Glass = new List<KeyValuePair<Renderer, int>>();  // what is drawn with them, and as which of its materials
            public Bounds Glowing;                                          // what is drawn with them
            public GameObject Rig;
            public readonly List<Light> Lamps = new List<Light>();
            public MeshRenderer Pools;                                      // the light of its windows, laid on the ground in front of them
            public TimeOfDayAnimation Clock;                                // the game's own switch for its windows
            public int Patches;
            public bool Found;                                              // (the windows were found on the building itself, not guessed at)
            public float On;
        }

        readonly List<Building> buildings = new List<Building>();
        float nextLook = 2f;
        int looks;
        static Material glow;
        static Mesh card;
        public static string Report = "";

        void Awake() { Daylight.Setup(); }

        void OnDestroy()
        {
            foreach (Building b in buildings) if (b.Rig != null) Destroy(b.Rig);
            buildings.Clear();
            Report = "";
        }

        /// <summary>The buildings with lit windows: found once the scene has settled, and looked for again a few times in case it had not.</summary>
        void Look()
        {
            PSystemSetup setup = PSystemSetup.Instance;
            if (setup == null) return;
            // The buildings with windows: whatever of the space centre is drawn with a material that glows.
            try
            {
                if (setup.SpaceCenterFacilities != null)
                    foreach (PSystemSetup.SpaceCenterFacility f in setup.SpaceCenterFacilities)
                    {
                        if (f == null || f.facilityTransform == null || buildings.Exists(b => b.At == f.facilityTransform)) continue;
                        var one = new Building { Name = f.name, At = f.facilityTransform };
                        bool any = false;
                        foreach (Renderer r in f.facilityTransform.GetComponentsInChildren<Renderer>(false))
                        {
                            if (r == null || !r.enabled || r is ParticleSystemRenderer) continue;
                            Material[] ms = r.sharedMaterials;
                            for (int i = 0; i < ms.Length; i++)
                            {
                                Material m = ms[i];
                                if (m == null || m.shader == null || !m.shader.name.Contains("Emissive") || !m.HasProperty("_EmissiveColor")) continue;
                                // (the runway's and the pad's own lamps are drawn the same way, and are not windows)
                                Texture where = m.HasProperty("_Emissive") ? m.GetTexture("_Emissive") : null;
                                if (where != null && where.name.Contains("runway")) continue;
                                if (!one.Lit.Contains(m)) one.Lit.Add(m);
                                one.Glass.Add(new KeyValuePair<Renderer, int>(r, i));
                                if (!any) { one.Glowing = r.bounds; any = true; } else one.Glowing.Encapsulate(r.bounds);
                            }
                        }
                        one.Clock = ClockOf(f.facilityTransform);
                        if (any && f.name != "Runway" && f.name != "LaunchPad") buildings.Add(one);
                    }
            }
            catch (Exception) { }
        }

        internal static Material Glow()
        {
            if (glow != null) return glow;
            Shader shader = Shader.Find("KSP/Particles/Additive") ?? Shader.Find("Legacy Shaders/Particles/Additive") ?? Shader.Find("Particles/Additive");
            if (shader == null) return null;
            // A lamp seen from in front: a white-hot middle and a soft glare round it.
            const int N = 64;
            var dot = new Texture2D(N, N, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            var dots = new Color32[N * N];
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    float dx = (x + 0.5f) / N * 2f - 1f, dy = (y + 0.5f) / N * 2f - 1f, r = Mathf.Sqrt(dx * dx + dy * dy);
                    float middle = Mathf.Clamp01(1f - r / 0.16f), glare = Mathf.Pow(Mathf.Clamp01(1f - r), 3f) * 0.4f;
                    // (and a faint streak each way, as a bright lamp has to the eye)
                    float streak = Mathf.Clamp01(1f - r) * 0.35f * (Mathf.Exp(-dy * dy * 900f) + 0.5f * Mathf.Exp(-dx * dx * 900f));
                    byte v = (byte)Mathf.RoundToInt(255f * Mathf.Clamp01(middle * middle * 1.5f + glare + streak));
                    dots[x + y * N] = new Color32(v, v, v, v);
                }
            dot.SetPixels32(dots); dot.Apply(true, true);
            glow = new Material(shader) { mainTexture = dot };
            return glow;
        }

        internal static Mesh Card()
        {
            if (card != null) return card;
            card = new Mesh
            {
                vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f) },
                uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) },
                triangles = new[] { 0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3 }
            };
            card.RecalculateBounds();
            return card;
        }

        static readonly MaterialPropertyBlock block = new MaterialPropertyBlock();

        void LateUpdate()
        {
            // ---- the windows of the buildings
            int glowing = 0;
            bool spill = Daylight.Near && Daylight.Body != null && Daylight.On && Daylight.Windows != null && Daylight.Windows && !MapView.MapIsEnabled;
            Vector3 here = Daylight.Here;
            if (spill && looks < 6 && Time.timeSinceLevelLoad > nextLook)
            {
                nextLook = Time.timeSinceLevelLoad + 5f; looks++;
                Look();
            }
            float bright = Daylight.WindowLight != null ? (float)Daylight.WindowLight : 1f;
            // (where the game's own switch for the windows cannot be found: by the sun, as the floodlights go)
            float dusk = Mathf.InverseLerp(0.03f, -0.02f, Daylight.SunUp);
            foreach (Building b in buildings)
            {
                if (b.At == null) { if (b.Rig != null) Destroy(b.Rig); b.Rig = null; continue; }
                // How brightly its windows are lit just now. The game lights them at dusk and puts them out at dawn, not in their
                // materials (whose colour never changes: reading that, as this did until 0.8.0, had the window light on by day too)
                // but by its time-of-day animation, which hands each window a colour whose alpha is how far it is lit.
                bool near = spill && (b.At.position - here).sqrMagnitude < 6000f * 6000f;
                float want = near ? (b.Clock != null ? Mathf.Clamp01(b.Clock.emissiveColor.a) : dusk) : 0f;
                b.On = near ? Mathf.MoveTowards(b.On, want, Mathf.Min(Time.unscaledDeltaTime, 0.1f) * 0.6f) : 0f;
                if (b.On <= 0.01f)
                {
                    if (b.Rig != null && !near) { Destroy(b.Rig); b.Rig = null; b.Lamps.Clear(); b.Pools = null; }
                    else
                    {
                        foreach (Light l in b.Lamps) if (l != null) l.enabled = false;
                        if (b.Pools != null) b.Pools.enabled = false;
                    }
                    continue;
                }
                if (b.Rig == null) Spill(b, Daylight.Body);
                glowing++;
                foreach (Light l in b.Lamps)
                {
                    if (l == null) continue;
                    l.enabled = true;
                    l.color = WindowLamp;
                    l.intensity = 0.8f * bright * b.On;
                }
                if (b.Pools != null)
                {
                    b.Pools.enabled = true;
                    float k = WindowPool * bright * b.On;
                    block.Clear();
                    block.SetColor("_TintColor", new Color(WindowLamp.r * k, WindowLamp.g * k, WindowLamp.b * k, 0.5f));
                    b.Pools.SetPropertyBlock(block);
                }
            }
            Report = glowing > 0 ? "Windows lit in " + glowing + (glowing == 1 ? " building." : " buildings.") : "";
        }

        /// <summary>The warm white of lit rooms as it falls on the pavement outside them.</summary>
        static readonly Color WindowLamp = new Color(1f, 0.86f, 0.66f);
        const float WindowPool = 0.34f;

        /// <summary>The game's own switch for a place's glowing things: the time-of-day animation on it or on something it is part of.</summary>
        static TimeOfDayAnimation ClockOf(Transform at)
        {
            for (Transform t = at; t != null; t = t.parent)
            {
                TimeOfDayAnimation a = t.GetComponent<TimeOfDayAnimation>();
                if (a != null) return a;
            }
            return null;
        }

        /// <summary>A stretch of a building's wall with lit windows in it, all facing one way: where its foot is, which way it faces and runs, how wide and how high its windows are, how much of it is glass.</summary>
        struct Patch
        {
            public Vector3 Foot, Facing, Along;     // the middle of the wall's foot (world), out from the wall, along it
            public float Half, Height, Glass;       // half the width of its windows, how high their middle is above the ground, square metres lit
        }

        /// <summary>
        /// The light a building's lit windows throw on the ground in front of them.
        ///
        /// Where the windows are is found on the building itself: its meshes, looked up in the pictures that say where they glow
        /// (GlowMap). The glowing bits are sorted by the way they face, then by how far out their wall stands, then along the wall,
        /// into stretches of lit wall; and in front of each stretch light is laid on the ground (Pools): as wide as its windows and a
        /// little wider, brightest a step out from the wall's foot and fading outward, the further the higher the windows are, and
        /// the brighter the more of the wall is glass. The building's own wall is not lit (a window does not light the wall it is
        /// in), and a stretch whose windows face a wall close in front of them throws nothing.
        ///
        /// A few lamps of the cheap kind stand in front of the brightest stretches, for what is standing there: a craft, a kerbal,
        /// a truck. Not for the ground and the walls, which are a few great flat pieces that such a lamp only smears.
        ///
        /// (Where the building's meshes cannot be read, the walls are found as they were before 0.8.0, by rays cast in at the
        /// building from all round, and each wall met is taken to have windows.)
        /// </summary>
        void Spill(Building b, CelestialBody body)
        {
            b.Rig = new GameObject("Natural Light window light at " + b.Name);
            b.Rig.transform.SetParent(b.At, false);
            b.Lamps.Clear();
            Vector3 middle = b.Glowing.center;
            Vector3 up = (middle - (Vector3)body.position).normalized;
            Vector3 north = Vector3.ProjectOnPlane((Vector3)body.transform.up, up).normalized, east = Vector3.Cross(up, north);
            float began = Time.realtimeSinceStartup;
            var patches = new List<Patch>();
            var bits = new List<GlowMap.Bit>();
            foreach (KeyValuePair<Renderer, int> g in b.Glass) if (g.Key != null) GlowMap.Find(g.Key, g.Value, 64, bits);
            if (bits.Count > 0) Facades(bits, middle, up, north, east, patches);
            b.Found = patches.Count > 0;
            if (patches.Count == 0) Guess(b, middle, up, north, east, patches);
            b.Patches = patches.Count;
            // ---- the light on the ground
            Matrix4x4 toLocal = b.Rig.transform.worldToLocalMatrix;
            var corners = new List<Vector3>(); var uvs = new List<Vector2>(); var colours = new List<Color>(); var triangles = new List<int>();
            foreach (Patch p in patches)
            {
                // (light from higher windows falls further out, and is spread thinner)
                float reach = Mathf.Clamp(5f + 0.55f * p.Height, 6f, 24f);
                float margin = Mathf.Clamp(0.25f * reach, 1.5f, 4f);
                float width = 2f * (p.Half + margin);
                float strength = Mathf.Clamp(0.3f + p.Glass / width / 1.6f, 0.3f, 1.2f) / (1f + Mathf.Max(0f, p.Height - 6f) / 22f);
                Vector3 side = p.Along * (p.Half + margin), outward = p.Facing * reach;
                float level = Vector3.Dot(p.Foot, up);
                int cells = Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(width, reach) / 5f), 2, 12);
                Pools.Lay(p.Foot - side, p.Foot + side, p.Foot + side + outward, p.Foot - side + outward, up, cells, toLocal, level, corners, uvs, colours, triangles, strength);
            }
            Material spill = Pools.Spill();
            if (spill != null && corners.Count > 0) b.Pools = Pools.Show("Natural Light window light", b.Rig.transform, Pools.Make("Natural Light window light", corners, uvs, colours, triangles), spill);
            // ---- and lamps for what stands in it, in front of the brightest stretches
            patches.Sort((p, q) => q.Glass.CompareTo(p.Glass));
            for (int k = 0; k < patches.Count && k < 4; k++)
            {
                Patch p = patches[k];
                var holder = new GameObject("window light " + k);
                holder.transform.SetParent(b.Rig.transform, true);
                holder.transform.position = p.Foot + p.Facing * Mathf.Clamp(3f + 0.25f * p.Height, 3f, 8f) + up * 3f;
                Light lamp = holder.AddComponent<Light>();
                lamp.type = LightType.Point;
                lamp.shadows = LightShadows.None;
                lamp.renderMode = LightRenderMode.ForceVertex;
                lamp.cullingMask = Daylight.Lit & ~(1 << 15);
                lamp.range = 26f;
                lamp.intensity = 0f;
                lamp.enabled = false;
                b.Lamps.Add(lamp);
            }
            Keystone.Kit.Log("Natural Light", "the windows of " + b.Name + ": " + patches.Count + " lit stretches of wall " + (b.Found ? "found from " + bits.Count + " glowing bits" : "guessed at by rays") + ", in " + Mathf.RoundToInt(1000f * (Time.realtimeSinceStartup - began)) + " ms");
        }

        /// <summary>The glowing bits of a building sorted into stretches of lit wall: by the way they face, then how far out their wall stands, then along it.</summary>
        static void Facades(List<GlowMap.Bit> bits, Vector3 middle, Vector3 up, Vector3 north, Vector3 east, List<Patch> into)
        {
            const int Ways = 16;
            var byWay = new List<GlowMap.Bit>[Ways];
            foreach (GlowMap.Bit bit in bits)
            {
                Vector3 level = Vector3.ProjectOnPlane(bit.Facing, up);
                // (only glass in a wall, within thirty degrees of upright: glass in a roof, the spaceplane hangar's great curved one among
                // them, lights the sky; and glass facing down lights the room inside)
                if (level.sqrMagnitude < 0.75f) continue;
                level.Normalize();
                float angle = Mathf.Atan2(Vector3.Dot(level, east), Vector3.Dot(level, north));
                int way = ((Mathf.RoundToInt(angle / (2f * Mathf.PI / Ways)) % Ways) + Ways) % Ways;
                if (byWay[way] == null) byWay[way] = new List<GlowMap.Bit>();
                byWay[way].Add(bit);
            }
            for (int w = 0; w < Ways; w++)
            {
                List<GlowMap.Bit> list = byWay[w];
                if (list == null) continue;
                Vector3 facing = Vector3.zero;
                foreach (GlowMap.Bit bit in list) facing += Vector3.ProjectOnPlane(bit.Facing, up).normalized * bit.Area;
                if (facing.sqrMagnitude < 1e-10f) continue;
                facing.Normalize();
                Vector3 along = Vector3.Cross(up, facing);
                // (walls facing the same way at different depths, a building's wings: apart where the depths part by three metres)
                list.Sort((p, q) => Vector3.Dot(p.At - middle, facing).CompareTo(Vector3.Dot(q.At - middle, facing)));
                int first = 0;
                for (int i = 1; i <= list.Count; i++)
                {
                    if (i < list.Count && Vector3.Dot(list[i].At - list[i - 1].At, facing) < 3f) continue;
                    // (and along the wall, apart where the windows part by more than ten metres: closer than that, their light runs together)
                    List<GlowMap.Bit> wall = list.GetRange(first, i - first);
                    wall.Sort((p, q) => Vector3.Dot(p.At - middle, along).CompareTo(Vector3.Dot(q.At - middle, along)));
                    int from = 0;
                    for (int j = 1; j <= wall.Count; j++)
                    {
                        if (j < wall.Count && Vector3.Dot(wall[j].At - wall[j - 1].At, along) < 10f) continue;
                        Stretch(wall, from, j, up, facing, along, into);
                        from = j;
                    }
                    first = i;
                }
            }
        }

        /// <summary>One stretch of lit wall from its glowing bits: where its foot is on the ground in front of it, and whether it faces out into the open.</summary>
        static void Stretch(List<GlowMap.Bit> wall, int from, int to, Vector3 up, Vector3 facing, Vector3 along, List<Patch> into)
        {
            float glass = 0f, a0 = float.MaxValue, a1 = float.MinValue, depth = 0f, low = float.MaxValue;
            Vector3 centre = Vector3.zero, origin = wall[from].At;
            for (int i = from; i < to; i++)
            {
                GlowMap.Bit bit = wall[i];
                glass += bit.Area;
                centre += bit.At * bit.Area;
                depth += Vector3.Dot(bit.At - origin, facing) * bit.Area;
                float s = Vector3.Dot(bit.At - origin, along);
                a0 = Mathf.Min(a0, s); a1 = Mathf.Max(a1, s);
                low = Mathf.Min(low, Vector3.Dot(bit.At, up));
            }
            // (less than this is a lit sign or a lamp, not windows)
            if (glass < 2f) return;
            centre /= glass; depth /= glass;
            // (facing out into the open, and not at a wall close in front of it)
            if (Physics.Raycast(centre + facing * 0.3f, facing, 2.5f, 1 << 15, QueryTriggerInteraction.Ignore)) return;
            // The foot of the wall: under the middle of the windows, a little out from the wall, on whatever ground is there (not on the
            // roof of a lower part of the building in front of it: the ground must be below the lowest window).
            Vector3 foot = origin + along * ((a0 + a1) * 0.5f) + facing * (depth + 0.4f);
            float wallUp = Vector3.Dot(foot, up);
            foot += up * (low - wallUp);
            if (!Physics.Raycast(foot + up * 0.5f, -up, out RaycastHit ground, 120f, 1 << 15, QueryTriggerInteraction.Ignore)) return;
            foot = ground.point;
            float height = Vector3.Dot(centre, up) - Vector3.Dot(foot, up);
            if (height < -0.5f) return;
            into.Add(new Patch { Foot = foot, Facing = facing, Along = along, Half = Mathf.Max(1.5f, (a1 - a0) * 0.5f + 1f), Height = Mathf.Max(0.5f, height), Glass = glass });
        }

        /// <summary>
        /// Where a building's meshes cannot be read: its walls found by casting rays in at it from all round, level with the ground
        /// floor, and each wall met taken to have windows along twenty metres of it. (So an L-shaped building has light along its
        /// own outline and none in the crook, and none falls over a ramp or into a pit.)
        /// </summary>
        static void Guess(Building b, Vector3 middle, Vector3 up, Vector3 north, Vector3 east, List<Patch> into)
        {
            // (how far out to start from: beyond the building's furthest corner)
            float out2 = new Vector2(Vector3.Dot(b.Glowing.extents, new Vector3(Mathf.Abs(east.x), Mathf.Abs(east.y), Mathf.Abs(east.z))), Vector3.Dot(b.Glowing.extents, new Vector3(Mathf.Abs(north.x), Mathf.Abs(north.y), Mathf.Abs(north.z)))).magnitude + 15f;
            int tries = Mathf.Clamp(Mathf.RoundToInt(2f * Mathf.PI * out2 / 40f), 6, 20);
            for (int k = 0; k < tries && into.Count < 12; k++)
            {
                float turn = (k + 0.5f) / tries * 2f * Mathf.PI;
                Vector3 from = middle + (north * Mathf.Cos(turn) + east * Mathf.Sin(turn)) * out2;
                // the ground out there, then in towards the building a little above it
                if (!Physics.Raycast(from + up * 150f, -up, out RaycastHit floor, 400f, 1 << 15, QueryTriggerInteraction.Ignore)) continue;
                Vector3 start = floor.point + up * 4f, inward = Vector3.ProjectOnPlane(middle - start, up).normalized;
                if (!Physics.Raycast(start, inward, out RaycastHit wall, out2 * 1.2f, 1 << 15, QueryTriggerInteraction.Ignore)) continue;
                // (a wall, not a slope of the ground: it has to stand up)
                if (Mathf.Abs(Vector3.Dot(wall.normal, up)) > 0.5f) continue;
                Vector3 facing = Vector3.ProjectOnPlane(wall.normal, up).normalized;
                Vector3 foot = wall.point + facing * 0.4f;
                if (Physics.Raycast(foot + up * 2f, -up, out RaycastHit under, 60f, 1 << 15, QueryTriggerInteraction.Ignore)) foot = under.point;
                into.Add(new Patch { Foot = foot, Facing = facing, Along = Vector3.Cross(up, facing), Half = 10f, Height = 3f, Glass = 12f });
            }
        }
    }
}
