#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Moves TextMeshPro text from one font asset to another, carrying its material presets across.
///
/// Typical uses:
///   - Merging a duplicate font asset (e.g. one with an effect baked into its atlas) into the base font.
///   - Swapping a project from one font asset to a regenerated one.
///
/// What it does:
///   1. Finds every material that uses the source font's atlas (its default material plus all presets).
///   2. Creates a matching preset on the target font's atlas, keeping face/outline/glow/underlay settings.
///      This includes the source font's own default material, saved as "<target>_FromSourceDefault".
///      Optionally applies the underlay from a reference material on the target font.
///   3. Repoints every TMP_Text in prefabs and scenes from the source font/materials to the target ones.
///   4. Lists any other files still referencing the source font or presets (ScriptableObjects,
///      Addressables groups, etc.) for manual cleanup.
///
/// Run "Dry run" first and read the log. Commit to version control before "Migrate".
/// Put this file in an Editor folder. Open it from Tools > TextMeshPro > Font Asset Migrator.
/// </summary>
public class TmpFontAssetMigrator : EditorWindow
{
    TMP_FontAsset sourceFont;
    TMP_FontAsset targetFont;
    string nameSuffix = "";
    string outputFolder = "";
    bool includeScenes = true;

    bool applyUnderlay;
    Material underlayReference;
    bool overwriteExistingUnderlay;

    Vector2 scroll;
    string lastLog = "";

    [MenuItem("Tools/TextMeshPro/Font Asset Migrator")]
    static void Open() => GetWindow<TmpFontAssetMigrator>("TMP Font Migrator");

    void OnGUI()
    {
        EditorGUILayout.LabelField("Fonts", EditorStyles.boldLabel);
        sourceFont = (TMP_FontAsset)EditorGUILayout.ObjectField("Source font (migrate from)", sourceFont, typeof(TMP_FontAsset), false);
        targetFont = (TMP_FontAsset)EditorGUILayout.ObjectField("Target font (migrate to)", targetFont, typeof(TMP_FontAsset), false);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("New presets", EditorStyles.boldLabel);
        nameSuffix = EditorGUILayout.TextField(new GUIContent("Name suffix",
            "Preset names have the source font name replaced by target font name + this suffix."), nameSuffix);
        if (targetFont != null && string.IsNullOrEmpty(outputFolder))
            outputFolder = Path.GetDirectoryName(AssetDatabase.GetAssetPath(targetFont)).Replace('\\', '/');
        outputFolder = EditorGUILayout.TextField("Output folder", outputFolder);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Optional effect", EditorStyles.boldLabel);
        applyUnderlay = EditorGUILayout.Toggle(new GUIContent("Apply underlay",
            "Copy underlay settings from a reference material onto every new preset. " +
            "Use when the source font had an effect baked into its atlas."), applyUnderlay);
        using (new EditorGUI.DisabledScope(!applyUnderlay))
        {
            underlayReference = (Material)EditorGUILayout.ObjectField("Underlay reference", underlayReference, typeof(Material), false);
            overwriteExistingUnderlay = EditorGUILayout.Toggle("Overwrite existing underlay", overwriteExistingUnderlay);
        }

        EditorGUILayout.Space();
        includeScenes = EditorGUILayout.Toggle("Include scenes", includeScenes);

        string problem = Validate();
        if (problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);

        using (new EditorGUI.DisabledScope(problem != null))
        {
            if (GUILayout.Button("Dry run")) Run(false);
            if (GUILayout.Button("Migrate") &&
                EditorUtility.DisplayDialog("Migrate", "This creates materials and rewrites prefabs/scenes. Commit first.", "Migrate", "Cancel"))
                Run(true);
        }

        scroll = EditorGUILayout.BeginScrollView(scroll);
        EditorGUILayout.TextArea(lastLog, GUILayout.ExpandHeight(true));
        EditorGUILayout.EndScrollView();
    }

