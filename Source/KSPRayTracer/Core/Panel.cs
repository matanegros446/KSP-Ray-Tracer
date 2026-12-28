using System;
using System.IO;
using KSP.UI.Screens;
using UnityEngine;

namespace KSPRayTracer.Core
{
    /// <summary>The menu: the switch at the top and, below, the tabs.</summary>
    sealed class Panel
    {
        const float Width = 620f;
        const string LockId = "KSPRayTracerPanel";

        bool uiHidden, showPanel, locked;
        ApplicationLauncherButton button;
        Texture2D iconOn, iconOff;
        bool iconIsOn;
        Rect windowRect = new Rect(Screen.width - Width - 40, 90, Width, 10);
        readonly int windowId = "KSPRayTracerPanel".GetHashCode();
        string page;
        readonly System.Collections.Generic.Dictionary<string, int> tabs = new System.Collections.Generic.Dictionary<string, int>();
        Vector2 scroll;
        string message = "";
        float messageUntil;

        public void Start()
        {
            iconOn = Icon(true); iconOff = Icon(false);
            GameEvents.onGUIApplicationLauncherReady.Add(AddButton);
            GameEvents.onGUIApplicationLauncherUnreadifying.Add(OnLauncherUnreadifying);
            GameEvents.onHideUI.Add(OnHideUI);
            GameEvents.onShowUI.Add(OnShowUI);
            if (ApplicationLauncher.Ready) AddButton();
        }

        public void Destroy()
        {
            GameEvents.onGUIApplicationLauncherReady.Remove(AddButton);
            GameEvents.onGUIApplicationLauncherUnreadifying.Remove(OnLauncherUnreadifying);
            GameEvents.onHideUI.Remove(OnHideUI);
            GameEvents.onShowUI.Remove(OnShowUI);
            RemoveButton(); Unlock();
        }

        void OnLauncherUnreadifying(GameScenes scene) { RemoveButton(); Unlock(); }
        void OnHideUI() { uiHidden = true; }
        void OnShowUI() { uiHidden = false; }

        void AddButton()
        {
            if (button != null || ApplicationLauncher.Instance == null) return;
            iconIsOn = Modules.AnyOn;
            button = ApplicationLauncher.Instance.AddModApplication(() => showPanel = true, () => showPanel = false, null, null, null, null,
                ApplicationLauncher.AppScenes.ALWAYS, iconIsOn ? iconOn : iconOff);
            if (showPanel) button.SetTrue(false);
        }

        void RemoveButton()
        {
            if (button == null) return;
            if (ApplicationLauncher.Instance != null) ApplicationLauncher.Instance.RemoveModApplication(button);
            button = null;
        }

        void Unlock() { if (locked) { InputLockManager.RemoveControlLock(LockId); locked = false; } }

        public void OnGUI()
        {
            if (button != null && iconIsOn != Modules.AnyOn) { iconIsOn = !iconIsOn; button.SetTexture(iconIsOn ? iconOn : iconOff); }
            if (!showPanel || uiHidden || button == null) { Unlock(); return; }
            GUISkin previous = GUI.skin;
            GUI.skin = HighLogic.Skin;
            windowRect.width = Mathf.Min(Width, Screen.width);
            Ui.Styles(windowRect.width);
            windowRect = GUILayout.Window(windowId, windowRect, DrawWindow, BuildInfo.Label, GUILayout.Width(windowRect.width));
            windowRect.x = Mathf.Clamp(windowRect.x, 0, Mathf.Max(0, Screen.width - windowRect.width));
            windowRect.y = Mathf.Clamp(windowRect.y, 0, Mathf.Max(0, Screen.height - windowRect.height));
            GUI.skin = previous;
            // With the mouse over it, clicks are for the window and not for the building or vessel behind it
            Vector3 mouse = Input.mousePosition;
            bool over = windowRect.Contains(new Vector2(mouse.x, Screen.height - mouse.y));
            if (over && !locked) { InputLockManager.SetControlLock(ControlTypes.ALLBUTCAMERAS, LockId); locked = true; }
            else if (!over) Unlock();
        }

        void DrawWindow(int id)
        {
            var all = Modules.All;
            if (all.Count == 0) { GUILayout.Label("The ray tracer didn't start (see KSP.log)."); GUI.DragWindow(); return; }
            VisualModule module = all[0];
            page = module.Id;
            GUI.color = module.On ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.6f, 0.6f);
            if (GUILayout.Button(new GUIContent(module.Title + ": " + (module.On ? "ON" : "OFF"), "Compare against stock KSP" + (module.Key != null ? " (" + module.Key + ")" : "")), GUILayout.Height(28))) module.On = !module.On;
            GUI.color = Color.white;
            if (module.Problem != null) { GUI.color = new Color(1f, 0.75f, 0.5f); GUILayout.Label(module.Problem, Ui.Wrap); GUI.color = Color.white; }
            module.DrawTop();
            int tab = PickTab(module.Id, module.Tabs);
            // No horizontal bar: the inner column is as wide as what fits, so no text gets cut off on the right
            scroll = GUILayout.BeginScrollView(scroll, false, true, GUIStyle.none, GUI.skin.verticalScrollbar, GUILayout.Height(Mathf.Clamp(Screen.height - 470, 200, 520)));
            GUILayout.BeginVertical(GUILayout.Width(Ui.Inner));
            try { module.Draw(tab); }
            catch (ExitGUIException) { throw; }
            catch (Exception e) { Ui.Once(page + ": " + e); }
            GUILayout.EndVertical();
            GUILayout.EndScrollView();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Save settings"))
            {
                bool ok = true;
                foreach (VisualModule m in all) try { ok &= m.Save(); } catch (Exception e) { ok = false; Log.Error("While saving " + m.Title + ": " + e); }
                Say(ok ? "Saved." : "Not everything could be saved (see KSP.log).");
            }
            if (GUILayout.Button("Close")) { showPanel = false; if (button != null) button.SetFalse(false); }
            GUILayout.EndHorizontal();
            // Fixed height: the explanation of what is under the mouse changes length and the window must not jump
            string hint = GUI.tooltip;
            if (Ui.Message != null) { Say(Ui.Message); Ui.Message = null; }
            GUILayout.Label(Time.realtimeSinceStartup < messageUntil ? message : !string.IsNullOrEmpty(hint) ? hint : "The ON/OFF switch saves itself; everything else, with Save settings.", Ui.Wrap, GUILayout.Height(40));
            GUI.DragWindow();
        }

