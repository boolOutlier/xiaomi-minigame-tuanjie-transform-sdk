using System;
using System.IO;
using System.Linq;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor
{
    internal sealed class PlayerTextureLayout
    {
        private readonly string typeHash;
        private readonly AssetTypeTemplateField template;

        private PlayerTextureLayout(string typeHash, AssetTypeTemplateField template)
        {
            this.typeHash = typeHash;
            this.template = template;
        }

        internal static PlayerTextureLayout BuildProbe(string outputDirectory)
        {
            string asset = AssetDatabase.GenerateUniqueAssetPath("Assets/MiQGameTextureLayoutProbe.asset");
            var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                AssetDatabase.CreateAsset(texture, asset);
                const string bundle = "miqgame-texture-layout-probe";
                var builds = new[] { new AssetBundleBuild { assetBundleName = bundle, assetNames = new[] { asset } } };
                var manifest = BuildPipeline.BuildAssetBundles(outputDirectory, builds,
                    BuildAssetBundleOptions.UncompressedAssetBundle, EditorUserBuildSettings.activeBuildTarget);
                if (manifest == null)
                    throw new InvalidDataException("Failed to obtain the Texture2D layout from the current editor target.");
                return FromBundle(Path.Combine(outputDirectory, bundle));
            }
            finally
            {
                AssetDatabase.DeleteAsset(asset);
                if (texture != null)
                    UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        private static PlayerTextureLayout FromBundle(string path)
        {
            var manager = new AssetsManager();
            try
            {
                var bundle = manager.LoadBundleFile(path, true);
                var index = bundle.file.BlockAndDirInfo.DirectoryInfos.FindIndex(entry => entry.IsSerialized);
                if (index < 0)
                    throw new InvalidDataException("The Texture2D layout probe has no serialized data.");
                var assets = manager.LoadAssetsFileFromBundle(bundle, index, false);
                var info = assets.file.GetAssetsOfType(AssetClassID.Texture2D).FirstOrDefault();
                if (info == null || !assets.file.Metadata.TypeTreeEnabled)
                    throw new InvalidDataException("The Texture2D layout probe has no type tree.");

                string hash = assets.file.Metadata.TypeTreeTypes[info.TypeIdOrIndex].TypeHash.ToString();
                var layout = manager.GetTemplateBaseField(assets, info);
                if (layout == null)
                    throw new InvalidDataException("The Texture2D layout probe has no readable fields.");
                return new PlayerTextureLayout(hash, layout);
            }
            finally
            {
                manager.UnloadAll();
            }
        }

        internal AssetTypeValueField Read(AssetsFile file, AssetFileInfo info)
        {
            var types = file.Metadata.TypeTreeTypes;
            if (info.TypeIdOrIndex < 0 || info.TypeIdOrIndex >= types.Count)
                return null;

            var type = types[info.TypeIdOrIndex];
            if (type.IsStrippedType || type.TypeHash.ToString() != typeHash)
                return null;

            var source = file.Reader;
            source.Position = info.GetAbsoluteByteOffset(file);
            byte[] objectData = source.ReadBytes(checked((int)info.ByteSize));
            if (objectData.Length != info.ByteSize)
                throw new EndOfStreamException("Incomplete Texture2D object in Web player data.");

            using (var reader = new AssetsFileReader(new MemoryStream(objectData, false)))
            {
                reader.BigEndian = source.BigEndian;
                var fields = template.MakeValue(reader, null);
                return reader.Position == objectData.Length ? fields : null;
            }
        }
    }
}
