// PUT_GraphicDump.cs - dumps the game's own 3D (512x512) and top-down 2D (128x128) item
// PNGs for a list of in-game GDO ids, so a release's graphics can be produced the moment
// the game data ships instead of waiting for the dev team to hand over files.
//
// Why this lives inside the mod rather than being a standalone tool:
//
//   * The two images are produced by the game itself, by Kitchen.PrefabSnapshot /
//     Kitchen.Snapshot in Kitchen.Common.dll (the same functions CrateView and the shop
//     menus call to draw item icons).  GetApplianceSnapshot is the 512x512 3D view; the
//     128x128 top-down view goes through Snapshot.RenderPrefabToTexture directly because the
//     game's GetSnapshot framing (0.5 orthographic window) crops tall appliances, while the
//     dev team's example icons are framed 1.25x wider (see TwoDOrthoSize).  Both renders
//     zero the _NightFade global shader property around the render so night-time lighting
//     cannot leak into the icon, instantiate the prefab on the game's own "Snapshot Camera",
//     and return a Texture2D.  Going through the game's renderer is what keeps the output
//     matching the files the dev team provides: same camera, same shaders, same encoder,
//     same Unity runtime.  No standalone program could reproduce the shader output without
//     the game's assets and renderer.
//
//   * The prefabs and game data only exist inside a running game process, and rendering
//     must happen on the main thread - which a menu button callback is.
//
// Usage: press "Dump item graphics (3D + 2D)" in the PlateUpTool pause menu, or call
// PUT_GraphicDump.DumpId(...) from other mod code.
//
//   * Ids come from ids.txt in the output folder if that file exists (one integer per
//     line, '#' starts a comment).  Otherwise: by default every appliance in the game
//     data is dumped (the same enumeration as PUT_Exporter.ReallyDumpAppliances),
//     skipping any whose name resolves to empty.  Set OnlyDefaultIds = true to instead
//     dump just the hand-picked handful in DefaultIds below.
//   * Output goes to {base}\3D\{id} - {name}.png and {base}\2D\{id} - {name}.png, where
//     {name} is the appliance's localised name (e.g. "-729493805 - Copying Desk.png").
//     The base folder is the PUT_GRAPHICS_DIR environment variable when set, otherwise
//     Application.persistentDataPath\PlateUpTool - the same layout as the web tool's
//     dumpgraphics folder, with "3D" and "2D" subfolders inside.
//
// Provider icons: a handful of appliances (the item-source fridges - Beef, Milk, the meats,
// etc.) show an extra icon floating above them in game.  Their prefabs carry an INACTIVE
// child ("Quad") whose "Flat Image" material starts on a 1x1 TransparentPixel placeholder;
// at runtime Kitchen.ItemSourceView (see KitchenMode.dll, on the appliance's "Fridge" node)
// activates that child and sets its _Image to PrefabSnapshot.GetSnapshot of the item the
// appliance provides (CItemProvider's provided item id).  The dump renders the bare prefab,
// so without help the Quad stays inactive and the icon is missing.  DumpId therefore
// reproduces the runtime behaviour for icon-bearing appliances - but on a THROWAWAY CLONE
// of the prefab, never on the prefab asset itself: the clone gets the Quad activated and
// the item snapshot assigned, both renders run against it, and afterwards the clone and
// its material instances are destroyed.  (The first version of this mutated the prefab
// asset's renderers and destroyed the material instances it created; that left the asset's
// renderers referencing dead materials and every appliance instantiated from the prefab
// afterwards rendered pink/magenta in game.  Nothing shared is ever touched now.)
// RenderProviderIcons = false turns this off.

using System;
using System.Collections.Generic;
using System.IO;
using Kitchen;
using KitchenData;
using UnityEngine;

namespace PlateUpTool_Integration
{
    public static class PUT_GraphicDump
    {
        // When ids.txt is absent and this is true, dump just DefaultIds below - the easy way
        // back to "only a handful of specific ids" behaviour: flip this to true and edit the
        // list.  When false (the default), every appliance in the game data is dumped instead.
        public static bool OnlyDefaultIds = false;

        // The ids used when OnlyDefaultIds is true (or when ids.txt lists them).  A leading
        // '-' is fine, these are plain GDO ids (e.g. BlueprintCopyDesk, SourceEgg).
        public static readonly int[] DefaultIds = new int[] { -729493805, 961148621, -759808000 };

