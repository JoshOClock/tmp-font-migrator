#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Moves TextMeshPro text from one font asset to another, carrying its material presets across.
///
/// Workflow:
///   1. Pick source (font to get rid of) and target (font to keep), then Scan.
///   2. The list shows every material on the source atlas and every prefab/scene using it.
///   3. Migrate one file, one material, or everything. "Create preset" alone makes the new
///      material without touching any text, so you can check how it looks first.
///   4. "Find leftover references" lists other files still pointing at the source font/presets.
///
/// New presets are tagged in their import settings with the material they came from, so re-scanning
/// (or reopening Unity) reuses them instead of making duplicates.
///
/// Commit to version control before migrating. Put this file in an Editor folder.
/// Open from Tools > TextMeshPro > Font Asset Migrator.
/// </summary>
public class TmpFontAssetMigrator : EditorWindow
{
    const string Tag = "TmpFontAssetMigrator:";

    class Usage
    {
        public string file;
        public bool isScene;
        public List<string> objects = new List<string>();
        public bool foldout;
        public bool selected;
    }

    class Entry
    {
        public Material source;      // null = texts on the source font whose material isn't on the source atlas
        public string sourceId;
        public Material preset;
        public List<Usage> usages = new List<Usage>();
        public bool foldout;
        public string Label => source != null ? source.name : "(font only, material not on source atlas)";
    }

    TMP_FontAsset sourceFont;
    TMP_FontAsset targetFont;
    string nameSuffix = "";
    string outputFolder = "";
    bool includeScenes = true;

    bool scaleEffects = true;
    bool matchTextSize = true;
    bool fitBounds = true;
    bool keepReference;
    bool fitWidth = true;
    const string RefPrefix = "[OLD] ";
    bool applyUnderlay;
    Material underlayReference;
    bool overwriteExistingUnderlay;

    List<Entry> entries;
    HashSet<Material> sourceMats = new HashSet<Material>();
    bool scanned;
    Vector2 listScroll, logScroll;
    readonly StringBuilder log = new StringBuilder();

    void OnSelectionChange() => Repaint();

    [MenuItem("Tools/TextMeshPro/Font Asset Migrator")]
    static void Open() => GetWindow<TmpFontAssetMigrator>("TMP Font Migrator");

    // ---------------------------------------------------------------- UI

    void OnGUI()
    {
        EditorGUI.BeginChangeCheck();
        sourceFont = (TMP_FontAsset)EditorGUILayout.ObjectField("Source font (migrate from)", sourceFont, typeof(TMP_FontAsset), false);
        targetFont = (TMP_FontAsset)EditorGUILayout.ObjectField("Target font (migrate to)", targetFont, typeof(TMP_FontAsset), false);
        if (EditorGUI.EndChangeCheck()) { scanned = false; entries = null; }

        nameSuffix = EditorGUILayout.TextField(new GUIContent("Name suffix",
            "New preset names have the source font name replaced by target font name + this suffix."), nameSuffix);
        if (targetFont != null && string.IsNullOrEmpty(outputFolder))
            outputFolder = Path.GetDirectoryName(AssetDatabase.GetAssetPath(targetFont)).Replace('\\', '/');
        outputFolder = EditorGUILayout.TextField("Output folder", outputFolder);
        includeScenes = EditorGUILayout.Toggle("Include scenes", includeScenes);

        scaleEffects = EditorGUILayout.Toggle(new GUIContent("Scale effects to match",
            "Scales outline, dilate, softness, underlay and glow so they look the same size on the target font " +
            "when the two fonts have different padding or sampling point size."), scaleEffects);
        matchTextSize = EditorGUILayout.Toggle(new GUIContent("Match text size",
            "Multiplies font size (and auto-size min/max) on migrated text by the cap height ratio, " +
            "so letters render the same height on the target font."), matchTextSize);
        fitBounds = EditorGUILayout.Toggle(new GUIContent("Fit to old bounds",
            "Measures each text's rendered bounds with the old font, then after migrating fine-tunes font size " +
            "and shifts the text's margins so the letter shapes match. Measures the text saved in the prefab/scene. " +
            "Skips empty and auto-size text. Leaves the RectTransform alone."), fitBounds);
        if (fitBounds)
        {
            EditorGUI.indentLevel++;
            fitWidth = EditorGUILayout.Toggle(new GUIContent("Fit width with character spacing",
                "Adjusts Character Spacing so the text is as wide as it was. Bold and regular letters have " +
                "different widths, so matching height alone leaves the text narrower or wider."), fitWidth);
            EditorGUI.indentLevel--;
        }
        keepReference = EditorGUILayout.Toggle(new GUIContent("Leave old copy (selected objects)",
            "Migrate selected objects also leaves a faded red copy of each text with the old font behind it, " +
            "so you can compare. Copies are never saved. Remove them with 'Remove old copies'."), keepReference);
        if (sourceFont != null && targetFont != null && sourceFont.material != null && targetFont.material != null)
        {
            ShaderUtilities.GetShaderPropertyIDs();
            EditorGUI.indentLevel++;
            if (matchTextSize) EditorGUILayout.LabelField($"Text size factor: {SizeRatio():0.###}", EditorStyles.miniLabel);
            if (scaleEffects) EditorGUILayout.LabelField($"Effect scale factor: {EffectScale(sourceFont.material):0.###}  " +
                $"(padding {sourceFont.atlasPadding} -> {targetFont.atlasPadding}, point size {sourceFont.faceInfo.pointSize} -> {targetFont.faceInfo.pointSize})",
                EditorStyles.miniLabel);
            EditorGUI.indentLevel--;
        }

        applyUnderlay = EditorGUILayout.Toggle(new GUIContent("Apply underlay",
            "Only for adding a shadow that no material has (e.g. it was baked into the source atlas). " +
            "Existing underlays are carried across without this."), applyUnderlay);
        if (applyUnderlay)
        {
            EditorGUI.indentLevel++;
            underlayReference = (Material)EditorGUILayout.ObjectField("Underlay reference", underlayReference, typeof(Material), false);
            overwriteExistingUnderlay = EditorGUILayout.Toggle("Overwrite existing underlay", overwriteExistingUnderlay);
            EditorGUI.indentLevel--;
        }

        string problem = Validate();
        if (problem != null) { EditorGUILayout.HelpBox(problem, MessageType.Warning); return; }

        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Scan")) Scan();
            using (new EditorGUI.DisabledScope(Selection.gameObjects.Length == 0))
                if (GUILayout.Button("Migrate selected objects")) MigrateSelectedObjects();
            using (new EditorGUI.DisabledScope(!scanned || entries.Count == 0))
                if (GUILayout.Button("Migrate all") &&
                    EditorUtility.DisplayDialog("Migrate all", "Rewrites every listed prefab/scene. Commit first.", "Migrate", "Cancel"))
                    MigrateAll();
            using (new EditorGUI.DisabledScope(!scanned || !entries.Any(e => e.preset != null)))
                if (GUILayout.Button("Rebuild all presets")) foreach (var e in entries) RebuildPreset(e);
            if (GUILayout.Button("Remove old copies")) RemoveReferenceCopies();
            if (GUILayout.Button("Check presets")) CheckPresets();
            if (GUILayout.Button("Find leftover references")) FindLeftovers();
        }

