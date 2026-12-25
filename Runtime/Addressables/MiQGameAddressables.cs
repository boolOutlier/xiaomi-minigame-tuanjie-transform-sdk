using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.Scripting;

[assembly: AlwaysLinkAssembly]

namespace miqgame
{
    public static class MiQGameAddressables
    {
#if (UNITY_WEBGL || WEIXINMINIGAME) && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern int MiQGameReadAddressableBundles([Out] byte[] buffer, int capacity);
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        public static void Install()
        {
#if (UNITY_WEBGL || WEIXINMINIGAME) && !UNITY_EDITOR
            var previous = Addressables.InternalIdTransformFunc;
            if (previous?.Target is BundleRedirects)
                return;

            int capacity = MiQGameReadAddressableBundles(null, 0);
            if (capacity <= 0)
                return;

            var buffer = new byte[capacity];
            if (MiQGameReadAddressableBundles(buffer, buffer.Length) != capacity)
                throw new InvalidOperationException("MiQGame Addressables release changed during initialization.");

            var config = JsonUtility.FromJson<Release>(Encoding.UTF8.GetString(buffer, 0, capacity - 1));
            Addressables.InternalIdTransformFunc = new BundleRedirects(config, previous).Transform;
#endif
        }

        [Serializable]
        private sealed class Release
        {
            public string baseUrl;
            public Bundle[] bundles;
            public string[] addressablesStartup;
        }

        [Serializable]
        private sealed class Bundle
        {
            public string addressablesUrl;
            public string addressablesHash;
            public uint addressablesCrc;
            public string url;
            public string hash;
            public uint crc;
            public long bytes;
        }

        private sealed class BundleRedirects
        {
            private readonly string baseUrl;
            private readonly Dictionary<string, Bundle> bundles;
            private readonly Dictionary<string, string> startup = new Dictionary<string, string>(StringComparer.Ordinal);
            // The provider may transform the same options again after calculating download size.
            // A fresh catalog entry must still prove its original version, even if its CRC happens to
            // equal the rewritten bundle's CRC.
            private readonly ConditionalWeakTable<AssetBundleRequestOptions, Bundle> redirected =
                new ConditionalWeakTable<AssetBundleRequestOptions, Bundle>();
            private readonly HashSet<string> warned = new HashSet<string>(StringComparer.Ordinal);
            private readonly Func<IResourceLocation, string> previous;

            internal BundleRedirects(Release config, Func<IResourceLocation, string> previous)
            {
                baseUrl = config.baseUrl.TrimEnd('/');
                bundles = config.bundles.ToDictionary(bundle => bundle.addressablesUrl, StringComparer.Ordinal);
                this.previous = previous;
                if (config.addressablesStartup != null)
                {
                    // Exact local runtime paths only. Remote catalog updates and other StreamingAssets stay untouched.
                    string root = Addressables.RuntimePath.TrimEnd('/') + "/";
                    foreach (string file in config.addressablesStartup)
                        startup.Add(root + Path.GetFileName(file), baseUrl + "/" + file);
                }
            }

            internal string Transform(IResourceLocation location)
            {
                string path = previous != null ? previous(location) : location.InternalId;
                if (path != null && startup.TryGetValue(path, out var startupUrl))
                    return startupUrl;
                if (!(location.Data is AssetBundleRequestOptions options) ||
                    (!TryFind(location.InternalId, out var bundle) && !TryFind(path, out bundle)))
                    return path;

                string replacementHash = bundle.hash.Substring(0, 32);
                if (!redirected.TryGetValue(options, out var applied) || applied != bundle ||
                    (!string.IsNullOrEmpty(options.Hash) && !SameHash(options.Hash, replacementHash)) ||
                    (options.Crc != 0 && options.Crc != bundle.crc))
                {
                    if (!MatchesRelease(bundle, options))
                    {
                        if (warned.Add(bundle.addressablesUrl))
                            Debug.LogWarning("Addressables 原始版本不匹配或缺少校验信息，保留原始 Bundle 地址。请检查原始 Hash、CRC 或带 Hash 的文件名。"
                                + Path.GetFileName(new Uri(bundle.addressablesUrl).AbsolutePath));
                        return path;
                    }
                    redirected.Remove(options);
                    redirected.Add(options, bundle);
                }

                // Empty Hash and zero CRC are the catalog's opt-outs. Keep them disabled.
                if (!string.IsNullOrEmpty(options.Hash))
                    options.Hash = replacementHash;
                if (options.Crc != 0)
                    options.Crc = bundle.crc;
                options.BundleSize = bundle.bytes;
                return baseUrl + "/" + string.Join("/", bundle.url.Split('/').Select(Uri.EscapeDataString));
            }

            private static bool SameHash(string a, string b) =>
                string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

            private static bool MatchesRelease(Bundle bundle, AssetBundleRequestOptions options)
            {
                bool hasHash = !string.IsNullOrEmpty(options.Hash);
                bool configured = !string.IsNullOrEmpty(bundle.addressablesHash);
                if (hasHash && configured && !SameHash(options.Hash, bundle.addressablesHash))
                    return false;
                if (options.Crc != 0)
                    return options.Crc == bundle.addressablesCrc;
                if (hasHash && configured)
                    return true;

                // AppendHash / OnlyHash need a second source of truth. Never trust a URL alone.
                string hash = hasHash ? options.Hash : bundle.addressablesHash;
                if (hash == null || hash.Length != 32 || !hash.All(Uri.IsHexDigit))
                    return false;
                string filename = Path.GetFileNameWithoutExtension(new Uri(bundle.addressablesUrl).AbsolutePath);
                return SameHash(filename, hash) || filename.EndsWith("_" + hash, StringComparison.OrdinalIgnoreCase);
            }

            private bool TryFind(string url, out Bundle bundle)
            {
                bundle = null;
                return Uri.TryCreate(url, UriKind.Absolute, out var address) &&
                    bundles.TryGetValue(address.AbsoluteUri, out bundle);
            }
        }
    }
}
