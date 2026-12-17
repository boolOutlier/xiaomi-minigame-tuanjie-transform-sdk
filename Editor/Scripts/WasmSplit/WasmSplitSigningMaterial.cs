using System;
using System.IO;
using UnityEngine;

namespace miqgame.editor.WasmSplit
{
    public sealed class WasmSplitSigningMaterial
    {
        public const int MaxPemBytes = 512 * 1024;

        public byte[] PrivateKey { get; private set; }
        public byte[] Certificate { get; private set; }

        public static bool TryGetDirectory(string signingDirectory, bool isDebugBuild,
            out string directory, out string error)
        {
            directory = null;
            error = null;
            if (string.IsNullOrWhiteSpace(signingDirectory))
            {
                error = "BuildProfile 未配置签名文件目录。";
                return false;
            }

            try
            {
                string root = signingDirectory;
                if (!Path.IsPathRooted(root))
                    root = Path.Combine(Path.GetDirectoryName(Application.dataPath), root);
                directory = Path.Combine(Path.GetFullPath(root), isDebugBuild ? "debug" : "release");
                return true;
            }
            catch (Exception exception)
            {
                error = "签名目录无效：" + exception.Message;
                return false;
            }
        }

        public static bool TryLoad(string signingDirectory, bool isDebugBuild,
            out WasmSplitSigningMaterial material, out string error)
        {
            material = null;
            if (!TryGetDirectory(signingDirectory, isDebugBuild, out var directory, out error)) return false;
            try
            {
                // 与 BuildProfile 和分包窗口共用目录规则，只读取本次构建类型对应的材料。
                material = new WasmSplitSigningMaterial
                {
                    PrivateKey = ReadPem(Path.Combine(directory, "private.pem")),
                    Certificate = ReadPem(Path.Combine(directory, "certificate.pem")),
                };
                return true;
            }
            catch (Exception exception)
            {
                error = "读取 " + (isDebugBuild ? "debug" : "release") + " 签名材料失败：" + exception.Message;
                return false;
            }
        }

        static byte[] ReadPem(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length == 0 || stream.Length > MaxPemBytes)
                    throw new InvalidDataException(Path.GetFileName(path) + " 必须非空且不超过 512 KiB。");
                byte[] bytes = new byte[(int)stream.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int count = stream.Read(bytes, offset, bytes.Length - offset);
                    if (count == 0) throw new EndOfStreamException("签名文件读取不完整。");
                    offset += count;
                }
                return bytes;
            }
        }
    }
}