        if (scanned) DrawList();

        EditorGUILayout.LabelField("Log", EditorStyles.boldLabel);
        logScroll = EditorGUILayout.BeginScrollView(logScroll, GUILayout.Height(140));
        EditorGUILayout.TextArea(log.ToString(), GUILayout.ExpandHeight(true));
        EditorGUILayout.EndScrollView();
    }

    void DrawList()
    {
        int total = entries.Sum(e => e.usages.Sum(u => u.objects.Count));
        int selectedCount = entries.Sum(e => e.usages.Where(u => u.selected).Sum(u => u.objects.Count));
        EditorGUILayout.LabelField($"{entries.Count} materials, {total} text components left to migrate", EditorStyles.boldLabel);

        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Select all", GUILayout.Width(80))) foreach (var u in entries.SelectMany(x => x.usages)) u.selected = true;
            if (GUILayout.Button("Select none", GUILayout.Width(85))) foreach (var u in entries.SelectMany(x => x.usages)) u.selected = false;
            using (new EditorGUI.DisabledScope(selectedCount == 0))
                if (GUILayout.Button($"Migrate selected ({selectedCount})")) MigrateSelected();
        }

        listScroll = EditorGUILayout.BeginScrollView(listScroll, GUILayout.ExpandHeight(true));
        foreach (var e in entries.ToList())
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                int count = e.usages.Sum(u => u.objects.Count);
                // Material checkbox: ticks/unticks all its files. Shows mixed when only some are ticked.
                bool all = e.usages.Count > 0 && e.usages.All(u => u.selected);
                EditorGUI.showMixedValue = !all && e.usages.Any(u => u.selected);
                EditorGUI.BeginChangeCheck();
                bool now = EditorGUILayout.Toggle(all, GUILayout.Width(16));
                if (EditorGUI.EndChangeCheck()) foreach (var u in e.usages) u.selected = now;
                EditorGUI.showMixedValue = false;
                e.foldout = EditorGUILayout.Foldout(e.foldout, $"{e.Label}  ({count})", true);
                if (e.source != null && GUILayout.Button("Ping", GUILayout.Width(40))) EditorGUIUtility.PingObject(e.source);
                if (e.source != null)
                {
                    if (e.preset == null) { if (GUILayout.Button("Create preset", GUILayout.Width(95))) GetOrCreatePreset(e); }
                    else
                    {
                        if (GUILayout.Button("Preset", GUILayout.Width(55))) { EditorGUIUtility.PingObject(e.preset); Selection.activeObject = e.preset; }
                        if (GUILayout.Button("Rebuild", GUILayout.Width(60))) RebuildPreset(e);
                    }
                }
                using (new EditorGUI.DisabledScope(count == 0))
                    if (GUILayout.Button("Migrate", GUILayout.Width(65))) MigrateEntry(e);
            }

            if (!e.foldout) continue;
            EditorGUI.indentLevel++;
            foreach (var u in e.usages.ToList())
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Space(16);
                    u.selected = EditorGUILayout.Toggle(u.selected, GUILayout.Width(16));
                    u.foldout = EditorGUILayout.Foldout(u.foldout, $"{u.file}  ({u.objects.Count})", true);
                    if (GUILayout.Button("Ping", GUILayout.Width(40)))
                        EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(u.file));
                    if (GUILayout.Button("Migrate", GUILayout.Width(65))) MigrateUsage(e, u);
                }
                if (u.foldout)
                {
                    EditorGUI.indentLevel++;
                    foreach (var o in u.objects) EditorGUILayout.LabelField(o, EditorStyles.miniLabel);
                    EditorGUI.indentLevel--;
                }
            }
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndScrollView();
    }

    string Validate()
    {
        if (sourceFont == null || targetFont == null) return "Assign a source and target font.";
        if (sourceFont == targetFont) return "Source and target must differ.";
        if (sourceFont.material == null || sourceFont.atlasTexture == null) return "Source font has no material or atlas.";
        if (targetFont.material == null || targetFont.atlasTexture == null) return "Target font has no material or atlas.";
        if (!AssetDatabase.IsValidFolder(outputFolder)) return "Output folder doesn't exist.";
        if (applyUnderlay)
        {
            ShaderUtilities.GetShaderPropertyIDs();
            if (underlayReference == null) return "Assign an underlay reference material, or turn off Apply underlay.";
            if (underlayReference.GetTexture(ShaderUtilities.ID_MainTex) != targetFont.atlasTexture)
                return "Underlay reference must use the target font's atlas.";
            if (!underlayReference.IsKeywordEnabled(ShaderUtilities.Keyword_Underlay) && !underlayReference.IsKeywordEnabled("UNDERLAY_INNER"))
                return "Underlay reference needs Underlay enabled.";
        }
        return null;
    }

    // ---------------------------------------------------------------- Scan

    void Scan()
    {
        ShaderUtilities.GetShaderPropertyIDs();
        log.Clear();
        Log($"Scan: {sourceFont.name} -> {targetFont.name}");
        if (sourceFont.atlasPadding != targetFont.atlasPadding || sourceFont.faceInfo.pointSize != targetFont.faceInfo.pointSize)
            Log($"WARNING: padding {sourceFont.atlasPadding} vs {targetFont.atlasPadding}, point size {sourceFont.faceInfo.pointSize} vs {targetFont.faceInfo.pointSize}. " +
                "Outline/dilate/glow/underlay widths may render thicker or thinner. Check each preset.");

        var byMat = FindSourceMaterials();
        var fontOnly = new Entry();

        void Collect(string file, bool isScene, IEnumerable<TMP_Text> texts)
        {
            foreach (var t in texts)
            {
                var e = Classify(t, byMat, fontOnly);
                if (e == null) continue;
                var u = e.usages.FirstOrDefault(x => x.file == file);
                if (u == null) e.usages.Add(u = new Usage { file = file, isScene = isScene });
                u.objects.Add(HierarchyPath(t.transform));
            }
        }

        var prefabs = PrefabPaths();
        for (int i = 0; i < prefabs.Length; i++)
        {
            if (EditorUtility.DisplayCancelableProgressBar("Scanning prefabs", prefabs[i], (float)i / prefabs.Length)) break;
            GameObject root = null;
            try
            {
                root = PrefabUtility.LoadPrefabContents(prefabs[i]);
                Collect(prefabs[i], false, root.GetComponentsInChildren<TMP_Text>(true).Where(t => t != null));
            }
            catch (Exception ex) { Log($"ERROR scanning {prefabs[i]}: {ex}"); }
            finally { if (root != null) PrefabUtility.UnloadPrefabContents(root); }
        }
        EditorUtility.ClearProgressBar();

        if (includeScenes) ForEachScene("Scanning scenes", (path, texts) => { Collect(path, true, texts); return false; });

        if (fontOnly.usages.Count > 0) entries.Add(fontOnly);
        scanned = true;
        Log($"Found {sourceMats.Count} materials, {entries.Sum(e => e.usages.Sum(u => u.objects.Count))} text components.");
    }

    // Finds every material on the source atlas and any presets this tool already made for them
    // (tagged in their import settings). Rebuilds the entry list, without usages.
    Dictionary<Material, Entry> FindSourceMaterials()
    {
        ShaderUtilities.GetShaderPropertyIDs();
        // Source materials, plus presets this tool already made (found by their import tag).
        sourceMats.Clear();
        var existingPresets = new Dictionary<string, Material>();
        if (sourceFont.material != null) sourceMats.Add(sourceFont.material);
        foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets" }))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            if (p.EndsWith(".mat"))
            {
                var importer = AssetImporter.GetAtPath(p);
                if (importer != null && importer.userData != null && importer.userData.StartsWith(Tag))
                    existingPresets[importer.userData.Substring(Tag.Length)] = AssetDatabase.LoadAssetAtPath<Material>(p);
            }
            foreach (var m in AssetDatabase.LoadAllAssetsAtPath(p).OfType<Material>())
                if (m != null && m.shader != null && m.HasProperty(ShaderUtilities.ID_MainTex) && m.GetTexture(ShaderUtilities.ID_MainTex) == sourceFont.atlasTexture)
                    sourceMats.Add(m);
        }

        var byMat = new Dictionary<Material, Entry>();
        entries = new List<Entry>();
        foreach (var m in sourceMats.OrderBy(m => m.name))
        {
            string id = GlobalObjectId.GetGlobalObjectIdSlow(m).ToString();
            existingPresets.TryGetValue(id, out var preset);
            var e = new Entry { source = m, sourceId = id, preset = preset };
            byMat[m] = e;
            entries.Add(e);
        }
        return byMat;
    }

    // Which entry a text component belongs to, or null if it doesn't need migrating here.
    // Values inherited from a nested prefab are skipped: they get fixed in that prefab's own file.
    Entry Classify(TMP_Text t, Dictionary<Material, Entry> byMat, Entry fontOnly, bool ignoreOwnership = false)
    {
        var so = new SerializedObject(t);
        var fontProp = so.FindProperty("m_fontAsset");
        var matProp = so.FindProperty("m_sharedMaterial");
        if (fontProp == null || matProp == null) return null;
        bool isInstance = PrefabUtility.IsPartOfPrefabInstance(t);
        bool ownsFont = ignoreOwnership || !isInstance || fontProp.prefabOverride;
        bool ownsMat = ignoreOwnership || !isInstance || matProp.prefabOverride;

        var mat = matProp.objectReferenceValue as Material;
        if (mat != null && ownsMat && byMat.TryGetValue(mat, out var e)) return e;
        if (ownsFont && fontProp.objectReferenceValue == sourceFont)
            return mat != null && byMat.TryGetValue(mat, out var e2) ? e2 : fontOnly;
        return null;
    }

    // ---------------------------------------------------------------- Migrate

    void MigrateAll()
    {
        foreach (var e in entries) if (e.source != null) GetOrCreatePreset(e);
        var files = entries.SelectMany(e => e.usages).GroupBy(u => u.file).Select(g => g.First()).ToList();
        if (files.Any(u => u.isScene) && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var setup = EditorSceneManager.GetSceneManagerSetup();
        for (int i = 0; i < files.Count; i++)
        {
            EditorUtility.DisplayProgressBar("Migrating", files[i].file, (float)i / files.Count);
            MigrateFile(files[i].file, files[i].isScene, entries);
        }
        EditorUtility.ClearProgressBar();
        if (setup.Length > 0 && files.Any(u => u.isScene)) EditorSceneManager.RestoreSceneManagerSetup(setup);
        foreach (var e in entries) e.usages.Clear();
        Log("Migrated all. Run 'Find leftover references' next.");
    }

    // Font and material are always switched together: TMP resets a material whose atlas
    // doesn't match the font, so a half-migrated component would lose its preset.
    void MigrateComponent(TMP_Text t, Entry e, string where, bool withUndo)
    {
        if (withUndo) Undo.RecordObject(t, "Migrate TMP font");

        // Uses TMP's own setters (not SerializedObject) so TMP reloads the font and material right away.
        // Otherwise it can keep stale font data and measure the text wrong.
        bool switchingFont = t.font == sourceFont;
        Measure before = switchingFont && fitBounds ? MeasureText(t) : null;
        if (switchingFont)
        {
            t.font = targetFont;
            // Only resize when this component's font actually switched here, so nothing gets scaled twice.
            float r = matchTextSize ? SizeRatio() : 1f;
            if (!Mathf.Approximately(r, 1f))
            {
                t.fontSize *= r; // also sets the base size
                t.fontSizeMin *= r;
                t.fontSizeMax *= r;
            }
        }
        t.fontSharedMaterial = e.source != null ? e.preset : targetFont.material;

        if (switchingFont && fitBounds) FitToBounds(t, before, where);
        else if (!switchingFont) Log($"  material only (font comes from a nested prefab): {where}");

        if (PrefabUtility.IsPartOfPrefabInstance(t)) PrefabUtility.RecordPrefabInstancePropertyModifications(t);
        EditorUtility.SetDirty(t);
    }

    // Migrates TMP text on the GameObjects selected in the Hierarchy (and their children), in place,
    // in the open scene or Prefab Mode. Undoable. Doesn't save: save the scene/prefab yourself.
    void MigrateSelectedObjects()
    {
        var texts = Selection.gameObjects
            .Where(g => g.scene.IsValid()) // Hierarchy objects only, not Project assets
            .SelectMany(g => g.GetComponentsInChildren<TMP_Text>(true))
            .Distinct().ToList();
        if (texts.Count == 0) { Log("No TMP text on the selected objects."); return; }

        var byMat = entries != null && sourceMats.Count > 0
            ? entries.Where(x => x.source != null).ToDictionary(x => x.source)
            : FindSourceMaterials();
        var fontOnly = entries.FirstOrDefault(x => x.source == null) ?? new Entry();

        Undo.SetCurrentGroupName("Migrate TMP font (selection)");
        int group = Undo.GetCurrentGroup();
        int n = 0;
        Log($"Selected objects: {texts.Count} TMP components");
        foreach (var t in texts)
        {
            var e = Classify(t, byMat, fontOnly, ignoreOwnership: true);
            string where = $"{t.gameObject.scene.name} :: {HierarchyPath(t.transform)}";
            if (e == null) { Log($"  not on the source font, skipped: {where}"); continue; }
            if (e.source != null) GetOrCreatePreset(e);

            if (keepReference) MakeReferenceCopy(t);
            MigrateComponent(t, e, where, true);
            if (PrefabUtility.IsPartOfPrefabInstance(t))
                Log("    prefab instance: saved as an override here. Migrate the prefab itself to avoid overrides.");
            EditorSceneManager.MarkSceneDirty(t.gameObject.scene);
            n++;
        }
        Undo.CollapseUndoOperations(group);
        Log($"Migrated {n}. Save the scene/prefab to keep it, or Ctrl+Z to undo. Rescan to refresh the list.");
    }

    // A faded red duplicate of the text, still on the old font, sitting in the same spot.
    // Never saved, ignored by layout groups, undoable.
    void MakeReferenceCopy(TMP_Text t)
    {
        var copy = Instantiate(t.gameObject, t.transform.parent, false);
        copy.name = RefPrefix + t.gameObject.name;
        var ct = copy.transform;
        ct.localPosition = t.transform.localPosition;
        ct.localRotation = t.transform.localRotation;
        ct.localScale = t.transform.localScale;
        if (ct is RectTransform crt && t.transform is RectTransform rt)
        {
            crt.anchorMin = rt.anchorMin; crt.anchorMax = rt.anchorMax;
            crt.pivot = rt.pivot; crt.sizeDelta = rt.sizeDelta; crt.anchoredPosition = rt.anchoredPosition;
        }
        ct.SetSiblingIndex(t.transform.GetSiblingIndex()); // draw behind the original

        // Only keep the text: drop children and anything that could move it or run logic.
        for (int i = ct.childCount - 1; i >= 0; i--) DestroyImmediate(ct.GetChild(i).gameObject);
        foreach (var c in copy.GetComponents<Component>())
            if (!(c is Transform) && !(c is TMP_Text) && !(c is CanvasRenderer) && !(c is MeshRenderer) && !(c is MeshFilter))
                DestroyImmediate(c);
        if (copy.GetComponent<RectTransform>() != null)
            copy.AddComponent<UnityEngine.UI.LayoutElement>().ignoreLayout = true;

        var text = copy.GetComponent<TMP_Text>();
        text.color = new Color(1f, 0.2f, 0.2f, 0.6f);
        text.raycastTarget = false;

        foreach (var go in copy.GetComponentsInChildren<Transform>(true))
            go.gameObject.hideFlags = HideFlags.DontSave;
        Undo.RegisterCreatedObjectUndo(copy, "Migrate TMP font");
    }

    void RemoveReferenceCopies()
    {
        int n = 0;
        foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>())
        {
            if (t == null || !t.gameObject.name.StartsWith(RefPrefix) || (t.gameObject.hideFlags & HideFlags.DontSave) == 0) continue;
            if (EditorUtility.IsPersistent(t.gameObject)) continue;
            DestroyImmediate(t.gameObject);
            n++;
        }
        Log($"Removed {n} old copies.");
    }

    // Migrates ticked file rows. Each file is opened once for all the materials ticked in it.
    void MigrateSelected()
    {
        var picks = entries.SelectMany(e => e.usages.Where(u => u.selected).Select(u => (e, u))).ToList();
        if (picks.Count == 0) return;
        foreach (var (e, _) in picks) if (e.source != null) GetOrCreatePreset(e);

        bool anyScene = picks.Any(p => p.u.isScene);
        if (anyScene && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var setup = EditorSceneManager.GetSceneManagerSetup();

        var byFile = picks.GroupBy(p => p.u.file).ToList();
        for (int i = 0; i < byFile.Count; i++)
        {
            var g = byFile[i];
            EditorUtility.DisplayProgressBar("Migrating selected", g.Key, (float)i / byFile.Count);
            MigrateFile(g.Key, g.First().u.isScene, g.Select(p => p.e).Distinct());
        }
        EditorUtility.ClearProgressBar();
        if (anyScene && setup.Length > 0) EditorSceneManager.RestoreSceneManagerSetup(setup);

        foreach (var (e, u) in picks) e.usages.Remove(u);
    }

    void MigrateEntry(Entry e)
    {
        if (e.source != null) GetOrCreatePreset(e);
        if (e.usages.Any(u => u.isScene) && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var setup = EditorSceneManager.GetSceneManagerSetup();
        foreach (var u in e.usages.ToList()) MigrateFile(u.file, u.isScene, new[] { e });
        if (setup.Length > 0 && e.usages.Any(u => u.isScene)) EditorSceneManager.RestoreSceneManagerSetup(setup);
        e.usages.Clear();
    }

    void MigrateUsage(Entry e, Usage u)
    {
        if (e.source != null) GetOrCreatePreset(e);
        if (u.isScene && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var setup = EditorSceneManager.GetSceneManagerSetup();
        MigrateFile(u.file, u.isScene, new[] { e });
        if (setup.Length > 0 && u.isScene) EditorSceneManager.RestoreSceneManagerSetup(setup);
        e.usages.Remove(u);
    }

    // Migrates the components in one file that belong to the given entries.
    void MigrateFile(string file, bool isScene, IEnumerable<Entry> only)
    {
        var allowed = new HashSet<Entry>(only);
        var byMat = entries.Where(e => e.source != null).ToDictionary(e => e.source);
        var fontOnly = entries.FirstOrDefault(e => e.source == null) ?? new Entry();

        int n = 0;
        void Apply(IEnumerable<TMP_Text> texts)
        {
            foreach (var t in texts)
            {
                var e = Classify(t, byMat, fontOnly);
                if (e == null || !allowed.Contains(e)) continue;

                MigrateComponent(t, e, $"{file} :: {HierarchyPath(t.transform)}", false);
                n++;
            }
        }

        if (isScene)
        {
            var scene = EditorSceneManager.OpenScene(file, OpenSceneMode.Single);
            Apply(scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<TMP_Text>(true)));
            if (n > 0) EditorSceneManager.SaveScene(scene);
        }
        else
        {
            var root = PrefabUtility.LoadPrefabContents(file);
            Apply(root.GetComponentsInChildren<TMP_Text>(true));
            if (n > 0) PrefabUtility.SaveAsPrefabAsset(root, file);
            PrefabUtility.UnloadPrefabContents(root);
        }
        Log($"{file}: {n} components{(fitBounds ? "" : " (fit to old bounds off)")}");
    }

    // ---------------------------------------------------------------- Fit to bounds

    class Measure
    {
        public Bounds bounds;
        public int lines;
    }

    static Measure MeasureText(TMP_Text t)
    {
        EnsureInitialized(t);
        t.havePropertiesChanged = true;
        t.ForceMeshUpdate(true, true);
        return new Measure { bounds = InkBounds(t), lines = t.textInfo != null ? t.textInfo.lineCount : 0 };
    }

    // Bounds of the visible letter shapes, from each glyph's own metrics (no SDF padding).
    // TMP's textBounds (the yellow box) uses the font's ascender/descender lines instead, which
    // differ between fonts, so two texts can have matching boxes while the letters sit differently.
    static Bounds InkBounds(TMP_Text t)
    {
        var info = t.textInfo;
        bool any = false;
        Vector2 min = Vector2.positiveInfinity, max = Vector2.negativeInfinity;
        for (int i = 0; info != null && i < info.characterCount; i++)
        {
            var c = info.characterInfo[i];
            if (!c.isVisible || c.textElement == null || c.textElement.glyph == null) continue;
            var g = c.textElement.glyph.metrics;
            float left = c.origin + g.horizontalBearingX * c.scale;
            float top = c.baseLine + g.horizontalBearingY * c.scale;
            min = Vector2.Min(min, new Vector2(left, top - g.height * c.scale));
            max = Vector2.Max(max, new Vector2(left + g.width * c.scale, top));
            any = true;
        }
        if (!any) return t.textBounds;
        var b = new Bounds();
        b.SetMinMax(min, max);
        return b;
    }

    // Objects in prefabs opened with LoadPrefabContents (and in closed-off preview scenes) may never get
    // Awake/OnEnable, and TMP won't build a mesh until it's awake, so bounds come back empty. Run them by hand.
    static readonly FieldInfo IsAwakeField = typeof(TMP_Text).GetField("m_isAwake", BindingFlags.Instance | BindingFlags.NonPublic);

    static void EnsureInitialized(TMP_Text t)
    {
        if (IsAwakeField == null || (bool)IsAwakeField.GetValue(t)) return;
        foreach (var name in new[] { "Awake", "OnEnable" })
        {
            var m = t.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            try { m?.Invoke(t, null); }
            catch (Exception ex) { Debug.LogWarning($"TMP Font Migrator: {name} failed on {t.name}: {ex.InnerException?.Message ?? ex.Message}"); }
        }
    }

    // Adjusts font size and margins so the text renders where and how big it did with the old font.
    // Font size handles height; margins move the text inside its own rect, so layout around it is untouched.
    void FitToBounds(TMP_Text t, Measure before, string where)
    {
        if (string.IsNullOrEmpty(t.text)) { Log($"  fit skipped, empty text: {where}"); return; }
        if (before == null || before.bounds.size.y < 0.01f) { Log($"  fit skipped, old font rendered nothing to measure: {where}"); return; }
        if (t.enableAutoSizing) { Log($"  fit skipped, auto size: {where}"); return; }

        var after = MeasureText(t);
        if (after.bounds.size.y < 0.01f) { Log($"  fit skipped, new font rendered nothing to measure: {where}"); return; }

        Vector3 after0 = after.bounds.size;
        int after0Lines = after.lines;
        float h = before.bounds.size.y;
        float startH = (after.bounds.size.y - h) / h * 100f;
        float startPos = (after.bounds.center.y - before.bounds.center.y) / h * 100f;
        var did = new List<string>();

        // Repeat a few times: each pass fixes height with font size, then center with margins.
        // One pass can leave a little error (rounding, alignment rules), so keep going until it's within 0.5%.
        float startSize = t.fontSize;
        float startSpacing = t.characterSpacing;
        Vector4 startMargin = t.margin;
        bool linesChanged = false;
        for (int pass = 0; pass < 5; pass++)
        {
            bool changed = false;

            // Height -> font size, only when wrapping didn't change, otherwise heights aren't comparable.
            if (after.lines == before.lines)
            {
                float s = h / after.bounds.size.y;
                if (Mathf.Abs(s - 1f) > 0.005f && s > 0.5f && s < 2f)
                {
                    t.fontSize *= s;
                    after = MeasureText(t);
                    changed = true;
                }
            }
            else linesChanged = true;

            // Width -> character spacing. TMP adds characterSpacing * fontSize / 100 between each pair of
            // characters (x0.1 for 3D TextMeshPro), so spread the width difference over the gaps on the widest line.
            if (fitWidth && after.lines == before.lines)
            {
                float dw = before.bounds.size.x - after.bounds.size.x;
                int gaps = 0;
                for (int l = 0; l < t.textInfo.lineCount; l++) gaps = Mathf.Max(gaps, t.textInfo.lineInfo[l].characterCount - 1);
                float emScale = t.fontSize * 0.01f * (t is TextMeshPro ? 0.1f : 1f);
                if (gaps > 0 && emScale > 0 && Mathf.Abs(dw) > h * 0.005f)
                {
                    float oldSpacing = t.characterSpacing;
                    t.characterSpacing += dw / gaps / emScale;
                    var trial = MeasureText(t);
                    if (trial.lines != before.lines) { t.characterSpacing = oldSpacing; after = MeasureText(t); } // would rewrap
                    else { after = trial; changed = true; }
                }
            }

            // Center -> margins. Moving both margins of an axis by the same amount shifts the text area
            // without resizing it, so this works for any alignment.
            Vector3 d = before.bounds.center - after.bounds.center;
            if (Mathf.Abs(d.x) > h * 0.005f || Mathf.Abs(d.y) > h * 0.005f)
            {
                var m = t.margin; // x = left, y = top, z = right, w = bottom
                m.x += d.x; m.z -= d.x;
                m.y -= d.y; m.w += d.y;
                t.margin = m;
                after = MeasureText(t);
                changed = true;
            }

            if (!changed) break;
        }
        if (!Mathf.Approximately(startSize, t.fontSize)) did.Add($"font size {startSize:0.##} -> {t.fontSize:0.##}");
        if (!Mathf.Approximately(startSpacing, t.characterSpacing)) did.Add($"character spacing {startSpacing:0.##} -> {t.characterSpacing:0.##}");
        if (startMargin != t.margin)
            did.Add($"margins (L,T,R,B) ({startMargin.x:0.#}, {startMargin.y:0.#}, {startMargin.z:0.#}, {startMargin.w:0.#}) -> " +
                    $"({t.margin.x:0.#}, {t.margin.y:0.#}, {t.margin.z:0.#}, {t.margin.w:0.#})");
        if (linesChanged) did.Add($"lines {before.lines} -> {after.lines}, size not fitted");

        float endH = (after.bounds.size.y - h) / h * 100f;
        float endPos = Vector2.Distance(before.bounds.center, after.bounds.center) / h * 100f;
        float widthErr = before.bounds.size.x > 0.01f ? (after.bounds.size.x - before.bounds.size.x) / before.bounds.size.x * 100f : 0f;
        bool check = Mathf.Abs(endH) > 2f || endPos > 2f || Mathf.Abs(widthErr) > 10f;

        Log($"  {(check ? "CHECK" : "fit")} {where}\n" +
            $"      old bounds {before.bounds.size.x:0.#} x {before.bounds.size.y:0.#}, {before.lines} lines; new {after0.x:0.#} x {after0.y:0.#}, {after0Lines} lines\n" +
            $"      before fit: height {startH:+0.#;-0.#;0}%, vertical {startPos:+0.#;-0.#;0}% of height\n" +
            $"      {(did.Count > 0 ? string.Join(", ", did) : "no change needed")}\n" +
            $"      result: height {endH:+0.#;-0.#;0}%, center off {endPos:0.#}%, width {widthErr:+0.#;-0.#;0}%");
    }

    Material GetOrCreatePreset(Entry e)
    {
        if (e.preset != null) return e.preset;
        var src = e.source;

        string newName = src == sourceFont.material
            ? targetFont.name + nameSuffix + "_FromSourceDefault"
            : src.name.Contains(sourceFont.name)
                ? src.name.Replace(sourceFont.name, targetFont.name + nameSuffix)
                : targetFont.name + nameSuffix + "_" + src.name;
        string path = AssetDatabase.GenerateUniqueAssetPath($"{outputFolder}/{Sanitize(newName)}.mat");

        var m = BuildMaterial(src);
        m.name = Path.GetFileNameWithoutExtension(path);
        AssetDatabase.CreateAsset(m, path);
        var importer = AssetImporter.GetAtPath(path);
        importer.userData = Tag + e.sourceId;
        importer.SaveAndReimport();

        e.preset = AssetDatabase.LoadAssetAtPath<Material>(path);
        Log($"Created {path}");
        return e.preset;
    }

    // Rewrites an existing preset in place from its source, keeping its GUID so references stay intact.
    void RebuildPreset(Entry e)
    {
        if (e.preset == null || e.source == null) return;
        var m = BuildMaterial(e.source);
        m.name = e.preset.name;
        EditorUtility.CopySerialized(m, e.preset);
        EditorUtility.SetDirty(e.preset);
        AssetDatabase.SaveAssets();
        Log($"Rebuilt {AssetDatabase.GetAssetPath(e.preset)}");
    }

    Material BuildMaterial(Material src)
    {
        var m = new Material(src);
        if (scaleEffects) ScaleEffects(src, m);
        CopyAtlasProps(targetFont.material, m);
        m.SetTexture(ShaderUtilities.ID_MainTex, targetFont.atlasTexture);

        if (applyUnderlay)
        {
            bool hasUnderlay = src.IsKeywordEnabled(ShaderUtilities.Keyword_Underlay) || src.IsKeywordEnabled("UNDERLAY_INNER");
            if (!m.HasProperty(ShaderUtilities.ID_UnderlayColor))
                Log($"WARNING {src.name}: shader '{src.shader.name}' has no underlay. Not added.");
            else if (hasUnderlay && !overwriteExistingUnderlay)
                Log($"NOTE {src.name}: has its own underlay, kept.");
            else
                CopyUnderlay(underlayReference, m); // reference is already on the target font, so not scaled
        }
        ShaderUtilities.UpdateShaderRatios(m);
        return m;
    }

    // TMP effect values are in SDF units. On screen they scale with gradient scale (padding + 1)
    // divided by sampling point size, so this factor keeps them the same visual size on the target font.
    float EffectScale(Material src)
    {
        float srcGS = src.HasProperty(ShaderUtilities.ID_GradientScale) ? src.GetFloat(ShaderUtilities.ID_GradientScale) : sourceFont.atlasPadding + 1;
        float dstGS = targetFont.material.HasProperty(ShaderUtilities.ID_GradientScale)
            ? targetFont.material.GetFloat(ShaderUtilities.ID_GradientScale) : targetFont.atlasPadding + 1;
        float srcPS = sourceFont.faceInfo.pointSize, dstPS = targetFont.faceInfo.pointSize;
        float srcS = FaceScale(sourceFont), dstS = FaceScale(targetFont);
        if (srcGS <= 0 || dstGS <= 0 || srcPS <= 0 || dstPS <= 0) return 1f;
        // Migrated text is also resized by SizeRatio, which enlarges effects by the same amount, so divide it out.
        return (srcGS * srcS / srcPS) / (dstGS * dstS / dstPS) / (matchTextSize ? SizeRatio() : 1f);
    }

    static float FaceScale(TMP_FontAsset f) => f.faceInfo.scale > 0 ? f.faceInfo.scale : 1f;

    // Cap height per unit of font size, including the font's Face Info scale. Falls back to ascent.
    static float CapPerEm(TMP_FontAsset f)
    {
        var fi = f.faceInfo;
        float cap = fi.capLine > 0 ? fi.capLine : fi.ascentLine;
        return fi.pointSize > 0 ? cap / fi.pointSize * FaceScale(f) : 0f;
    }

    float SizeRatio()
    {
        float src = CapPerEm(sourceFont), dst = CapPerEm(targetFont);
        return src > 0 && dst > 0 ? src / dst : 1f;
    }

    static readonly string[] ScaledProps =
    {
        "_FaceDilate", "_OutlineWidth", "_OutlineSoftness",
        "_UnderlayOffsetX", "_UnderlayOffsetY", "_UnderlayDilate", "_UnderlaySoftness",
        "_GlowOffset", "_GlowInner", "_GlowOuter",
    };

    void ScaleEffects(Material src, Material dst)
    {
        float k = EffectScale(src);
        if (Mathf.Approximately(k, 1f)) return;
        foreach (var name in ScaledProps)
        {
            int id = Shader.PropertyToID(name);
            if (!dst.HasProperty(id)) continue;
            float v = src.GetFloat(id) * k;
            float min = name == "_OutlineWidth" || name == "_OutlineSoftness" || name == "_UnderlaySoftness" ||
                        name == "_GlowInner" || name == "_GlowOuter" ? 0f : -1f;
            if (v < min || v > 1f)
            {
                Log($"WARNING {src.name}: {name} {src.GetFloat(id):0.###} x {k:0.###} = {v:0.###}, clamped. Target font needs more padding for this effect.");
                v = Mathf.Clamp(v, min, 1f);
            }
            dst.SetFloat(id, v);
        }
    }

    // ---------------------------------------------------------------- Check

    static readonly (string prop, string ratio)[] EffectProps =
    {
        ("_FaceDilate", "_ScaleRatioA"), ("_OutlineWidth", "_ScaleRatioA"), ("_OutlineSoftness", "_ScaleRatioA"),
        ("_UnderlayOffsetX", "_ScaleRatioC"), ("_UnderlayOffsetY", "_ScaleRatioC"),
        ("_UnderlayDilate", "_ScaleRatioC"), ("_UnderlaySoftness", "_ScaleRatioC"),
        ("_GlowOffset", "_ScaleRatioB"), ("_GlowInner", "_ScaleRatioB"), ("_GlowOuter", "_ScaleRatioB"),
    };
    static readonly string[] Keywords = { "OUTLINE_ON", "UNDERLAY_ON", "UNDERLAY_INNER", "GLOW_ON", "BEVEL_ON" };
    static readonly string[] Colors = { "_FaceColor", "_OutlineColor", "_UnderlayColor", "_GlowColor" };

    // Compares each source material with its preset as they'd actually appear on screen,
    // accounting for padding, point size, face scale, text size change and TMP's scale ratios.
    void CheckPresets()
    {
        if (!scanned) Scan();
        ShaderUtilities.GetShaderPropertyIDs();

        var sf = sourceFont.faceInfo; var tf = targetFont.faceInfo;
        Log("\n=== Font metrics (per unit of font size) ===");
        void Metric(string label, float a, float b)
        {
            float pct = a != 0 ? (b - a) / Mathf.Abs(a) * 100f : 0f;
            Log($"  {label,-12} {a,8:0.####}  ->  {b,8:0.####}{(Mathf.Abs(pct) > 1f ? $"   ({pct:+0.#;-0.#}%)" : "")}");
        }
        float r = matchTextSize ? SizeRatio() : 1f;
        float sEm = FaceScale(sourceFont) / sf.pointSize, tEm = FaceScale(targetFont) / tf.pointSize * r;
        Metric("Cap height", sf.capLine * sEm, tf.capLine * tEm);
        Metric("Ascent", sf.ascentLine * sEm, tf.ascentLine * tEm);
        Metric("Descent", sf.descentLine * sEm, tf.descentLine * tEm);
        Metric("Line height", sf.lineHeight * sEm, tf.lineHeight * tEm);
        Log($"  (target values include the {r:0.###} text size factor)");
        if (sourceFont.atlasRenderMode != targetFont.atlasRenderMode)
            Log($"  Render mode differs: {sourceFont.atlasRenderMode} -> {targetFont.atlasRenderMode}. Edges will look different.");

        Log("\n=== Presets (on-screen size, relative to the text) ===");
        int issues = 0, unbuilt = 0;
        foreach (var e in entries.Where(x => x.source != null))
        {
            if (e.preset == null) { unbuilt++; continue; }
            var diffs = DiffMaterial(e.source, e.preset, r);
            if (diffs.Count == 0) continue;
            issues++;
            Log($"{e.source.name}  vs  {e.preset.name}");
            foreach (var d in diffs) Log("  " + d);
        }
        Log(issues == 0 ? "All created presets match." : $"{issues} presets differ.");
        if (unbuilt > 0) Log($"{unbuilt} materials have no preset yet (use Create preset to check them).");
    }

    List<string> DiffMaterial(Material src, Material dst, float sizeRatio)
    {
        var diffs = new List<string>();
        var a = new Material(src); ShaderUtilities.UpdateShaderRatios(a);
        var b = new Material(dst); ShaderUtilities.UpdateShaderRatios(b);

        // Screen size of one SDF unit, per unit of font size.
        float unitA = Get(a, "_GradientScale", 1) * FaceScale(sourceFont) / sourceFont.faceInfo.pointSize;
        float unitB = Get(b, "_GradientScale", 1) * FaceScale(targetFont) / targetFont.faceInfo.pointSize * sizeRatio;

        foreach (var k in Keywords)
            if (a.IsKeywordEnabled(k) != b.IsKeywordEnabled(k))
                diffs.Add($"{k}: {(a.IsKeywordEnabled(k) ? "on" : "off")} -> {(b.IsKeywordEnabled(k) ? "on" : "off")}");

        foreach (var (prop, ratio) in EffectProps)
        {
            if (!a.HasProperty(prop) || !b.HasProperty(prop)) continue;
            float va = a.GetFloat(prop) * Get(a, ratio, 1) * unitA;
            float vb = b.GetFloat(prop) * Get(b, ratio, 1) * unitB;
            if (Mathf.Abs(va) < 1e-5f && Mathf.Abs(vb) < 1e-5f) continue;
            float pct = Mathf.Abs(va) > 1e-5f ? (vb - va) / Mathf.Abs(va) * 100f : 100f;
            if (Mathf.Abs(pct) > 2f)
                diffs.Add($"{prop}: {pct:+0.#;-0.#}% on screen (value {src.GetFloat(prop):0.###} -> {dst.GetFloat(prop):0.###}, " +
                          $"{ratio} {Get(a, ratio, 1):0.###} -> {Get(b, ratio, 1):0.###})");
        }

        foreach (var c in Colors)
            if (a.HasProperty(c) && b.HasProperty(c) && a.GetColor(c) != b.GetColor(c))
                diffs.Add($"{c}: {a.GetColor(c)} -> {b.GetColor(c)}");

        DestroyImmediate(a);
        DestroyImmediate(b);
        return diffs;
    }

    static float Get(Material m, string prop, float fallback) => m.HasProperty(prop) ? m.GetFloat(prop) : fallback;

    // ---------------------------------------------------------------- Leftovers

    void FindLeftovers()
    {
        if (sourceMats.Count == 0) Scan();
        var guids = new HashSet<string> { AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(sourceFont)) };
        foreach (var m in sourceMats)
        {
            string p = AssetDatabase.GetAssetPath(m);
            if (p.EndsWith(".mat")) guids.Add(AssetDatabase.AssetPathToGUID(p));
        }
        var skip = new HashSet<string>(sourceMats.Select(AssetDatabase.GetAssetPath)) { AssetDatabase.GetAssetPath(sourceFont) };
        string[] exts = { ".prefab", ".unity", ".asset", ".mat", ".playable", ".controller" };

        Log("Files still referencing the source font/presets (needs Force Text serialization):");
        int found = 0;
        foreach (var file in Directory.EnumerateFiles("Assets", "*.*", SearchOption.AllDirectories))
        {
            string f = file.Replace('\\', '/');
            if (!exts.Any(f.EndsWith) || skip.Contains(f)) continue;
            string text;
            try { text = File.ReadAllText(f); } catch { continue; }
            if (guids.Any(text.Contains)) { Log("  " + f); found++; }
        }
        Log(found == 0 ? "  none. Also search code for address/path strings." : "Also search code for address/path strings.");
    }

    // ---------------------------------------------------------------- Helpers

    static string[] PrefabPaths() => AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" })
        .Select(AssetDatabase.GUIDToAssetPath).Where(p => p.EndsWith(".prefab")).ToArray();

    void ForEachScene(string title, Func<string, IEnumerable<TMP_Text>, bool> action)
    {
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var setup = EditorSceneManager.GetSceneManagerSetup();
        var scenes = AssetDatabase.FindAssets("t:Scene", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).ToArray();
        for (int i = 0; i < scenes.Length; i++)
        {
            if (EditorUtility.DisplayCancelableProgressBar(title, scenes[i], (float)i / scenes.Length)) break;
            try
            {
                var scene = EditorSceneManager.OpenScene(scenes[i], OpenSceneMode.Single);
                action(scenes[i], scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<TMP_Text>(true)).Where(t => t != null).ToList());
            }
            catch (Exception ex) { Log($"ERROR scanning {scenes[i]}: {ex}"); }
        }
        EditorUtility.ClearProgressBar();
        if (setup.Length > 0) EditorSceneManager.RestoreSceneManagerSetup(setup);
    }

    // Atlas-dependent SDF values must come from the target font.
    static void CopyAtlasProps(Material src, Material dst)
    {
        CopyFloat(src, dst, ShaderUtilities.ID_TextureWidth);
        CopyFloat(src, dst, ShaderUtilities.ID_TextureHeight);
        CopyFloat(src, dst, ShaderUtilities.ID_GradientScale);
        CopyFloat(src, dst, ShaderUtilities.ID_WeightNormal);
        CopyFloat(src, dst, ShaderUtilities.ID_WeightBold);
    }

    static void CopyUnderlay(Material src, Material dst)
    {
        dst.DisableKeyword(ShaderUtilities.Keyword_Underlay);
        dst.DisableKeyword("UNDERLAY_INNER");
        dst.EnableKeyword(src.IsKeywordEnabled("UNDERLAY_INNER") ? "UNDERLAY_INNER" : ShaderUtilities.Keyword_Underlay);
        if (src.HasProperty(ShaderUtilities.ID_UnderlayColor) && dst.HasProperty(ShaderUtilities.ID_UnderlayColor))
            dst.SetColor(ShaderUtilities.ID_UnderlayColor, src.GetColor(ShaderUtilities.ID_UnderlayColor));
        CopyFloat(src, dst, ShaderUtilities.ID_UnderlayOffsetX);
        CopyFloat(src, dst, ShaderUtilities.ID_UnderlayOffsetY);
        CopyFloat(src, dst, ShaderUtilities.ID_UnderlayDilate);
        CopyFloat(src, dst, ShaderUtilities.ID_UnderlaySoftness);
    }

    static void CopyFloat(Material src, Material dst, int id)
    {
        if (src.HasProperty(id) && dst.HasProperty(id)) dst.SetFloat(id, src.GetFloat(id));
    }

    static string HierarchyPath(Transform t)
    {
        var parts = new List<string>();
        for (; t != null; t = t.parent) parts.Add(t.name);
        parts.Reverse();
        return string.Join("/", parts);
    }

    static string Sanitize(string name) => string.Concat(name.Split(Path.GetInvalidFileNameChars()));

    void Log(string line)
    {
        log.AppendLine(line);
        Repaint();
    }
}
#endif
