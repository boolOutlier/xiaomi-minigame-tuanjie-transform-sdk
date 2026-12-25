using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor
{
    // Row zero is part of the Player. It must never be exported as a remote Bundle.
    [Serializable]
    internal sealed class TextureScope
    {
        public TextureReleaseBundle first;
        public TextureReleaseBundle[] bundles;

        internal static TextureScope Snapshot(RemoteTextureOptions options)
        {
            var scope = new TextureScope
            {
                first = new TextureReleaseBundle
                {
                    ignored = !options.optimizeFirstPackage,
                    excludedTextureNames = options.excludedFirstPackageTextures
                },
                bundles = options.bundles ?? Array.Empty<TextureReleaseBundle>()
            };
            return JsonUtility.FromJson<TextureScope>(JsonUtility.ToJson(scope));
        }

        internal TextureReleaseBundle Row(int index) => index == 0 ? first : bundles[index - 1];

        internal void ApplyTo(RemoteTextureOptions options)
        {
            options.optimizeFirstPackage = !first.ignored;
            options.excludedFirstPackageTextures = first.excludedTextureNames;
            options.bundles = bundles;
        }

        internal void AddFiles(IEnumerable<string> paths, string root)
        {
            bundles = TextureBundleSelection.Merge(bundles, paths, root);
        }

        internal void Validate(string root)
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in bundles)
            {
                if (string.IsNullOrWhiteSpace(row.path))
                    throw new InvalidOperationException("请填写空白行的文件路径，或删除该行。");
                if (row.ignored) continue;
                if (!targets.Add(TextureBundleSelection.OutputName(row.path, root)))
                    throw new InvalidOperationException("输出路径重复，请检查同名包或启用保留相对目录。" + row.path);
            }
        }

        internal void UpdateExclusions(int index, string source, string[] original, IEnumerable<string> names)
        {
            if (index < 0 || index > bundles.Length || (index > 0 && Row(index).path != source) ||
                !(Row(index).excludedTextureNames ?? Array.Empty<string>()).SequenceEqual(original))
                throw new InvalidOperationException("资源或排除列表已变化，请重新选择纹理。");
            Row(index).excludedTextureNames = names.Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        }
    }

    internal sealed class TextureBundleSelectionWindow : EditorWindow
    {
        private const int PageSize = 50;
        [SerializeField] private TextureScope draft;
        [SerializeField] private string saved;
        [SerializeField] private bool dirty;
        private readonly HashSet<int> selected = new HashSet<int>();
        private readonly Dictionary<string, string[]> unpacked = new Dictionary<string, string[]>(StringComparer.Ordinal);
        private string filter = "", message = "";
        private int page;
        private Vector2 scroll;

        internal static void Open()
        {
            var window = GetWindow<TextureBundleSelectionWindow>(true, "Bundle 配置面板", true);
            window.minSize = new Vector2(630, 365);
            if (window.draft == null || window.draft.first == null || !window.dirty) window.ResetDraft();
            window.ShowUtility();
            window.Focus();
        }

        private void ResetDraft()
        {
            draft = TextureScope.Snapshot(RemoteTextureSettings.Options);
            saved = JsonUtility.ToJson(draft);
            selected.Clear();
            unpacked.Clear();
            filter = "";
            page = 0;
            dirty = false;
            message = "";
        }

        private static string SourceKey(string path) => path ?? "";
        internal string[] Exclusions(int index) => draft.Row(index).excludedTextureNames ?? Array.Empty<string>();

        internal string[] ReadNames(string source, bool refresh)
        {
            if (source != null && string.IsNullOrWhiteSpace(source))
                throw new InvalidOperationException("请先为手动添加的 Bundle 填写文件路径。");
            string key = SourceKey(source);
            if (!refresh && unpacked.TryGetValue(key, out var cached)) return cached;
            var names = TexturePickerWindow.ReadNames(source, refresh);
            if (names != null) unpacked[key] = names;
            return names;
        }

        internal void ApplyExclusions(int index, string source, string[] original, IEnumerable<string> names)
        {
            draft.UpdateExclusions(index, source, original, names);
            dirty = true;
            message = "排除列表已更新，保存配置后生效。";
            Repaint();
        }

        private void Scan()
        {
            if (!this) return;
            string folder = RemoteTextureSettings.Options.bundleRoot;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                folder = EditorUtility.OpenFolderPanel("选择已构建的 AssetBundle 目录", "", "");
            if (string.IsNullOrEmpty(folder)) return;
            try
            {
                var rows = TextureBundleSelection.Scan(folder, (path, progress) =>
                    EditorUtility.DisplayCancelableProgressBar("扫描 UnityFS AssetBundle", path, progress));
                int before = draft.bundles.Length;
                var eligible = rows.Where(r => r.Issue == null).Select(r => r.Path);
                draft.AddFiles(eligible, RemoteTextureSettings.Options.RelativeRoot);
                int added = draft.bundles.Length - before;
                dirty |= added > 0;
                filter = "";
                page = 0;
                scroll = Vector2.zero;
                unpacked.Clear();
                message = $"扫描 {rows.Length} 个包，新增 {added} 个，跳过 {rows.Count(r => r.Issue != null)} 个。已有配置保持不变。";
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { EditorUtility.DisplayDialog("无法扫描 AssetBundle", error.Message, "确定"); }
            finally { EditorUtility.ClearProgressBar(); Repaint(); }
        }

        private void Unpack(int[] indices)
        {
            if (!this) return;
            int total = 0, count = 0;
            try
            {
                foreach (int index in indices)
                {
                    var path = index == 0 ? null : draft.Row(index).path ?? "";
                    if (EditorUtility.DisplayCancelableProgressBar("解包纹理", path ?? "首包资源",
                        (float)count / indices.Length)) break;
                    var names = ReadNames(path, true);
                    if (names == null) continue;
                    total += names.Length;
                    count++;
                }
                message = $"已解包 {count} 个来源，找到 {total} 个纹理名称。可按名称搜索并选择纹理。";
            }
            catch (Exception e) { EditorUtility.DisplayDialog("无法解包纹理", e.Message, "确定"); }
            finally { EditorUtility.ClearProgressBar(); Repaint(); }
        }

        private bool Visible(int i)
        {
            if (string.IsNullOrWhiteSpace(filter)) return true;
            string path = i == 0 ? "首包资源" : draft.Row(i).path;
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return unpacked.TryGetValue(i == 0 ? "" : path, out var names) &&
                names.Any(n => n.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void Save()
        {
            try
            {
                string root = draft.bundles.Any(b => !b.ignored) ? RemoteTextureSettings.Options.RelativeRoot : null;
                draft.Validate(root);
                RemoteTextureSettings.Current.SaveScope(draft, saved);
                saved = JsonUtility.ToJson(draft);
                dirty = false;
                message = "配置已保存。";
                foreach (var tool in Resources.FindObjectsOfTypeAll<TextureToolWindow>()) tool.Repaint();
            }
            catch (Exception e) { EditorUtility.DisplayDialog("无法保存配置", e.Message, "确定"); }
        }

        private void SetIgnored(bool ignored)
        {
            foreach (int index in selected) draft.Row(index).ignored = ignored;
            dirty = true;
            message = "";
        }

        private void OnGUI()
        {
            if (draft == null || draft.first == null || string.IsNullOrEmpty(saved)) ResetDraft();
            using (new EditorGUILayout.VerticalScope(EditorStyles.inspectorDefaultMargins))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("扫描资源", GUILayout.Width(82))) EditorApplication.delayCall += Scan;
                    if (GUILayout.Button(new GUIContent("解包纹理", "读取所选来源的纹理名称。未选择时读取所有来源。"), GUILayout.Width(82)))
                    {
                        int[] ids = (selected.Count == 0 ? Enumerable.Range(0, draft.bundles.Length + 1) : selected.AsEnumerable()).ToArray();
                        EditorApplication.delayCall += () => Unpack(ids);
                    }
                    if (GUILayout.Button("+ 手动添加", GUILayout.Width(90))) AddRow();
                    GUILayout.FlexibleSpace();
                    GUILayout.Label("搜索", GUILayout.Width(32));
                    var next = EditorGUILayout.TextField(filter, GUILayout.MinWidth(120));
                    if (filter != next) { filter = next; page = 0; scroll = Vector2.zero; }
                }

                var visible = Enumerable.Range(0, draft.bundles.Length + 1).Where(Visible).ToArray();
                int pages = Math.Max(1, (visible.Length + PageSize - 1) / PageSize);
                page = Math.Min(page, pages - 1);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("全选", GUILayout.Width(54))) selected.UnionWith(visible);
                    if (GUILayout.Button("反选", GUILayout.Width(54))) selected.SymmetricExceptWith(visible);
                    if (GUILayout.Button("清空选择", GUILayout.Width(80))) selected.Clear();
                    using (new EditorGUI.DisabledScope(selected.Count == 0))
                    {
                        if (GUILayout.Button("忽略所选", GUILayout.Width(80))) SetIgnored(true);
                        if (GUILayout.Button("恢复所选", GUILayout.Width(80))) SetIgnored(false);
                    }
                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"共 {visible.Length} 项，已选 {selected.Count} 项");
                }
                EditorGUILayout.HelpBox(string.IsNullOrEmpty(message)
                    ? "勾选右侧「忽略」可跳过整个包。展开资源可手动填写排除项。修改需保存后生效。" : message, MessageType.None);
                using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
                {
                    GUILayout.Label("选择    资源名称", EditorStyles.miniBoldLabel);
                    GUILayout.FlexibleSpace();
                    GUILayout.Label("排除数", GUILayout.Width(60));
                    GUILayout.Label("忽略", GUILayout.Width(43));
                    GUILayout.Label("操作", GUILayout.Width(139));
                }

                scroll = EditorGUILayout.BeginScrollView(scroll);
                using (var so = new SerializedObject(this))
                {
                    var scope = so.FindProperty(nameof(draft));
                    var bundles = scope.FindPropertyRelative(nameof(TextureScope.bundles));
                    int remove = -1;
                    foreach (int i in visible.Skip(page * PageSize).Take(PageSize))
                    {
                        var item = i == 0 ? scope.FindPropertyRelative(nameof(TextureScope.first)) : bundles.GetArrayElementAtIndex(i - 1);
                        if (DrawRow(i, item)) remove = i;
                    }
                    if (remove > 0)
                    {
                        GUI.FocusControl(null);
                        bundles.DeleteArrayElementAtIndex(remove - 1);
                        selected.Clear();
                    }
                    if (so.ApplyModifiedPropertiesWithoutUndo()) { dirty = true; message = ""; }
                }
                if (visible.Length == 0) EditorGUILayout.LabelField("没有匹配的资源。可先解包纹理，再按纹理名搜索。");
                EditorGUILayout.EndScrollView();

                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(page == 0))
                        if (GUILayout.Button("上一页", GUILayout.Width(66))) { page--; scroll = Vector2.zero; }
                    GUILayout.Label($"{page + 1} / {pages}", GUILayout.Width(60));
                    using (new EditorGUI.DisabledScope(page + 1 >= pages))
                        if (GUILayout.Button("下一页", GUILayout.Width(66))) { page++; scroll = Vector2.zero; }
                    GUILayout.FlexibleSpace();
                    if (dirty) GUILayout.Label("尚未保存", EditorStyles.miniLabel);
                    if (GUILayout.Button("取消", GUILayout.Width(62))) Close();
                    if (GUILayout.Button("保存配置", GUILayout.Width(104))) Save();
                }
            }
        }

        private void AddRow()
        {
            using (var so = new SerializedObject(this))
            {
                RemoteTextureSettings.AppendBundle(so.FindProperty("draft.bundles"));
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            filter = "";
            page = draft.bundles.Length / PageSize;
            scroll = new Vector2(0, float.MaxValue);
            dirty = true;
            message = "";
        }

        private bool DrawRow(int index, SerializedProperty item)
        {
            bool first = index == 0;
            var path = item.FindPropertyRelative(nameof(TextureReleaseBundle.path));
            var ignore = item.FindPropertyRelative(nameof(TextureReleaseBundle.ignored));
            var excluded = item.FindPropertyRelative(nameof(TextureReleaseBundle.excludedTextureNames));
            bool remove;
            using (new EditorGUILayout.HorizontalScope())
            {
                bool check = GUILayout.Toggle(selected.Contains(index), GUIContent.none, GUILayout.Width(30));
                if (check) selected.Add(index); else selected.Remove(index);
                string title = first ? "首包资源" : string.IsNullOrWhiteSpace(path.stringValue) ? "未填写路径" : path.stringValue;
                item.isExpanded = EditorGUILayout.Foldout(item.isExpanded, new GUIContent(title, title), true);
                GUILayout.Label(excluded.arraySize.ToString(), GUILayout.Width(60));
                bool ignored = GUILayout.Toggle(ignore.boolValue, new GUIContent("", "忽略整个来源，并保留该行的配置。"), GUILayout.Width(43));
                if (ignored != ignore.boolValue) ignore.boolValue = ignored;
                if (GUILayout.Button("选择纹理", EditorStyles.miniButton, GUILayout.Width(82)))
                {
                    string source = first ? null : path.stringValue;
                    EditorApplication.delayCall += () =>
                    {
                        if (this) TexturePickerWindow.Open(this, index, source);
                    };
                }
                if (first)
                {
                    GUILayoutUtility.GetRect(GUIContent.none, EditorStyles.miniButton, GUILayout.Width(50));
                    remove = false;
                }
                else remove = GUILayout.Button("删除", EditorStyles.miniButton, GUILayout.Width(50));
            }
            if (item.isExpanded)
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    if (!first)
                    {
                        EditorGUILayout.PropertyField(path, new GUIContent("文件路径"));
#if UNITY_ADDRESSABLES
                        EditorGUILayout.PropertyField(item.FindPropertyRelative(nameof(TextureReleaseBundle.addressablesUrl)));
                        EditorGUILayout.PropertyField(item.FindPropertyRelative(nameof(TextureReleaseBundle.addressablesHash)));
#endif
                    }
                    RemoteTextureSettings.DrawExclusions(excluded, first ? "首包纹理排除列表" : "包内纹理排除列表");
                }
            }
            return remove;
        }
    }
}
