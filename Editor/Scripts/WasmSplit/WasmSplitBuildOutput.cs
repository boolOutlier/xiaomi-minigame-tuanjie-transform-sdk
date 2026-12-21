using System;
using System.IO;
using Newtonsoft.Json;

namespace miqgame.editor.WasmSplit
{
    public static class WasmSplitBuildOutput
    {
        public static string GetGameDirectory(string buildPath)
        {
            string resolved = Util.ResolveBuildPath(buildPath);
            return Path.GetFullPath(Path.Combine(resolved, "minigame"));
        }

        public static bool TryPrepareRpkOutput(string gameDirectory, out string error)
        {
            if (!TryGetRpkPaths(gameDirectory, out var paths, out error)) return false;
            try
            {
                // 只清理当前包名的两个生成文件，后续才能确认候选来自本次 CLI，而非遗留产物。
                // dist 目录可能尚不存在，此时 File.Delete 会抛 DirectoryNotFoundException，先判断文件是否存在。
                foreach (string path in paths)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                return true;
            }
            catch (Exception exception)
            {
                error = "无法清理本次 RPK 构建的候选产物：" + exception.Message;
                return false;
            }
        }

        public static bool TryGetBuiltRpk(string gameDirectory, bool isDebugBuild, out string rpkPath, out string error)
        {
            rpkPath = null;
            if (!TryGetRpkPaths(gameDirectory, out var paths, out error)) return false;
            string builtPath = null;
            foreach (string path in paths)
            {
                if (!File.Exists(path)) continue;
                if (builtPath != null)
                {
                    error = "本次构建同时生成了 .rpk 和 .signed.rpk，无法确定用于分包的整包，请检查 QG CLI 输出。";
                    return false;
                }
                builtPath = path;
            }
            string command = isDebugBuild ? "qg build" : "qg release";
            if (builtPath == null)
            {
                error = command + " 已完成，但未生成当前包名的 RPK：" + string.Join(" 或 ", paths);
                return false;
            }
            if (!WasmSplitRpkReader.TryValidatePackage(builtPath, out _, out error))
            {
                error = "本次构建产物无效：" + builtPath + "（" + error + "）";
                return false;
            }
            // 由调用方确认 CLI 成功；两个候选已在构建前清理，只接受实际生成的唯一产物。
            rpkPath = Path.GetFullPath(builtPath);
            return true;
        }

        static bool TryGetRpkPaths(string gameDirectory, out string[] paths, out string error)
        {
            paths = null;
            error = null;
            string manifestPath = Path.Combine(gameDirectory, "src", "manifest.json");
            if (!File.Exists(manifestPath)) manifestPath = Path.Combine(gameDirectory, "manifest.json");
            string packageName;
            try
            {
                // 以 CLI 实际使用的生成工程为准，不依赖导出临时配置，也不猜测 dist 中最新文件。
                var manifest = JsonConvert.DeserializeObject<WasmSplitManifest>(File.ReadAllText(manifestPath));
                packageName = manifest?.Package;
                if (!WasmSplitRpkReader.IsIdentifier(packageName))
                {
                    error = "生成工程的 manifest 缺少有效包名：" + manifestPath;
                    return false;
                }
            }
            catch (Exception exception)
            {
                error = "无法读取生成工程的 manifest：" + manifestPath + "（" + exception.Message + "）";
                return false;
            }
            paths = new[]
            {
                Path.Combine(gameDirectory, "dist", packageName + ".rpk"),
                Path.Combine(gameDirectory, "dist", packageName + ".signed.rpk"),
            };
            return true;
        }
    }
}