        // Orthographic window half-height for the 2D top-down icon.  The game's own
        // PrefabSnapshot.GetSnapshot uses 0.5, which shows exactly one world unit and crops
        // tall appliances; the dev team's example 2D icons are framed 1.25x wider than that
        // (0.5 * 1.25 = 0.625).  Nudge this if the examples ever change framing again.
        public const float TwoDOrthoSize = 0.625f;

        // The global shader property PrefabSnapshot zeroes around its renders; we set it
        // ourselves because the 2D path now calls Snapshot.RenderPrefabToTexture directly.
        private const string NightFadeProperty = "_NightFade";

        // The shader property the provider-icon "Flat Image" material draws its texture in -
        // the same id Kitchen.ItemSourceView sets when it activates the icon Quad in game.
        private const string IconImageProperty = "_Image";

        // Whether DumpId reproduces the in-game provider icon (see the file header).  Only
        // affects appliances that actually have one (a CItemProvider with an item + a Quad
        // renderer in the prefab); everything else renders exactly as before.
        public static bool RenderProviderIcons = true;

        // Dumps every id from the list (or ids.txt).  Reports what happened through the
        // PlateUpTool menu when one is open, and always to the log.
        public static void Run()
        {
            if (GameData.Main == null)
            {
                PlateUpTool_Integration.TError("Graphic dump: game data is not loaded yet.");
                PUT_Menu.ShowMessage("Game data is not loaded yet - try again once a restaurant is running.");
                return;
            }

            string baseDir = GetBaseDirectory();
            List<int> ids = ReadIds(baseDir);
            if (ids.Count == 0)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: no ids to process (add ids.txt or set OnlyDefaultIds).");
                PUT_Menu.ShowMessage("No item ids to dump - check ids.txt in " + baseDir + " or OnlyDefaultIds.");
                return;
            }

            Directory.CreateDirectory(Path.Combine(baseDir, "3D"));
            Directory.CreateDirectory(Path.Combine(baseDir, "2D"));

            int done = 0;
            List<string> failures = new List<string>();
            foreach (int id in ids)
            {
                try
                {
                    DumpId(id, baseDir);
                    done++;
                }
                catch (Exception ex)
                {
                    failures.Add(id + ": " + ex.Message);
                    PlateUpTool_Integration.TError("Graphic dump failed for id " + id + ": " + ex);
                }
            }

            string summary = "Dumped " + done + " of " + ids.Count + " item(s) to " + baseDir + " (3D + 2D).";
            if (failures.Count > 0)
            {
                // Keep the menu message short when a bulk dump has many failures; the log
                // above always gets every one of them.
                int shown = Math.Min(failures.Count, 5);
                summary += " Failed: " + string.Join(", ", failures.GetRange(0, shown));
                if (failures.Count > shown) summary += " (+" + (failures.Count - shown) + " more, see log)";
            }
            PlateUpTool_Integration.TDbg(summary);
            foreach (string line in Directory.GetFiles(Path.Combine(baseDir, "3D")))
                PlateUpTool_Integration.TDbg("  3D: " + line);
            foreach (string line in Directory.GetFiles(Path.Combine(baseDir, "2D")))
                PlateUpTool_Integration.TDbg("  2D: " + line);
            PUT_Menu.ShowMessage(summary);
        }

        // Dumps one id into the default output folder.  Public so other mod code (or a future
        // release script) can call it directly; throws with a readable message when the id
        // cannot be dumped.
        public static void DumpId(int id)
        {
            DumpId(id, GetBaseDirectory());
        }

