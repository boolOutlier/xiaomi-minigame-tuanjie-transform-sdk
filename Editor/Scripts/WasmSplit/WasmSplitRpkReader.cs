using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace miqgame.editor.WasmSplit
{
    /// <summary>
    /// 本地 RPK 校验与 manifest 预填。只读，不拍平、不重打包、不修改原文件。
    /// </summary>
    public static class WasmSplitRpkReader
    {
        public const long MaxPackageBytes = 2L * 1024L * 1024L * 1024L;
        public const long LargePackageWarningBytes = 256L * 1024L * 1024L;

        const int MaxManifestBytes = 1024 * 1024;

        static readonly Regex IdentifierPattern = new Regex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$");

        public static bool IsIdentifier(string value)
        {
            return !string.IsNullOrEmpty(value) && IdentifierPattern.IsMatch(value);
        }

        public static bool TryComputePackageSha256(string path, out string fingerprint, out string error)
        {
            fingerprint = null;
            error = null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var sha256 = SHA256.Create())
                    fingerprint = FormatHash(sha256.ComputeHash(stream));
                return true;
            }
            catch (Exception exception)
            {
                error = "读取 RPK 内容指纹失败：" + exception.Message;
                return false;
            }
        }

        public static string ComputePackageSha256(byte[] packageBytes)
        {
            using (var sha256 = SHA256.Create())
                return FormatHash(sha256.ComputeHash(packageBytes));
        }

        static string FormatHash(byte[] hash) => BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();

        // 下载临时文件不以 .rpk 结尾；校验实际 ZIP 与 manifest，不能复用上传文件名校验。
        public static bool TryValidateDownloadedPackage(string path, out string error)
        {
            error = null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0 || info.Length > MaxPackageBytes)
                {
                    error = "下载文件不存在、为空或超过 2 GiB 上限。";
                    return false;
                }
                return TryReadManifest(path, true, out _, out error);
            }
            catch (Exception exception)
            {
                error = "无法校验下载文件：" + exception.Message;
                return false;
            }
        }

        public static bool TryValidatePackage(string path, out long sizeBytes, out string error)
        {
            sizeBytes = 0;
            error = null;

            if (string.IsNullOrWhiteSpace(path))
            {
                error = "没有可用的 RPK 产物，请在 BuildProfile 中构建。";
                return false;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(path);
            }
            catch (Exception)
            {
                error = "无法读取文件信息";
                return false;
            }

            if (!info.Exists)
            {
                error = "文件不存在";
                return false;
            }

            if (!string.Equals(info.Extension, ".rpk", StringComparison.OrdinalIgnoreCase))
            {
                error = "仅支持 .rpk 文件";
                return false;
            }

            if (info.Length <= 0)
            {
                error = "文件为空";
                return false;
            }

            if (info.Length > MaxPackageBytes)
            {
                error = "文件超过服务端 2 GiB 上限";
                return false;
            }

            if (!IsIdentifier(info.Name))
            {
                error = "文件名不符合服务端标识符规范（字母或数字开头，仅含字母、数字、点、横线、下划线，最长 128 字符），请检查 BuildProfile 包名配置并重新构建";
                return false;
            }

            sizeBytes = info.Length;
            return true;
        }

        /// <summary>
        /// 读取根目录或容器内 main.rpk 的 manifest，用于只读展示和查询同包名增量基准。
        /// 普通上传以服务端解析结果为准，不允许通过手填包名覆盖身份。
        /// </summary>
        public static bool TryReadManifest(string path, out WasmSplitManifest manifest, out string error)
        {
            return TryReadManifest(path, false, out manifest, out error);
        }

        static bool TryReadManifest(string path, bool validateDownload, out WasmSplitManifest manifest, out string error)
        {
            manifest = null;
            error = null;

            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    var rootManifest = FindEntry(archive, "manifest.json");
                    if (rootManifest != null)
                    {
                        if (validateDownload) ValidateGameEntry(archive);
                        return ReadManifest(rootManifest, out manifest, out error);
                    }
                    var main = FindEntry(archive, "main.rpk");
                    if (main == null || main.Length <= 0 || main.Length > MaxPackageBytes)
                    {
                        error = "未找到根目录或 main.rpk 中的 manifest.json";
                        return false;
                    }

                    // 内嵌 ZIP 需要可 seek 的流；使用自动删除的临时文件，避免整份 main.rpk 驻留内存。
                    string temporary = Path.Combine(Path.GetTempPath(), "wasmsplit-manifest-" + Guid.NewGuid().ToString("N") + ".rpk");
                    using (var nested = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                        FileShare.None, 81920, FileOptions.DeleteOnClose))
                    {
                        using (var source = main.Open())
                        {
                            var buffer = new byte[81920];
                            int read;
                            long total = 0;
                            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                total += read;
                                if (total > MaxPackageBytes) throw new InvalidDataException("main.rpk 超出读取上限");
                                nested.Write(buffer, 0, read);
                            }
                        }
                        nested.Position = 0;
                        using (var mainArchive = new ZipArchive(nested, ZipArchiveMode.Read))
                        {
                            if (validateDownload) ValidateGameEntry(mainArchive);
                            return ReadManifest(FindEntry(mainArchive, "manifest.json"), out manifest, out error);
                        }
                    }
                }
            }
            catch (InvalidDataException)
            {
                error = "文件不是有效的 RPK 压缩包";
                return false;
            }
            catch (Exception exception)
            {
                error = "读取 manifest 失败：" + exception.Message;
                return false;
            }
        }

        static void ValidateGameEntry(ZipArchive archive)
        {
            var game = FindEntry(archive, "game.js");
            if (game == null || game.Length <= 0 || game.Length > MaxPackageBytes)
                throw new InvalidDataException("RPK 缺少可用的 game.js。");
            // 实际读取必要入口，避免只检查 ZIP 目录而接受损坏或被截断的入口内容。
            using (var source = game.Open())
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > game.Length) throw new InvalidDataException("game.js 内容超出 ZIP 声明长度。");
                }
                if (total != game.Length) throw new InvalidDataException("game.js 内容不完整。");
            }
        }

        static ZipArchiveEntry FindEntry(ZipArchive archive, string name)
        {
            foreach (var entry in archive.Entries)
                if (string.Equals(entry.FullName, name, StringComparison.OrdinalIgnoreCase)) return entry;
            return null;
        }

        static bool ReadManifest(ZipArchiveEntry entry, out WasmSplitManifest manifest, out string error)
        {
            manifest = null;
            error = null;
            if (entry == null || entry.Length <= 0 || entry.Length > MaxManifestBytes)
            {
                error = "包内没有可用的 manifest.json";
                return false;
            }
            string json;
            using (var stream = entry.Open())
            using (var reader = new StreamReader(stream, Encoding.UTF8)) json = reader.ReadToEnd();
            manifest = JsonConvert.DeserializeObject<WasmSplitManifest>(json);
            if (manifest != null && IsIdentifier(manifest.Package)) return true;
            manifest = null;
            error = "manifest.json 缺少有效的 package 字段";
            return false;
        }
    }
}
