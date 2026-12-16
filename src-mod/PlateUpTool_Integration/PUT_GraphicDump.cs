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
//     Application.persistentDataPath\PlateUpTool, with "3D" and "2D" subfolders inside.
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
//
// Ghost appliances: the four "ghostly" appliances (Ghostly Rolling Pin, Ghost Knife, Ghostly
// Clipboard, Ghost Scrubber) are prefabs of a whole ghost character (a MorphmanPlus rig: the
// ghost body is a SkinnedMeshRenderer on the "Body" node, the tool it holds hangs off a hand
// bone).  Dumping them raw only ever showed the tool: the ghost body is drawn with materials
// that depend on the game's Ghosts-layer render setup (the "Outlines Only" URP shader plus a
// vertex-colour prepass), which the snapshot camera never feeds - the body renders as zero
// pixels.  DumpId therefore handles ghost prefabs on a THROWAWAY CLONE too (same dispose
// discipline as the provider-icon clone):
//   * poses the rig's Animator(s) the way the game's own ApplianceView does
//     (Animator.Update(0f) on an AlwaysAnimate animator);
//   * attaches the sheet costume the ghost wears in game - "Ghost Hat - Transparent", a
//     Hat-type PlayerCosmetic flagged DisableInGame (the internal ghost sheet, not a
//     player-selectable costume; the appliance prefab asset has no such child) - pulled
//     from the game's costume catalogue (GameData.Main), so the dump never depends on what
//     happens to be in the current restaurant.  The costume's skinned-mesh bones are bound
//     to the clone's own armature (the game's own PlayerOutfitComponent.SetupBones, plus a
//     name-based rebind as a safety net): Unity's Instantiate only remaps references that
//     point inside the instantiated subtree, so the copy would otherwise stay skinned to
//     the costume prefab's own placeholder armature and render far away from the clone;
//   * swaps the prepass-dependent ghost materials on the clone for a flat translucent
//     "Universal Render Pipeline/Unlit" material tinted from the original's _Color0 - the
//     in-game ghost reads as a flat see-through tint (the floor shows through it), and a lit
//     shader would paint light shading onto it instead.  The costume's own "Simple
//     Transparent" sheet material and the held tool's ordinary materials render fine under
//     the snapshot camera and are kept exactly as the game has them.
// Only the sheet-wearing ghosts get a sheet: a MorphmanPlus character rig that the game
// data ALSO marks as an automated helper (a Kitchen.CAutomatedInteractor property - all
// four ghosts carry it; the host stand and buffet counters, whose rigs are the visible
// host NPC / serving figure, and the plants/decorations do not).  The 3D view's 180
// degree turn is limited to those same ghosts.  The prefab asset is never touched.
// RenderGhostAppliances = false turns the clone/pose handling off; GhostMaterialFallback =
// false keeps the original (invisible-in-snapshot) materials but still poses the rig.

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

        // Whether DumpId handles ghost-appliance prefabs (see the file header): a prefab with
        // any ACTIVE SkinnedMeshRenderer is treated as a ghost/animated character.  Ordinary
        // appliances have no skinned meshes at all, so this never changes their output; a
        // handful of other animated props (swaying plants, buffet counters, host stand,
        // decorations) also match and get posed like before.  On those the rig is posed and
        // the prepass-dependent ghost materials get the unlit translucent fallback; the
        // sheet costume (from the game's costume catalogue) and the 3D 180 degree turn go
        // only to the sheet-wearing ghosts - character rigs the game data marks as automated
        // helpers (see IsAutomatedHelper).
        public static bool RenderGhostAppliances = true;

        // Whether the ghost body's prepass-dependent materials ("Outlines Only" / "Player -
        // Ghost") are swapped on the clone for the flat translucent unlit material (see the
        // file header for why the originals can never render under the snapshot camera).  Set
        // false to keep the originals - the ghost will then render tool-only, exactly like the
        // raw dump did.
        public static bool GhostMaterialFallback = true;

        // The name of the game's custom URP shader the ghost bodies are drawn with.  Matched
        // by shader name (duck-typing, no hard assembly dependency) when deciding which
        // materials on the clone need the fallback.
        private const string GhostShaderName = "Outlines Only";

        // The sheet costume the ghostly appliances wear in game: "Ghost Hat - Transparent", a
        // Hat-type PlayerCosmetic flagged DisableInGame (the internal ghost sheet, not a
        // player-selectable costume - the separate "Ghost Hat" costume is a normal hat).  Its
        // id and asset name are read from the game data dump; the id is tried first and the
        // name is the fallback in case the id ever shifts between game versions.
        private const string GhostSheetCostumeName = "Ghost Hat - Transparent";
        private const int GhostSheetCostumeId = 1601535819;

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
            DumpClone iconClone = CreateProviderIconClone(prefab, id);

            // Ghost appliances (see the file header): ghost/animated character prefabs get the
            // same throwaway-clone treatment - rig posed, skinned meshes force-updated, and
            // the snapshot-invisible "Outlines Only" body materials swapped for a translucent
            // ghost material.  Only when there is no icon clone (none of the ghost appliances
            // provide items, so in practice the two never overlap).
            DumpClone ghostClone = iconClone != null ? null : CreateGhostClone(prefab, id);

            GameObject renderTarget = prefab;
            if (iconClone != null) renderTarget = iconClone.RenderObject;
            else if (ghostClone != null) renderTarget = ghostClone.RenderObject;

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

                // The sheet's face points away from the snapshot camera: turn the ghost 180
                // degrees around the vertical axis for the 3D view only - and only for the
                // sheet-wearing ghosts, so other character rigs (host stand, buffet counters)
                // keep the game's own orientation.  The 2D top-down dump above is already
                // captured, so it keeps the game's own orientation either way.
                // The turn has to happen INSIDE the hierarchy: Snapshot.RenderPrefabToTexture
                // renders its own Instantiate of the clone and forces the ROOT rotation to a
                // fixed isometric orientation, erasing any root turn.  Rotating the rig root
                // turns the posed bones, and with them the skinned body, the sheet costume
                // (skinned to the same bones) and the held tool.  The turn is about the rig's
                // OWN vertical axis (local Y): the forced root orientation tilts the character
                // in snapshot world space, so a world-Y turn would wobble it instead.
                if (ghostClone != null && ghostClone.SheetWearer)
                {
                    foreach (Transform t in ghostClone.RenderObject.GetComponentsInChildren<Transform>(includeInactive: true))
                    {
                        if (t.name == "MorphmanPlus")
                        {
                            t.rotation = t.rotation * Quaternion.Euler(0f, 180f, 0f);
                            break;
                        }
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
                if (ghostClone != null) ghostClone.Dispose();
            }
        }

        // A throwaway copy of an appliance prefab used for one dump only (provider-icon and
        // ghost handling share this container).  RenderObject is what gets rendered; Dispose
        // destroys the clone, every material instance the icon assignment created on it, and
        // any runtime-built replacement materials.  Nothing on the prefab asset or in any
        // shared material/texture cache is ever modified here.
        private sealed class DumpClone : IDisposable
        {
            public GameObject RenderObject;

            // Whether this clone is a sheet-wearing ghost (character rig + automated-helper
            // marker, see CreateGhostClone): the 3D view's 180 degree turn and the sheet
            // costume belong to those only - other animated rigs keep the game's own look.
            public bool SheetWearer;

            // Icon renderers on the clone whose material we instantiated - destroyed in
            // Dispose so they cannot leak between dumps.
            public readonly List<MeshRenderer> iconRenderers = new List<MeshRenderer>();

            // Materials we created ourselves (ghost fallback bodies) - destroyed in Dispose.
            public readonly List<Material> ownedMaterials = new List<Material>();

            public void Dispose()
            {
                if (RenderObject == null) return;
                foreach (MeshRenderer renderer in iconRenderers)
                {
                    // The instance created by .material on the CLONE - destroying it can
                    // never affect the prefab asset or the shared "Flat Image" material.
                    if (renderer != null) UnityEngine.Object.DestroyImmediate(renderer.material);
                }
                foreach (Material material in ownedMaterials)
                {
                    if (material != null) UnityEngine.Object.DestroyImmediate(material);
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
        private static DumpClone CreateProviderIconClone(GameObject prefab, int id)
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
            DumpClone result = new DumpClone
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

        // Ghost/animated appliance handling (see the file header).  A prefab with any ACTIVE
        // SkinnedMeshRenderer is a ghost/animated character - the four sheet-wearing ghostly
        // appliances plus a handful of other animated props (plants, buffet counters,
        // decorations).  Returns null - changing nothing - when there is nothing to do;
        // otherwise a posed, material-fixed clone for the dump renders.
        private static DumpClone CreateGhostClone(GameObject prefab, int id)
        {
            if (!RenderGhostAppliances) return null;

            // Read-only scan of the prefab first: no active skinned mesh -> no ghost body ->
            // nothing special needed (the vast majority of appliances land here).  NOTE: the
            // "active" test must walk the activeSelf chain by hand - GameObject.activeInHierarchy
            // is FALSE for objects that belong to a prefab ASSET (they are not part of any
            // loaded scene hierarchy), which made this scan report zero active bodies for the
            // ghost rigs even though their "Body" renderers ship active.
            int totalSkinned = 0;
            int activeSkinned = 0;
            foreach (SkinnedMeshRenderer renderer in prefab.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true))
            {
                totalSkinned++;
                if (PrefabActive(renderer.transform)) activeSkinned++;
            }
            if (totalSkinned == 0) return null;   // ordinary appliance, no skinned meshes at all
            if (activeSkinned == 0)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: id " + id + " (" + prefab.name + ") has " + totalSkinned + " skinned mesh(es) but none active - rendered without ghost handling.");
                return null;
            }

            // A sheet-wearer is a MorphmanPlus character rig that the game data ALSO marks as
            // an automated helper (Kitchen.CAutomatedInteractor) - the four spooky ghost
            // helpers.  The rig check alone is not enough: the host stand and the buffet
            // counters carry visible character rigs too (the host NPC, the serving figure),
            // and those must stay sheet-free.  Props without a rig (plants, decorations) and
            // rigs without the helper marker get no costume and no 3D turn.
            bool characterRig = HasGhostCharacterRig(prefab);
            bool sheetWearer = characterRig && IsAutomatedHelper(id);

            DumpClone result = new DumpClone
            {
                RenderObject = UnityEngine.Object.Instantiate(prefab),
            };
            result.RenderObject.name = prefab.name + " (PUT ghost)";
            result.SheetWearer = sheetWearer;

            // 1. Pose the rig.  The snapshot render happens in the same frame the clone is
            //    created, so the Animators never run on their own (and would be culled anyway -
            //    the clone is not on any camera).  ApplianceView poses appliances the same way
            //    (Animator.Play + Animator.Update(0f)); AlwaysAnimate makes Update(0f) evaluate
            //    the default state instead of skipping a culled animator.  (This game build's
            //    UnityEngine names the culling property "cullingMode" - there is no cullingType.)
            foreach (Animator animator in result.RenderObject.GetComponentsInChildren<Animator>(includeInactive: true))
            {
                if (!PrefabActive(animator.transform)) continue;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.Update(0f);
            }

            // 1c. The sheet costume.  The ghostly appliances wear a sheet in game: the
            //     "Ghost Hat - Transparent" costume.  Its semi-transparent meshes ARE the
            //     sheet that makes the ghost look like a ghost.  It is pulled from the
            //     game's costume catalogue (GameData.Main), so the dump never depends on
            //     what happens to be in the current restaurant.  The costume is destroyed
            //     together with the clone, and its skinned-mesh bones end up bound to the
            //     clone's own armature (SetupBones + RebindCostumeBones) so the sheet
            //     follows the posed body.
            bool costumeAttached = false;
            try
            {
                GameObject costume = null;
                if (sheetWearer)
                {
                    // The Visual is authored around the character rig, so place it at the
                    // clone root with an identity transform - the sheet is skinned, so its
                    // rendered position comes from the bones, not from where the costume
                    // node sits.
                    PlayerCosmetic sheet = FindGhostSheetCostume();
                    if (sheet != null && sheet.Visual != null)
                    {
                        // Find the ghost body renderer BEFORE instantiating the costume -
                        // afterwards GetComponentsInChildren would pick up the costume's
                        // own meshes too.
                        SkinnedMeshRenderer body = FindGhostBodyRenderer(result.RenderObject);
                        costume = UnityEngine.Object.Instantiate(sheet.Visual);
                        costume.name = sheet.Visual.name + " (PUT ghost costume)";
                        costume.transform.SetParent(result.RenderObject.transform, worldPositionStays: false);
                        costume.transform.localPosition = Vector3.zero;
                        costume.transform.localRotation = Quaternion.identity;
                        costume.transform.localScale = Vector3.one;

                        // Seat the sheet on the clone's skeleton the way the game's own
                        // costume system does (PlayerCosmeticSubview.AddAttachment ->
                        // PlayerOutfitComponent.SetupBones).  That binding is positional
                        // (bones assigned straight from the body renderer), so it works even
                        // if bone names differ; the name-based rebind below is the safety
                        // net for renderers SetupBones did not cover.
                        PlayerOutfitComponent outfit = costume.GetComponent<PlayerOutfitComponent>();
                        if (outfit != null && body != null)
                        {
                            outfit.SetupBones(body);
                        }
                    }
                    else
                    {
                        PlateUpTool_Integration.TWarn("Graphic dump: id " + id + " ghost costume: '" + GhostSheetCostumeName + "' not found in the game data - dumping the bare rig.");
                    }
                }

                if (costume != null)
                {
                    costumeAttached = true;
                    RebindCostumeBones(costume, result.RenderObject, id);
                }
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: id " + id + " ghost costume: attach failed: " + ex.Message);
            }

            // 1b. Same cleanup KitchenMode's ApplianceGhostView.UpdateData does on its ghost
            //     container: NavMeshObstacles off (the clone is throwaway, but a live obstacle
            //     in the scene would only confuse things), and particle/VFX renderers disabled -
            //     the ghost rigs carry e.g. a "Knife Glint" VFX that would not survive the
            //     snapshot render anyway.
            foreach (UnityEngine.AI.NavMeshObstacle obstacle in result.RenderObject.GetComponentsInChildren<UnityEngine.AI.NavMeshObstacle>(includeInactive: true))
            {
                obstacle.enabled = false;
            }
            foreach (Renderer renderer in result.RenderObject.GetComponentsInChildren<Renderer>(includeInactive: true))
            {
                if (renderer.GetComponent<UnityEngine.VFX.VisualEffect>() != null) renderer.enabled = false;
            }

            // 2. No explicit skinned-mesh bake step: this game build's UnityEngine strips
            //    SkinnedMeshRenderer.UpdateBounds/UpdateGeometricBounds/ForceUpdateVertices out
            //    of the shipped assemblies (they are absent at runtime too, so reflection could
            //    not call them either).  That is fine - once the bones above are posed, Unity
            //    recomputes the skinned bounds and vertices from those bones itself during the
            //    snapshot camera's culling/draw phase, so the body draws correctly without it.

            // 3. Material fallback: the prefab's own ghost materials ("Outlines Only" /
            //    "Player - Ghost") cannot reproduce the in-game look under the snapshot camera
            //    (they depend on the Ghosts-layer vertex-colour prepass / ghost-view setup -
            //    see file header), so prepass-dependent ghost-body materials get a pale
            //    translucent emission material we build ourselves.  Materials that render fine
            //    on their own (the sheet costume's "Simple Transparent" variant, the held
            //    tool's ordinary materials) are kept exactly as the game has them.  Only the
            //    CLONE's renderers are touched; the prefab's sharedMaterials stay put.
            if (GhostMaterialFallback)
            {
                foreach (SkinnedMeshRenderer renderer in result.RenderObject.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true))
                {
                    if (!PrefabActive(renderer.transform)) continue;
                    Material[] originals = renderer.sharedMaterials;
                    bool anyGhostMaterial = false;
                    foreach (Material material in originals)
                    {
                        if (IsGhostBodyMaterial(material))
                        {
                            anyGhostMaterial = true;
                            break;
                        }
                    }
                    if (!anyGhostMaterial) continue;   // ordinary materials (the held tool etc.) - left alone

                    Material replacement = CreateGhostFallbackMaterial(originals);
                    if (replacement == null) continue;
                    result.ownedMaterials.Add(replacement);
                    Material[] swapped = new Material[originals.Length];
                    for (int i = 0; i < originals.Length; i++)
                    {
                        swapped[i] = IsGhostBodyMaterial(originals[i]) ? replacement : originals[i];
                    }
                    renderer.sharedMaterials = swapped;
                }
            }

            PlateUpTool_Integration.TDbg("Graphic dump: id " + id + " (" + prefab.name + ") is a ghost/animated appliance - rendered from a posed clone" + (costumeAttached ? " with the sheet costume from the costume catalogue" : sheetWearer ? " (no sheet costume available - bare rig)" : characterRig ? " (character rig, but not a sheet-wearing ghost - bare)" : " (not a sheet-wearing rig - bare)") + (GhostMaterialFallback ? " and ghost material fallback." : "."));
            return result;
        }

        // Rebind the costume's skinned-mesh bones onto the clone's own armature so the sheet
        // follows the posed body.  Unity's Instantiate only remaps references that point
        // inside the instantiated subtree, so a copied costume's meshes are still skinned to
        // the costume prefab's own placeholder armature.  Bones that belong to the clone's
        // OWN rig (under the clone, but not under the costume) are kept; anything else is
        // rebound to the identically-named bone under the clone's armature, which was already
        // posed in step 1.  PlayerOutfitComponent.SetupBones has usually already bound the
        // sheet's renderers positionally; this pass only mops up the ones it missed.
        private static void RebindCostumeBones(GameObject costume, GameObject clone, int id)
        {
            Transform cloneArmature = null;
            foreach (Transform t in clone.GetComponentsInChildren<Transform>(includeInactive: true))
            {
                if (t.name == "Armature" && t.parent != null && t.parent.name == "MorphmanPlus") { cloneArmature = t; break; }
            }
            if (cloneArmature == null)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: id " + id + " ghost costume: clone has no 'MorphmanPlus/Armature' - cannot rebind costume bones.");
                return;
            }
            Dictionary<string, Transform> boneMap = CollectBoneMap(cloneArmature);
            Transform cloneRoot = clone.transform;
            Transform costumeRoot = costume.transform;
            int orphaned = 0;
            foreach (SkinnedMeshRenderer smr in costume.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true))
            {
                if (!PrefabActive(smr.transform)) continue;
                Transform[] bones = smr.bones;
                if (bones == null) continue;
                Transform[] fixedBones = new Transform[bones.Length];
                bool rebound = false;
                for (int i = 0; i < bones.Length; i++)
                {
                    Transform bone = bones[i];
                    // Keep bones that are part of the clone's own rig; rebind bones from the
                    // costume's placeholder armature (under the costume subtree).
                    if (bone != null && IsUnder(bone, cloneRoot) && !IsUnder(bone, costumeRoot))
                    {
                        fixedBones[i] = bone;
                        continue;
                    }
                    Transform match = null;
                    if (bone != null) boneMap.TryGetValue(bone.name, out match);
                    fixedBones[i] = match != null ? match : bone;
                    if (match != null) rebound = true;
                    else orphaned++;
                }
                if (rebound) smr.bones = fixedBones;
                // rootBone: only rebind when it points outside the clone.  One under the
                // costume's placeholder armature is kept as-is - that is how the approved
                // ghost graphics were produced.
                Transform rootBone = smr.rootBone;
                if (rootBone != null && !IsUnder(rootBone, cloneRoot))
                {
                    Transform rb = null;
                    if (boneMap.TryGetValue(rootBone.name, out rb)) smr.rootBone = rb;
                }
            }
            if (orphaned > 0)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: id " + id + " ghost costume: " + orphaned + " bone(s) had no match under the clone's armature - the sheet may render misplaced.");
            }
        }

        // Whether the prefab/clone is a MorphmanPlus character rig with an active skinned
        // body.  All four ghostly appliances are - but so are the host stand and the buffet
        // counters (their rigs are the visible host NPC / serving figure), so the rig check
        // alone does NOT make something a sheet-wearer; IsAutomatedHelper narrows it down.
        private static bool HasGhostCharacterRig(GameObject obj)
        {
            foreach (Transform t in obj.GetComponentsInChildren<Transform>(includeInactive: true))
            {
                if (t.name != "MorphmanPlus") continue;
                foreach (SkinnedMeshRenderer smr in t.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true))
                {
                    if (PrefabActive(smr.transform)) return true;
                }
            }
            return false;
        }

        // Whether the game data marks this appliance as an automated helper - a
        // Kitchen.CAutomatedInteractor in its Properties list.  This is the game's own
        // signal for "a character that acts on appliances in front of it", and all four
        // sheet-wearing ghosts ("Spooky Helper" section) carry it.  None of the other
        // animated props do: the host stand (CApplianceHostStand), the buffet counters
        // (CProvidesBuffet) and the plants/decorations carry different properties or none.
        // (Auto Plater / Combiner / Portioner also carry the marker, but they have no active
        // skinned rig at all, so HasGhostCharacterRig already excludes them.)
        private static bool IsAutomatedHelper(int id)
        {
            Appliance appliance;
            if (GameData.Main == null || !GameData.Main.TryGet(id, out appliance) || appliance.Properties == null) return false;
            foreach (IApplianceProperty property in appliance.Properties)
            {
                if (property is CAutomatedInteractor) return true;
            }
            return false;
        }

        // The ghost body's SkinnedMeshRenderer - the skeleton source PlayerOutfitComponent
        // .SetupBones binds the sheet's meshes to (the game's own costume system passes the
        // character's body renderer the same way).  Prefers the rig's "Body" node; falls
        // back to the first active skinned mesh on the object.  Must be called BEFORE the
        // costume is instantiated, or the costume's own meshes would be candidates too.
        private static SkinnedMeshRenderer FindGhostBodyRenderer(GameObject obj)
        {
            SkinnedMeshRenderer fallback = null;
            foreach (SkinnedMeshRenderer smr in obj.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true))
            {
                if (!PrefabActive(smr.transform)) continue;
                if (smr.name == "Body") return smr;
                if (fallback == null) fallback = smr;
            }
            return fallback;
        }

        // The sheet costume from the game's costume catalogue, scene-independently: looked up
        // by its known id first, then by asset name in case the id ever shifts between game
        // versions.  Null when the game data does not carry it (then the bare rig is dumped,
        // with a warning).
        private static PlayerCosmetic FindGhostSheetCostume()
        {
            try
            {
                GameData data = GameData.Main;
                if (data == null) return null;
                PlayerCosmetic sheet;
                if (data.TryGet<PlayerCosmetic>(GhostSheetCostumeId, out sheet)) return sheet;
                foreach (PlayerCosmetic cosmetic in data.Get<PlayerCosmetic>())
                {
                    if (cosmetic != null && cosmetic.name == GhostSheetCostumeName) return cosmetic;
                }
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: ghost costume catalogue lookup failed: " + ex.Message);
            }
            return null;
        }

        // Name -> Transform map of a subtree (first writer wins on duplicate names), used to
        // rebind the costume's skinned-mesh bones onto the clone's own armature.
        private static Dictionary<string, Transform> CollectBoneMap(Transform root)
        {
            Dictionary<string, Transform> map = new Dictionary<string, Transform>();
            foreach (Transform t in root.GetComponentsInChildren<Transform>(includeInactive: true))
            {
                if (!map.ContainsKey(t.name)) map[t.name] = t;
            }
            return map;
        }

        // Whether transform t is t's ancestor chain's member "ancestor" (t itself included).
        private static bool IsUnder(Transform t, Transform ancestor)
        {
            for (Transform p = t; p != null; p = p.parent)
            {
                if (p == ancestor) return true;
            }
            return false;
        }

        // Whether a transform is active in its own hierarchy - the activeSelf chain walked by
        // hand.  GameObject.activeInHierarchy cannot be used on prefab ASSETS (objects that
        // were never instantiated into a scene report false no matter what), and DumpId scans
        // both prefab assets and scene clones with the same helper.
        private static bool PrefabActive(Transform transform)
        {
            while (transform != null)
            {
                if (!transform.gameObject.activeSelf) return false;
                transform = transform.parent;
            }
            return true;
        }

        // Whether a material is one of the game's ghost-body materials, i.e. one that renders
        // the ghost appliance's body and cannot reproduce its in-game look under the snapshot
        // camera.  Two families exist on the ghost rigs:
        //   - "Outlines Only": depends on the Ghosts-layer vertex-colour prepass (file header);
        //   - "Player - Ghost" / "Player - Ghost Visible": the game's own ghost-player body
        //     materials.  The rig's active Body skinned mesh carries "Player - Ghost" over the
        //     ordinary chibi character body mesh (same bounds as the game's other ~80 "Body"
        //     meshes), so without a swap the dump shows a solid, shaded, human-looking body -
        //     in-game that body is drawn semi-transparent and ghost-tinted instead (the
        //     restaurant swaps ghost bodies to GhostReplaceMaterial*, see KitchenMode's
        //     ApplianceGhostView).  The tools held in the ghost's hands use ordinary materials
        //     (e.g. "Metal- Shiny"/"Wood - Dark") and are deliberately left alone.
        private static bool IsGhostBodyMaterial(Material material)
        {
            if (material == null) return false;
            string shaderName = null;
            try { if (material.shader != null) shaderName = material.shader.name; } catch { }

            // "Outlines Only" needs the Ghosts-layer vertex-colour prepass - it renders
            // nothing (or solid garbage) under the snapshot camera, so it always swaps.
            if (shaderName == GhostShaderName) return true;

            string name = material.name;
            if (name != "Player - Ghost" && name != "Player - Ghost Visible") return false;

            // The sheet costume's "White" mesh carries "Player - Ghost Visible" on
            // "Simple Transparent" (alpha ~0.15) - that IS the in-game sheet look and it
            // renders fine under the snapshot camera, so keep it.  Ordinary rendering
            // shaders never need the swap; only a missing/unknown shader (prepass-
            // dependent ghost variant) does.
            if (shaderName == "Simple Transparent" || shaderName == "Simple Flat") return false;
            if (shaderName != null && shaderName.StartsWith("Universal Render Pipeline/")) return false;
            return true;
        }

        // Builds the translucent ghost material used in place of the game's ghost-body materials
        // (see CreateGhostClone/IsGhostBodyMaterial).  Tint comes from the original material's
        // _Color0 when it has one (the ghostly blue the game tints ghosts with), else a default
        // pale blue; emission (keyword-enabled) is the brightness floor that stops the
        // open-sheet body's interior faces from rendering black under the snapshot light.
        // Returns null (with a warning) when no suitable shader can be found, leaving the
        // original materials in place.  The caller owns the returned material and destroys it
        // with the clone.
        private static Material CreateGhostFallbackMaterial(Material[] originals)
        {
            // In-game the ghost reads as a FLAT translucent tint - the flooring colour shows
            // through the sheet and there is no lit shading on the body at all.  A LIT shader
            // (URP Lit / Standard) responds to the snapshot lights, which painted grey shading
            // onto the character under the sheet; an UNLIT shader ignores lights entirely and
            // paints one flat colour, so prefer "Universal Render Pipeline/Unlit" and only
            // fall back to a lit shader (with the emission floor below) if it is missing.
            Color tint = new Color(0.78f, 0.87f, 1f, 0.55f);
            foreach (Material material in originals)
            {
                if (!IsGhostBodyMaterial(material)) continue;
                if (material.HasProperty("_Color0"))
                {
                    // The game's ghost tint (_Color0) is a saturated blue; in-game the body
                    // reads as a PALE ghost (the shader blends it with light/whiteness), so
                    // blend halfway to white to keep the hue but get that pale look.
                    Color source = material.GetColor("_Color0");
                    tint = new Color(source.r * 0.5f + 0.5f, source.g * 0.5f + 0.5f, source.b * 0.5f + 0.5f, 0.55f);
                }
                break;
            }

            Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
            bool unlit = shader != null;
            if (!unlit) shader = Shader.Find("Universal Render Pipeline/Lit");
            if (!unlit && shader == null) shader = Shader.Find("Standard");
            if (shader == null)
            {
                PlateUpTool_Integration.TWarn("Graphic dump: no Unlit/Lit/Standard shader found for the ghost material fallback - keeping the original (snapshot-invisible) ghost materials.");
                return null;
            }

            Material result = new Material(shader);
            result.name = "PUT ghost fallback";
            // Universal RP (Un)Lit: _Surface 1 = transparent blend mode.  Classic Standard: _Mode 2 = Fade.
            if (result.HasProperty("_Surface")) result.SetFloat("_Surface", 1f);
            if (result.HasProperty("_Blend")) result.SetFloat("_Blend", 0f);
            if (result.HasProperty("_AlphaClip")) result.SetFloat("_AlphaClip", 0f);
            if (result.HasProperty("_Mode")) result.SetFloat("_Mode", 2f);
            if (result.HasProperty("_Cull")) result.SetFloat("_Cull", 0f);   // ghosts read from every side
            if (result.HasProperty("_BaseColor")) result.SetColor("_BaseColor", tint);
            if (result.HasProperty("_Color")) result.SetColor("_Color", tint);
            if (!unlit)
            {
                // Lit-shader fallback only.  The ghost body mesh is an open sheet (the topology
                // has ~940 boundary edges), so with culling off the snapshot camera sees
                // interior faces whose normals point away from the light; purely lit shading
                // renders those black, which read as torn, wrongly-oriented patches on the
                // body.  Emission is the floor that keeps every face at least ghost-tinted
                // regardless of its normal.  Both URP Lit and Standard gate emission behind
                // the _EMISSION keyword, so set _EmissionColor AND enable it.
                if (result.HasProperty("_EmissionColor"))
                {
                    result.SetColor("_EmissionColor", new Color(tint.r * 0.9f, tint.g * 0.9f, tint.b * 0.9f, 1f));
                    result.EnableKeyword("_EMISSION");
                }
            }
            if (result.HasProperty("_ZWrite")) result.SetFloat("_ZWrite", 0f);
            return result;
        }

        // Whether DumpId renders under SnapshotLightBoost (see that class for what and why).
        public static bool MatchExampleLighting = true;

        // Snapshot-light correction, fitted from the dev team's Counter example vs the in-game
        // render.  Measurements showed the icons are lit solely by the game's dedicated
        // "Snapshot Lighting" directional light: rendering with only that light is
        // byte-identical to the base render, and the scene light alone renders black.  Best
        // measured configuration is intensity-only: x1.274 landed at meanL1 3.4/765 with
        // residual p95 0.0098 (vs 47.4/0.041 uncorrected).  Two obvious refinements measured
        // worse and were not kept: a colour tilt on top of x1.274, and bumping to x1.282 -
        // the byte-space metric is dominated by the red channel of the brown wood, which
        // responds sub-linearly, so more intensity is not more accurate.  x1.274 stands.
        private const float SnapshotLightIntensityFactor = 1.274f;

        // The 2D top-down render needs its own extra brightness on top of the boost.  The 2D
        // view is lit solely by "Snapshot Lighting" too (base is byte-identical to
        // snapshot-only; scene-only is black), and repeat runs of the same uniform config
        // reproduced the fit to 4 decimals - the system is stable.  The uniform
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
                Light[] found = FindSnapshotLights();
                if (found.Length == 0)
                {
                    PlateUpTool_Integration.TWarn("Graphic dump: no light with 'Snapshot' in its name found - rendering without the example lighting match.");
                }
                lights = found;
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

        // Every light with "Snapshot" in its name (the dedicated snapshot lighting rig).
        private static Light[] FindSnapshotLights()
        {
            List<Light> found = new List<Light>();
            foreach (Light light in UnityEngine.Object.FindObjectsOfType<Light>())
            {
                if (light.name.IndexOf("Snapshot", StringComparison.OrdinalIgnoreCase) >= 0)
                    found.Add(light);
            }
            return found.ToArray();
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

        // The 2D top-down icon render (128x128, straight down, zoomed-out orthographic window,
        // night fade zeroed).
        //
        // The game's snapshot rig light ("Snapshot Lighting") is aimed 60 degrees from vertical
        // (euler 330,180,180 -> forward (0,-0.5,-0.866)).  At that shallow angle the counter
        // swatch shows a pronounced dark ring around the appliance silhouette (near/far
        // luminance ~0.78) that the dev team's reference icons do not have.  Measurements
        // showed the reference renders were made with the rig light aimed STRAIGHT DOWN:
        // re-aiming the rig light to polar 0 reproduces the dev counter pixels within
        // +/-1-2 RGB on both the coffee machine (484/16384 px differ >8, all on the machine
        // itself) and the cupcake tray (431 px), and the dark ring disappears (near/far ~0.81,
        // same as dev).  The re-aim is scoped to this 2D helper and restored afterwards; the
        // 3D pass is untouched.
        private static Texture2D RenderAppliance2D(GameObject prefab)
        {
            float nightFade = Shader.GetGlobalFloat(NightFadeProperty);
            Shader.SetGlobalFloat(NightFadeProperty, 0f);
            Light[] rig = FindSnapshotLights();
            Quaternion[] savedRigRot = rig.Length > 0 ? new Quaternion[rig.Length] : null;
            if (savedRigRot != null)
            {
                Quaternion straightDown = Quaternion.LookRotation(new Vector3(0f, -1f, 0f), Vector3.forward);
                for (int i = 0; i < rig.Length; i++)
                {
                    savedRigRot[i] = rig[i].transform.rotation;
                    rig[i].transform.rotation = straightDown;
                }
            }
            try
            {
                Quaternion rotation = Quaternion.LookRotation(new Vector3(0f, 0f, 1f), Vector3.up);
                SnapshotTexture shot = Snapshot.RenderPrefabToTexture(128, 128, prefab, rotation, TwoDOrthoSize, TwoDOrthoSize);
                return shot.Snapshot;
            }
            finally
            {
                if (savedRigRot != null)
                {
                    for (int i = 0; i < rig.Length; i++)
                        rig[i].transform.rotation = savedRigRot[i];
                }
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
