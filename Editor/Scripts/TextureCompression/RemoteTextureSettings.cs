using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;

[assembly: InternalsVisibleTo("MiQGame.TextureCompression.Tests")]

namespace miqgame.editor
{
    [Serializable]
    internal sealed class TextureReleaseBundle
    {
        public string path;
        public bool ignored;
        [Tooltip("可选。填写 Addressables catalog 中该远程 AssetBundle 的完整原始 URL。")]
        public string addressablesUrl;
        [Tooltip("原 catalog 的 Bundle Hash。原 URL 不含版本 Hash 且未启用 CRC 时填写。")]
        public string addressablesHash;
        public string[] excludedTextureNames = Array.Empty<string>();
    }

    [Serializable]
    internal sealed class RemoteTextureOptions
    {
        public bool enabled;
        public string cdnRoot;
        public bool optimizeFirstPackage;
        public bool astcAndPngOnly;
        public bool includeAddressablesStartup;
        public string[] excludedFirstPackageTextures = Array.Empty<string>();
        public TextureReleaseBundle[] bundles = Array.Empty<TextureReleaseBundle>();

        public bool forceRebuild;
        public string bundleRoot;
        public string outputDirectory;
        public bool preserveFolders;

        internal string RelativeRoot
        {
            get
            {
                if (!preserveFolders) return null;
                if (string.IsNullOrWhiteSpace(bundleRoot))
                    throw new InvalidOperationException("保留相对目录时请指定 Bundle 根目录。");
                return bundleRoot;
            }
        }

        internal string ReleaseRoot(string buildRoot)
        {
            string path = string.IsNullOrWhiteSpace(outputDirectory) ? buildRoot : Util.ResolveBuildPath(outputDirectory);
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("请在构建配置中指定导出目录，或选择资源输出目录。");
            return Path.GetFullPath(path);
        }

        internal string ResolveCdn(string gameCdn)
        {
            return string.IsNullOrWhiteSpace(cdnRoot) ? gameCdn : cdnRoot;
        }

        internal RemoteTextureOptions ForPlayerBuild(string gameCdn = null)
        {
            var copy = (RemoteTextureOptions)MemberwiseClone();
            copy.cdnRoot = ResolveCdn(gameCdn);
#if !UNITY_ADDRESSABLES
            copy.includeAddressablesStartup = false;
#endif
            return copy;
        }

