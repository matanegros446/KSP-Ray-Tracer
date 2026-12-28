using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace KSPRayTracer.Core
{
    /// <summary>
    /// What the menu shows: a switch and its tabs. It registers with Modules.Add when KSP starts.
    /// </summary>
    public abstract class VisualModule
    {
        public abstract string Id { get; }
        public abstract string Title { get; }
        public abstract string Summary { get; }
        /// <summary>Position in the menu.</summary>
        public abstract int Order { get; }
        /// <summary>Key that switches it on and off, to show in the menu (null: none).</summary>
        public virtual string Key { get { return null; } }

        bool on = true;
        /// <summary>The menu's switch. Saves itself.</summary>
        public bool On { get { return on; } set { if (on != value) Modules.Switch(this, value); } }
        internal void SetQuietly(bool value) { on = value; }

        /// <summary>If something keeps it from working (a missing mod, another one doing the same), what it is. null: nothing.</summary>
        public virtual string Problem { get { return null; } }
        /// <summary>It has just been switched on or off.</summary>
        public virtual void Switched() { }

        public abstract string[] Tabs { get; }
        /// <summary>What goes above the tabs, always visible.</summary>
        public virtual void DrawTop() { }
        public abstract void Draw(int tab);
        /// <summary>"Save settings" button. False if it could not.</summary>
        public virtual bool Save() { return true; }
    }

    public static class Modules
    {
        const string NodeName = "KSPRAYTRACER_MODULES";
        static readonly List<VisualModule> all = new List<VisualModule>();
        static readonly Dictionary<string, bool> saved = new Dictionary<string, bool>();
        static bool loaded;

        public static IList<VisualModule> All { get { return all; } }
        static string FilePath { get { return Path.Combine(KSPUtil.ApplicationRootPath, "GameData/KSPRayTracer/PluginData/Modules.cfg"); } }

        public static void Add(VisualModule module)
        {
            Load();
            if (Find(module.Id) != null) return;
            bool on;
            if (saved.TryGetValue(module.Id, out on)) module.SetQuietly(on);
            all.Add(module);
            all.Sort((a, b) => a.Order.CompareTo(b.Order));
            Log.Info("Module " + module.Title + ": " + (module.On ? "on" : "off"));
        }

        public static VisualModule Find(string id)
        {
            for (int i = 0; i < all.Count; i++) if (all[i].Id == id) return all[i];
            return null;
        }

        internal static void Switch(VisualModule module, bool on)
        {
            module.SetQuietly(on);
            Save();
            Log.Info(module.Title + ": " + (on ? "on" : "off"));
            try { module.Switched(); } catch (Exception e) { Log.Error(module.Title + " while switching " + (on ? "on" : "off") + ": " + e); }
        }

        public static bool AnyOn { get { for (int i = 0; i < all.Count; i++) if (all[i].On) return true; return false; } }

        static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                ConfigNode root = File.Exists(FilePath) ? ConfigNode.Load(FilePath) : null, node = root != null && root.nodes.Count > 0 ? root.nodes[0] : null;
                if (node == null) return;
                foreach (ConfigNode.Value v in node.values) { bool on; if (bool.TryParse(v.value.Trim(), out on) && v.name == "PathTracing") saved[v.name] = on; }
            }
            catch (Exception e) { Log.Warn("Could not read Modules.cfg: " + e.Message); }
        }

        static void Save()
        {
            try
            {
                foreach (VisualModule m in all) saved[m.Id] = m.On;   // the ones not installed keep theirs
                var root = new ConfigNode();
                ConfigNode node = root.AddNode(NodeName);
                foreach (KeyValuePair<string, bool> pair in saved) node.AddValue(pair.Key, pair.Value.ToString());
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                root.Save(FilePath);
            }
            catch (Exception e) { Log.Warn("Could not save Modules.cfg: " + e.Message); }
        }
    }
}
