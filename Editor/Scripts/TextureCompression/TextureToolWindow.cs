using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor
{
    internal sealed class TextureToolWindow : EditorWindow
    {
        private Vector2 scroll;
        private bool showAdvanced, showHelp, showReport;
        private string lastVersion;
        private Vector2 detailsScroll;
        private string reportText;

        [MenuItem("小米快游戏/压缩纹理", false, 16)]
        internal static void Open()
        {
            RemoteTextureSettings.ReadBuildContext();
            ShowTool();
        }

        internal static void ShowTool()
        {
            var window = GetWindow<TextureToolWindow>("小米快游戏压缩纹理");
            window.minSize = new Vector2(510, 425);
            if (window.position.width < 550 || window.position.height < 425)
                window.position = new Rect(window.position.x, window.position.y, 620, 465);
            window.Show();
        }

        private void OnFocus() { Repaint(); }

        private void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            using (new EditorGUILayout.VerticalScope(EditorStyles.inspectorDefaultMargins))
            {
                RemoteTextureSettings.Edit(DrawSettings);
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("操作", EditorStyles.boldLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(!RemoteTextureSettings.Options.enabled ||
                        EditorApplication.isCompiling || BuildPipeline.isBuildingPlayer))
                    {
                        if (GUILayout.Button(new GUIContent("处理资源", "使用已有的 Player 数据和选择的 Bundle 独立处理，不重打游戏包。"),
                            GUILayout.Height(31))) EditorApplication.delayCall += TextureStandalone.Process;
                    }
                    if (GUILayout.Button("使用指南", GUILayout.Height(31))) showHelp = !showHelp;
                    if (GUILayout.Button("导出日志", GUILayout.Height(31))) TextureProcessReport.ExportLog();
                }
                EditorGUILayout.HelpBox("正常构建会自动处理纹理。单独处理会生成新资源和配置，不会更新现有小米 RPK。", MessageType.Info);
                using (new EditorGUI.DisabledScope(TextureReleaseValidator.IsRunning))
                    if (GUILayout.Button("校验已发布的纹理资源"))
                        TextureReleaseValidator.SelectManifest(RemoteTextureSettings.EffectiveCdn);
                if (showHelp)
                    EditorGUILayout.HelpBox(
                        "1. 在构建设置中填写游戏资源 CDN，或单独指定纹理 CDN。只填写根地址。\n" +
                        "2. 在 Bundle 配置面板勾选要忽略的来源，选择纹理后应用到列表，再点保存配置。首包需原始 webgl.data 或处理清单。\n" +
                        "3. 调试模式仅生成 ASTC 和 PNG。正式发布请改用全量模式并重新构建。\n" +
                        "4. 将本次 TextureReleases 版本目录原样上传到 CDN。自管包需同步切换 URL、CRC 和缓存版本。\n" +
                        "5. 独立处理时，TextureBuilds 目录保存本轮配置和首包副本。游戏上线前请重新构建并核对版本。", MessageType.None);
                DrawReport();
            }
            EditorGUILayout.EndScrollView();
        }

        private void DrawSettings(SerializedProperty options)
        {
            EditorGUILayout.LabelField("基本设置", EditorStyles.boldLabel);
            var enabled = options.FindPropertyRelative(nameof(RemoteTextureOptions.enabled));
            enabled.boolValue = EditorGUILayout.ToggleLeft("启用远程纹理压缩", enabled.boolValue);
            var bundles = RemoteTextureSettings.Options.bundles ?? Array.Empty<TextureReleaseBundle>();
            var first = options.FindPropertyRelative(nameof(RemoteTextureOptions.optimizeFirstPackage));
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Bundle 资源配置", GUILayout.Width(135));
                if (GUILayout.Button("打开 Bundle 配置面板", GUILayout.Width(184)))
                    EditorApplication.delayCall += TextureBundleSelectionWindow.Open;
                int count = bundles.Count(b => b != null && !b.ignored);
                GUILayout.Label((first.boolValue ? "首包参与" : "首包忽略") + $" · 远程包 {count}/{bundles.Length}");
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("自定义目录", EditorStyles.boldLabel);
            var input = options.FindPropertyRelative(nameof(RemoteTextureOptions.bundleRoot));
            DirectoryField(input, "Bundle 根目录", "可选，扫描从此目录开始");
            DirectoryField(options.FindPropertyRelative(nameof(RemoteTextureOptions.outputDirectory)), "资源输出目录", "可选，默认使用游戏构建目录");
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("功能选项", EditorStyles.boldLabel);
            var preview = options.FindPropertyRelative(nameof(RemoteTextureOptions.astcAndPngOnly));
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Toggle(preview.boolValue, "调试模式（ASTC、PNG）", EditorStyles.radioButton))
                    preview.boolValue = true;
                if (GUILayout.Toggle(!preview.boolValue, "全量模式（ASTC、DXT5、ETC2、PNG）", EditorStyles.radioButton))
                    preview.boolValue = false;
            }
            var force = options.FindPropertyRelative(nameof(RemoteTextureOptions.forceRebuild));
            force.boolValue = EditorGUILayout.ToggleLeft("Force · 强制重新生成（默认使用增量缓存）", force.boolValue);
            EditorGUILayout.Space();
            showAdvanced = EditorGUILayout.Foldout(showAdvanced, "高级设置", true);
            if (showAdvanced) DrawAdvanced(options);
        }

        private static void DrawAdvanced(SerializedProperty options)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                var cdn = options.FindPropertyRelative(nameof(RemoteTextureOptions.cdnRoot));
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.PropertyField(cdn, new GUIContent("纹理 CDN 根地址", "留空时沿用当前游戏资源 CDN。"));
                    using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(cdn.stringValue)))
                        if (GUILayout.Button("沿用游戏 CDN", GUILayout.Width(105))) cdn.stringValue = "";
                }
                string url = string.IsNullOrWhiteSpace(cdn.stringValue) ? RemoteTextureSettings.GameCdn : cdn.stringValue;
                EditorGUILayout.HelpBox(string.IsNullOrWhiteSpace(url) ? "请设置游戏资源 CDN，或填写独立地址。" :
                    (string.IsNullOrWhiteSpace(cdn.stringValue) ? "沿用游戏 CDN：" : "使用独立地址：") + url, MessageType.None);
                var keep = options.FindPropertyRelative(nameof(RemoteTextureOptions.preserveFolders));
                keep.boolValue = EditorGUILayout.ToggleLeft(new GUIContent("保留 Bundle 相对目录",
                    "例如 Bundles/characters/cat。请确认加载器使用清单中的相对路径。"), keep.boolValue);
                if (keep.boolValue && string.IsNullOrWhiteSpace(options.FindPropertyRelative(nameof(RemoteTextureOptions.bundleRoot)).stringValue))
                    EditorGUILayout.HelpBox("请先指定 Bundle 根目录。", MessageType.Warning);