        // Dumps one id into the given base directory.  This is the whole point of the file in
        // one place: the game's own snapshot functions decide what the images look like, and
        // everything here is plumbing - find the prefab, call the game, encode, write.
        private static void DumpId(int id, string baseDir)
        {
            if (!GameData.Main.Has(id))
                throw new KeyNotFoundException("no game data object with this id");

            GameObject prefab = GameData.Main.GetPrefab(id);   // throws KeyNotFoundException when the GDO has no prefab
            if (prefab == null)
                throw new InvalidOperationException("game data object has a null prefab");

            string name = SanitizeFileName(ResolveName(GameData.Main.Get(id)));
            string fileName = id + " - " + name + ".png";

            // Both renders below are made with skip_cache-style handling: we only ever hold
            // textures we rendered ourselves, so destroying them after writing is safe even
            // while the game's own UI icons live in PrefabSnapshot's cache.  (The cache is a
            // shared static keyed by prefab instance id, so cache hits would happily hand
            // back the wrong view - the first build of this file wrote the 3D image into the
            // 2D folder exactly that way.)

            // Provider icon (see the file header): for appliances that show one in game, both
            // renders run against a throwaway clone of the prefab with the icon Quad active
            // and the provided item's snapshot assigned to it - the prefab asset itself is
            // never modified.  Null when the appliance has no icon, where the prefab is
            // rendered directly exactly as before.
            ProviderIconClone iconClone = CreateProviderIconClone(prefab, id);
            GameObject renderTarget = iconClone != null ? iconClone.RenderObject : prefab;

            // Both renders also run under the example-lighting match: the dev team's icons
            // were rendered with the game's dedicated "Snapshot Lighting" light brighter
            // than the current game has it (see SnapshotLightBoost for how that was measured
            // and by how much).  Set MatchExampleLighting = false for the raw game look.
            try
            {
                using (MatchExampleLighting ? new SnapshotLightBoost(TwoDIntensityFactor, new Color(TwoDLightTintR, TwoDLightTintG, TwoDLightTintB, 1f)) : null)
                {
                    // 2D top-down: rendered directly through Snapshot.RenderPrefabToTexture rather
                    // than PrefabSnapshot.GetSnapshot.  GetSnapshot hardcodes a 0.5 orthographic
                    // window (a 1x1 world-unit view from directly above), which crops anything taller
                    // than a tile - the Counter example came back edge-to-edge with the knobs and the
                    // cabinet sides missing.  The dev team's example icons are rendered from the same
                    // overhead camera but zoomed out 1.25x (measured: the eggs icon is 94x71 px in the
                    // examples vs 118x89 px from the game call, the same 1.25 ratio on both axes and
                    // the same world size once converted back), so RenderAppliance2D reproduces the
                    // example framing.  GetSnapshot also zeroes the _NightFade global around the
                    // render, so the helper does that too before calling Snapshot directly.
                    Texture2D twoD = RenderAppliance2D(renderTarget);
                    if (twoD != null)
                    {
                        WritePng(Path.Combine(baseDir, "2D", fileName), twoD, id, "2D");
                        UnityEngine.Object.Destroy(twoD);
                    }
                }

                using (MatchExampleLighting ? new SnapshotLightBoost(1f, Color.white) : null)
                {
                    // 3D: identical call to the game's appliance icon (GetApplianceSnapshot - the
                    // 512x512 isometric view, night fade zeroed inside), with the boosted light.
                    Texture2D threeD = PrefabSnapshot.GetApplianceSnapshot(renderTarget, skip_cache: true);
                    WritePng(Path.Combine(baseDir, "3D", fileName), threeD, id, "3D");
                    UnityEngine.Object.Destroy(threeD);
                }
            }
            finally
            {
                if (iconClone != null) iconClone.Dispose();
            }
        }

        // A throwaway copy of an appliance prefab with its provider icon made visible, for
        // the dump renders only.  RenderObject is what gets rendered; Dispose destroys the
        // clone and every material instance the icon assignment created on it.  Nothing on
        // the prefab asset or in any shared material/texture cache is ever modified here.
        private sealed class ProviderIconClone : IDisposable
        {
            public GameObject RenderObject;

            // Icon renderers on the clone whose material we instantiated - destroyed in
            // Dispose so they cannot leak between dumps.
            public readonly List<MeshRenderer> iconRenderers = new List<MeshRenderer>();

            public void Dispose()
            {
                if (RenderObject == null) return;
                foreach (MeshRenderer renderer in iconRenderers)
                {
                    // The instance created by .material on the CLONE - destroying it can
                    // never affect the prefab asset or the shared "Flat Image" material.
                    if (renderer != null) UnityEngine.Object.DestroyImmediate(renderer.material);
                }
                UnityEngine.Object.DestroyImmediate(RenderObject);
                RenderObject = null;
            }
        }