        internal TextureCompressionSettings CreateCompressionSettings()
        {
            return new TextureCompressionSettings
            {
                AstcAndPngOnly = astcAndPngOnly,
                ForceRebuild = forceRebuild,
                CacheDirectory = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "MiQGame", "EncodedTextures")
            };
        }
    }

    internal sealed class RemoteTextureSettings : ScriptableObject
    {
        [SerializeField] private RemoteTextureOptions options = new RemoteTextureOptions();
        private static RemoteTextureSettings settings;

        internal const string AssetPath = "Assets/QG-WASM-SDK-V2/Editor/MiQGameRemoteTextures.asset";
        private static string LegacyPath => Path.Combine(
            Path.GetDirectoryName(Application.dataPath), "ProjectSettings", "MiQGameRemoteTextures.json");

        internal static RemoteTextureOptions Options => Current.options;

        internal static RemoteTextureSettings Current
        {
            get
            {
                if (settings == null)
                    settings = Load(AssetPath, LegacyPath);
                return settings;
            }
        }

        // The build UI, bundle scanner and CDN validator share this editor-only asset.
        // An untouched project does not need an asset until a setting is changed.
        internal static RemoteTextureSettings Load(string assetPath, string legacyPath)
        {
            var asset = AssetDatabase.LoadAssetAtPath<RemoteTextureSettings>(assetPath);
            if (asset != null)
                return asset;
            if (File.Exists(assetPath))
                throw new InvalidDataException("无法读取现有远程纹理配置。" + assetPath);

            var created = CreateInstance<RemoteTextureSettings>();
            try
            {
                // HideAndDontSave would also make the first checkbox read-only.
                created.hideFlags = HideFlags.DontSave;
                if (File.Exists(legacyPath))
                {
                    JsonUtility.FromJsonOverwrite(File.ReadAllText(legacyPath), created);
                    created.CreateAsset(assetPath);
                }
                else
                {
                    // Only a new project starts with the Player selected. Existing opt-outs survive.
                    created.options.optimizeFirstPackage = true;
                }
                return created;
            }
            catch
            {
                if (!AssetDatabase.Contains(created))
                    DestroyImmediate(created);
                throw;
            }
        }

        private void CreateAsset(string path)
        {
            if (File.Exists(path))
                throw new IOException("远程纹理配置已存在，无法覆盖。" + path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            hideFlags = HideFlags.None;
            AssetDatabase.CreateAsset(this, path);
            if (!AssetDatabase.Contains(this))
                throw new IOException("无法保存远程纹理配置。" + path);
        }

        private void Save()
        {
            if (!AssetDatabase.Contains(this))
            {
                CreateAsset(AssetPath);
                return;
            }
            EditorUtility.SetDirty(this);
#if UNITY_2020_3_OR_NEWER
            AssetDatabase.SaveAssetIfDirty(this);
#endif
        }

        internal void SaveScope(TextureScope draft, string expected)
        {
            var previous = TextureScope.Snapshot(options);
            if (JsonUtility.ToJson(previous) != expected)
                throw new InvalidOperationException("配置已在其他位置更改，请取消并重新打开面板。");
            var updated = JsonUtility.FromJson<TextureScope>(JsonUtility.ToJson(draft));
            Undo.RecordObject(this, "保存纹理处理范围");
            updated.ApplyTo(options);
            try { Save(); }
            catch
            {
                previous.ApplyTo(options);
                throw;
            }
        }

        // Unity draws an editable size field for array PropertyFields. Keep the count in the label.
        private static bool DrawListHeader(SerializedProperty list, string label, string addLabel)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                list.isExpanded = EditorGUILayout.Foldout(list.isExpanded, $"{label}（{list.arraySize}）", true);
                return GUILayout.Button(addLabel, EditorStyles.miniButton, GUILayout.ExpandWidth(false));
            }
        }

        // Growing a serialized array can copy its last element, including nested exclusions.
        internal static void AppendExclusion(SerializedProperty names)
        {
            int index = names.arraySize++;
            names.GetArrayElementAtIndex(index).stringValue = string.Empty;
            names.isExpanded = true;
        }

        internal static void AppendBundle(SerializedProperty bundles)
        {
            int index = bundles.arraySize++;
            var item = bundles.GetArrayElementAtIndex(index);
            item.FindPropertyRelative(nameof(TextureReleaseBundle.path)).stringValue = string.Empty;
            item.FindPropertyRelative(nameof(TextureReleaseBundle.ignored)).boolValue = false;
            item.FindPropertyRelative(nameof(TextureReleaseBundle.addressablesUrl)).stringValue = string.Empty;
            item.FindPropertyRelative(nameof(TextureReleaseBundle.addressablesHash)).stringValue = string.Empty;
            item.FindPropertyRelative(nameof(TextureReleaseBundle.excludedTextureNames)).ClearArray();
            item.isExpanded = true;
            bundles.isExpanded = true;
        }

        internal static void DrawExclusions(SerializedProperty names, string label)
        {
            bool add = DrawListHeader(names, label, "+ 添加排除纹理");
            int remove = -1;
            if (names.isExpanded && names.arraySize > 0)
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    EditorGUILayout.LabelField("填写纹理对象名，区分大小写。", EditorStyles.miniLabel);
                    for (int i = 0; i < names.arraySize; i++)
                    {
                        using (new EditorGUILayout.HorizontalScope())
                        {
                            EditorGUILayout.PropertyField(names.GetArrayElementAtIndex(i), GUIContent.none);
                            if (GUILayout.Button("删除", EditorStyles.miniButton, GUILayout.Width(50)))
                                remove = i;
                        }
                    }
                }
            }
            if (add || remove >= 0)
            {
                GUI.FocusControl(null);
                if (add)
                    AppendExclusion(names);
                else
                    names.DeleteArrayElementAtIndex(remove);
            }
        }

        private const string ContextKey = "MiQGame.TextureTool.";
        internal static string GameCdn => SessionState.GetString(ContextKey + "CDN", "");
        internal static string EffectiveCdn
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Options.cdnRoot) && string.IsNullOrWhiteSpace(GameCdn))
                    ReadBuildContext();
                return Options.ResolveCdn(GameCdn);
            }
        }
        internal static string BuildRoot
        {
            get
            {
                string path = SessionState.GetString(ContextKey + "Build", "");
                return string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(Util.ResolveBuildPath(path));
            }
        }

        // The active profile supplies the default, never persist it as a project-wide override.
        internal static void SetBuildContext(string cdn, string path)
        {
            if (GameCdn != (cdn ?? "")) SessionState.SetString(ContextKey + "CDN", cdn ?? "");
            if (SessionState.GetString(ContextKey + "Build", "") != (path ?? ""))
                SessionState.SetString(ContextKey + "Build", path ?? "");
        }

        internal static void ReadBuildContext()
        {
#if TUANJIE_1_5_OR_NEWER
            if (UseProfile(Selection.activeObject as UnityEditor.Build.Profile.BuildProfile)) return;
            var profiles = EditorBuildSettings.buildProfiles;
            if (profiles != null)
                foreach (var profile in profiles)
                    if (profile.enabled && UseProfile(AssetDatabase.LoadAssetAtPath<UnityEditor.Build.Profile.BuildProfile>(profile.path)))
                        return;
#endif
            var config = AssetDatabase.LoadAssetAtPath<EditorScriptObject>(Path.GetDirectoryName(AssetPath).Replace('\\', '/') + "/MiniGameConfig.asset");
            if (config?.ProjectConf != null)
                SetBuildContext(config.ProjectConf.CDN, config.ProjectConf.DST);
        }