    string Validate()
    {
        if (sourceFont == null || targetFont == null) return "Assign a source and target font.";
        if (sourceFont == targetFont) return "Source and target must differ.";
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

    void Run(bool apply)
    {
        ShaderUtilities.GetShaderPropertyIDs();
        var log = new StringBuilder();
        log.AppendLine(apply ? "=== MIGRATE ===" : "=== DRY RUN (nothing changed) ===");
        log.AppendLine($"{sourceFont.name}  ->  {targetFont.name}");

        if (sourceFont.atlasPadding != targetFont.atlasPadding || sourceFont.faceInfo.pointSize != targetFont.faceInfo.pointSize)
            log.AppendLine($"WARNING: padding {sourceFont.atlasPadding} vs {targetFont.atlasPadding}, " +
                           $"point size {sourceFont.faceInfo.pointSize} vs {targetFont.faceInfo.pointSize}. " +
                           "Outline/dilate/glow/underlay widths are relative to these, so presets may render thicker or thinner. Check each one.");

        // 1. Every material on the source atlas.
        var sourceAtlas = sourceFont.atlasTexture;
        var sourceMats = new HashSet<Material>();
        if (sourceFont.material != null) sourceMats.Add(sourceFont.material);
        foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets" }))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            foreach (var m in AssetDatabase.LoadAllAssetsAtPath(p).OfType<Material>())
                if (m.HasProperty(ShaderUtilities.ID_MainTex) && m.GetTexture(ShaderUtilities.ID_MainTex) == sourceAtlas)
                    sourceMats.Add(m);
        }
        log.AppendLine($"\nFound {sourceMats.Count} materials on the source atlas.");

        // 2. Matching presets on the target atlas. The source font's default material is copied too,
        //    so texts using it keep its look (underlay, outline, etc.) instead of falling back to
        //    the target's default material.
        var map = new Dictionary<Material, Material>();
        foreach (var src in sourceMats.OrderBy(m => m.name))
        {
            string newName = src == sourceFont.material
                ? targetFont.name + nameSuffix + "_FromSourceDefault"
                : src.name.Contains(sourceFont.name)
                ? src.name.Replace(sourceFont.name, targetFont.name + nameSuffix)
                : targetFont.name + nameSuffix + "_" + src.name;
            string path = AssetDatabase.GenerateUniqueAssetPath($"{outputFolder}/{Sanitize(newName)}.mat");

            var m = new Material(src) { name = Path.GetFileNameWithoutExtension(path) };
            CopyAtlasProps(targetFont.material, m);
            m.SetTexture(ShaderUtilities.ID_MainTex, targetFont.atlasTexture);

            if (applyUnderlay)
            {
                bool hasUnderlay = src.IsKeywordEnabled(ShaderUtilities.Keyword_Underlay) || src.IsKeywordEnabled("UNDERLAY_INNER");
                if (!m.HasProperty(ShaderUtilities.ID_UnderlayColor))
                    log.AppendLine($"  WARNING {src.name}: shader '{src.shader.name}' has no underlay. Not added.");
                else if (hasUnderlay && !overwriteExistingUnderlay)
                    log.AppendLine($"  NOTE {src.name}: has its own underlay, kept.");
                else
                    CopyUnderlay(underlayReference, m);
            }

            ShaderUtilities.UpdateShaderRatios(m);
            log.AppendLine($"  {src.name}  ->  {path}");

            if (apply) AssetDatabase.CreateAsset(m, path);
            map[src] = m;
        }
        if (apply) AssetDatabase.SaveAssets();

        // 3. Prefabs.
        int changed = 0;
        log.AppendLine("\nPrefabs:");
        foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (!path.EndsWith(".prefab")) continue;
            var root = PrefabUtility.LoadPrefabContents(path);
            int n = Process(root.GetComponentsInChildren<TMP_Text>(true), map, sourceMats, path, apply, log);
            if (n > 0 && apply) PrefabUtility.SaveAsPrefabAsset(root, path);
            PrefabUtility.UnloadPrefabContents(root);
            changed += n;
        }

