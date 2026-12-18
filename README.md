# TMP Font Asset Migrator

Unity editor tool that moves TextMeshPro text from one font asset to another and carries its material presets across.

## Install

Copy the `Editor` folder into your project's `Assets`. Open it from **Tools > TextMeshPro > Font Asset Migrator**.

## Use

1. Set **Source font** (the one you're getting rid of) and **Target font** (the one you keep).
2. Click **Scan**. The list shows every material on the source atlas, and under each one the prefabs and scenes using it, with the objects inside.
3. Migrate as much or as little as you want:
   - **Create preset** makes the new material on the target atlas without touching any text, so you can check it first.
   - **Migrate** on a file row migrates just that file for that material.
   - **Migrate** on a material row migrates every file using it.
   - **Migrate all** does everything.
4. Click **Find leftover references** to list other files still pointing at the source font or presets, such as Addressables groups, ScriptableObjects and fallback tables.

Commit before migrating.

## Details

- New presets copy everything from the source material (face, outline, glow, underlay) and take the atlas-specific values from the target font. The source font's own default material is copied as `<target>_FromSourceDefault`.
- New presets are tagged in their import settings with the material they came from. Re-scanning or reopening Unity reuses them instead of making duplicates.
- Font and material are always switched together on each text component, since TMP resets a material whose atlas doesn't match the font.
- Values inherited from a nested prefab are left for that prefab's own file, so no new overrides are created.
- **Apply underlay** is only for adding a shadow that no material has, such as one baked into the source atlas. Existing underlays come across without it.
- **Scale effects to match** (on by default) adjusts outline, dilate, softness, underlay and glow values when the fonts differ in padding or sampling point size, so effects look the same size on the target font. The scale factor shows in the window. Values that would go past TMP's limits are clamped and logged; that means the target font needs more padding.
- **Rebuild** (per material) and **Rebuild all presets** regenerate presets already created, in place, keeping their GUIDs so migrated text keeps pointing at them. Use after changing options.
- The leftover scan needs Force Text asset serialization. Code that loads fonts or materials by address or path is not checked.
