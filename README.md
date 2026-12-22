# TMP Font Asset Migrator

Unity editor tool that moves TextMeshPro text from one font asset to another and carries its material presets across.

## Install

Copy the `Editor` folder into your project's `Assets`. Open it from **Tools > TextMeshPro > Font Asset Migrator**.

## Use

1. Set **Source font** (the one you're getting rid of) and **Target font** (the one you keep).
2. To do just a few texts: select them (or a parent) in the Hierarchy, in a scene or Prefab Mode, and click **Migrate selected objects**. It changes them in place, is undoable with Ctrl+Z, and doesn't save, so save the scene or prefab yourself. Tick **Leave old copy** to also leave a faded red copy of each text, still on the old font, right behind it so you can compare. Copies are never saved and are ignored by layout groups. **Remove old copies** clears them. On a prefab instance the change is saved as an override, so for prefabs it's cleaner to open the prefab in Prefab Mode and do it there.
3. Click **Scan**. The list shows every material on the source atlas, and under each one the prefabs and scenes using it, with the objects inside.
4. Migrate as much or as little as you want:
   - **Create preset** makes the new material on the target atlas without touching any text, so you can check it first.
   - **Migrate** on a file row migrates just that file for that material.
   - **Migrate** on a material row migrates every file using it.
   - Tick files (or a material to tick all its files) and click **Migrate selected**.
   - **Migrate all** does everything.
5. Click **Check presets** to compare each preset with its source as it will look on screen (see below).
6. Click **Find leftover references** to list other files still pointing at the source font or presets, such as Addressables groups, ScriptableObjects and fallback tables.

Commit before migrating.

## Details

- New presets copy everything from the source material (face, outline, glow, underlay) and take the atlas-specific values from the target font. The source font's own default material is copied as `<target>_FromSourceDefault`.
- New presets are tagged in their import settings with the material they came from. Re-scanning or reopening Unity reuses them instead of making duplicates.
- Font and material are always switched together on each text component, since TMP resets a material whose atlas doesn't match the font.
- Values inherited from a nested prefab are left for that prefab's own file, so no new overrides are created.
- **Apply underlay** is only for adding a shadow that no material has, such as one baked into the source atlas. Existing underlays come across without it.
- **Scale effects to match** (on by default) adjusts outline, dilate, softness, underlay and glow values when the fonts differ in padding or sampling point size, so effects look the same size on the target font. The scale factor shows in the window. Values that would go past TMP's limits are clamped and logged; that means the target font needs more padding.
- **Match text size** (on by default) multiplies font size and auto-size min/max on migrated text by the cap height ratio between the fonts, so letters render the same height. Effect scaling accounts for this. Rich text `<size>` tags are not changed.
- **Fit to old bounds** (on by default) renders each migrated text with the old font, then again after migrating, and fine-tunes font size and the text's margins so the actual letter shapes match in height and position. It measures each glyph's outline, not the yellow box TMP draws, because that box comes from the font's ascender and descender lines, which differ between fonts. It repeats until within 0.5% of the text height. **Fit width with character spacing** (on by default) also adjusts Character Spacing so the text is as wide as before, since bold and regular letters differ in width. The RectTransform is not touched, so layout groups and neighbors are unaffected. It measures the text saved in the prefab or scene, skips empty and auto-size text, and skips the size fit when line wrapping changes. Anything still more than 2% off in height or position, or 10% in width, is logged as CHECK.
- **Check presets** reports font metric differences (cap height, ascent, descent, line height, after size matching) and, for each preset, any keyword, color or on-screen effect size that differs from its source by more than 2%. On-screen size accounts for padding, point size, face scale, text size change and TMP's scale ratios. A difference usually means a value was clamped or TMP's scale ratio shrank an effect because it overflowed the padding.
- **Rebuild** (per material) and **Rebuild all presets** regenerate presets already created, in place, keeping their GUIDs so migrated text keeps pointing at them. Use after changing options.
- The leftover scan needs Force Text asset serialization. Code that loads fonts or materials by address or path is not checked.

---

# Share Font Atlas

Separate tool in the same folder, at **Tools > TextMeshPro > Share Font Atlas**.

Use it when you have duplicate font assets made from the same font that only differ in Face Info (descent, line height and so on). Each duplicate normally carries its own atlas texture. This tool makes the duplicates ("variants") use the base font's atlas instead, so the texture is stored once.

For each variant it:

1. Copies the base font's glyph table, character table, kerning and atlas settings.
2. Points the variant at the base atlas and removes the variant's own atlas texture from its asset file.
3. Keeps the variant's own Face Info, rescaled to the base font's sampling point size.
4. Repoints every material that used the variant's old atlas to the base atlas, in place.

Font assets and materials keep their GUIDs, so prefabs, scenes and text components don't change, and text using a variant keeps its metrics.

## Use

1. Set the **Base font**. It must be Static.
2. Add the variants (select them in the Project window and click **Add selected fonts**).
3. If a variant's atlas had an effect baked in, such as a drop shadow, tick **Add underlay** and pick a reference material on the base atlas with the underlay tuned.
4. Click **Dry run**. The log shows Face Info differences kept, atlas textures removed, materials repointed, effect scaling, and any characters the variant has that the base doesn't (those would render as missing).
5. Commit, then click **Sync**.

Run **Sync** again after regenerating the base font so the variants pick up the new glyph tables.

## Notes

- **Scale effects to match** rescales outline, dilate, softness, underlay and glow on repointed materials when the base atlas has a different padding or sampling point size. Values past TMP's limits are clamped and logged; that means the base font needs more padding.
- Once shared, a variant's presets use the same atlas as the base font's, so TMP's Material Preset dropdown shows them for both.
- Atlas memory only drops if nothing else still references the removed textures. Check in the Profiler or a build.