        // Reproduces Kitchen.ItemSourceView.UpdateData on a clone of the prefab:
        //   Renderer.gameObject.SetActive(true);
        //   Renderer.material.SetTexture("_Image", PrefabSnapshot.GetSnapshot(GetPrefab(IconPrefab)));
        // where IconPrefab is the provided item id the view's update system takes from
        // CItemProvider (provider.ProvidedItem; for a base appliance that is its serialized
        // item, exposed as DefaultProvidedItem).  Icon renderers are found by duck-typing the
        // prefab: any MeshRenderer whose shared material has the _Image property (the "Flat
        // Image" material every icon Quad uses).  The game's own cached item snapshot is used
        // as the texture - literally the same Texture2D the in-game icon displays.  Returns
        // null (and changes nothing) when the appliance has no icon to draw.
        private static ProviderIconClone CreateProviderIconClone(GameObject prefab, int id)
        {
            if (!RenderProviderIcons) return null;

            int itemID = 0;
            Appliance appliance = GameData.Main.Get(id) as Appliance;
            if (appliance != null && appliance.Properties != null)
            {
                foreach (IApplianceProperty property in appliance.Properties)
                {
                    if (property is CItemProvider provider && provider.DefaultProvidedItem != 0)
                    {
                        itemID = provider.DefaultProvidedItem;
                        break;
                    }
                }
            }
            if (itemID == 0) return null;   // no provider item -> the game would show no icon either

            GameObject itemPrefab;
            try
            {
                itemPrefab = GameData.Main.GetPrefab(itemID);
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: id " + id + " provides item " + itemID + " but that item has no prefab - rendering without the provider icon. " + ex.Message);
                return null;
            }
            if (itemPrefab == null)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: id " + id + " provides item " + itemID + " with a null prefab - rendering without the provider icon.");
                return null;
            }

            // The same call ItemSourceView makes (cache included - this is the texture the
            // in-game icon shows).  Never destroy it: it belongs to PrefabSnapshot's cache.
            Texture2D icon = PrefabSnapshot.GetSnapshot(itemPrefab);
            if (icon == null) return null;

            // Find the icon renderers on the PREFAB first (read-only), so we know whether
            // there is an icon at all before cloning anything.
            List<MeshRenderer> prefabIconRenderers = new List<MeshRenderer>();
            foreach (MeshRenderer renderer in prefab.GetComponentsInChildren<MeshRenderer>(includeInactive: true))
            {
                if (renderer.sharedMaterial != null && renderer.sharedMaterial.HasProperty(IconImageProperty))
                    prefabIconRenderers.Add(renderer);
            }
            if (prefabIconRenderers.Count == 0)
            {
                // Has a provider item but no icon renderer in the prefab - nothing extra is
                // drawn in game either (ItemSourceView's Renderer reference would be null).
                return null;
            }

            // Clone, then apply the icon to the CLONE only.  The material instances created
            // here belong to the clone and die with it (Dispose destroys them explicitly so
            // they do not leak between dumps).
            ProviderIconClone result = new ProviderIconClone
            {
                RenderObject = UnityEngine.Object.Instantiate(prefab),
            };
            result.RenderObject.name = prefab.name + " (PUT provider icon)";

            // Match each prefab icon renderer to its clone counterpart by hierarchy path
            // (Transform.Find with the full path; duplicates by name are still disambiguated
            // because the path includes every ancestor name).
            foreach (MeshRenderer source in prefabIconRenderers)
            {
                Transform cloneTransform = result.RenderObject.transform.Find(GetHierarchyPath(source.transform));
                MeshRenderer cloneRenderer = cloneTransform != null ? cloneTransform.GetComponent<MeshRenderer>() : null;
                if (cloneRenderer == null) continue;
                cloneRenderer.gameObject.SetActive(true);   // the Quads ship inactive in the prefab
                cloneRenderer.material.SetTexture(IconImageProperty, icon);   // instantiates on the clone
                result.iconRenderers.Add(cloneRenderer);
            }

