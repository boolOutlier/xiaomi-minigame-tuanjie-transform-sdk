using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor
{
    internal sealed class TexturePickerWindow : EditorWindow
    {
        private const int PageSize = 50;
        private TextureBundleSelectionWindow owner;
        private int row;
        private string source, search = "";
        private string[] names;
        private string[] original;
        private HashSet<string> excluded;
        private int page;
        private Vector2 scroll;

        internal static string[] InspectBundle(string file, PlayerTextureLayout layout = null)
        {
            var manager = new AssetsManager();
            var result = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var bundle = manager.LoadBundleFile(Path.GetFullPath(file), true);
                var entries = bundle.file.BlockAndDirInfo.DirectoryInfos;
                for (int index = 0; index < entries.Count; index++)
                {
                    var entry = entries[index];
                    if (!entry.IsSerialized) continue;
                    if (layout != null && (entry.Name.StartsWith("globalgamemanagers", StringComparison.Ordinal) ||
                        entry.Name.StartsWith("Resources/", StringComparison.Ordinal))) continue;
                    var assets = manager.LoadAssetsFileFromBundle(bundle, index, false);
                    foreach (var info in assets.file.GetAssetsOfType(AssetClassID.Texture2D))
                    {
                        var fields = assets.file.Metadata.TypeTreeEnabled
                            ? manager.GetBaseField(assets, info) : layout?.Read(assets.file, info);
                        if (fields == null) continue;
                        string name = fields["m_Name"].AsString;
                        if (!string.IsNullOrEmpty(name)) result.Add(name);
                    }
                }
                return result.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            }
            finally { manager.UnloadAll(); }
        }

        private static string[] InspectPlayer(string path)
        {
            string work = Path.Combine(Path.GetTempPath(), "MiQGame-inspect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                string file;
                using (var input = File.OpenRead(path))
                {
                    var player = WebPlayerData.Read(input);
                    file = Path.Combine(work, player.BundleName);
                    using (var output = File.Create(file)) player.ExtractBundle(output);
                }
                var folder = Directory.CreateDirectory(Path.Combine(work, "layout"));
                return InspectBundle(file, PlayerTextureLayout.BuildProbe(folder.FullName));
            }
            finally { Directory.Delete(work, true); }
        }

        internal static string[] NamesFromManifest(TextureCompressionManifest data, string bundle)
        {
            return data.textures.Where(t => t.bundle == bundle).Select(t => t.name)
                .Concat(data.skipped.Where(t => t.bundle == bundle).Select(t => t.name))
                .Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        }

        internal static string[] ReadNames(string source, bool unpack)
        {
            if (source != null)
                return InspectBundle(Util.ResolveBuildPath(source));
            if (!unpack && TextureProcessReport.Last.HasRelease)
            {
                var data = TextureProcessReport.Last.ReadManifest();
                var cached = NamesFromManifest(data, "data.tj3d").Concat(NamesFromManifest(data, "data.unity3d")).ToArray();
                if (cached.Length > 0) return cached;
            }
            var path = TextureStandalone.ChoosePlayer(RemoteTextureSettings.BuildRoot);
            return string.IsNullOrEmpty(path) ? null : InspectPlayer(path);
        }

        internal static void Open(TextureBundleSelectionWindow owner, int row, string source)
        {
            if (source != null && string.IsNullOrWhiteSpace(source))
            {
                EditorUtility.DisplayDialog("选择纹理", "请先填写或选择 Bundle 路径。", "确定");
                return;
            }
            var window = CreateInstance<TexturePickerWindow>();
            window.owner = owner;
            window.row = row;
            window.source = source;
            if (!window.Reload(false)) { DestroyImmediate(window); return; }
            window.titleContent = new GUIContent(source == null ? "首包纹理" : Path.GetFileName(source) + " · 纹理");
            window.minSize = new Vector2(485, 340);
            window.ShowUtility();
        }

        private bool Reload(bool unpack)
        {
            try
            {
                var found = owner.ReadNames(source, unpack);
                if (found == null) return false;
                if (original == null)
                {
                    original = owner.Exclusions(row).ToArray();
                    excluded = new HashSet<string>(original, StringComparer.Ordinal);
                }
                names = found.Concat(original).Where(n => !string.IsNullOrEmpty(n))
                    .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                page = 0;
                scroll = Vector2.zero;
                return true;
            }
            catch (Exception error)
            {
                EditorUtility.DisplayDialog("无法解包纹理", error.Message, "确定");
                return false;
            }
        }

        private void OnGUI()
        {
            if (!owner || names == null || excluded == null) { Close(); return; }
            EditorGUILayout.LabelField(source ?? "首包资源", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("勾选要留在原包中的纹理。同名项一起生效。应用后请在 Bundle 面板保存配置。"
                + (source == null ? "首包优先读取上次处理清单，资源有变化时请重新解包。" : ""), MessageType.Info);
            bool unpack;
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("搜索纹理", GUILayout.Width(64));
                string value = EditorGUILayout.TextField(search);
                if (value != search) { search = value; page = 0; scroll = Vector2.zero; }
                unpack = GUILayout.Button("重新解包纹理", GUILayout.Width(106));
            }
            var visible = names.Where(n => n.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("排除筛选结果")) excluded.UnionWith(visible);
                if (GUILayout.Button("取消排除")) excluded.ExceptWith(visible);
                if (GUILayout.Button("反选")) excluded.SymmetricExceptWith(visible);
                GUILayout.Label($"找到 {visible.Length} 项，已排除 {excluded.Count} 项");
            }
            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var name in visible.Skip(page * PageSize).Take(PageSize))
            {
                bool skip = EditorGUILayout.ToggleLeft(name, excluded.Contains(name));
                if (skip) excluded.Add(name); else excluded.Remove(name);
            }
            if (names.Length == 0) EditorGUILayout.LabelField("没有可读取名称的纹理，请检查资源包和类型树。");
            EditorGUILayout.EndScrollView();
            int pages = Math.Max(1, (visible.Length + PageSize - 1) / PageSize);
            bool save;
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(page == 0))
                    if (GUILayout.Button("上一页")) { page--; scroll = Vector2.zero; }
                GUILayout.Label($"{page + 1} / {pages}");
                using (new EditorGUI.DisabledScope(page + 1 >= pages))
                    if (GUILayout.Button("下一页")) { page++; scroll = Vector2.zero; }
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("取消")) Close();
                save = GUILayout.Button("应用到列表", GUILayout.Width(125));
            }
            if (unpack) Reload(true);
            if (!save) return;
            try
            {
                owner.ApplyExclusions(row, source, original, excluded);
                Close();
            }
            catch (Exception e) { EditorUtility.DisplayDialog("保存失败", e.Message, "确定"); }
        }
    }
}