#if UNITY_ADDRESSABLES
                var startup = options.FindPropertyRelative(nameof(RemoteTextureOptions.includeAddressablesStartup));
                startup.boolValue = EditorGUILayout.ToggleLeft(new GUIContent("将 Addressables 启动配置发布到 CDN",
                    "将 settings.json 和它引用的本地 catalog 复制到本次纹理版本目录。"), startup.boolValue);
                if (startup.boolValue)
                    EditorGUILayout.HelpBox("请先构建 Addressables 内容，并至少为一个远程 AssetBundle 填写 Addressables URL。", MessageType.Info);
#endif
            }
        }

        private static void DirectoryField(SerializedProperty field, string title, string empty)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(title, GUILayout.Width(130));
                string path = field.stringValue;
                if (string.IsNullOrEmpty(path)) GUILayout.Label(empty, EditorStyles.miniLabel);
                else EditorGUILayout.SelectableLabel(path, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
                if (GUILayout.Button("选择", GUILayout.Width(48)))
                {
                    string folder = EditorUtility.OpenFolderPanel(title, path, "");
                    if (!string.IsNullOrEmpty(folder)) field.stringValue = folder;
                }
                using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(path)))
                {
                    if (GUILayout.Button("打开", GUILayout.Width(48))) EditorUtility.RevealInFinder(path);
                    if (GUILayout.Button("清除", GUILayout.Width(48))) field.stringValue = "";
                }
            }
        }

        private void DrawReport()
        {
            var report = TextureProcessReport.Last;
            if (!string.IsNullOrEmpty(report.failure)) EditorGUILayout.HelpBox(report.failure, MessageType.Error);
            if (string.IsNullOrEmpty(report.directory)) return;
            showReport = EditorGUILayout.Foldout(showReport, "最近一次处理结果", true);
            if (!showReport) return;
            EditorGUILayout.HelpBox(report.Summary(), MessageType.None);
            using (new EditorGUI.DisabledScope(!report.HasRelease))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("查看详细报告"))
                {
                    reportText = report.DiagnosticText();
                    lastVersion = report.completed;
                }
                if (GUILayout.Button("打开资源目录")) EditorUtility.RevealInFinder(report.directory);
            }
            if (lastVersion == report.completed && !string.IsNullOrEmpty(reportText))
            {
                detailsScroll = EditorGUILayout.BeginScrollView(detailsScroll, GUILayout.Height(160));
                EditorGUILayout.TextArea(reportText, EditorStyles.wordWrappedLabel);
                EditorGUILayout.EndScrollView();
                if (GUILayout.Button("收起详情")) reportText = null;
            }
        }
    }
}
