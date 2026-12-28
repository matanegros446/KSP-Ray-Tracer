using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    
    /// </summary>
    [KSPAddon(KSPAddon.Startup.AllGameScenes, false)]
    public sealed class PlanetEditor : MonoBehaviour
    {
        const string LockId = "KSPRayTracerPlanetEditor";
        static readonly string[] LayerNames = { "Low", "Mid", "High", "Slope" };
        static readonly string[] LayerHints = { "Lowlands (on Minmus, the flats)", "Midlands", "Highlands", "Slopes" };
        static bool open;
        static Rect window = new Rect(60, 120, 430, 10);
        static int layer, what, cloud;
        static string chosen;            // null: the planet you are at
        
        internal static int Blink { get; private set; }
        internal static string BlinkPlanet { get; private set; }
        static string blinkCloud;
        
        internal static bool Blinks(EveClouds.Layer l) { return blinkCloud != null && blinkCloud == l.Name && Mathf.Repeat(Time.realtimeSinceStartup, 1f) < 0.5f; }

        bool pickPlanet, locked, blinking;
        Vector2 scroll;
        string message = ""; float messageUntil;
        
        Vector3 tint = Vector3.one; float strength; PlanetSurface tintOf; int tintLayer = -1;

        static PlanetEditor() { Blink = -1; }

        void Update()
        {
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            if (shift && !alt && Input.GetKeyDown(Settings.PlanetEditorKey)) open = !open;
            if (!open) Close();
        }

        void Close() { Blink = -1; blinkCloud = null; blinking = false; Unlock(); }
        void Unlock() { if (locked) { InputLockManager.RemoveControlLock(LockId); locked = false; } }
        void OnDestroy() { Close(); }

        void OnGUI()
        {
            if (!open) return;
            GUISkin before = GUI.skin;
            GUI.skin = HighLogic.Skin;
            window = GUILayout.Window(LockId.GetHashCode(), window, Draw, "Planet and cloud materials (Shift+" + Settings.PlanetEditorKey + ")", GUILayout.Width(430));
            window.x = Mathf.Clamp(window.x, 0, Mathf.Max(0, Screen.width - window.width));
            window.y = Mathf.Clamp(window.y, 0, Mathf.Max(0, Screen.height - window.height));
            GUI.skin = before;
            Vector3 mouse = Input.mousePosition;
            bool over = window.Contains(new Vector2(mouse.x, Screen.height - mouse.y));
            if (over && !locked) { InputLockManager.SetControlLock(ControlTypes.ALLBUTCAMERAS, LockId); locked = true; }
            else if (!over) Unlock();
        }

        static CelestialBody Here { get { return FlightGlobals.fetch != null ? FlightGlobals.currentMainBody : null; } }

        CelestialBody Body()
        {
            if (chosen != null && FlightGlobals.Bodies != null)
                foreach (CelestialBody b in FlightGlobals.Bodies) if (b.bodyName == chosen) return b;
            return Here;
        }

        void Draw(int id)
        {
            what = GUILayout.SelectionGrid(what, new[] { "Ground", "Clouds" }, 2);
            if (what == 1) { Blink = -1; blinking = false; DrawClouds(); GUI.DragWindow(); return; }
            blinkCloud = null;
            CelestialBody body = Body();
            if (!Settings.Enabled || !Settings.PlanetSurfaces) GUILayout.Label("Turn on the Ray Tracing module and \"Each planet's own ground material\" to see the changes.");
            if (body == null) { GUILayout.Label("Load a game to choose a planet."); GUI.DragWindow(); return; }
            
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Planet: " + body.bodyName + (body == Here ? " (here)" : "") + (PlanetSurface.For(body).Edited ? " *" : ""))) pickPlanet = !pickPlanet;
            if (body != Here && GUILayout.Button("Go to this one", GUILayout.Width(110))) { chosen = null; pickPlanet = false; }
            GUILayout.EndHorizontal();
            if (pickPlanet)
            {
                scroll = GUILayout.BeginScrollView(scroll, GUILayout.Height(190));
                foreach (CelestialBody b in FlightGlobals.Bodies)
                {
                    if (b.pqsController == null) continue;   // stars and gas planets: they have no ground
                    if (GUILayout.Button(b.bodyName + (PlanetSurface.For(b).Edited ? " *" : ""))) { chosen = b.bodyName; pickPlanet = false; }
                }
                GUILayout.EndScrollView();
            }
            if (body.pqsController == null) { GUILayout.Label("This body has no ground."); GUI.DragWindow(); return; }
            
            PlanetSurface s = PlanetSurface.For(body);
            layer = GUILayout.SelectionGrid(layer, LayerNames, 4);
            string under = body == Here ? s.Under(FlightGlobals.ActiveVessel, LayerNames) : null;
            GUILayout.Label(LayerHints[layer] + (under != null ? ". Under the craft: " + under : "."));
            blinking = GUILayout.Toggle(blinking, " Blink this terrain to see where it is");
            Blink = blinking ? layer : -1; BlinkPlanet = body.bodyName;

            Vector4 g = s.Ground[layer];
            bool changed = Bar("Smoothness", ref g.w, 0f, 1f, "0.00");
            GUILayout.Label("<size=11>0 dust · 0.3 rock · 0.6 worn ice · 0.9 polished ice · 1 mirror</size>");
            float f0 = g.x;
            if (Bar("Reflectance", ref f0, 0f, 1f, "0.000", 3f)) { changed = true; g.x = g.y = g.z = f0; }
            GUILayout.Label("<size=11>0.02 ice and water · 0.04 rock · 0.06 glass · above 0.5 metal</size>");
            if (changed) { s.Ground[layer] = g; s.Edited = true; }
            
            if (tintOf != s || tintLayer != layer)
            {
                tintOf = s; tintLayer = layer;
                Vector4 l = s.Light[layer]; strength = Mathf.Max(l.x, Mathf.Max(l.y, l.z));
                tint = strength > 0f ? new Vector3(l.x, l.y, l.z) / strength : Vector3.one;
            }
            bool lit = Bar("Own light", ref strength, 0f, 20f, "0.00", 3f);
            if (strength > 0f)
            {
                lit |= Bar("   Red", ref tint.x, 0f, 1f, "0.00"); lit |= Bar("   Green", ref tint.y, 0f, 1f, "0.00"); lit |= Bar("   Blue", ref tint.z, 0f, 1f, "0.00");
            }
            if (lit) { s.Light[layer] = new Vector4(tint.x, tint.y, tint.z, 0f) * strength; s.Edited = true; }
            
            GUILayout.Label("<b>All of " + body.bodyName + "</b>");
            if (Bar("Parallax texture", ref s.Slope.w, 0f, 1f, "0.00")) s.Edited = true;
            
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Export and copy")) Export();
            if (GUILayout.Button("Restore " + body.bodyName)) { PlanetSurface.Restore(body.bodyName); Rewrite(); tintOf = null; Say(body.bodyName + " is back to Planets.cfg."); }
            if (GUILayout.Button("Close", GUILayout.Width(80))) open = false;
            GUILayout.EndHorizontal();
            GUILayout.Label(Time.realtimeSinceStartup < messageUntil ? message : "* = changed. Export saves and copies every changed planet.", GUILayout.Height(40));
            GUI.DragWindow();
        }

        Vector3 cloudTint = Vector3.one; float cloudStrength; CloudMaterial cloudOf;
        
        void DrawClouds()
        {
            if (!EveClouds.Installed) { GUILayout.Label("EVE's volumetric clouds (Blackrack) were not found."); return; }
            if (!Settings.Enabled || !Settings.GIClouds || Settings.Mode == Settings.ModeLite) GUILayout.Label("Choose Ultra mode to see the changes.");
            EveClouds.Read();
            List<EveClouds.Layer> all = EveClouds.Layers;
            if (all.Count == 0) { GUILayout.Label("There are no volumetric cloud layers here."); return; }
            cloud = Mathf.Clamp(cloud, 0, all.Count - 1);
            var names = new string[all.Count];
            for (int i = 0; i < names.Length; i++) names[i] = all[i].Name + (all[i].Material.Edited ? " *" : "") + (!all[i].Visible || all[i].Seen == 0 ? " (not here)" : "");
            scroll = GUILayout.BeginScrollView(scroll, GUILayout.Height(150));
            cloud = GUILayout.SelectionGrid(cloud, names, 1);
            GUILayout.EndScrollView();
            EveClouds.Layer l = all[cloud]; CloudMaterial m = l.Material;
            bool blink = GUILayout.Toggle(blinkCloud != null, " Blink this layer (it shows in reflections and in the light)");
            blinkCloud = blink ? l.Name : null;

            bool changed = Bar("Reflectance", ref m.Reflect, 0f, 1f, "0.00");
            GUILayout.Label("<size=11>How much light comes back: 0.95 water cloud · 0.6 dust · 0 reflects nothing (aurora)</size>");
            changed |= Bar("Glow against the Sun", ref m.Shine, 0f, 1f, "0.00");
            changed |= Bar("Density ×", ref m.Density, 0f, 4f, "0.00", 2f);
            if (cloudOf != m)
            {
                cloudOf = m; cloudStrength = Mathf.Max(m.Light.x, Mathf.Max(m.Light.y, m.Light.z));
                cloudTint = cloudStrength > 0f ? new Vector3(m.Light.x, m.Light.y, m.Light.z) / cloudStrength : Vector3.one;
            }
            bool lit = Bar("Own light", ref cloudStrength, 0f, 20f, "0.00", 3f);
            if (cloudStrength > 0f) { lit |= Bar("   Red", ref cloudTint.x, 0f, 1f, "0.00"); lit |= Bar("   Green", ref cloudTint.y, 0f, 1f, "0.00"); lit |= Bar("   Blue", ref cloudTint.z, 0f, 1f, "0.00"); }
            if (lit) m.Light = new Vector4(cloudTint.x, cloudTint.y, cloudTint.z, 0f) * cloudStrength;
            if (changed || lit) m.Edited = true;

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Export and copy")) Export();
            if (GUILayout.Button("Restore layer")) { CloudMaterial.Restore(m, l.Glow ? l.Chroma : Color.clear); Rewrite(); cloudOf = null; Say(l.Name + " is back to Clouds.cfg."); }
            if (GUILayout.Button("Close", GUILayout.Width(80))) open = false;
            GUILayout.EndHorizontal();
            GUILayout.Label(Time.realtimeSinceStartup < messageUntil ? message : "* = changed. Export saves and copies everything changed, ground and clouds. The clouds you see on screen are still drawn by EVE.", GUILayout.Height(54));
        }
        
        static void Rewrite()
        {
            try { if (File.Exists(PlanetSurface.EditedPath)) File.WriteAllText(PlanetSurface.EditedPath, PlanetSurface.ExportEdited()); }
            catch (System.Exception e) { Log.Warn("Could not update PlanetsEdited.cfg: " + e.Message); }
        }

        void Say(string text) { message = text; messageUntil = Time.realtimeSinceStartup + 8f; }

        void Export()
        {
            string text = PlanetSurface.ExportEdited();
            if (text == "") { Say("Nothing to export."); return; }
            GUIUtility.systemCopyBuffer = text;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PlanetSurface.EditedPath));
                File.WriteAllText(PlanetSurface.EditedPath, text);
                Log.Info("Planet and cloud materials exported to " + PlanetSurface.EditedPath);
                Say("Copied to the clipboard and saved to GameData\\KSPRayTracer\\PluginData\\PlanetsEdited.cfg.");
            }
            catch (System.Exception e) { Log.Error("Could not save PlanetsEdited.cfg: " + e.Message); Say("Copied to the clipboard, but the file could not be saved (see KSP.log)."); }
        }
        
        static bool Bar(string label, ref float value, float min, float max, string format, float curve = 1f)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(150));
            float t = Mathf.Pow(Mathf.InverseLerp(min, max, value), 1f / curve);
            float u = GUILayout.HorizontalSlider(t, 0f, 1f, GUILayout.ExpandWidth(true));
            bool moved = Mathf.Abs(u - t) > 1e-5f;
            if (moved) value = Mathf.Lerp(min, max, Mathf.Pow(u, curve));
            GUILayout.Label(value.ToString(format, CultureInfo.InvariantCulture), GUILayout.Width(50));
            GUILayout.EndHorizontal();
            return moved;
        }
    }
}
