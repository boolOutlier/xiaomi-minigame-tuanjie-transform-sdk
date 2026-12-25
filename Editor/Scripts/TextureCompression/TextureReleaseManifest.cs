using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace miqgame.editor
{
    [Serializable]
    internal sealed class TextureReleaseManifest
    {
        internal const string FileName = "texture-release-check.json";
        internal const string ReleaseFolder = "TextureReleases";
        internal const string ManifestFile = "texture-manifest.json";
        internal const int CurrentVersion = 1;
        internal const string StartupFolder = "StreamingAssets/aa/";

        internal static bool IsStartupCatalog(string path)
        {
            return path == StartupFolder + "catalog.json" || path == StartupFolder + "catalog.bin" ||
                path == StartupFolder + "catalog.bundle";
        }

        public int version = CurrentVersion;
        public string cdnRoot;
        public string release;
        public TextureReleaseFile[] files;

        internal static TextureReleaseManifest Create(string payload, string cdnRoot)
        {
            var files = Directory.GetFiles(payload, "*", SearchOption.AllDirectories).Select(file =>
            {
                string path = file.Substring(payload.Length + 1).Replace(Path.DirectorySeparatorChar, '/');
                if (!IsResourcePath(path))
                    throw new InvalidDataException($"远程纹理资源路径无效。{path}");
                using (var stream = File.OpenRead(file))
                using (var sha = SHA256.Create())
                {
                    return new TextureReleaseFile
                    {
                        path = path,
                        bytes = stream.Length,
                        sha256 = ToHex(sha.ComputeHash(stream)),
                    };
                }
            }).OrderBy(file => file.path, StringComparer.Ordinal).ToArray();
            return new TextureReleaseManifest
            {
                cdnRoot = cdnRoot,
                release = files.Single(file => file.path == ManifestFile).sha256,
                files = files,
            };
        }

        internal static string NormalizeCdnRoot(string address)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
                throw new InvalidDataException("远程纹理需要有效的 HTTP 或 HTTPS CDN 根地址，地址不能包含凭据、查询参数或片段。");

            return uri.AbsoluteUri.TrimEnd('/');
        }

        internal static bool IsResourcePath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.IndexOfAny(new[] { '\\', '?', '#', '%' }) >= 0)
                return false;
            if (path == ManifestFile || path == StartupFolder + "settings.json" || IsStartupCatalog(path))
                return true;

            return (path.StartsWith("Bundles/", StringComparison.Ordinal) ||
                    path.StartsWith("Assets/Textures/", StringComparison.Ordinal)) &&
                path.Split('/').All(part => part.Length > 0 && part != "." && part != ".." && !part.Any(char.IsControl));
        }

        internal static string ToHex(byte[] hash)
        {
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }

    [Serializable]
    internal sealed class TextureReleaseFile
    {
        public string path;
        public long bytes;
        public string sha256;
    }
}