            if (result.iconRenderers.Count == 0)
            {
                result.Dispose();
                return null;
            }
            PlateUpTool_Integration.TDbg("Graphic dump: id " + id + " has the provider icon (item " + itemID + ") - " + result.iconRenderers.Count + " icon renderer(s) rendered with the item snapshot.");
            return result;
        }

        // Path of a transform relative to its root (root name excluded), for Transform.Find
        // on the clone: "Quad" for a direct child, "Fridge/Quad" for a grandchild, etc.
        private static string GetHierarchyPath(Transform transform)
        {
            string path = transform.name;
            Transform current = transform.parent;
            List<string> names = new List<string>();
            while (current != null && current.parent != null)
            {
                names.Insert(0, current.name);
                current = current.parent;
            }
            foreach (string name in names) path = name + "/" + path;
            return path;
        }

        // Whether DumpId renders under SnapshotLightBoost (see that class for what and why).
        public static bool MatchExampleLighting = true;

        // Snapshot-light correction, fitted from the dev team's Counter example vs the in-game
        // render (dumpgraphics fit.py / score.py / mixture.py).  Diagnostic renders proved the
        // icons are lit solely by the game's dedicated "Snapshot Lighting" directional light:
        // rendering with only that light is byte-identical to the base render, and the scene
        // light alone renders black.  Best measured configuration is intensity-only: x1.25
        // left a per-channel residual of (1.0014, 1.0191, 1.0374), and x1.274 landed at
        // meanL1 3.4/765 with residual p95 0.0098 (vs 47.4/0.041 uncorrected).  Both obvious
        // refinements measured WORSE and were reverted: a colour tilt on top of x1.274 scored
        // 3.95, and bumping to x1.282 (the geometric mean of the remaining fit) scored 4.37 -
        // the byte-space metric is dominated by the red channel of the brown wood, which
        // responds sub-linearly, so more intensity is not more accurate.  x1.274 stands.
        private const float SnapshotLightIntensityFactor = 1.274f;

        // The 2D top-down render needs its own extra brightness on top of the boost.  Diagnostic
        // renders proved the 2D view is lit solely by "Snapshot Lighting" too (base is
        // byte-identical to snapshot-only; scene-only is black), and two runs of the same
        // uniform config reproduced fitK to 4 decimals - the system is stable.  The uniform
        // x1.127 total (1.274 x 1.127 ~ 1.436) leaves fitK (0.9963, 1.0561, 1.0215): red on
        // target, green ~5.5% dark, blue ~2% dark.  The tint below is that fit applied per
        // channel (light response measured linear for red, within ~3% for green/blue).
        private const float TwoDIntensityFactor = 1.127f;
        private const float TwoDLightTintR = 0.996f;
        private const float TwoDLightTintG = 1.056f;
        private const float TwoDLightTintB = 1.022f;

        // Temporarily brightens every light with "Snapshot" in its name to the fitted values,
        // and restores the originals on Dispose.  Applied at the light level (not as a post
        // multiply) so shadows and speculars stay physically consistent.  extraIntensity and
        // extraTint scale the boost for one render only - the 2D pass has its own intensity
        // offset, both passes currently use a white tint.
        private sealed class SnapshotLightBoost : IDisposable
        {
            private readonly Light[] lights;
            private readonly Color[] colors;
            private readonly float[] intensities;

            public SnapshotLightBoost(float extraIntensity, Color extraTint)
            {
                List<Light> found = new List<Light>();
                foreach (Light light in UnityEngine.Object.FindObjectsOfType<Light>())
                {
                    if (light.name.IndexOf("Snapshot", StringComparison.OrdinalIgnoreCase) >= 0)
                        found.Add(light);
                }
                if (found.Count == 0)
                {
                    PlateUpTool_Integration.TWarn("Graphic dump: no light with 'Snapshot' in its name found - rendering without the example lighting match.");
                }
                lights = found.ToArray();
                colors = new Color[lights.Length];
                intensities = new float[lights.Length];
                for (int i = 0; i < lights.Length; i++)
                {
                    colors[i] = lights[i].color;
                    intensities[i] = lights[i].intensity;
                    Color c = lights[i].color;
                    lights[i].color = new Color(c.r * extraTint.r, c.g * extraTint.g, c.b * extraTint.b, c.a);
                    lights[i].intensity *= SnapshotLightIntensityFactor * extraIntensity;
                }
            }

            public void Dispose()
            {
                for (int i = 0; i < lights.Length; i++)
                {
                    lights[i].color = colors[i];
                    lights[i].intensity = intensities[i];
                }
            }
        }

        // The game's encoder, the same call the game itself makes when it saves icon PNGs
        // (ImageConversion.EncodeToPNG), which is what keeps the bytes identical.
        private static void WritePng(string path, Texture2D texture, int id, string which)
        {
            if (texture == null)
                throw new InvalidOperationException(which + " snapshot came back null");

            byte[] png = ImageConversion.EncodeToPNG(texture);
            if (png == null || png.Length == 0)
                throw new InvalidOperationException(which + " PNG encode failed for id " + id);

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, png);
        }

        // The 2D top-down icon render exactly as DumpId makes it (128x128, straight down,
        // zoomed-out orthographic window, night fade zeroed), callable repeatedly with the
        // lighting knobs changed in between.
        private static Texture2D RenderAppliance2D(GameObject prefab)
        {
            float nightFade = Shader.GetGlobalFloat(NightFadeProperty);
            Shader.SetGlobalFloat(NightFadeProperty, 0f);
            try
            {
                Quaternion rotation = Quaternion.LookRotation(new Vector3(0f, 0f, 1f), Vector3.up);
                SnapshotTexture shot = Snapshot.RenderPrefabToTexture(128, 128, prefab, rotation, TwoDOrthoSize, TwoDOrthoSize);
                return shot.Snapshot;
            }
            finally
            {
                Shader.SetGlobalFloat(NightFadeProperty, nightFade);
            }
        }

        // Base output folder: PUT_GRAPHICS_DIR when set, else persistentDataPath\PlateUpTool.
        private static string GetBaseDirectory()
        {
            string env = Environment.GetEnvironmentVariable("PUT_GRAPHICS_DIR");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(Application.persistentDataPath, "PlateUpTool");
        }

        // Id selection when the menu button is pressed:
        //   1. ids.txt (one id per line, '#' comments) if present, as always;
        //   2. otherwise DefaultIds when OnlyDefaultIds is true - the hand-picked handful;
        //   3. otherwise every appliance in the game data, mirroring PUT_Exporter's
        //      ReallyDumpAppliances, minus the entries with no name and minus any without a
        //      prefab (there is nothing to render for those and they would just be failures).
        private static List<int> ReadIds(string baseDir)
        {
            List<int> ids = new List<int>();
            string file = Path.Combine(baseDir, "ids.txt");
            if (File.Exists(file))
            {
                foreach (string raw in File.ReadAllLines(file))
                {
                    string line = raw.Split('#')[0].Trim();
                    if (line.Length == 0) continue;
                    int id;
                    if (int.TryParse(line, out id)) ids.Add(id);
                    else PlateUpTool_Integration.TWarn("Graphic dump: ignoring unparseable line in ids.txt: " + line);
                }
                return ids;
            }

            if (OnlyDefaultIds)
            {
                ids.AddRange(DefaultIds);
                return ids;
            }

            foreach (Appliance appliance in GameData.Main.Get<Appliance>())
            {
                if (appliance == null) continue;
                if (string.IsNullOrWhiteSpace(ResolveName(appliance))) continue;   // "ignore any where the Name is empty"
                if (!GameData.Main.Prefabs.ContainsKey(appliance.ID)) continue;    // no prefab -> nothing to render
                ids.Add(appliance.ID);
            }
            return ids;
        }

        // The name the dev team's files use: the appliance's localised display name
        // (e.g. "Copying Desk").  LocalisedGameDataObject.Localisation is filled in when the
        // game data loads, so it is normally ready here; anything unusual falls back to the
        // GDO's own name so a dump never dies over a label.  Also used by ReadIds to decide
        // which appliances to skip in the dump-everything mode (empty name = skip).
        private static string ResolveName(GameDataObject gdo)
        {
            Appliance appliance = gdo as Appliance;
            if (appliance != null && appliance.Localisation != null && !string.IsNullOrEmpty(appliance.Localisation.Name))
                return StripSourcePrefix(appliance.Localisation.Name);
            return StripSourcePrefix(gdo.name);
        }

        // Some names arrive as "Source - <name>" (the dev team's own labelling on localised
        // entries); the dump file names should not carry it.
        private static string StripSourcePrefix(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            const string prefix = "Source - ";
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return name.Substring(prefix.Length).Trim();
            return name;
        }

        // A display name is somebody's label, not a file name: strip what Windows refuses and
        // trim the edges so "{id} - {name}.png" stays a valid path.
        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "unnamed";
            char[] invalid = Path.GetInvalidFileNameChars();
            char[] clean = name.ToCharArray();
            for (int i = 0; i < clean.Length; i++)
            {
                if (Array.IndexOf(invalid, clean[i]) >= 0 || clean[i] == '\0')
                    clean[i] = '_';
            }
            return new string(clean).Trim().TrimEnd('.');
        }
    }
}
