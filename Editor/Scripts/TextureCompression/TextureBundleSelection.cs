using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using UnityEngine;
using IOPath = System.IO.Path;

namespace miqgame.editor
{
    internal sealed class TextureBundleSelection
    {
        internal string Path { get; private set; }
        internal int TextureCount { get; private set; }
        internal string Issue { get; private set; }

        private static readonly StringComparer Paths = IOPath.DirectorySeparatorChar == '\\'
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        // Bundle names need not have an extension. Read the signature before opening an archive.
        private static IEnumerable<string> FindBundles(DirectoryInfo root)
        {
            foreach (var item in root.EnumerateFileSystemInfos())
            {
                if (item.Name.StartsWith(".", StringComparison.Ordinal) ||
                    (item.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (item is DirectoryInfo folder)
                {
                    if (!folder.Name.Equals(TextureReleaseManifest.ReleaseFolder, StringComparison.OrdinalIgnoreCase))
                        foreach (var child in FindBundles(folder))
                            yield return child;
                    continue;
                }
                using (var stream = File.OpenRead(item.FullName))
                {
                    var header = new byte[8];
                    if (stream.Read(header, 0, header.Length) != header.Length ||
                        System.Text.Encoding.ASCII.GetString(header) != "UnityFS\0")
                        continue;
                }
                yield return item.FullName;
            }
        }

        internal static TextureBundleSelection[] Scan(string folder, Func<string, float, bool> cancel = null)
        {
            var paths = FindBundles(new DirectoryInfo(folder)).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            var results = new List<TextureBundleSelection>();
            for (int i = 0; i < paths.Length; ++i)
            {
                if (cancel != null && cancel(paths[i], (float)i / paths.Length))
                    throw new OperationCanceledException();

                var row = new TextureBundleSelection { Path = paths[i] };
                row.ReadMetadata();
                results.Add(row);
            }
            return results.ToArray();
        }

        private void ReadMetadata()
        {
            var manager = new AssetsManager();
            try
            {
                if (!TextureReleaseManifest.IsResourcePath("Bundles/" + IOPath.GetFileName(Path)))
                {
                    Issue = "文件名无法作为发布路径";
                    return;
                }
                if (new FileInfo(Path).Length < 32)
                    throw new InvalidDataException("UnityFS 文件头不完整");
                var bundle = manager.LoadBundleFile(Path, true);
                var entries = bundle.file.BlockAndDirInfo.DirectoryInfos;
                int withTypeTree = 0;
                for (int i = 0; i < entries.Count; ++i)
                {
                    if (!entries[i].IsSerialized)
                        continue;
                    var assets = manager.LoadAssetsFileFromBundle(bundle, i, false);
                    int count = assets.file.GetAssetsOfType(AssetClassID.Texture2D).Count();
                    TextureCount += count;
                    if (assets.file.Metadata.TypeTreeEnabled)
                        withTypeTree += count;
                }
                if (TextureCount == 0)
                    Issue = "无 Texture2D";
                else if (withTypeTree == 0)
                    Issue = "缺少类型树";
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                Issue = "读取失败：" + ex.Message;
            }
            finally
            {
                manager.UnloadAll();
            }
        }

        internal static HashSet<string> ConfiguredPaths(TextureReleaseBundle[] current)
        {
            var paths = new HashSet<string>(Paths);
            foreach (var item in current ?? Array.Empty<TextureReleaseBundle>())
                if (!string.IsNullOrWhiteSpace(item?.path))
                    paths.Add(IOPath.GetFullPath(Util.ResolveBuildPath(item.path)));
            return paths;
        }

        internal static string OutputName(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return IOPath.GetFileName(path);
            var folder = IOPath.GetFullPath(Util.ResolveBuildPath(root))
                .TrimEnd(IOPath.DirectorySeparatorChar, IOPath.AltDirectorySeparatorChar) + IOPath.DirectorySeparatorChar;
            var full = IOPath.GetFullPath(Util.ResolveBuildPath(path));
            if (full.Length <= folder.Length || !Paths.Equals(full.Substring(0, folder.Length), folder))
                throw new ArgumentException("保留子目录时，所有资源包都必须位于 Bundle 根目录内。" + path);
            string relative = full.Substring(folder.Length).Replace(IOPath.DirectorySeparatorChar, '/');
            if (!TextureReleaseManifest.IsResourcePath("Bundles/" + relative))
                throw new ArgumentException("Bundle 相对路径不适用于发布。" + relative);
            return relative;
        }

        // Check every selection before updating the settings. Keep existing URL, hash and exclusions.
        internal static TextureReleaseBundle[] Merge(TextureReleaseBundle[] current, IEnumerable<string> selected, string bundleRoot = null)
        {
            var configured = ConfiguredPaths(current);
            var filenames = new HashSet<string>(configured.Select(p => OutputName(p, bundleRoot)), StringComparer.OrdinalIgnoreCase);
            var merged = new List<TextureReleaseBundle>(current ?? Array.Empty<TextureReleaseBundle>());
            string root = IOPath.GetDirectoryName(Application.dataPath) + IOPath.DirectorySeparatorChar;
            foreach (string path in selected)
            {
                string full = IOPath.GetFullPath(Util.ResolveBuildPath(path));
                if (!configured.Add(full))
                    continue;
                if (!File.Exists(full))
                    throw new FileNotFoundException("文件已移动或删除，请重新扫描。" + full, full);
                if (!filenames.Add(OutputName(full, bundleRoot)))
                    throw new ArgumentException("所选或已配置的 Bundle 中存在同名文件，请只选择一个。" + full);
                string saved = full.Length > root.Length && Paths.Equals(full.Substring(0, root.Length), root)
                    ? full.Substring(root.Length) : full;
                merged.Add(new TextureReleaseBundle { path = saved.Replace(IOPath.DirectorySeparatorChar, '/') });
            }
            return merged.ToArray();
        }
    }
}
