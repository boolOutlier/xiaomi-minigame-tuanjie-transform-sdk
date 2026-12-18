using System;
using System.IO;
using UnityEngine;

namespace miqgame.editor.WasmSplit
{
    public sealed class WasmSplitSigningMaterial
    {
        public const int MaxPemBytes = 512 * 1024;
        public const string PrivateKeyFileName = "private.pem";
        public const string CertificateFileName = "certificate.pem";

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
            return TryLoadDirectory(directory, out material, out error);
        }

        /// <summary>读取目录下的 private.pem 与 certificate.pem，用于生成单个版本的 release 发布包。</summary>
        public static bool TryLoadDirectory(string directory, out WasmSplitSigningMaterial material, out string error)
        {
            material = null;
            error = DescribeMissingFiles(directory);
            if (error != null) return false;
            return TryLoadFiles(Path.Combine(directory, PrivateKeyFileName), Path.Combine(directory, CertificateFileName),
                out material, out error);
        }

        /// <summary>返回目录下缺失的 PEM 文件说明；目录未选择或文件缺失时非空，齐全时为 null。</summary>
        public static string DescribeMissingFiles(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return "请选择签名目录。";
            try
            {
                string missing = null;
                if (!File.Exists(Path.Combine(directory, PrivateKeyFileName))) missing = PrivateKeyFileName;
                if (!File.Exists(Path.Combine(directory, CertificateFileName)))
                    missing = missing == null ? CertificateFileName : missing + "、" + CertificateFileName;
                return missing == null ? null : "签名目录下缺少 " + missing + "。";
            }
            catch (Exception exception)
            {
                return "签名目录无效：" + exception.Message;
            }
        }

        public static bool TryLoadFiles(string privateKeyPath, string certificatePath,
            out WasmSplitSigningMaterial material, out string error)
        {
            material = null;
            error = null;
            if (string.IsNullOrWhiteSpace(privateKeyPath) || string.IsNullOrWhiteSpace(certificatePath))
            {
                error = "请同时选择签名私钥和证书 PEM 文件。";
                return false;
            }
            try
            {
                material = new WasmSplitSigningMaterial
                {
                    PrivateKey = ReadPem(privateKeyPath),
                    Certificate = ReadPem(certificatePath),
                };
                return true;
            }
            catch (Exception exception)
            {
                error = "读取签名材料失败：" + exception.Message;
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
