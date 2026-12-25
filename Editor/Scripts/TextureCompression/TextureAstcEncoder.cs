using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using UnityEditor.PackageManager;
using UnityEngine;

namespace miqgame.editor
{
    internal sealed class TextureAstcEncoder
    {
        internal string Executable { get; }
        internal string Digest { get; }

        internal TextureAstcEncoder(string configuredPath)
        {
            // Retain the explicit override for callers of the standalone conversion API.
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                Executable = Path.GetFullPath(Util.ResolveBuildPath(configuredPath));
                if (!File.Exists(Executable))
                    throw new FileNotFoundException("找不到指定的 ASTC 编码器。" + Executable, Executable);
                Digest = TextureReleaseExport.ComputeHash(Executable);
                return;
            }

            var package = PackageInfo.FindForAssembly(typeof(TextureAstcEncoder).Assembly);
            string root = package == null ? Path.Combine(Application.dataPath, "QG-WASM-SDK-V2") : package.resolvedPath;
            string tools = Path.Combine(root, "Editor", ".astcenc");
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                Digest = "f0dacc8e079bbfeaa5c807783e8c46269e14e3cee398096b5d4ba64229e024a0";
                string source = Path.Combine(tools, "astcenc");
                Verify(source, Digest);
                Executable = PrepareMacTool(source, Digest);
            }
            else if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
                Digest = arm ? "eece0cc32caff3bbcf7343623a7490d355eed6141f3694b5759156311027917f"
                             : "84573f8eddec1c3f6c79585f42a8026257b53e21252615e7f3657eca3d4dbc54";
                Executable = Path.Combine(tools, arm ? "astcenc-neon.exe" : "astcenc-sse2.exe");
                Verify(Executable, Digest);
            }
            else
            {
                throw new PlatformNotSupportedException("远程纹理内置编码器仅支持 macOS 和 Windows 编辑器。");
            }
        }

        internal static void Verify(string file, string digest)
        {
            if (!File.Exists(file))
                throw new FileNotFoundException("缺少 SDK 自带的 ASTC 编码器。请重新安装完整的 MiQGame SDK。", file);
            if (TextureReleaseExport.ComputeHash(file) != digest)
                throw new InvalidDataException("ASTC 编码器的 SHA-256 校验失败，请重新安装插件。" + file);
        }

        // UPM extraction can drop the executable bit. Keep the package cache read-only.
        private static string PrepareMacTool(string source, string digest)
        {
            string folder = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "MiQGame", "Tools", digest);
            Directory.CreateDirectory(folder);
            string executable = Path.Combine(folder, "astcenc");
            if (!File.Exists(executable) || TextureReleaseExport.ComputeHash(executable) != digest)
            {
                File.Copy(source, executable, true);
                Verify(executable, digest);
            }
            var start = new ProcessStartInfo("/bin/chmod", "u+x astcenc")
            {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true
            };
            using (var process = Process.Start(start))
            {
                if (process == null || !process.WaitForExit(10000) || process.ExitCode != 0)
                    throw new IOException("无法为本地 ASTC 编码器设置执行权限。" + executable);
            }
            return executable;
        }
    }
}
