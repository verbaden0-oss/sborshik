using System;
using System.IO;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace VoxelTear.VoxImport.Editor
{
    [ScriptedImporter(1, "vox")]
    public sealed class VoxScriptedImporter : ScriptedImporter
    {
        [Min(0.001f)] public float VoxelSize = 0.1f;
        public bool AllowSplitting = true;
        public VoxAnchorMode AnchorMode = VoxAnchorMode.Automatic;

        public override void OnImportAsset(AssetImportContext ctx)
        {
            VoxAssetData imported;
            try
            {
                imported = VoxReader.Read(ctx.assetPath);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
            {
                ctx.LogImportError(ex.Message);
                return;
            }

            string name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            var asset = ScriptableObject.CreateInstance<VoxPrefabAsset>();
            asset.name = name + " (VOX data)";
            asset.Initialize(imported);

            var root = new GameObject(name);
            var authoring = root.AddComponent<VoxAuthoring>();
            authoring.Asset = asset;
            authoring.VoxelSize = VoxelSize;
            authoring.AllowSplitting = AllowSplitting;
            authoring.DefaultAnchor = AnchorMode;

            // Stable identifiers preserve asset and prefab references across reimports.
            ctx.AddObjectToAsset("vox-data", asset);
            ctx.AddObjectToAsset("vox-prefab", root);
            ctx.SetMainObject(root);
        }
    }
}