        int PickTab(string id, string[] names)
        {
            int tab; tabs.TryGetValue(id, out tab);
            tab = Mathf.Clamp(tab, 0, names.Length - 1);
            if (names.Length < 2) return tab;
            int picked = GUILayout.SelectionGrid(tab, names, names.Length > 6 ? 4 : names.Length);
            if (picked != tab) { tabs[id] = tab = picked; scroll = Vector2.zero; }
            return tab;
        }
        void Say(string text) { message = text; messageUntil = Time.realtimeSinceStartup + 5f; }

        /// <summary>Three bands with a sun on top.</summary>
        static Texture2D Icon(bool on)
        {
            const int size = 38;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            Color[] bands = { new Color(0.62f, 0.66f, 0.70f), new Color(1f, 0.78f, 0.25f), new Color(0.95f, 0.42f, 0.62f) };
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
            {
                float dx = x - 18.5f, dy = y - 18.5f, r = Mathf.Sqrt(dx * dx + dy * dy);
                Color c = bands[Mathf.Clamp(y * 3 / size, 0, 2)];
                if (!on) { float g = c.grayscale * 0.6f; c = new Color(g, g, g); }
                float sun = Mathf.Clamp01(7.5f - r);
                c = Color.Lerp(c, on ? Color.white : new Color(0.65f, 0.65f, 0.65f), sun);
                c.a = Mathf.Clamp01(17.5f - r);
                pixels[y * size + x] = c;
            }
            tex.SetPixels(pixels); tex.Apply(); return tex;
        }
    }

    /// <summary>The menu's controls, so everything looks the same.</summary>
    public static class Ui
    {
        public static GUIStyle Wrap { get; private set; }
        public static GUIStyle Title { get; private set; }
        /// <summary>Message for the menu's bottom line.</summary>
        public static string Message;
        static readonly System.Collections.Generic.HashSet<string> said = new System.Collections.Generic.HashSet<string>();
        internal static void Once(string error) { if (said.Count < 50 && said.Add(error)) Log.Error("Menu, " + error); }

        /// <summary>Width of the column of controls.</summary>
        public static float Inner { get; private set; }

        internal static void Styles(float window)
        {
            GUIStyle bar = GUI.skin.verticalScrollbar;
            Inner = window - GUI.skin.window.padding.horizontal - GUI.skin.scrollView.padding.horizontal - GUI.skin.scrollView.margin.horizontal
                - Mathf.Max(bar.fixedWidth, 16f) - bar.margin.horizontal - 14f;
            if (Wrap != null) return;
            Wrap = new GUIStyle(GUI.skin.label) { wordWrap = true };
            Title = new GUIStyle(GUI.skin.label) { wordWrap = true, fontStyle = FontStyle.Bold };
            Title.normal.textColor = new Color(1f, 0.82f, 0.4f);
        }

        public static void Heading(string text) { GUILayout.Label(text, Title); }
        public static void Note(string text) { GUILayout.Label(text, Wrap); }

        public static bool Slider(string label, ref float value, float min, float max, string format, string hint = null)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(new GUIContent(label, hint ?? ""), GUILayout.Width(230));
            float v = GUILayout.HorizontalSlider(value, min, max, GUILayout.ExpandWidth(true));
            GUILayout.Label(v.ToString(format, System.Globalization.CultureInfo.InvariantCulture), GUILayout.Width(48));
            GUILayout.EndHorizontal();
            if (Mathf.Approximately(v, value)) return false;
            value = v; return true;
        }

        public static bool IntSlider(string label, ref int value, int min, int max, string hint = null)
        {
            float v = value;
            if (!Slider(label, ref v, min, max, "0", hint)) return false;
            int rounded = Mathf.RoundToInt(v);
            if (rounded == value) return false;
            value = rounded; return true;
        }

        public static bool Toggle(string label, ref bool value, string hint = null)
        {
            bool v = GUILayout.Toggle(value, new GUIContent(" " + label, hint ?? ""));
            if (v == value) return false;
            value = v; return true;
        }

        public static void Check(string label, bool ok, string problem)
        {
            GUI.color = ok ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.75f, 0.5f);
            GUILayout.Label((ok ? "[OK] " : "[--] ") + label + (ok ? "" : ": " + problem), Wrap);
            GUI.color = Color.white;
        }
    }
}
