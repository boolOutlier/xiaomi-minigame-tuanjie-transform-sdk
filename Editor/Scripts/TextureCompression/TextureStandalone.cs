using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor
{
    internal static class TextureStandalone
    {
        internal static string PlayerData(string buildRoot)
        {
            if (string.IsNullOrEmpty(buildRoot)) return null;
            foreach (var file in new[] { "webgl.data", "webgl.data.unityweb" })
            {
                string path = Path.Combine(buildRoot, ConvertCore.webglDir, "Build", file);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        internal static string ChoosePlayer(string buildRoot)
        {
            return PlayerData(buildRoot) ?? EditorUtility.OpenFilePanel(
                "选择已构建的原始 webgl.data 或 webgl.data.unityweb", buildRoot ?? "", "");
        }

        internal static void Process()
        {
            var options = RemoteTextureSettings.Options.ForPlayerBuild(RemoteTextureSettings.GameCdn);
            string source = RemoteTextureSettings.BuildRoot;
            string data = null;
            try
            {
                if (options.optimizeFirstPackage)
                {
                    data = ChoosePlayer(source);
                    if (string.IsNullOrEmpty(data)) return;
                    var folder = new FileInfo(data).Directory;
                    if (folder.Name == "Build" && folder.Parent?.Parent != null)
                        source = folder.Parent.Parent.FullName;
                }
                EditorUtility.DisplayProgressBar("压缩纹理", "正在处理本地资源，原游戏包保持不变…", 0.2f);
                var result = Process(options, source, data);
                Debug.Log("独立处理已完成。配置和校验清单位于 " + result + "。如需更新 小米 RPK，请重新构建。");
                EditorUtility.RevealInFinder(result);
            }
            catch (Exception e)
            {
                TextureProcessReport.Failed(e);
                Debug.LogError("独立处理失败。" + e.Message);
            }
            finally { EditorUtility.ClearProgressBar(); }
        }

        internal static string Process(RemoteTextureOptions options, string buildRoot, string dataPath)
        {
            if (!options.enabled) throw new InvalidOperationException("请先启用远程纹理压缩。");
            TextureReleaseManifest.NormalizeCdnRoot(options.cdnRoot);
            if (options.optimizeFirstPackage && !File.Exists(dataPath))
                throw new FileNotFoundException("请先构建首包，或选择已导出的原始 Player 数据。", dataPath);
            if (options.includeAddressablesStartup && string.IsNullOrWhiteSpace(buildRoot))
                throw new InvalidOperationException("发布 Addressables 启动配置时请从构建窗口打开工具。");
            var output = options.ReleaseRoot(buildRoot);
            var prepared = Path.Combine(output, "TextureBuilds",
                DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            string config = Path.Combine(prepared, "src", "texture-config.js");
            Directory.CreateDirectory(Path.GetDirectoryName(config));
            bool completed = false;
            try
            {
                File.WriteAllText(config, "GameGlobal.MIQGAME_REMOTE_TEXTURES = null;\n");
                // Never edit an earlier Player, game package, or its CDN preflight file in place.
                var work = Path.Combine(prepared, ".work");
                string original = null;
                if (options.optimizeFirstPackage)
                {
                    Directory.CreateDirectory(work);
                    original = Path.Combine(work, Path.GetFileName(dataPath));
                    File.Copy(dataPath, original);
                }
                using (var first = options.optimizeFirstPackage
                    ? TextureFirstPackageExport.Prepare(original, options.CreateCompressionSettings(), options.excludedFirstPackageTextures)
                    : null)
                {
                    if (first != null)
                    {
                        Directory.CreateDirectory(Path.Combine(prepared, "Build"));
                        File.Copy(original, Path.Combine(prepared, "Build", Path.GetFileName(original)));
                    }
                    if (!TextureReleaseExport.Run(prepared, options, () => true, first, buildRoot ?? output, output))
                        throw new InvalidDataException("未生成纹理资源。");
                }

                if (Directory.Exists(work)) Directory.Delete(work, true);
                completed = true;
                return prepared;
            }
            finally
            {
                if (!completed && Directory.Exists(prepared)) Directory.Delete(prepared, true);
            }
        }
    }
}
