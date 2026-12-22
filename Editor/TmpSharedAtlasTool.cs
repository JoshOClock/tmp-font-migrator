#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore;

/// <summary>
/// Makes "variant" TMP font assets share a base font asset's atlas, so duplicates that only differ in
/// Face Info (descent, line height, etc.) stop costing a full atlas texture each.
///
/// For each variant it:
///   - copies the base font's glyph table, character table, kerning and atlas settings,
///   - points it at the base font's atlas texture(s) and removes its own atlas texture(s),
///   - keeps its own Face Info, rescaled to the base font's sampling point size,
///   - repoints every material that used its old atlas to the base atlas, in place.
///
/// Every font asset and material keeps its GUID, so prefabs, scenes and text components need no changes.
/// Run "Sync" again whenever the base font is regenerated.
///
/// Optional: if a variant's atlas had an effect baked in (e.g. a drop shadow), it is lost when switching
/// to the base atlas. "Add underlay" copies the underlay from a reference material onto the repointed
/// materials to replace it.
///
/// Base font must be static (dynamic fonts add glyphs at runtime that variants wouldn't know about).
/// Commit to version control first. Open from Tools > TextMeshPro > Share Font Atlas.
/// </summary>
public class TmpSharedAtlasTool : EditorWindow
{
    TMP_FontAsset baseFont;
    List<TMP_FontAsset> variants = new List<TMP_FontAsset>();
    bool scaleEffects = true;
    bool addUnderlay;
    Material underlayReference;
    bool overwriteExistingUnderlay;

    Vector2 scroll, logScroll;
    readonly StringBuilder log = new StringBuilder();

    // Font asset fields copied from the base. Face Info and the variant's own material are not in this list.
    static readonly string[] CopiedFields =
    {
        "m_GlyphTable", "m_CharacterTable", "m_FontFeatureTable",
        "m_AtlasTextures", "m_AtlasTextureIndex", "m_IsMultiAtlasTexturesEnabled",
        "m_AtlasWidth", "m_AtlasHeight", "m_AtlasPadding", "m_AtlasRenderMode",
        "m_UsedGlyphRects", "m_FreeGlyphRects", "m_AtlasPopulationMode",
    };

    static readonly string[] ScaledProps =
    {
        "_FaceDilate", "_OutlineWidth", "_OutlineSoftness",
        "_UnderlayOffsetX", "_UnderlayOffsetY", "_UnderlayDilate", "_UnderlaySoftness",
        "_GlowOffset", "_GlowInner", "_GlowOuter",
    };

    [MenuItem("Tools/TextMeshPro/Share Font Atlas")]
    static void Open() => GetWindow<TmpSharedAtlasTool>("Share Font Atlas");

    // ---------------------------------------------------------------- UI

