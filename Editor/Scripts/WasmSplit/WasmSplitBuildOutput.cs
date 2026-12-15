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

        public static bool TryGetBuiltRpk(string gameDirectory, bool isDebugBuild, out string rpkPath, out string error)
        {
            rpkPath = null;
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
                error = "RPK 打包已完成，但无法读取生成工程的 manifest：" + manifestPath + "（" + exception.Message + "）";
                return false;
            }
            // qg release 的正式产物带 .signed 后缀，不能回退到同目录遗留的 debug 整包。
            string fileName = packageName + (isDebugBuild ? ".rpk" : ".signed.rpk");
            string path = Path.Combine(gameDirectory, "dist", fileName);
            if (!WasmSplitRpkReader.TryValidatePackage(path, out _, out error))
            {
                error = "未找到有效的本次构建产物：" + path + "（" + error + "）";
                return false;
            }
            // 由调用方确认 CLI 成功；允许 CLI 复用有效产物，不以文件修改时间推断构建结果。
            rpkPath = Path.GetFullPath(path);
            return true;
        }
    }
}
