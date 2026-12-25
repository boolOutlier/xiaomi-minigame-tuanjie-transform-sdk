using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UnityEngine;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace miqgame.editor
{
    internal static class TextureReleaseExport
    {
        private static readonly Regex DefaultConfig = new Regex(@"\bGameGlobal\.MIQGAME_REMOTE_TEXTURES\s*=\s*null\s*;");

        internal static bool Run(string targetPath, RemoteTextureOptions options, Func<bool> runBabel,
            TextureFirstPackageExport firstPackage = null, string standaloneSource = null, string standaloneOutput = null)
        {
            string checkPath = Path.Combine(targetPath, TextureReleaseManifest.FileName);
            if (!options.enabled)
            {
                if (File.Exists(checkPath))
                    File.Delete(checkPath);
                return runBabel();
            }

            string cdnRoot = TextureReleaseManifest.NormalizeCdnRoot(options.cdnRoot);
            var bundleOptions = (options.bundles ?? Array.Empty<TextureReleaseBundle>())
                .Where(b => b == null || !b.ignored).ToArray();
            if (bundleOptions.Any(bundle => bundle == null || string.IsNullOrWhiteSpace(bundle.path)))
                throw new ArgumentException("请选择要转换的远程 AssetBundle。");
            if (options.optimizeFirstPackage && firstPackage == null)
                throw new InvalidDataException("压缩首包纹理需要重新构建小游戏。");
            if (bundleOptions.Length == 0 && firstPackage == null)
                throw new ArgumentException("请在 Bundle 配置面板取消对首包资源或至少一个远程包的忽略，然后保存配置。");

            // Xiaomi packs src/ into the RPK. The CDN check manifest stays in the build workspace.
            string configPath = Path.Combine(targetPath, "src", "texture-config.js");
            byte[] original = File.ReadAllBytes(configPath);
            string configuration = File.ReadAllText(configPath);
            if (DefaultConfig.Matches(configuration).Count != 1)
                throw new InvalidDataException("导出模板没有唯一的远程纹理配置。请重新导出小游戏。");

            var bundles = bundleOptions
                .Select(bundle => new TextureBundleInput(
                    Util.ResolveBuildPath(bundle.path), bundle.excludedTextureNames,
                    bundle.addressablesUrl, bundle.addressablesHash)
                {
                    BundlePath = TextureBundleSelection.OutputName(bundle.path, options.RelativeRoot)
                })
                .OrderBy(bundle => bundle.OutputName, StringComparer.Ordinal).ToArray();
            string buildRoot = new DirectoryInfo(targetPath).Parent.FullName;
            if (options.includeAddressablesStartup && !bundles.Any(bundle => bundle.AddressablesUrl != null))
                throw new InvalidDataException("将 Addressables 启动配置发布到 CDN 需要至少一个配置了 Addressables URL 的远程 AssetBundle。");
            // The catalog can be supplied separately, so cache/CRC settings may only be known at runtime.
            if (bundles.Any(bundle => bundle.AddressablesUrl != null &&
                (string.IsNullOrEmpty(bundle.AddressablesHash) ||
                 !Regex.IsMatch(Path.GetFileNameWithoutExtension(new Uri(bundle.AddressablesUrl).AbsolutePath),
                     "(^|_)" + bundle.AddressablesHash + "$", RegexOptions.IgnoreCase))))
                Debug.LogWarning("部分 Addressables Bundle 无法仅凭文件名和原始 Hash 确认版本。若同时关闭缓存和 CRC，"
                    + "这些 Bundle 将保留原始地址。请启用 CRC，或使用带 Hash 的文件名并填写对应的原始 Hash。");
            string outputRoot = standaloneOutput ?? options.ReleaseRoot(buildRoot);
            string staging = Path.Combine(outputRoot, ".texture-release-" + Guid.NewGuid().ToString("N"));
            string payload = Path.Combine(staging, "payload");
            byte[] originalCheck = File.Exists(checkPath) ? File.ReadAllBytes(checkPath) : null;
            bool configChanged = false;
            bool checkChanged = false;
            bool succeeded = false;

            try
            {
                var settings = options.CreateCompressionSettings();
                TextureCompressionManifest manifest;
                if (bundles.Length == 0)
                {
                    Directory.CreateDirectory(payload);
                    manifest = new TextureCompressionManifest();
                }
                else
                {
                    manifest = TextureBundleProcessor.Build(settings, bundles, payload);
                }

                firstPackage?.AddTexturesTo(payload, manifest);
                // Preserve existing release IDs when startup file publication is disabled.
                string json;
                object runtimeManifest = manifest;
                if (options.includeAddressablesStartup)
                {
                    var expanded = JObject.FromObject(manifest);
                    expanded["addressablesStartup"] = CopyAddressablesStartup(standaloneSource ?? buildRoot, payload);
                    json = expanded.ToString(Formatting.Indented);
                    runtimeManifest = expanded;
                }
                else
                    json = JsonUtility.ToJson(manifest, true);
                File.WriteAllText(Path.Combine(payload, TextureReleaseManifest.ManifestFile), json);
                var uploadManifest = TextureReleaseManifest.Create(payload, cdnRoot);
                string baseUrl = $"{cdnRoot}/{TextureReleaseManifest.ReleaseFolder}/{uploadManifest.release}";
                string release = Path.Combine(outputRoot, TextureReleaseManifest.ReleaseFolder, uploadManifest.release);

                var config = JsonConvert.SerializeObject(new { manifest = runtimeManifest, baseUrl },
                    new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii });
                configChanged = true;
                File.WriteAllText(configPath, DefaultConfig.Replace(configuration,
                    _ => "GameGlobal.MIQGAME_REMOTE_TEXTURES = " + config + ";", 1));
                if (!runBabel())
                {
                    TextureProcessReport.Failed(new InvalidOperationException("脚本转换失败，请检查 Console 中的 Babel 日志。"));
                    return false;
                }

                checkChanged = true;
                File.WriteAllText(checkPath, UnityEngine.JsonUtility.ToJson(uploadManifest, true));
                CommitRelease(payload, release, uploadManifest.files);
                succeeded = true;
                TextureProcessReport.Record(release, baseUrl, uploadManifest, bundles, manifest, firstPackage, standaloneSource != null);
                UnityEngine.Debug.Log($"远程纹理资源已生成到 {release}，发布地址为 {baseUrl}");
                return true;
            }
            finally
            {
                try
                {
                    if (!succeeded)
                    {
                        try
                        {
                            if (configChanged)
                                File.WriteAllBytes(configPath, original);
                        }
                        finally
                        {
                            if (checkChanged)
                            {
                                if (originalCheck == null)
                                    File.Delete(checkPath);
                                else
                                    File.WriteAllBytes(checkPath, originalCheck);
                            }
                        }
                    }
                }
                finally
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, true);
                }
            }
        }

        private static JArray CopyAddressablesStartup(string buildRoot, string payload)
        {
            const string runtimeRoot = "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/";
            const string folder = TextureReleaseManifest.StartupFolder;
            string source = Path.Combine(buildRoot, ConvertCore.webglDir, folder);
            string settings = Path.Combine(source, "settings.json");
            if (!File.Exists(settings))
                throw new InvalidDataException("缺少 StreamingAssets/aa/settings.json。请先构建 Addressables 内容并重新生成 Player。");

            var locations = JObject.Parse(File.ReadAllText(settings))["m_CatalogLocations"] as JArray;
            var local = locations?.OfType<JObject>().Select(item => (string)item["m_InternalId"])
                .Where(id => id != null && id.StartsWith(runtimeRoot, StringComparison.Ordinal))
                .Select(id => id.Substring(runtimeRoot.Length)).Distinct().ToArray();
            if (local == null || local.Length != 1 || !TextureReleaseManifest.IsStartupCatalog(folder + local[0]))
                throw new InvalidDataException("无法确认本地 Addressables catalog。请检查 settings.json，或在「高级设置」中关闭「将 Addressables 启动配置发布到 CDN」。");

            var result = new JArray();
            Directory.CreateDirectory(Path.Combine(payload, folder));
            foreach (string name in new[] { "settings.json", local[0] })
            {
                string original = Path.Combine(source, name);
                string path = folder + name;
                if (!File.Exists(original) || new FileInfo(original).Length == 0 ||
                    (File.GetAttributes(original) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("缺少或无法读取 Addressables 启动文件。" + path);
                string copy = Path.Combine(payload, path);
                File.Copy(original, copy);
                result.Add(new JObject { ["path"] = path, ["sha256"] = ComputeHash(copy) });
            }
            return result;
        }

        private static void CommitRelease(string payload, string release, TextureReleaseFile[] files)
        {
            if (!Directory.Exists(release))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(release));
                try
                {
                    Directory.Move(payload, release);
                    return;
                }
                catch (IOException) when (Directory.Exists(release))
                {
                    // A concurrent export might have generated the same version.
                }
            }

            if (Directory.GetFiles(release, "*", SearchOption.AllDirectories).Length != files.Length)
                throw new IOException($"已存在的远程纹理版本不完整：{release}");

            foreach (var file in files)
            {
                string existing = Path.Combine(release, file.path);
                if (!File.Exists(existing) || ComputeHash(existing) != file.sha256)
                    throw new IOException($"已存在的远程纹理版本内容不一致：{release}");
            }
        }

        internal static string ComputeHash(string path)
        {
            using (var sha = SHA256.Create())
            using (var data = File.OpenRead(path))
                return TextureReleaseManifest.ToHex(sha.ComputeHash(data));
        }
    }
}