#if TUANJIE_1_5_OR_NEWER
        private static bool UseProfile(UnityEditor.Build.Profile.BuildProfile profile)
        {
            if (profile == null || !(profile.miniGameSettings is MiQGameSettings settings) || settings.ProjectConf == null)
                return false;
            SetBuildContext(settings.ProjectConf.CDN, profile.buildPath);
            return true;
        }
#endif

        internal static void Draw(ref bool expanded, string cdn, string buildPath)
        {
            SetBuildContext(cdn, buildPath);
            expanded = EditorGUILayout.Foldout(expanded, "远程纹理压缩", true);
            if (!expanded) return;
            using (new EditorGUILayout.VerticalScope("frameBox"))
            {
                using (var serialized = new SerializedObject(Current))
                {
                    EditorGUILayout.PropertyField(serialized.FindProperty("options.enabled"), new GUIContent("启用远程纹理压缩"));
                    if (serialized.ApplyModifiedProperties()) Current.Save();
                }
                if (Options.enabled)
                {
                    int n = Options.bundles?.Count(b => b != null && !b.ignored) ?? 0;
                    EditorGUILayout.LabelField((Options.optimizeFirstPackage ? "首包已开启" : "首包未开启")
                        + $"    远程包 {n} 个    " + (Options.astcAndPngOnly ? "调试模式" : "全量模式"));
                }
                if (GUILayout.Button("打开压缩纹理工具"))
                {
                    TextureToolWindow.ShowTool();
                }
            }
        }

        internal static void Edit(Action<SerializedProperty> draw)
        {
            var current = Current;
            using (var serialized = new SerializedObject(current))
            {
                draw(serialized.FindProperty(nameof(options)));
                if (serialized.ApplyModifiedProperties()) current.Save();
            }
        }
    }
}
