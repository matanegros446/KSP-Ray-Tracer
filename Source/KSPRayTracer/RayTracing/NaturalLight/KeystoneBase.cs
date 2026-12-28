// The settings side of Keystone 0.13.2 by Ishiaki (CC BY 4.0, https://github.com/IshiakiZ/ksp-keystone), rewritten small for
// KSPRayTracer: the same calls Natural Light makes, with KSPRayTracer's own panel in place of Keystone's window.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace KSPRayTracer.NaturalLight.Keystone
{
    public static class Kit
    {
        static readonly List<Mod> mods = new List<Mod>();
        public static IList<Mod> Mods => mods;

        public static Mod Register(string name, string version)
        {
            var mod = new Mod(name, version);
            int at = mods.FindIndex(m => m.Name == name);
            if (at >= 0) mods[at] = mod; else mods.Add(mod);
            Log(name, version + " (integrated in " + BuildInfo.Label + ")");
            return mod;
        }

        public static Mod Find(string name) => mods.Find(m => m.Name == name);
        public static void Log(string who, string text) => KSPRayTracer.Log.Info(who + ": " + text);
    }

    /// <summary>Only the style its readout asks for.</summary>
    public static class Host
    {
        static GUIStyle small;
        public static GUIStyle Small => small ?? (small = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true, fontSize = 11 });
    }

    public sealed class Mod
    {
        public readonly string Name, Version;
        readonly List<Setting> settings = new List<Setting>();
        readonly ConfigNode saved;
        bool fine;
        float saveAt = -1f;

        public IList<Setting> Settings => settings;
        /// <summary>What the mod has to say of itself (drawn under its settings).</summary>
        public Action Panel;

        static string OwnFile => Path.Combine(KSPUtil.ApplicationRootPath, "GameData/KSPRayTracer/PluginData/NaturalLight.cfg");
        static string KeystoneFile => Path.Combine(KSPUtil.ApplicationRootPath, "GameData/Keystone/PluginData/NaturalLight.cfg");

        internal Mod(string name, string version)
        {
            Name = name; Version = version;
            try
            {
                if (File.Exists(OwnFile)) saved = ConfigNode.Load(OwnFile);
                else if (File.Exists(KeystoneFile))
                {
                    // The player had the mod on its own: its levels are taken over once. Not its grain, which works against a clean night.
                    saved = ConfigNode.Load(KeystoneFile);
                    if (saved != null)
                    {
                        saved.RemoveValue("grain");
                        saveAt = 0f;
                        Kit.Log(Name, "settings taken over from " + KeystoneFile);
                    }
                }
            }
            catch (Exception ex) { Kit.Log(Name, "could not read its settings: " + ex.Message); }
        }

        T Add<T>(T setting) where T : Setting
        {
            setting.Owner = this; setting.Fine = fine;
            string text = saved != null && setting.Key != null ? saved.GetValue(setting.Key) : null;
            if (text != null) { try { setting.Read(text); } catch (Exception) { } }
            settings.Add(setting);
            return setting;
        }

        public Toggle Toggle(string key, string label, bool value, string hint = null) => Add(new Toggle(key, label, hint, value));
        public Slider Slider(string key, string label, float value, float least, float most, string unit = "", int decimals = 1, string hint = null) =>
            Add(new Slider(key, label, hint, value, least, most, unit, decimals));
        public Heading Heading(string label) => Add(new Heading(label));

        public void Advanced() => fine = true;
        public void Simple() => fine = false;

        internal void Touched() => saveAt = Time.realtimeSinceStartup + 1f;

        public void Reset() { foreach (Setting s in settings) s.Reset(); Touched(); }

        internal void SaveIfDue(bool now = false)
        {
            if (saveAt < 0f || (!now && Time.realtimeSinceStartup < saveAt)) return;
            saveAt = -1f;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(OwnFile));
                var node = new ConfigNode("NATURALLIGHT");
                node.AddValue("version", Version);
                foreach (Setting s in settings) if (s.Key != null) node.AddValue(s.Key, s.Write());
                node.Save(OwnFile);
            }
            catch (Exception ex) { Kit.Log(Name, "could not save its settings: " + ex.Message); }
        }
    }

    public abstract class Setting
    {
        public readonly string Key;
        public string Label, Hint;
        internal Mod Owner;
        /// <summary>A fine detail: in the panel only when it shows every setting.</summary>
        internal bool Fine;

        protected Setting(string key, string label, string hint) { Key = key; Label = label; Hint = hint; Texts.Translate(this); }
        protected void Touch() { if (Owner != null) Owner.Touched(); }

        internal abstract void Read(string text);
        internal abstract string Write();
        internal abstract void Reset();
        protected static readonly CultureInfo Plain = CultureInfo.InvariantCulture;
    }

    public sealed class Toggle : Setting
    {
        readonly bool first;
        bool value;
        internal Toggle(string key, string label, string hint, bool value) : base(key, label, hint) { first = this.value = value; }
        public bool Value { get => value; set { if (value == this.value) return; this.value = value; Touch(); } }
        public static implicit operator bool(Toggle toggle) => toggle.value;
        internal override void Read(string text) => value = bool.Parse(text);
        internal override string Write() => value ? "True" : "False";
        internal override void Reset() => Value = first;
    }

    public sealed class Slider : Setting
    {
        public readonly float Least, Most;
        public readonly string Format;
        readonly float first, step;
        float value;
        internal Slider(string key, string label, string hint, float value, float least, float most, string unit, int decimals) : base(key, label, hint)
        {
            Least = least; Most = most;
            decimals = Mathf.Clamp(decimals, 0, 4);
            Format = "F" + decimals; step = Mathf.Pow(10f, -decimals);
            first = this.value = Mathf.Clamp(value, least, most);
        }
        public float Value
        {
            get => value;
            set
            {
                value = Mathf.Clamp(Mathf.Round(value / step) * step, Least, Most);
                if (value == this.value) return;
                this.value = value;
                Touch();
            }
        }
        public static implicit operator float(Slider slider) => slider.value;
        internal override void Read(string text)
        {
            float v = float.Parse(text, Plain);
            if (float.IsNaN(v) || float.IsInfinity(v)) throw new FormatException("not a finite figure: " + text);
            value = Mathf.Clamp(v, Least, Most);
        }
        internal override string Write() => value.ToString(Plain);
        internal override void Reset() => Value = first;
    }

    public sealed class Heading : Setting
    {
        internal Heading(string label) : base(null, label, null) { }
        internal override void Read(string text) { }
        internal override string Write() => "";
        internal override void Reset() { }
    }
}