    void OnGUI()
    {
        baseFont = (TMP_FontAsset)EditorGUILayout.ObjectField("Base font (keeps its atlas)", baseFont, typeof(TMP_FontAsset), false);

        EditorGUILayout.LabelField("Variants (will use the base atlas)", EditorStyles.boldLabel);
        for (int i = 0; i < variants.Count; i++)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                variants[i] = (TMP_FontAsset)EditorGUILayout.ObjectField(variants[i], typeof(TMP_FontAsset), false);
                if (GUILayout.Button("X", GUILayout.Width(22))) { variants.RemoveAt(i); GUIUtility.ExitGUI(); }
            }
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Add slot", GUILayout.Width(80))) variants.Add(null);
            if (GUILayout.Button("Add selected fonts", GUILayout.Width(130)))
                foreach (var f in Selection.objects.OfType<TMP_FontAsset>())
                    if (f != baseFont && !variants.Contains(f)) variants.Add(f);
        }

        EditorGUILayout.Space();
        scaleEffects = EditorGUILayout.Toggle(new GUIContent("Scale effects to match",
            "If the base atlas has a different padding or sampling point size, rescales outline, dilate, " +
            "softness, underlay and glow on the repointed materials so they look the same size."), scaleEffects);
        addUnderlay = EditorGUILayout.Toggle(new GUIContent("Add underlay",
            "For variants whose atlas had a shadow baked in. Copies the underlay from a reference material " +
            "(on the base atlas) onto the repointed materials."), addUnderlay);
        if (addUnderlay)
        {
            EditorGUI.indentLevel++;
            underlayReference = (Material)EditorGUILayout.ObjectField("Underlay reference", underlayReference, typeof(Material), false);
            overwriteExistingUnderlay = EditorGUILayout.Toggle("Overwrite existing underlay", overwriteExistingUnderlay);
            EditorGUI.indentLevel--;
        }

        string problem = Validate();
        if (problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);

        using (new EditorGUI.DisabledScope(problem != null))
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Dry run")) Run(false);
            if (GUILayout.Button("Sync") &&
                EditorUtility.DisplayDialog("Share Font Atlas", "Rewrites the variant font assets and their materials in place. Commit first.", "Sync", "Cancel"))
                Run(true);
        }

        EditorGUILayout.LabelField("Log", EditorStyles.boldLabel);
        logScroll = EditorGUILayout.BeginScrollView(logScroll, GUILayout.ExpandHeight(true));
        EditorGUILayout.TextArea(log.ToString(), GUILayout.ExpandHeight(true));
        EditorGUILayout.EndScrollView();
    }

    string Validate()
    {
        if (baseFont == null) return "Assign a base font.";
        if (baseFont.atlasTexture == null || baseFont.material == null) return "Base font has no atlas or material.";
        if (baseFont.atlasPopulationMode != AtlasPopulationMode.Static)
            return "Base font must be Static. A dynamic base adds glyphs at runtime that variants wouldn't get.";
        var list = variants.Where(v => v != null).ToList();
        if (list.Count == 0) return "Add at least one variant.";
        if (list.Contains(baseFont)) return "The base font can't also be a variant.";
        if (list.Distinct().Count() != list.Count) return "A variant is listed twice.";
        if (addUnderlay)
        {
            ShaderUtilities.GetShaderPropertyIDs();
            if (underlayReference == null) return "Assign an underlay reference material, or turn off Add underlay.";
            if (underlayReference.GetTexture(ShaderUtilities.ID_MainTex) != baseFont.atlasTexture)
                return "Underlay reference must use the base font's atlas.";
            if (!underlayReference.IsKeywordEnabled(ShaderUtilities.Keyword_Underlay) && !underlayReference.IsKeywordEnabled("UNDERLAY_INNER"))
                return "Underlay reference needs Underlay enabled.";
        }
        return null;
    }

    // ---------------------------------------------------------------- Run

    void Run(bool apply)
    {
        ShaderUtilities.GetShaderPropertyIDs();
        log.Clear();
        Log(apply ? "=== SYNC ===" : "=== DRY RUN (nothing changed) ===");
        Log($"Base: {baseFont.name}  ({baseFont.atlasWidth}x{baseFont.atlasHeight}, padding {baseFont.atlasPadding}, " +
            $"point size {baseFont.faceInfo.pointSize}, {baseFont.characterTable.Count} characters)");

        var allMats = AllMaterials();
        foreach (var v in variants.Where(x => x != null))
        {
            Log($"\n{v.name}");
            SyncVariant(v, allMats, apply);
        }

        if (apply)
        {
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Log("\nDone. Check a few texts using each variant, then check memory in a build or the Profiler.");
        }
    }

    void SyncVariant(TMP_FontAsset v, List<Material> allMats, bool apply)
    {
        var baseAtlases = new HashSet<Texture2D>(baseFont.atlasTextures.Where(t => t != null));
        var oldAtlases = v.atlasTextures.Where(t => t != null && !baseAtlases.Contains(t)).ToList();
        bool alreadyShared = oldAtlases.Count == 0;

        // Characters the variant had that the base atlas doesn't: these would render as missing.
        var baseChars = new HashSet<uint>(baseFont.characterTable.Select(c => c.unicode));
        var lost = v.characterTable.Select(c => c.unicode).Where(u => !baseChars.Contains(u)).ToList();
        if (lost.Count > 0)
            Log($"  WARNING: {lost.Count} characters in this variant aren't in the base font and will be missing: " +
                string.Join("", lost.Take(40).Select(u => u <= 0xFFFF ? ((char)u).ToString() : $" U+{u:X} ")) + (lost.Count > 40 ? " ..." : ""));

        if (v.atlasPopulationMode != AtlasPopulationMode.Static)
            Log("  NOTE: variant is Dynamic. It will be set to Static, like the base.");

        // Face Info: keep the variant's own metrics, rescaled to the base sampling point size so they line up
        // with the base glyph metrics.
        var oldFace = v.faceInfo;
        var newFace = RescaleFaceInfo(oldFace, baseFont.faceInfo.pointSize);
        LogFaceInfoDiff(baseFont.faceInfo, newFace);
        if (!Mathf.Approximately(oldFace.pointSize, newFace.pointSize))
            Log($"  Face Info rescaled from point size {oldFace.pointSize} to {newFace.pointSize}.");

        // Materials that use the variant's own atlas (its default material and all presets).
        // On a re-sync, also the ones already on the base atlas that belong to this variant's asset file.
        var mats = allMats.Where(m => oldAtlases.Contains(m.GetTexture(ShaderUtilities.ID_MainTex) as Texture2D)).ToList();
        if (v.material != null && !mats.Contains(v.material)) mats.Add(v.material);

        long freed = oldAtlases.Sum(t => (long)UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t));
        Log(alreadyShared
            ? "  Already shares the base atlas. Re-syncing glyph tables. Presets now on the shared atlas can't be told apart " +
              "from the base font's, so only this variant's own material is updated. If the base was regenerated with a " +
              "different padding or point size, rescale those presets with the Font Asset Migrator's Check presets / Rebuild."
            : $"  Removes {oldAtlases.Count} atlas texture(s) ({oldAtlases.Sum(t => t.width * t.height) / 1024 / 1024f:0.#} MP, ~{freed / 1024f / 1024f:0.#} MB in editor).");
        Log($"  Repoints {mats.Count} material(s):");

        // Effect scale for the repointed materials: same text size, so only padding and point size matter.
        float oldPS = oldFace.pointSize, newPS = baseFont.faceInfo.pointSize;
        float newGS = baseFont.material.HasProperty(ShaderUtilities.ID_GradientScale) ? baseFont.material.GetFloat(ShaderUtilities.ID_GradientScale) : baseFont.atlasPadding + 1;

        foreach (var m in mats)
        {
            float oldGS = m.HasProperty(ShaderUtilities.ID_GradientScale) ? m.GetFloat(ShaderUtilities.ID_GradientScale) : v.atlasPadding + 1;
            float k = scaleEffects && oldPS > 0 && newPS > 0 && newGS > 0 ? (oldGS / oldPS) / (newGS / newPS) : 1f;
            Log($"    {m.name}{(Mathf.Approximately(k, 1f) ? "" : $"  (effects x{k:0.###})")}");
            if (!apply) { ReportClamps(m, k); continue; }

            Undo.RecordObject(m, "Share Font Atlas");
            ScaleEffects(m, k);
            m.SetTexture(ShaderUtilities.ID_MainTex, baseFont.atlasTexture);
            CopyFloat(baseFont.material, m, ShaderUtilities.ID_TextureWidth);
            CopyFloat(baseFont.material, m, ShaderUtilities.ID_TextureHeight);
            CopyFloat(baseFont.material, m, ShaderUtilities.ID_GradientScale);
            CopyFloat(baseFont.material, m, ShaderUtilities.ID_WeightNormal);
            CopyFloat(baseFont.material, m, ShaderUtilities.ID_WeightBold);

            if (addUnderlay)
            {
                bool has = m.IsKeywordEnabled(ShaderUtilities.Keyword_Underlay) || m.IsKeywordEnabled("UNDERLAY_INNER");
                if (!m.HasProperty(ShaderUtilities.ID_UnderlayColor)) Log($"      no underlay in shader '{m.shader.name}', skipped");
                else if (has && !overwriteExistingUnderlay) Log("      has its own underlay, kept");
                else CopyUnderlay(underlayReference, m);
            }
            ShaderUtilities.UpdateShaderRatios(m);
            EditorUtility.SetDirty(m);
        }

        if (!apply) return;

        // Copy the base font's tables and atlas references onto the variant.
        var src = new SerializedObject(baseFont);
        var dst = new SerializedObject(v);
        foreach (var name in CopiedFields)
        {
            var p = src.FindProperty(name);
            if (p != null && dst.FindProperty(name) != null) dst.CopyFromSerializedProperty(p);
        }
        dst.ApplyModifiedPropertiesWithoutUndo();
        v.faceInfo = newFace;

        // Remove the variant's own atlas texture(s), which live inside its .asset file.
        string vPath = AssetDatabase.GetAssetPath(v);
        foreach (var tex in oldAtlases)
        {
            if (AssetDatabase.GetAssetPath(tex) != vPath) { Log($"  kept {tex.name}: not stored in the variant's file"); continue; }
            AssetDatabase.RemoveObjectFromAsset(tex);
            DestroyImmediate(tex, true);
        }

        v.ReadFontAssetDefinition();
        EditorUtility.SetDirty(v);
        Log("  Synced.");
    }

    // ---------------------------------------------------------------- Helpers

    static FaceInfo RescaleFaceInfo(FaceInfo f, float newPointSize)
    {
        if (f.pointSize <= 0 || Mathf.Approximately(f.pointSize, newPointSize)) return f;
        float k = newPointSize / f.pointSize;
        f.lineHeight *= k;
        f.ascentLine *= k;
        f.capLine *= k;
        f.meanLine *= k;
        f.baseline *= k;
        f.descentLine *= k;
        f.superscriptOffset *= k;
        f.subscriptOffset *= k;
        f.underlineOffset *= k;
        f.underlineThickness *= k;
        f.strikethroughOffset *= k;
        f.strikethroughThickness *= k;
        f.tabWidth *= k;
        f.pointSize = (int)newPointSize;
        return f;
    }

    void LogFaceInfoDiff(FaceInfo b, FaceInfo v)
    {
        var diffs = new List<string>();
        void D(string n, float x, float y) { if (!Mathf.Approximately(x, y)) diffs.Add($"{n} {x:0.##} (base) vs {y:0.##}"); }
        D("Line Height", b.lineHeight, v.lineHeight);
        D("Ascent", b.ascentLine, v.ascentLine);
        D("Cap", b.capLine, v.capLine);
        D("Mean", b.meanLine, v.meanLine);
        D("Baseline", b.baseline, v.baseline);
        D("Descent", b.descentLine, v.descentLine);
        D("Scale", b.scale, v.scale);
        D("Underline", b.underlineOffset, v.underlineOffset);
        Log(diffs.Count == 0 ? "  Face Info: same as base." : "  Face Info kept: " + string.Join(", ", diffs));
    }

    static List<Material> AllMaterials()
    {
        var list = new List<Material>();
        foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets" }))
            foreach (var m in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GUIDToAssetPath(guid)).OfType<Material>())
                if (m != null && m.shader != null && m.HasProperty(ShaderUtilities.ID_MainTex) && !list.Contains(m))
                    list.Add(m);
        // Font assets hold their default material as a sub-asset; FindAssets may not list those.
        foreach (var guid in AssetDatabase.FindAssets("t:TMP_FontAsset", new[] { "Assets" }))
            foreach (var m in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GUIDToAssetPath(guid)).OfType<Material>())
                if (m != null && m.shader != null && m.HasProperty(ShaderUtilities.ID_MainTex) && !list.Contains(m))
                    list.Add(m);
        return list;
    }

    static float Min(string p) => p == "_OutlineWidth" || p == "_OutlineSoftness" || p == "_UnderlaySoftness" || p == "_GlowInner" || p == "_GlowOuter" ? 0f : -1f;

    void ScaleEffects(Material m, float k)
    {
        if (Mathf.Approximately(k, 1f)) return;
        foreach (var p in ScaledProps)
        {
            if (!m.HasProperty(p)) continue;
            float v = m.GetFloat(p) * k;
            if (v < Min(p) || v > 1f)
            {
                Log($"      {p} {m.GetFloat(p):0.###} x {k:0.###} = {v:0.###}, clamped. Base font needs more padding for this effect.");
                v = Mathf.Clamp(v, Min(p), 1f);
            }
            m.SetFloat(p, v);
        }
    }

    void ReportClamps(Material m, float k)
    {
        if (Mathf.Approximately(k, 1f)) return;
        foreach (var p in ScaledProps)
        {
            if (!m.HasProperty(p)) continue;
            float v = m.GetFloat(p) * k;
            if (v < Min(p) || v > 1f) Log($"      {p} would be {v:0.###}, past TMP's limit. Base font needs more padding for this effect.");
        }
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

    void Log(string line)
    {
        log.AppendLine(line);
        Repaint();
    }
}
#endif
