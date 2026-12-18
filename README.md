# TMP Font Asset Migrator

Unity editor tool that moves TextMeshPro text from one font asset to another and carries its material presets across.

## Install

Copy the `Editor` folder into your project's `Assets`. Open it from **Tools > TextMeshPro > Font Asset Migrator**.

## What it does

1. Finds every material on the source font's atlas (default material plus presets).
2. Creates a matching preset on the target font's atlas, keeping face, outline, glow and underlay settings. The source font's own default material is copied too, as `<target>_FromSourceDefault`, so texts using it keep their look.
3. Optionally applies an underlay from a reference material. Use this when the source font had a shadow baked into its atlas.
4. Repoints every TMP_Text in prefabs and scenes to the target font and matching preset. Values inherited from nested prefabs are left for the source prefab, so no new overrides are created.
5. Lists other files that still reference the source font or presets, such as Addressables groups and ScriptableObjects.

## Use

1. If adding a shadow, make one material on the target font with Underlay tuned how you want it.
2. Set source font, target font and options.
3. Click **Dry run** and read the log (also written to `Temp/TmpFontAssetMigrator.log`).
4. Commit, then click **Migrate**.

## Notes

- If the two fonts differ in padding or point size, outline, glow and underlay widths may render differently. The log warns about this.
- Existing files are never overwritten. Name clashes get a unique name.
- The leftover reference scan needs Force Text asset serialization.
- Code that loads fonts or materials by address or path is not checked.
