using System;
using System.IO;

namespace miqgame.editor
{
    internal sealed class TextureFirstPackageExport : IDisposable
    {
        private readonly string stage;
        private readonly string dataPath;
        private readonly string originalData;
        private bool replaced;
        internal long OriginalBytes { get; private set; }
        internal long ProcessedBytes { get; private set; }

        internal TextureCompressionManifest Manifest { get; private set; }
        private string Payload => Path.Combine(stage, "payload");

        private TextureFirstPackageExport(string dataPath, string stage)
        {
            this.dataPath = dataPath;
            this.stage = stage;
            originalData = Path.Combine(stage, "original.data");
        }

        internal static TextureFirstPackageExport Prepare(string dataPath, TextureCompressionSettings settings,
            string[] excludedTextures)
        {
            string stage = Path.Combine(Path.GetDirectoryName(dataPath), ".texture-player-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            var result = new TextureFirstPackageExport(dataPath, stage);
            try
            {
                string layoutDirectory = Path.Combine(stage, "layout");
                Directory.CreateDirectory(layoutDirectory);
                var layout = PlayerTextureLayout.BuildProbe(layoutDirectory);
                result.Rewrite(settings, excludedTextures, layout);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private void Rewrite(TextureCompressionSettings settings, string[] excludedTextures, PlayerTextureLayout layout)
        {
            OriginalBytes = ProcessedBytes = new FileInfo(dataPath).Length;
            string updated = Path.Combine(stage, "updated.data");
            using (var source = File.OpenRead(dataPath))
            {
                var data = WebPlayerData.Read(source);
                string bundlePath = Path.Combine(stage, data.BundleName);
                using (var bundle = File.Create(bundlePath))
                    data.ExtractBundle(bundle);

                var bundleInput = new TextureBundleInput(bundlePath, excludedTextures);
                Manifest = TextureBundleProcessor.BuildPlayerBundle(settings, bundleInput, Payload, layout);
                if (Manifest.textures.Count == 0)
                    return;

                using (var bundle = File.OpenRead(Path.Combine(Payload, "Bundles", data.BundleName)))
                using (var output = File.Create(updated))
                    data.Write(output, bundle);
            }

            File.Replace(updated, dataPath, originalData);
            replaced = true;
            ProcessedBytes = new FileInfo(dataPath).Length;
        }

        internal void AddTexturesTo(string releasePayload, TextureCompressionManifest release)
        {
            release.textures.AddRange(Manifest.textures);
            release.skipped.AddRange(Manifest.skipped);
            string textures = Path.Combine(Payload, "Assets", "Textures");
            if (!Directory.Exists(textures))
                return;

            foreach (string file in Directory.GetFiles(textures, "*", SearchOption.AllDirectories))
            {
                string relativePath = file.Substring(Payload.Length + 1);
                string destination = Path.Combine(releasePayload, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                if (!File.Exists(destination))
                    File.Copy(file, destination);
                else if (TextureReleaseExport.ComputeHash(file) != TextureReleaseExport.ComputeHash(destination))
                    throw new InvalidDataException($"Conflicting remote texture files: {relativePath}");
            }
        }

        public void Dispose()
        {
            if (replaced)
            {
                File.Replace(originalData, dataPath, null);
                replaced = false;
            }
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
        }
    }
}
