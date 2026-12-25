using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor
{
    [Serializable]
    internal sealed class TextureProcessReport
    {
        public string completed, directory, baseUrl, verification, failure;
        public bool standalone;
        public int converted, skipped, unique, bundleCount, files;
        public long bundleBefore, bundleAfter, playerBefore, playerAfter, totalBytes;

        private static string ReportPath => Path.Combine(Path.GetDirectoryName(Application.dataPath),
            "Library", "MiQGame", "TextureReport.json");
        private static TextureProcessReport last;
        internal static TextureProcessReport Last
        {
            get
            {
                if (last == null && File.Exists(ReportPath))
                {
                    try { last = JsonUtility.FromJson<TextureProcessReport>(File.ReadAllText(ReportPath)); }
                    catch (Exception e) { Debug.LogWarning("无法读取上次纹理报告。" + e.Message); }
                }
                return last ?? (last = new TextureProcessReport());
            }
        }

        internal bool HasRelease => !string.IsNullOrEmpty(directory) &&
            File.Exists(Path.Combine(directory, TextureReleaseManifest.ManifestFile));

        internal TextureCompressionManifest ReadManifest()
        {
            if (!HasRelease)
                throw new FileNotFoundException("没有可用的纹理清单，请先构建或选择已导出的 texture-manifest.json。");
            return JsonUtility.FromJson<TextureCompressionManifest>(
                File.ReadAllText(Path.Combine(directory, TextureReleaseManifest.ManifestFile)));
        }

        private void Save()
        {
            last = this;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ReportPath));
                File.WriteAllText(ReportPath, JsonUtility.ToJson(this, true));
            }
            catch (Exception e) { Debug.LogWarning("无法保存本地纹理报告。" + e.Message); }
        }

        internal static void Record(string release, string url, TextureReleaseManifest check,
            TextureBundleInput[] inputs, TextureCompressionManifest manifest, TextureFirstPackageExport first, bool preview)
        {
            // Diagnostics must not invalidate a successfully committed release.
            try
            {
                var report = new TextureProcessReport
                {
                    completed = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    directory = Path.GetFullPath(release), baseUrl = url, standalone = preview,
                    converted = manifest.textures.Count, skipped = manifest.skipped.Count,
                    unique = manifest.textures.Select(t => t.id).Distinct().Count(),
                    bundleBefore = inputs.Sum(i => new FileInfo(i.Path).Length),
                    bundleAfter = manifest.bundles.Sum(b => b.bytes), bundleCount = inputs.Length,
                    playerBefore = first?.OriginalBytes ?? 0, playerAfter = first?.ProcessedBytes ?? 0,
                    files = check.files.Length, totalBytes = check.files.Sum(f => f.bytes),
                    verification = "未校验"
                };
                report.Save();
            }
            catch (Exception e) { Debug.LogWarning("生成纹理报告失败。" + e.Message); }
        }

        internal static void Failed(Exception error)
        {
            var report = Last;
            report.failure = DateTime.Now.ToString("HH:mm:ss") + "  " + error.Message;
            report.Save();
        }

        internal static void Verified(TextureReleaseManifest check, string error)
        {
            if (check == null) return;
            var report = Last;
            if (report.baseUrl != check.cdnRoot + "/" + TextureReleaseManifest.ReleaseFolder + "/" + check.release) return;
            report.verification = error == null ? "通过" : "失败：" + error;
            report.Save();
        }

        internal static string Size(long bytes)
        {
            return bytes < 1024 ? bytes + " B" : bytes < 1048576
                ? (bytes / 1024d).ToString("0.##") + " KiB" : (bytes / 1048576d).ToString("0.##") + " MiB";
        }

        internal static string Change(long before, long after)
        {
            var delta = before > 0 ? (after - before) * 100d / before : 0;
            return Size(before) + "  →  " + Size(after) + "   (" + delta.ToString("+0.0;-0.0;0.0") + "%)";
        }

        internal string Summary()
        {
            var text = new StringBuilder();
            text.AppendLine((standalone ? "独立处理" : "随构建处理") + "    " + completed);
            text.AppendLine($"外置 {converted} 张，去重后 {unique} 个 ID，跳过 {skipped} 项");
            if (bundleCount > 0) text.AppendLine($"远程 Bundle（{bundleCount}）   " + Change(bundleBefore, bundleAfter));
            if (playerBefore > 0) text.AppendLine("首包原始数据    " + Change(playerBefore, playerAfter));
            text.Append($"CDN 全部格式共 {files} 个文件，{Size(totalBytes)}    校验：{verification}");
            return text.ToString();
        }

        internal string DiagnosticText()
        {
            var text = new StringBuilder("MiQGame   Unity " + Application.unityVersion + Environment.NewLine);
            if (!string.IsNullOrEmpty(failure)) text.AppendLine("最近一次失败    " + failure);
            if (string.IsNullOrEmpty(directory)) return text.ToString();
            text.AppendLine(Summary()).AppendLine(directory).AppendLine(baseUrl);
            if (!HasRelease) return text.AppendLine("清单已移动或删除").ToString();
            var manifest = ReadManifest();
            foreach (var b in manifest.bundles) text.AppendLine($"{b.url}    {b.bytes} B    CRC {b.crc}");
            foreach (var t in manifest.skipped) text.AppendLine($"跳过    {t.bundle}    {t.name}    {t.reason}");
            foreach (var t in manifest.textures) text.AppendLine($"外置    {t.bundle}    {t.name}    {t.width}×{t.height}    {t.id}");
            return text.ToString();
        }

        internal static void ExportLog()
        {
            var file = EditorUtility.SaveFilePanel("导出纹理处理日志", "", "MiQGame-textures", "txt");
            if (!string.IsNullOrEmpty(file))
                File.WriteAllText(file, Last.DiagnosticText(), new UTF8Encoding(true));
        }
    }
}
