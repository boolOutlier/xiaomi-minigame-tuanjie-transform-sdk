using System;
using System.Collections.Generic;
using System.Linq;

namespace miqgame.editor
{
    public sealed class TextureCompressionSettings
    {
        public string AstcEncoderPath { get; set; }
        public bool AstcAndPngOnly { get; set; }
        public bool ForceRebuild { get; set; }
        internal string CacheDirectory { get; set; }
    }

    public sealed class TextureBundleInput
    {
        public string Path { get; }
        internal string BundlePath { get; set; }
        internal string OutputName => BundlePath ?? System.IO.Path.GetFileName(Path);
        internal HashSet<string> ExcludedTextureNames { get; }
        internal string AddressablesUrl { get; }
        internal string AddressablesHash { get; }

        public TextureBundleInput(string path, IEnumerable<string> excludedTextureNames = null)
            : this(path, excludedTextureNames, null)
        {
        }

        public TextureBundleInput(string path, IEnumerable<string> excludedTextureNames, string addressablesUrl,
            string addressablesHash = null)
        {
            Path = path;
            ExcludedTextureNames = new HashSet<string>(
                excludedTextureNames ?? Array.Empty<string>(), StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(addressablesUrl))
                return;

            if (!Uri.TryCreate(addressablesUrl.Trim(), UriKind.Absolute, out var original) ||
                (original.Scheme != Uri.UriSchemeHttp && original.Scheme != Uri.UriSchemeHttps) ||
                original.UserInfo.Length != 0 || original.Fragment.Length != 0)
                throw new ArgumentException("请输入 Addressables catalog 中原有的 HTTP 或 HTTPS Bundle 地址。",
                    nameof(addressablesUrl));

            AddressablesUrl = original.AbsoluteUri;
            if (!string.IsNullOrWhiteSpace(addressablesHash))
            {
                string hash = addressablesHash.Trim();
                if (hash.Length != 32 || !hash.All(Uri.IsHexDigit))
                    throw new ArgumentException("Addressables 原始 Hash 应为 32 位十六进制值。", nameof(addressablesHash));
                AddressablesHash = hash.ToLowerInvariant();
            }
        }
    }

    [Serializable]
    public sealed class TextureCompressionManifest
    {
        public int version = 1;
        public List<RewrittenTextureBundle> bundles = new List<RewrittenTextureBundle>();
        public List<ExternalTexture> textures = new List<ExternalTexture>();
        public List<SkippedTexture> skipped = new List<SkippedTexture>();
    }

    [Serializable]
    public sealed class RewrittenTextureBundle
    {
        public string url;
        public uint crc;
        public string hash;
        public long bytes;
        public string addressablesUrl;
        public string addressablesHash;
        public uint addressablesCrc;
    }

    [Serializable]
    public sealed class ExternalTexture
    {
        public string bundle;
        public long pathId;
        public string name;
        public string id;
        public int width;
        public int height;
        public int mipCount = 1;
        public int colorSpace;
        public bool srgb;
        public string astcUrl;
        public int astcBytes;
        public int astcBlockSize;
        public string etc2Url;
        public int etc2Bytes;
        public string dxtUrl;
        public int dxtBytes;
        public string pngUrl;
        public int pngBytes;
    }

    [Serializable]
    public sealed class SkippedTexture
    {
        public string bundle;
        public long pathId;
        public string name;
        public string reason;
    }
}
