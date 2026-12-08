using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using BepInEx.Configuration;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// A set of presets for one tab: the config entries it covers, built-in presets (the defaults plus a few overrides) and a
    /// folder with the user's own presets, BepInEx\config\pathologic2-world-tuner-&lt;id&gt;-presets\, one text file per preset
    /// ("Section.Key = value" lines), so they can be copied and shared. Files are read when the tab is shown and after saving
    /// or deleting; whether the settings equal a preset is checked twice a second while the tab is shown, never per frame.
    /// </summary>
    internal sealed class PresetStore
    {
        internal sealed class Preset
        {
            public string Name;
            public bool BuiltIn;
            public string File;
            public Dictionary<string, string> Values; // "Section.Key" -> serialized value; built-ins: overrides of the defaults
        }

        public readonly string Id, Title;
        public readonly List<Preset> All = new List<Preset>();
        public int Version; // changes whenever the list is reloaded
        public readonly string Folder;

        private readonly Func<ConfigDefinition, bool> includes;
        private readonly Preset[] builtIns;
        private readonly Action beginApply, endApply;
        private bool loaded;
        private List<ConfigEntryBase> entries;
        private int entriesCount = -1;
        private float nextMatch;
        private string matching;

        // State of the tab's preset row.
        public string NameField = "My preset";
        public string DeleteArmed;
        public string[] ShownNames;
        public Action<int> PickAction;
        public int ShownNamesVersion = -1;

        public PresetStore(string id, string title, Func<ConfigDefinition, bool> includes, Preset[] builtIns,
            Action beginApply = null, Action endApply = null)
        {
            Id = id;
            Title = title;
            this.includes = includes;
            this.builtIns = builtIns;
            this.beginApply = beginApply;
            this.endApply = endApply;
            Folder = Path.Combine(Paths.ConfigPath, $"pathologic2-world-tuner-{id}-presets");
            NameField = "My " + id;
        }

        public static Preset BuiltIn(string name, params string[] pairs)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i + 1 < pairs.Length; i += 2)
            {
                values[pairs[i]] = pairs[i + 1];
            }
            return new Preset { Name = name, BuiltIn = true, Values = values };
        }

        public static bool InSections(ConfigDefinition d, params string[] sections)
        {
            foreach (string s in sections)
            {
                if (s.EndsWith(".*") ? d.Section.StartsWith(s.Substring(0, s.Length - 1), StringComparison.OrdinalIgnoreCase) ||
                                       d.Section.Equals(s.Substring(0, s.Length - 2), StringComparison.OrdinalIgnoreCase)
                                     : d.Section.Equals(s, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static string Key(ConfigDefinition d) => d.Section + "." + d.Key;

        /// <summary>The settings of this set, in a stable order (rebuilt when settings are added, e.g. a new weather).</summary>
        private List<ConfigEntryBase> Entries()
        {
            if (entries != null && entriesCount == Plugin.Cfg.Count)
            {
                return entries;
            }
            entriesCount = Plugin.Cfg.Count;
            entries = Plugin.Cfg.Keys.Where(includes).Select(d => Plugin.Cfg[d])
                .OrderBy(e => e.Definition.Section).ThenBy(e => e.Definition.Key).ToList();
            return entries;
        }

        // Built-in presets the user deleted (all sets in one config entry: "fog:Lighter;image:Vivid"). Game cannot be deleted.
        private static ConfigEntry<string> hiddenEntry;

        private static ConfigEntry<string> Hidden => hiddenEntry ?? (hiddenEntry = Plugin.Cfg.Bind("Presets", "HiddenBuiltIn", "",
            "Built-in presets deleted in the window, as set:name separated by ';'. Empty = all shown."));

        private bool IsHidden(Preset p)
        {
            if (!p.BuiltIn || IsGame(p))
            {
                return false;
            }
            string key = Id + ":" + p.Name;
            return Hidden.Value.Split(';').Any(k => string.Equals(k.Trim(), key, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsGame(Preset p) => p != null && p.BuiltIn && string.Equals(p.Name, "Game", StringComparison.OrdinalIgnoreCase);

        /// <summary>How many built-in presets of this set are deleted (hidden).</summary>
        public int HiddenCount => builtIns.Count(IsHidden);

        public void RestoreBuiltIns()
        {
            string prefix = Id + ":";
            Hidden.Value = string.Join(";", Hidden.Value.Split(';')
                .Where(k => k.Trim().Length > 0 && !k.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
            Plugin.RequestSave();
            Reload();
            nextMatch = 0f;
            Plugin.ShowMessage($"{Title}: built-in presets restored");
        }

        public void Reload()
        {
            All.Clear();
            All.AddRange(builtIns.Where(b => !IsHidden(b)));
            try
            {
                if (Directory.Exists(Folder))
                {
                    foreach (string file in Directory.GetFiles(Folder, "*.cfg").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        Preset p = Read(file);
                        if (p != null)
                        {
                            All.Add(p);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.LogOnce("presets-read-" + Id, $"{Title} presets: {e.Message}");
            }
            loaded = true;
            Version++;
        }

        public void EnsureLoaded()
        {
            if (!loaded)
            {
                Reload();
            }
        }

        private static Preset Read(string file)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string name = Path.GetFileNameWithoutExtension(file);
            foreach (string raw in System.IO.File.ReadAllLines(file, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.StartsWith("# Name:", StringComparison.Ordinal))
                {
                    name = line.Substring(7).Trim();
                    continue;
                }
                if (line.Length == 0 || line.StartsWith("#"))
                {
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
            return values.Count == 0 ? null : new Preset { Name = name, Values = values, File = file };
        }

        public Preset Find(string name)
        {
            return All.FirstOrDefault(p => string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The value the preset gives a setting: its own, or for built-ins the default.</summary>
        private static string ValueOf(Preset p, ConfigEntryBase e)
        {
            if (p.Values.TryGetValue(Key(e.Definition), out string v))
            {
                return v;
            }
            return p.BuiltIn ? TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType) : null;
        }

        public void Apply(Preset p) => Apply(p, false);

        public void Apply(Preset p, bool quiet)
        {
            beginApply?.Invoke();
            try
            {
                foreach (ConfigEntryBase e in Entries())
                {
                    string v = ValueOf(p, e);
                    if (v != null && !SameValue(e.GetSerializedValue(), v))
                    {
                        try
                        {
                            e.SetSerializedValue(v);
                        }
                        catch (Exception ex)
                        {
                            Plugin.LogOnce($"preset-{Id}-{Key(e.Definition)}", $"{Title} preset {p.Name}: {Key(e.Definition)} = {v}: {ex.Message}");
                        }
                    }
                }
            }
            finally
            {
                endApply?.Invoke();
            }
            Plugin.RequestSave();
            if (!quiet)
            {
                Plugin.ShowMessage($"{Title} preset: {p.Name}");
            }
            nextMatch = 0f;
        }

        private bool Matches(Preset p)
        {
            foreach (ConfigEntryBase e in Entries())
            {
                string v = ValueOf(p, e);
                if (v != null && !SameValue(e.GetSerializedValue(), v))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Name of the preset the current settings equal (null = none), re-checked twice a second.</summary>
        public string Matching(float now)
        {
            if (now >= nextMatch)
            {
                nextMatch = now + 0.5f;
                matching = All.FirstOrDefault(Matches)?.Name;
            }
            return matching;
        }

        private static bool SameValue(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                   float.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                   Math.Abs(x - y) < 0.0001f;
        }

        public bool IsValidName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 40 &&
                   name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                   !builtIns.Any(b => string.Equals(b.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public void Save(string name)
        {
            name = name.Trim();
            try
            {
                Directory.CreateDirectory(Folder);
                var sb = new StringBuilder();
                sb.AppendLine($"# World Tuner {Title.ToLowerInvariant()} preset");
                sb.AppendLine("# Name: " + name);
                foreach (ConfigEntryBase e in Entries())
                {
                    sb.Append(Key(e.Definition)).Append(" = ").AppendLine(e.GetSerializedValue());
                }
                Preset existing = Find(name);
                string file = existing != null && !existing.BuiltIn && existing.File != null ? existing.File : Path.Combine(Folder, name + ".cfg");
                System.IO.File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
                Plugin.ShowMessage($"{Title} preset saved: {name}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"{Title} preset save failed: {e.Message}");
                Plugin.ShowMessage($"{Title} preset: saving failed (see the log)");
            }
            Reload();
            nextMatch = 0f;
        }

        public void Delete(Preset p)
        {
            if (p == null || IsGame(p))
            {
                return;
            }
            if (p.BuiltIn)
            {
                // Built-in presets live in the code: deleting one hides it (the header's Restore button brings it back).
                Hidden.Value = Hidden.Value.Trim().Length == 0 ? Id + ":" + p.Name : Hidden.Value + ";" + Id + ":" + p.Name;
                Plugin.RequestSave();
                Plugin.ShowMessage($"{Title} preset deleted: {p.Name}");
                Reload();
                nextMatch = 0f;
                return;
            }
            try
            {
                string file = p.File ?? Path.Combine(Folder, p.Name + ".cfg");
                if (System.IO.File.Exists(file))
                {
                    System.IO.File.Delete(file);
                }
                Plugin.ShowMessage($"{Title} preset deleted: {p.Name}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"{Title} preset delete failed: {e.Message}");
            }
            Reload();
            nextMatch = 0f;
        }
    }

    /// <summary>The preset sets of the window's tabs.</summary>
    internal static class Presets
    {
        /// <summary>
        /// On a fresh install (no [Presets] InstallDefaultsApplied in the config yet) the fog and distance start from the
        /// Enhanced presets; the "Game" values stay the config defaults, so Game still means the game.
        /// </summary>
        internal static void ApplyInstallDefaults()
        {
            ConfigEntry<bool> done = Plugin.Cfg.Bind("Presets", "InstallDefaultsApplied", false,
                "Set after the first start, when the Enhanced fog and distance presets were applied. false = apply them again.");
            if (done.Value)
            {
                return;
            }
            foreach (PresetStore store in new[] { Fog, Distance })
            {
                store.EnsureLoaded();
                PresetStore.Preset enhanced = store.Find("Enhanced");
                if (enhanced != null)
                {
                    store.Apply(enhanced, true);
                }
            }
            done.Value = true;
            Plugin.RequestSave();
            Plugin.Log.LogInfo("First start: the Enhanced fog and distance presets are applied");
        }

        /// <summary>
        /// Render Quality (1.4.0) starts from the Recommended preset, once per config: also for an existing install, which had
        /// no such tab before.
        /// </summary>
        internal static void ApplyQualityDefaults()
        {
            ConfigEntry<bool> done = Plugin.Cfg.Bind("Presets", "QualityDefaultsApplied", false,
                "Set after the first start of 1.4.0, when the Recommended render quality preset was applied. false = apply it again.");
            if (done.Value)
            {
                return;
            }
            Quality.EnsureLoaded();
            PresetStore.Preset recommended = Quality.Find("Recommended");
            if (recommended != null)
            {
                Quality.Apply(recommended, true);
            }
            done.Value = true;
            Plugin.RequestSave();
            Plugin.Log.LogInfo("First start of 1.4.0: the Recommended render quality preset is applied");
        }

        private static PresetStore.Preset B(string name, params string[] pairs) => PresetStore.BuiltIn(name, pairs);

        internal static readonly PresetStore Fog = new PresetStore("fog", "Fog",
            d => PresetStore.InSections(d, "Fog.*"),
            new[]
            {
                B("Game"),
                B("Enhanced", "Fog.Mode", "Global", "Fog.Global.DensityScale", "0.7", "Fog.Global.StartOffset", "9"),
                B("Enough fog", "Fog.Mode", "Global", "Fog.Global.DensityScale", "0.55", "Fog.Global.StartOffset", "38"),
                B("No fog", "Fog.Mode", "Global", "Fog.Global.DensityScale", "0", "Fog.Global.FogginessScale", "0.3"),
                B("Thick", "Fog.Mode", "Global", "Fog.Global.DensityScale", "2", "Fog.Global.FogginessScale", "1.5")
            },
            FogTweaks.BeginBatch, FogTweaks.EndBatch);

        internal static readonly PresetStore Distance = new PresetStore("distance", "Distance",
            d => PresetStore.InSections(d, "Distance.*"),
            new[]
            {
                B("Game"),
                B("Enhanced", "Distance.Streaming.Houses", "1.75", "Distance.Streaming.Landmarks", "1.75", "Distance.Streaming.Districts", "1.5",
                    "Distance.Detail.LodBias", "3", "Distance.Detail.GrassScale", "2.2", "Distance.Detail.TerrainError", "24"),
                B("Enough far", "Distance.Streaming.Houses", "2.4", "Distance.Streaming.Landmarks", "2.3", "Distance.Streaming.Districts", "2.05",
                    "Distance.Detail.LodBias", "4.35", "Distance.Detail.GrassScale", "3.2", "Distance.Detail.TerrainError", "28"),
                // Every slider at its maximum (terrain mesh error at its minimum, the most detailed): very heavy.
                B("Max", "Distance.Rendering.Objects", "6000", "Distance.Rendering.InfectionDecalsSameAsObjects", "true",
                    "Distance.Rendering.Interiors", "1000", "Distance.Rendering.KeyBuildings", "6000", "Distance.Rendering.Terrain", "6000",
                    "Distance.Rendering.FarClip", "6000", "Distance.Streaming.Houses", "6", "Distance.Streaming.Landmarks", "6",
                    "Distance.Streaming.Districts", "4", "Distance.Streaming.IndoorLoad", "3", "Distance.Detail.LodBias", "8",
                    "Distance.Detail.ShadowDistance", "500", "Distance.Detail.GrassScale", "6", "Distance.Detail.GroundTexture", "2000",
                    "Distance.Detail.TerrainError", "1", "Distance.Detail.ReflectionCulling", "1")
            },
            null, DistanceTweaks.MarkDirty);

        // Sky: the Sky tab (rain and wind of Sky.Elements; the falling leaves are on the Life & Lights tab).
        internal static readonly PresetStore Sky = new PresetStore("sky", "Sky",
            d => PresetStore.InSections(d, "Sky.Clouds", "Sky.Day", "Sky.Night", "Sky.Bodies", "Sky.Colors", "Sky.Place") ||
                 (PresetStore.InSections(d, "Sky.Elements") && !d.Key.StartsWith("Leaves", StringComparison.OrdinalIgnoreCase)),
            new[]
            {
                B("Game"),
                B("Lighter nights", "Sky.Night.LightIntensity", "6", "Sky.Night.AmbientMultiplier", "2.5"),
                B("Clear sky", "Sky.Clouds.Coverage", "0.3", "Sky.Elements.Rain", "0"),
                B("Overcast", "Sky.Clouds.Coverage", "3", "Sky.Day.LightIntensity", "0.7"),
                B("Warm light", "Sky.Colors.LightWarmth", "0.4", "Sky.Colors.SkyWarmth", "0.2", "Sky.Colors.AmbientWarmth", "0.3"),
                B("Noon at 12:00", "Sky.Place.UtcOffset", "5.75"),
                B("White nights", "Sky.Place.Latitude", "64", "Sky.Place.DateShiftDays", "-55"),
                B("Polar day", "Sky.Place.Latitude", "75", "Sky.Place.DateShiftDays", "-55"),
                B("Polar night", "Sky.Place.Latitude", "75", "Sky.Place.DateShiftDays", "128"),
                B("Equator", "Sky.Place.Latitude", "0")
            });

        internal static readonly PresetStore Life = new PresetStore("life", "Life & Lights",
            d => PresetStore.InSections(d, "Life", "Lantern") ||
                 (PresetStore.InSections(d, "Sky.Elements") && d.Key.StartsWith("Leaves", StringComparison.OrdinalIgnoreCase)),
            new[]
            {
                B("Game"),
                B("Crowds farther", "Life.CrowdSpawnMinDistance", "95", "Life.CrowdSpawnMaxDistance", "140", "Life.CrowdDestroyDistance", "190"),
                B("Lit streets", "Life.LampShadowDistance", "2", "Life.LampFadeDistance", "2"),
                B("Brighter lantern", "Lantern.Range", "1.5", "Lantern.Brightness", "1.5"),
                B("Lively", "Life.Birds", "2", "Sky.Elements.LeavesRate", "2")
            });

        internal static readonly PresetStore Memory = new PresetStore("memory", "Memory & Loading",
            d => PresetStore.InSections(d, "Memory", "Loading"),
            new[]
            {
                B("Game"),
                B("Faster loading", "Loading.BackgroundPriority", "Normal", "Loading.UploadTimeSliceMs", "4"),
                B("Fewer cleanups", "Memory.CleanupPeriod", "3000")
            });

        internal static readonly PresetStore Image = new PresetStore("image", "Image",
            d => PresetStore.InSections(d, "Image"),
            new[]
            {
                B("Game"),
                B("Vivid", "Image.Saturation", "1.45", "Image.Contrast", "1.2", "Image.Exposure", "0.15", "Image.Bloom", "1.4"),
                B("Bleak", "Image.Saturation", "0.45", "Image.Contrast", "1.2", "Image.Temperature", "-18", "Image.Tint", "4",
                    "Image.Exposure", "-0.25", "Image.Bloom", "0.6", "Image.VignetteAmount", "0.3"),
                B("Plague", "Image.Saturation", "0.7", "Image.Tint", "-28", "Image.Temperature", "-8", "Image.Contrast", "1.12",
                    "Image.ChromaticAberration", "3.5", "Image.Exposure", "-0.1", "Image.VignetteAmount", "0.35"),
                B("Old photo", "Image.Saturation", "0.12", "Image.Temperature", "38", "Image.Tint", "6", "Image.Contrast", "1.15",
                    "Image.Bloom", "1.6", "Image.ChromaticAberration", "3", "Image.VignetteAmount", "0.45"),
                B("Noir", "Image.Saturation", "0", "Image.Contrast", "1.45", "Image.Exposure", "-0.2", "Image.Bloom", "1.2",
                    "Image.VignetteAmount", "0.4")
            });

        internal static readonly PresetStore Quality = new PresetStore("quality", "Render Quality",
            d => PresetStore.InSections(d, "Quality.*"),
            new[]
            {
                B("Game"),
                B("Recommended", "Quality.AO.Samples", "High", "Quality.Textures.Anisotropic", "Forced16x",
                    "Quality.SkinAO.Enabled", "true"),
                B("Enhanced", "Quality.AO.Samples", "High", "Quality.AO.BlurPasses", "2", "Quality.ContactShadows.RaySamples", "32",
                    "Quality.SunShadows.FilterSamples", "32", "Quality.SunShadows.BlockerSamples", "16", "Quality.VolumetricLight.Samples", "6",
                    "Quality.Textures.Anisotropic", "Forced16x", "Quality.SkinAO.Enabled", "true"),
                B("Ultra", "Quality.AO.Samples", "VeryHigh", "Quality.AO.BlurPasses", "2", "Quality.ContactShadows.RaySamples", "64",
                    "Quality.SunShadows.ShadowMapSize", "Size8192", "Quality.SunShadows.FilterSamples", "48",
                    "Quality.SunShadows.BlockerSamples", "16", "Quality.VolumetricLight.Samples", "12", "Quality.Textures.Anisotropic", "Forced16x",
                    "Quality.SkinAO.Enabled", "true")
            },
            null, QualityTweaks.Apply);
    }
}