        // 4. Scenes.
        if (includeScenes)
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) { log.AppendLine("Cancelled before scenes."); Finish(log); return; }
            var setup = EditorSceneManager.GetSceneManagerSetup();
            log.AppendLine("\nScenes:");
            foreach (var guid in AssetDatabase.FindAssets("t:Scene", new[] { "Assets" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                var texts = scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<TMP_Text>(true));
                int n = Process(texts, map, sourceMats, path, apply, log);
                if (n > 0 && apply) EditorSceneManager.SaveScene(scene);
                changed += n;
            }
            if (setup.Length > 0) EditorSceneManager.RestoreSceneManagerSetup(setup);
        }
        log.AppendLine($"\n{(apply ? "Changed" : "Would change")} {changed} TMP components.");

        // 5. Other references (needs Force Text serialization).
        var sourceGuids = new HashSet<string> { AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(sourceFont)) };
        foreach (var m in sourceMats)
        {
            string p = AssetDatabase.GetAssetPath(m);
            if (p.EndsWith(".mat")) sourceGuids.Add(AssetDatabase.AssetPathToGUID(p));
        }
        var skipFiles = new HashSet<string>(sourceMats.Select(AssetDatabase.GetAssetPath)) { AssetDatabase.GetAssetPath(sourceFont) };
        string[] exts = apply
            ? new[] { ".prefab", ".unity", ".asset", ".mat", ".playable", ".controller" }
            : new[] { ".asset", ".mat", ".playable", ".controller" }; // dry run: prefabs/scenes still reference, so skip them
        log.AppendLine(apply ? "\nFiles still referencing the source font/presets:" : "\nNon-prefab/scene files referencing the source font/presets:");
        foreach (var file in Directory.EnumerateFiles("Assets", "*.*", SearchOption.AllDirectories))
        {
            string f = file.Replace('\\', '/');
            if (!exts.Any(f.EndsWith) || skipFiles.Contains(f)) continue;
            string text;
            try { text = File.ReadAllText(f); } catch { continue; }
            if (sourceGuids.Any(text.Contains)) log.AppendLine("  " + f);
        }
        log.AppendLine("Also search code for address/path strings that load the source font or presets.");

        Finish(log);
    }

    int Process(IEnumerable<TMP_Text> texts, Dictionary<Material, Material> map, HashSet<Material> sourceMats,
                string context, bool apply, StringBuilder log)
    {
        int count = 0;
        foreach (var t in texts)
        {
            var so = new SerializedObject(t);
            var fontProp = so.FindProperty("m_fontAsset");
            var matProp = so.FindProperty("m_sharedMaterial");
            bool isInstance = PrefabUtility.IsPartOfPrefabInstance(t);
            bool touched = false;

            // Values inherited from a nested prefab are fixed in that prefab's own asset, so skip them here.
            if (fontProp.objectReferenceValue == sourceFont && (!isInstance || fontProp.prefabOverride))
            {
                fontProp.objectReferenceValue = targetFont;
                touched = true;
            }
            if (matProp.objectReferenceValue is Material mat && sourceMats.Contains(mat) && (!isInstance || matProp.prefabOverride))
            {
                matProp.objectReferenceValue = map[mat];
                touched = true;
            }

            if (!touched) continue;
            count++;
            log.AppendLine($"  {context} :: {HierarchyPath(t.transform)}");
            if (apply) so.ApplyModifiedPropertiesWithoutUndo();
        }
        return count;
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
        if (src.IsKeywordEnabled("UNDERLAY_INNER")) dst.EnableKeyword("UNDERLAY_INNER");
        else dst.EnableKeyword(ShaderUtilities.Keyword_Underlay);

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

    void Finish(StringBuilder log)
    {
        lastLog = log.ToString();
        string file = "Temp/TmpFontAssetMigrator.log";
        File.WriteAllText(file, lastLog);
        Debug.Log($"TMP Font Asset Migrator finished. Full log: {Path.GetFullPath(file)}\n{lastLog}");
        AssetDatabase.Refresh();
    }
}
#endif
