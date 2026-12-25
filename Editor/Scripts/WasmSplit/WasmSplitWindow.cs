using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor.WasmSplit
{
    public sealed class WasmSplitWindow : EditorWindow
    {
        const string PrefLastDir = "miqgame.wasmsplit.lastDir";
        const string PrefDeveloperVersion = "miqgame.wasmsplit.developerVersion";
        const float LabelWidth = 108f;
        const float ButtonHeight = 30f;
        static readonly Color Accent = new Color(0.20f, 0.54f, 0.92f);
        static readonly Color Success = new Color(0.22f, 0.65f, 0.39f);
        static readonly Color Error = new Color(0.88f, 0.34f, 0.32f);

        enum Page { UploadStart, UploadForm, Task }

        WasmSplitFlow flow;
        WasmSplitQrWindow qrWindow;
        Vector2 formScroll, versionScroll, baseVersionScroll, taskScroll;
        GUIStyle titleStyle, sectionStyle, bodyStyle, mutedStyle, metricStyle, buttonStyle, primaryStyle, cellStyle;
        bool stylesAreDark;
        string rpkPath = string.Empty, packageName = string.Empty, developerVersion = string.Empty;
        string packageSummary = string.Empty, manifestNotice = string.Empty;
        bool packageIsLarge, connectOnNextUpdate;
        bool showTaskDetails = true, showVersionDetails;
        WasmSplitHistoryVersion incrementalBaseVersion;
        string incrementalPackageName;
        bool requireIncrementalBase, showBaseVersionPicker, historyRefreshPending;
        Page page;
        [SerializeField] string buildOutputRpkPath;
        [SerializeField] string buildOutputSha256;
        [SerializeField] bool hasBuildSigningContext;
        [SerializeField] bool buildIsDebug;
        [SerializeField] string buildSigningDirectory;
        string pendingBuildRpkPath;
        string pendingBuildSha256;
        bool pendingBuildIsDebug;
        string pendingBuildSigningDirectory;
        string releaseSigningJobId, releaseSigningDirectory;
        bool UsesBuildOutput => !string.IsNullOrEmpty(buildOutputRpkPath);

        public static void OpenForBuild(string rpkPath, bool isDebugBuild, string signingDirectory)
        {
            if (!isDebugBuild)
            {
                Debug.LogError("WASM 分包仅支持 debug RPK；请先完成 debug 分包，再在版本详情中生成 release RPK。");
                return;
            }
            if (!WasmSplitRpkReader.TryValidatePackage(rpkPath, out _, out var error))
            {
                Debug.LogError("无法打开本次构建的 WASM 分包：" + error);
                return;
            }
            // 在构建完成回调处记录内容，即使窗口正忙而推迟展示，也不重新绑定到后来覆盖的文件。
            if (!WasmSplitRpkReader.TryComputePackageSha256(rpkPath, out var fingerprint, out error))
            {
                Debug.LogError("无法打开本次构建的 WASM 分包：" + error);
                return;
            }
            var window = GetOrShowWindow();
            string path = Path.GetFullPath(rpkPath);
            if (window.flow.IsForegroundBusy)
            {
                window.pendingBuildRpkPath = path;
                window.pendingBuildSha256 = fingerprint;
                window.pendingBuildIsDebug = isDebugBuild;
                window.pendingBuildSigningDirectory = signingDirectory;
                window.ShowNotification(new GUIContent("RPK 已生成，当前操作完成后进入本次分包。"));
            }
            else window.UseBuildOutput(path, isDebugBuild, signingDirectory, fingerprint);
        }

        static WasmSplitWindow GetOrShowWindow()
        {
            var window = GetWindow<WasmSplitWindow>("小米 WASM 分包");
            window.minSize = new Vector2(1000f, 560f);
            if (window.position.width < 1000f || window.position.height > 720f)
            {
                var center = window.position.center;
                window.position = new Rect(Mathf.Max(20f, center.x - 600f), Mathf.Max(40f, center.y - 320f), 1200f, 640f);
            }
            window.Show();
            return window;
        }

        void OnEnable()
        {
            minSize = new Vector2(1000f, 560f);
            flow = new WasmSplitFlow(Repaint);
            developerVersion = LoadPref(PrefDeveloperVersion, string.Empty);
            page = Page.UploadStart;
            showTaskDetails = true;
            connectOnNextUpdate = true;
            if (UsesBuildOutput) BeginUploadForm();
            EditorApplication.update += OnEditorUpdate;
        }

        void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            if (qrWindow != null) qrWindow.Close();
            if (flow == null) return;
            SaveFormPrefs();
            flow.Dispose();
            flow = null;
            ClearReleaseSigningSelection();
        }

        void OnEditorUpdate()
        {
            if (flow == null) return;
            if (!string.IsNullOrEmpty(pendingBuildRpkPath) && !flow.IsForegroundBusy)
            {
                string path = pendingBuildRpkPath;
                pendingBuildRpkPath = null;
                UseBuildOutput(path, pendingBuildIsDebug, pendingBuildSigningDirectory, pendingBuildSha256);
                pendingBuildSha256 = null;
                pendingBuildSigningDirectory = null;
            }
            if (connectOnNextUpdate && !NeedsInsecureHttpAllowed(WasmSplitApiClient.ServiceBaseUrl))
            {
                connectOnNextUpdate = false;
                flow.Connect();
            }
            flow.Update();
            if (page == Page.UploadForm && historyRefreshPending && flow.IsConnected && !flow.IsForegroundBusy &&
                WasmSplitRpkReader.IsIdentifier(packageName))
            {
                // 只消费进入页面/展开列表时排队的一次刷新；失败或取消后不逐帧重试。
                historyRefreshPending = false;
                flow.LoadSplitHistory();
            }
            if (qrWindow != null) qrWindow.Repaint();
        }

        void OnGUI()
        {
            if (flow == null) return;
            EnsureStyles();
            bool busy = flow.IsForegroundBusy;
            DrawHeader(new Rect(16f, 12f, position.width - 32f, 38f), busy);
            float contentHeight = Mathf.Max(200f, position.height - 104f);
            var taskRect = new Rect(16f, 62f, 300f, contentHeight);
            var workRect = new Rect(332f, 62f, position.width - 348f, contentHeight);
            DrawTaskPanel(taskRect, busy);
            DrawWorkspace(workRect, busy);
            DrawStatusBar(new Rect(16f, position.height - 32f, position.width - 32f, 24f), busy);
        }

        void DrawHeader(Rect rect, bool busy)
        {
            GUILayout.BeginArea(rect);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("WASM 分包", titleStyle, GUILayout.Width(130f), GUILayout.Height(32f));
                GUILayout.FlexibleSpace();
                Color previous = GUI.contentColor;
                GUI.contentColor = flow.IsConnected ? Success : flow.StatusIsError ? Error : MutedColor;
                GUILayout.Label(flow.IsConnected ? "● 服务已连接" : flow.IsForegroundBusy ? "● 正在连接" : "● 服务未连接",
                    bodyStyle, GUILayout.Height(30f));
                GUI.contentColor = previous;
                if (GUILayout.Button("连接详情", buttonStyle, GUILayout.Width(88f), GUILayout.Height(30f)))
                    PopupWindow.Show(new Rect(position.width - 244f, 46f, 0f, 0f), new ConnectionPopup(this));
                GUILayout.Space(8f);
                using (new EditorGUI.DisabledScope(busy || !UsesBuildOutput))
                    if (GUILayout.Button("新建上传任务", buttonStyle, GUILayout.Width(100f), GUILayout.Height(30f))) BeginNewUpload();
            }
            GUILayout.EndArea();
        }

        void DrawTaskPanel(Rect rect, bool busy)
        {
            DrawPanel(rect);
            Rect area = Inset(rect, 16f);
            GUI.Label(new Rect(area.x, area.y, 180f, 24f), "当前任务", sectionStyle);
            var job = flow.Job;
            if (job == null)
            {
                GUILayout.BeginArea(new Rect(area.x, area.y + 36f, area.width, area.height - 36f));
                bool uploading = page == Page.UploadStart || page == Page.UploadForm;
                GUILayout.Label(uploading ? "新建上传任务" : page == Page.Task ?
                    busy ? "正在读取任务" : "任务暂不可用" : "尚未选择任务", sectionStyle);
                GUILayout.Space(8f);
                GUILayout.Label(uploading ? UsesBuildOutput ? "本次 RPK 已生成，请确认上传信息。" : "请在 BuildProfile 勾选进行WASM分包并构建。" :
                    page == Page.Task ? "请查看下方状态，或从服务端历史版本重新打开任务。" : "请通过 BuildProfile 构建后继续。", bodyStyle);
                GUILayout.Space(20f);
                DrawGuide("1", "上传游戏包", "使用 BuildProfile 本次构建的 RPK");
                DrawGuide("2", "真机采集", "运行采集包并覆盖主要场景");
                DrawGuide("3", "分包与下载", "提交分包后获取发布 RPK");
                GUILayout.EndArea();
                return;
            }

            // 固定摘要行高，展开详情也能放进最小窗口，不产生左侧滚动条。
            GUI.Label(new Rect(area.x, area.y + 34f, area.width, 22f), new GUIContent(job.PackageName ?? "—", job.PackageName), sectionStyle);
            DrawStatusTag(new Rect(area.x, area.y + 60f, area.width, 26f), job.Status, job.Disabled);
            GUI.Label(new Rect(area.x, area.y + 94f, 76f, 20f), "开发版本", mutedStyle);
            GUI.Label(new Rect(area.x + 76f, area.y + 94f, area.width - 76f, 20f),
                new GUIContent(string.IsNullOrEmpty(job.DeveloperVersion) ? "—" : job.DeveloperVersion, job.DeveloperVersion), cellStyle);
            GUI.Label(new Rect(area.x, area.y + 118f, 76f, 20f), "最近采集", mutedStyle);
            GUI.Label(new Rect(area.x + 76f, area.y + 118f, area.width - 76f, 20f),
                string.IsNullOrEmpty(job.LastCollectTime) ? "—" : FormatTime(job.LastCollectTime), cellStyle);
            EditorGUI.DrawRect(new Rect(area.x, area.y + 148f, area.width, 1f), new Color(0.5f, 0.5f, 0.5f, 0.18f));
            float column = area.width / 2f;
            DrawMetric(new Rect(area.x, area.y + 158f, column, 44f), "原始函数总数", job.TotalFuncNum ?? job.Stats?.TotalFuncNum);
            bool noSplitPackage = string.IsNullOrEmpty(job.SplitGamePath) && job.Status != WasmSplitJobStatus.SplitSucceeded;
            DrawMetric(new Rect(area.x + column, area.y + 158f, column, 44f), "已生成首包函数", job.MainPkgFuncNum ?? job.Stats?.MainPkgFuncNum,
                noSplitPackage ? job.IsFailed ? "未生成" : job.Status == WasmSplitJobStatus.Splitting ? "生成中" : "待分包" : null,
                "分包完成后保留在主包中的函数数。采集阶段尚无分包产物，请查看已采集函数了解采集画像。");
            DrawMetric(new Rect(area.x, area.y + 210f, column, 44f), "已采集函数", flow.CollectedFunctionCount,
                tooltip: "服务端返回的采集画像覆盖函数数。增量场景是否已合并继承基线，以服务端的统计口径为准。");
            DrawMetric(new Rect(area.x + column, area.y + 210f, column, 44f), "新增采集函数", job.NewFuncNum ?? job.Stats?.NewFuncNum,
                tooltip: "服务端 newFuncNum，表示相对历史画像新增的覆盖。实时更新与回填时机由服务端提供，前端不根据两个总数相减推算。");
            DrawMetric(new Rect(area.x, area.y + 262f, column, 44f), "已上报 miss", job.MissFuncNum ?? job.Stats?.MissFuncNum,
                tooltip: "服务端返回的任务级 miss 统计。已合并旧版本的数据可能仍保留在该字段中，不代表当前所选版本仍有同样数量的未合并 miss。");
            DrawMetric(new Rect(area.x + column, area.y + 262f, column, 44f), "继承覆盖函数", job.HistoryFuncNum ?? job.Stats?.HistoryFuncNum,
                tooltip: "服务端 historyFuncNum。应以历史函数映射到当前构建后的覆盖为准，不能直接使用旧构建的首包总数代替。");
            GUI.Label(new Rect(area.x, area.y + 312f, area.width - 26f, 22f), "统计来自服务端", mutedStyle);
            HelpIcon(new Rect(area.xMax - 18f, area.y + 312f, 18f, 22f),
                "首包函数是分包产物的结果，采集阶段显示待分包。其余显示任务级原始统计；新增采集与继承覆盖由服务端回填，前端不推算。已上报 miss 不代表当前所选版本尚未合并的数量，前端不会在合并后自行清零。— 表示未提供，0 表示服务端返回零。");
            EditorGUI.DrawRect(new Rect(area.x, area.y + 338f, area.width, 1f), new Color(0.5f, 0.5f, 0.5f, 0.18f));
            showTaskDetails = EditorGUI.Foldout(new Rect(area.x, area.y + 346f, area.width, 20f), showTaskDetails, "任务详情", true);
            if (showTaskDetails)
            {
                GUI.Label(new Rect(area.x, area.y + 372f, 24f, 22f), "ID", mutedStyle);
                EditorGUI.SelectableLabel(new Rect(area.x + 28f, area.y + 372f, area.width - 80f, 22f), job.SplitJobId, cellStyle);
                if (GUI.Button(new Rect(area.xMax - 46f, area.y + 372f, 46f, 22f), "复制", buttonStyle))
                    EditorGUIUtility.systemCopyBuffer = job.SplitJobId;
                GUI.Label(new Rect(area.x, area.y + 400f, area.width, 18f), new GUIContent(job.Status, job.Status), mutedStyle);
            }
        }

        void DrawWorkspace(Rect rect, bool busy)
        {
            DrawPanel(rect);
            GUILayout.BeginArea(Inset(rect, 20f));
            if (page == Page.UploadForm)
            {
                formScroll = EditorGUILayout.BeginScrollView(formScroll);
                DrawUploadForm(busy);
                EditorGUILayout.EndScrollView();
            }
            else if (page == Page.UploadStart)
            {
                DrawHome();
            }
            else if (flow.Job != null)
            {
                var job = flow.Job;
                bool showStage = job.Status != WasmSplitJobStatus.SplitSucceeded || flow.IsAwaitingSplitStatus || flow.IsAwaitingRetryStatus;
                // 采集包生成失败时，不展示版本操作或首次分包入口。
                bool showVersions = job.Status != WasmSplitJobStatus.GenerateFailed;
                bool hasVersions = flow.Versions != null && flow.Versions.Count > 0;
                bool scrollTask = hasVersions && showVersions && (showStage || showVersionDetails);
                if (scrollTask) taskScroll = EditorGUILayout.BeginScrollView(taskScroll);
                if (showStage) DrawStage(job, busy);
                if (showVersions && (!showStage || hasVersions))
                    DrawVersions(rect.height - 40f - (showStage ? 124f : 0f), busy);
                else if (showVersions)
                {
                    GUILayout.Space(24f);
                    DrawSeparator();
                    GUILayout.Space(18f);
                    GUILayout.Label("分包版本", sectionStyle);
                    GUILayout.Space(12f);
                    GUILayout.Label(flow.IsLoadingVersions ? "正在读取当前任务的分包版本…" :
                        flow.Versions == null ? "暂未取得当前任务的分包版本。" : "当前任务暂无分包版本。", mutedStyle);
                }
                if (scrollTask) EditorGUILayout.EndScrollView();
            }
            else
            {
                GUILayout.Label(busy ? "正在读取任务…" : "任务信息暂不可用", sectionStyle);
                GUILayout.Space(12f);
                GUILayout.Label("返回上传确认页，可查看本次构建包名对应的服务端成功版本。", bodyStyle);
                using (new EditorGUI.DisabledScope(busy))
                    if (GUILayout.Button("返回主页", buttonStyle, GUILayout.Width(88f), GUILayout.Height(26f))) ReturnToHome();
            }
            GUILayout.EndArea();
        }

        void OpenServerVersion(WasmSplitHistoryVersion version)
        {
            string jobId = version.SplitJobId;
            string versionId = version.SplitGameVersionId;
            if (qrWindow != null) qrWindow.Close();
            ClearIncrementalBase();
            page = Page.Task;
            showTaskDetails = true;
            showVersionDetails = false;
            versionScroll = Vector2.zero;
            taskScroll = Vector2.zero;
            flow.OpenJob(jobId, versionId);
        }

        void DrawUploadForm(bool busy)
        {
            bool incremental = requireIncrementalBase || incrementalBaseVersion != null;
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(incremental ? "增量分包" : "上传 RPK", sectionStyle);
                HelpIcon(incremental ? "使用 BuildProfile 本次构建的 RPK，以所选 READY 版本的采集快照为增量基准。" :
                    "使用 BuildProfile 本次构建的 RPK；确认信息后原样上传并继续采集与分包。");
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(busy))
                    if (GUILayout.Button("返回主页", buttonStyle, GUILayout.Width(88f), GUILayout.Height(26f))) ReturnToHome();
            }
            GUILayout.Space(10f);
            GUILayout.Label(incremental ? "确认同一游戏的新构建信息后再上传。" : "确认文件和包内信息，点击上传后才会创建任务。", mutedStyle);
            GUILayout.Space(24f);
            using (new EditorGUI.DisabledScope(busy))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label("游戏包", bodyStyle, GUILayout.Width(LabelWidth), GUILayout.Height(26f));
                    EditorGUILayout.SelectableLabel(rpkPath, cellStyle, GUILayout.Height(26f));
                }
                GUILayout.Space(8f);
                GUILayout.Label("使用 BuildProfile 本次构建产物", mutedStyle);
                if (!string.IsNullOrEmpty(packageSummary)) GUILayout.Label(packageSummary, mutedStyle);
                if (!string.IsNullOrEmpty(manifestNotice)) GUILayout.Label(manifestNotice, mutedStyle);
                GUILayout.Space(8f);
                GUILayout.Label("构建类型：" + (hasBuildSigningContext ? buildIsDebug ? "debug" : "release" : "请重新构建以读取"), mutedStyle);
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label("本次签名目录", bodyStyle, GUILayout.Width(LabelWidth), GUILayout.Height(26f));
                    string signingPath = "请重新构建以读取";
                    if (hasBuildSigningContext)
                        signingPath = WasmSplitSigningMaterial.TryGetDirectory(buildSigningDirectory, buildIsDebug,
                            out var directory, out var signingError) ? directory : signingError;
                    EditorGUILayout.SelectableLabel(signingPath, cellStyle, GUILayout.Height(26f));
                }
                GUILayout.Label("debug 签名取不到时警告并继续；release RPK 在分包版本详情中生成。", mutedStyle);
                GUILayout.Label("配置了 debug 签名时，私钥和证书将通过 HTTPS 上传至小米分包服务，并按游戏保存，用于采集包签名。", mutedStyle);
                GUILayout.Space(22f);
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(new GUIContent("项目 ID", "来自当前 Unity 工程，上传时作为 gameId 用于服务端数据隔离。"),
                        bodyStyle, GUILayout.Width(LabelWidth), GUILayout.Height(26f));
                    EditorGUILayout.SelectableLabel(WasmSplitFlow.ProjectGameId ?? "无法读取工程 ID", cellStyle, GUILayout.Height(26f));
                }
                GUILayout.Space(14f);
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(new GUIContent("游戏包名", "只读预览 manifest.package；实际身份由服务端解析。"), bodyStyle,
                        GUILayout.Width(LabelWidth), GUILayout.Height(26f));
                    EditorGUILayout.SelectableLabel(string.IsNullOrEmpty(packageName) ? "上传后由服务端解析" : packageName,
                        cellStyle, GUILayout.Height(26f));
                }
                GUILayout.Space(14f);
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(new GUIContent("开发版本（选填）", "接口字段 developerVersion，用于标记本次构建。"), bodyStyle,
                        GUILayout.Width(LabelWidth), GUILayout.Height(26f));
                    developerVersion = EditorGUILayout.TextField(developerVersion, GUILayout.Height(26f));
                }
            }
            GUILayout.Space(18f);
            DrawIncrementalBasePicker(busy);
            if (!string.IsNullOrEmpty(flow.UploadBaseError))
            {
                GUILayout.Space(12f);
                EditorGUILayout.HelpBox(flow.UploadBaseError, MessageType.Error);
            }
            if (packageIsLarge)
            {
                GUILayout.Space(14f);
                EditorGUILayout.HelpBox("该文件超过 256 MiB，上传需要较多可用内存。", MessageType.Warning);
            }
            GUILayout.Space(24f);
            string inputError;
            bool valid = IsUploadInputValid(out inputError);
            using (new EditorGUI.DisabledScope(busy || !flow.IsConnected || !valid))
                if (PrimaryButton(incremental ? "上传并创建增量任务" : "上传并创建任务", 180f)) SubmitUpload();
            if (!valid && !string.IsNullOrEmpty(rpkPath))
            {
                GUILayout.Space(10f);
                GUILayout.Label(inputError, mutedStyle);
            }
        }

        void SubmitUpload()
        {
            SaveFormPrefs();
            if (qrWindow != null) qrWindow.Close();
            string uploadedPath = buildOutputRpkPath;
            flow.CreateJob(developerVersion, uploadedPath, incrementalBaseVersion?.SplitGameVersionId, success =>
            {
                if (!success) return;
                ClearIncrementalBase();
                page = Page.Task;
                Repaint();
            }, isDebugBuild: buildIsDebug, signingDirectory: buildSigningDirectory, expectedPackageSha256: buildOutputSha256);
        }

        void ClearIncrementalBase()
        {
            incrementalBaseVersion = null;
            incrementalPackageName = null;
            requireIncrementalBase = false;
            showBaseVersionPicker = false;
            baseVersionScroll = Vector2.zero;
        }

        void DrawIncrementalBasePicker(bool busy)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("增量基准", bodyStyle, GUILayout.Width(LabelWidth));
                GUILayout.Label(incrementalBaseVersion == null ? "不使用历史基准" : "v" + incrementalBaseVersion.VersionNo + " · " +
                    ShortFingerprint(incrementalBaseVersion.PackageSha256), cellStyle);
                HelpIcon("在新 RPK 第一次上传前选择同包名的历史成功版本，复用其采集覆盖数据。同一 RPK 会复用已有任务，后续上传不能切换该任务的基准。默认不使用基准；基准快照是否可用由服务端校验。");
                using (new EditorGUI.DisabledScope(busy || !flow.IsConnected || !WasmSplitRpkReader.IsIdentifier(packageName)))
                    if (GUILayout.Button(showBaseVersionPicker ? "收起" : "选择历史版本", buttonStyle,
                        GUILayout.Width(100f), GUILayout.Height(26f)))
                    {
                        showBaseVersionPicker = !showBaseVersionPicker;
                        if (showBaseVersionPicker)
                        {
                            historyRefreshPending = true;
                            baseVersionScroll = Vector2.zero;
                        }
                    }
                using (new EditorGUI.DisabledScope(busy || (!requireIncrementalBase && incrementalBaseVersion == null)))
                    if (GUILayout.Button("不使用基准", buttonStyle, GUILayout.Width(90f), GUILayout.Height(26f))) ClearIncrementalBase();
            }
            if (incrementalBaseVersion != null)
            {
                GUILayout.Space(6f);
                GUILayout.Label(new GUIContent("基准包名：" + incrementalBaseVersion.PackageName,
                    "版本 ID：" + incrementalBaseVersion.SplitGameVersionId), mutedStyle);
            }
            if (string.IsNullOrEmpty(packageName))
            {
                GUILayout.Space(6f);
                GUILayout.Label("读取到包名后可选择历史基准；普通上传由服务端解析包名。", mutedStyle);
                return;
            }
            if (!showBaseVersionPicker) return;
            GUILayout.Space(10f);
            if (flow.IsLoadingHistory)
            {
                GUILayout.Label("正在读取该游戏的成功分包版本…", mutedStyle);
            }
            else if (!string.IsNullOrEmpty(flow.HistoryError))
            {
                EditorGUILayout.HelpBox(flow.HistoryError, MessageType.Warning);
                using (new EditorGUI.DisabledScope(busy || !flow.IsConnected))
                    if (GUILayout.Button("重试读取历史", buttonStyle, GUILayout.Width(120f), GUILayout.Height(26f)))
                        flow.RetrySplitHistory();
            }
            else if (flow.HistoryVersions == null)
            {
                GUILayout.Label(busy ? "正在读取该游戏的成功分包版本…" : "尚未读取成功分包版本。", mutedStyle);
                using (new EditorGUI.DisabledScope(busy || !flow.IsConnected))
                    if (GUILayout.Button("读取历史版本", buttonStyle, GUILayout.Width(120f), GUILayout.Height(26f))) flow.LoadSplitHistory();
            }
            var versions = flow.HistoryVersions;
            bool showPinned = incrementalBaseVersion != null && incrementalBaseVersion.PackageName == packageName &&
                (versions == null || !versions.Exists(item => item.SplitGameVersionId == incrementalBaseVersion.SplitGameVersionId));
            if (!flow.IsLoadingHistory && string.IsNullOrEmpty(flow.HistoryError) &&
                versions != null && versions.Count == 0 && !showPinned)
                GUILayout.Label("该游戏暂无成功分包版本，可不使用基准直接上传。", mutedStyle);
            if (showPinned || (versions != null && versions.Count > 0))
            {
                baseVersionScroll = EditorGUILayout.BeginScrollView(baseVersionScroll, GUILayout.Height(176f));
                if (showPinned) DrawBaseVersionRow(incrementalBaseVersion, busy);
                if (versions != null)
                    foreach (var item in versions) DrawBaseVersionRow(item, busy);
                EditorGUILayout.EndScrollView();
            }
            if (!string.IsNullOrEmpty(flow.HistoryNextCursor))
                using (new EditorGUI.DisabledScope(busy || !flow.IsConnected))
                    if (GUILayout.Button("加载更多", buttonStyle, GUILayout.Width(100f), GUILayout.Height(26f))) flow.LoadSplitHistory(true);
        }

        void DrawBaseVersionRow(WasmSplitHistoryVersion version, bool busy)
        {
            bool selected = incrementalBaseVersion?.SplitGameVersionId == version.SplitGameVersionId;
            Rect fullRow = GUILayoutUtility.GetRect(0f, 58f, GUILayout.ExpandWidth(true));
            using (new EditorGUI.DisabledScope(busy))
                if (GUI.Button(new Rect(fullRow.xMax - 178f, fullRow.y + 14f, 84f, 28f),
                    new GUIContent(selected ? "已选择" : "选择基准", "将该版本作为本次新 RPK 的增量基准；不打开已有任务。"), buttonStyle))
                    SelectIncrementalBase(version);
            using (new EditorGUI.DisabledScope(busy || !flow.IsConnected || string.IsNullOrEmpty(version.SplitJobId)))
                if (GUI.Button(new Rect(fullRow.xMax - 86f, fullRow.y + 14f, 80f, 28f),
                    new GUIContent("查看任务", "打开该版本所属任务，可下载产物或进行 miss 重新分包，不会上传 RPK。"), buttonStyle))
                    EditorApplication.delayCall += () =>
                    {
                        if (this != null && flow != null && !flow.IsForegroundBusy) OpenServerVersion(version);
                    };
            Rect row = new Rect(fullRow.x, fullRow.y, fullRow.width - 186f, fullRow.height);
            if (selected) EditorGUI.DrawRect(row, new Color(Accent.r, Accent.g, Accent.b, 0.14f));
            using (new EditorGUI.DisabledScope(busy))
                if (GUI.Button(row, new GUIContent(string.Empty, "版本 ID：" + version.SplitGameVersionId + "\nRPK SHA-256：" + version.PackageSha256), GUIStyle.none))
                    SelectIncrementalBase(version);
            GUI.Label(new Rect(row.x + 8f, row.y, 174f, 28f), (selected ? "✓ " : string.Empty) + "v" + version.VersionNo +
                " · " + ShortFingerprint(version.PackageSha256Short ?? version.PackageSha256), cellStyle);
            GUI.Label(new Rect(row.x + 188f, row.y, Mathf.Max(40f, row.width - 196f), 28f),
                new GUIContent(string.IsNullOrEmpty(version.DeveloperVersion) ? "未标记开发版本" : version.DeveloperVersion,
                    version.DeveloperVersion), cellStyle);
            GUI.Label(new Rect(row.x + 8f, row.y + 28f, 90f, 24f), SourceName(version.SourceType), cellStyle);
            GUI.Label(new Rect(row.x + 100f, row.y + 28f, Mathf.Max(60f, row.width - 250f), 24f), "已覆盖 " + FormatStat(version.CollectedFuncNum) + " 个函数", cellStyle);
            GUI.Label(new Rect(row.xMax - 150f, row.y + 28f, 142f, 24f), FormatTime(version.CreatedAt, true), cellStyle);
        }

        void SelectIncrementalBase(WasmSplitHistoryVersion version)
        {
            incrementalBaseVersion = version;
            incrementalPackageName = version.PackageName;
            requireIncrementalBase = true;
            showBaseVersionPicker = false;
        }

        static string ShortFingerprint(string value) => string.IsNullOrEmpty(value) ? "—" : value.Substring(0, Math.Min(12, value.Length));

        void DrawHome()
        {
            GUILayout.Space(20f);
            GUILayout.Label("开始 WASM 分包", titleStyle);
            GUILayout.Space(14f);
            GUILayout.Label(UsesBuildOutput ? "使用 BuildProfile 本次构建的 RPK，确认信息后继续采集与分包。" :
                "请在 BuildProfile 中勾选进行WASM分包并构建；RPK 生成成功后会自动进入上传确认页。", bodyStyle);
            GUILayout.Space(24f);
            using (new EditorGUI.DisabledScope(flow.IsForegroundBusy || !UsesBuildOutput))
                if (PrimaryButton("使用构建产物", 144f)) BeginNewUpload();
            GUILayout.Space(12f);
            GUILayout.Label("进入确认页不会立即上传，点击上传后才会创建任务。", mutedStyle);
        }

        void ReturnToHome()
        {
            if (qrWindow != null) qrWindow.Close();
            ClearIncrementalBase();
            page = Page.UploadStart;
            formScroll = Vector2.zero;
        }

        void BeginNewUpload()
        {
            if (!UsesBuildOutput || flow.IsForegroundBusy) return;
            BeginUploadForm();
        }

        void UseBuildOutput(string path, bool isDebugBuild, string signingDirectory, string fingerprint)
        {
            buildOutputRpkPath = Path.GetFullPath(path);
            buildOutputSha256 = fingerprint;
            hasBuildSigningContext = true;
            buildIsDebug = isDebugBuild;
            buildSigningDirectory = signingDirectory;
            BeginUploadForm();
            Repaint();
        }

        void BeginUploadForm()
        {
            ClearIncrementalBase();
            ClearReleaseSigningSelection();
            if (qrWindow != null) qrWindow.Close();
            flow.ResetTask();
            // 同包名再次新建也必须丢弃上次的历史快照，重新查询服务端。
            flow.SetHistoryPackage(null);
            developerVersion = string.Empty;
            packageSummary = manifestNotice = string.Empty;
            packageIsLarge = false;
            showBaseVersionPicker = false;
            page = Page.UploadForm;
            historyRefreshPending = true;
            formScroll = Vector2.zero;
            taskScroll = Vector2.zero;
            ApplyRpkPath(buildOutputRpkPath);
        }

        void DrawStage(WasmSplitJob job, bool busy)
        {
            if (flow.IsAwaitingRetryStatus)
            {
                bool confirming = busy || flow.IsAutoPolling;
                GUILayout.Label(confirming ? "正在确认重试状态" : "重试结果待确认", sectionStyle);
                GUILayout.Space(10f);
                GUILayout.Label(confirming ? "正在查询服务端任务状态，请稍候。" :
                    "暂时无法确认服务端状态，可在连接详情中重新连接后确认。", bodyStyle);
                return;
            }
            bool waiting = flow.IsAwaitingSplitStatus || job.Status == WasmSplitJobStatus.Splitting;
            string title = job.IsFailed ? "处理失败" : waiting ? "正在分包" : job.HasCollectPackage ? "采集与分包" : "正在生成采集包";
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(title, sectionStyle);
                GUILayout.FlexibleSpace();
                if (job.IsFailed)
                {
                    using (new EditorGUI.DisabledScope(!flow.CanRetryTask))
                        if (GUILayout.Button(job.Status == WasmSplitJobStatus.GenerateFailed ? "重新生成采集包" : "重试分包",
                            buttonStyle, GUILayout.Width(132f), GUILayout.Height(28f)))
                        {
                            if (qrWindow != null) qrWindow.Close();
                            flow.RetryTask();
                        }
                    HelpIcon("恢复当前失败任务，不需要重新上传 RPK。服务端按失败阶段执行重试。");
                }
                else if (job.Status == WasmSplitJobStatus.GeneratingCollectPackage || job.Status == WasmSplitJobStatus.Collecting)
                {
                    using (new EditorGUI.DisabledScope(true))
                        GUILayout.Button("重新生成采集包", buttonStyle, GUILayout.Width(132f), GUILayout.Height(28f));
                    HelpIcon(job.HasCollectPackage ? "采集包已就绪，无需重新生成。" : "服务端正在生成采集包，请等待处理完成。");
                }
            }
            GUILayout.Space(10f);
            if (job.IsFailed)
            {
                EditorGUILayout.HelpBox(WasmSplitApiResult.DescribeServerFailure(job.FailureCode, job.FailureMessage) ??
                    "服务端处理失败，请查看任务状态或错误详情。", MessageType.Error);
                return;
            }
            if (waiting)
            {
                GUILayout.Label(flow.IsAwaitingSplitStatus ? "分包请求已提交，正在确认服务端状态…" : "服务端正在处理，完成后将自动更新分包版本。", bodyStyle);
                return;
            }
            if (!job.HasCollectPackage)
            {
                GUILayout.Label("采集包生成后，可扫码下载并在真机运行。", bodyStyle);
                return;
            }
            GUILayout.Label("在真机运行采集包，覆盖主要场景后开始分包。", bodyStyle);
            GUILayout.Space(20f);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(busy || job.Disabled))
                {
                    if (GUILayout.Button("扫码下载采集包", buttonStyle, GUILayout.Width(144f), GUILayout.Height(ButtonHeight))) OpenQr(false);
                    if (GUILayout.Button("下载采集 RPK", buttonStyle, GUILayout.Width(132f), GUILayout.Height(ButtonHeight))) DownloadCollectPackage();
                }
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(!flow.CanStartFirstSplit))
                    if (PrimaryButton("开始分包", 112f)) flow.StartFirstSplit();
                HelpIcon("服务端返回的已采集函数数大于 0 后才能开始分包。开始分包后不再接受本任务的新采集报告。");
            }
        }

        void DrawVersions(float availableHeight, bool busy)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("分包版本", sectionStyle);
                HelpIcon("只显示当前任务的分包版本，版本号在任务内递增。新构建会创建新任务，首个产物仍可为 v1；请结合开发版本、RPK 指纹和版本 ID 区分不同构建。");
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(!flow.CanStartMissResplit))
                    if (GUILayout.Button("根据已上报miss函数重新分包", buttonStyle, GUILayout.Width(236f), GUILayout.Height(28f)))
                        flow.StartMissResplit(flow.SelectedVersionId);
                HelpIcon("使用所选版本回流的 miss 数据生成新版本，服务端校验该版本是否存在未合并报告。新增构建的增量分包请在上传确认页选择历史基准。");
            }
            GUILayout.Space(8f);
            var job = flow.Job;
            string developer = string.IsNullOrEmpty(job.DeveloperVersion) ? "未标记开发版本" : job.DeveloperVersion;
            GUILayout.Label(new GUIContent("当前构建：" + developer + " · SHA-256 " + ShortFingerprint(job.PackageSha256),
                "任务 ID：" + job.SplitJobId + "\nRPK SHA-256：" + job.PackageSha256), mutedStyle);
            GUILayout.Label(new GUIContent("上传基准：" + (string.IsNullOrEmpty(job.BaseSplitGameVersionId)
                ? "无（普通上传任务）" : job.BaseSplitGameVersionId), "创建任务时实际采用的增量基准，由服务端返回。"), mutedStyle);
            GUILayout.Space(6f);
            DrawVersionColumns(GUILayoutUtility.GetRect(0f, 28f, GUILayout.ExpandWidth(true)), null);
            DrawSeparator();
            float tableHeight = Mathf.Max(80f, availableHeight - (showVersionDetails ? 510f : 230f));
            versionScroll = EditorGUILayout.BeginScrollView(versionScroll, GUILayout.Height(tableHeight));
            if (flow.Versions == null || flow.Versions.Count == 0)
            {
                GUILayout.Space(18f);
                GUILayout.Label(flow.IsLoadingVersions ? "正在读取分包版本…" : "暂无分包版本。", mutedStyle);
            }
            else foreach (var version in flow.Versions)
            {
                Rect row = GUILayoutUtility.GetRect(0f, 36f, GUILayout.ExpandWidth(true));
                if (flow.SelectedVersionId == version.SplitGameVersionId)
                {
                    EditorGUI.DrawRect(row, new Color(Accent.r, Accent.g, Accent.b, EditorGUIUtility.isProSkin ? 0.19f : 0.10f));
                    EditorGUI.DrawRect(new Rect(row.x, row.y, 3f, row.height), Accent);
                }
                using (new EditorGUI.DisabledScope(busy))
                    if (GUI.Button(row, GUIContent.none, GUIStyle.none) && flow.SelectedVersionId != version.SplitGameVersionId)
                    {
                        if (qrWindow != null) qrWindow.Close();
                        flow.SelectVersion(version.SplitGameVersionId);
                    }
                DrawVersionColumns(row, version);
            }
            EditorGUILayout.EndScrollView();
            DrawSeparator();
            GUILayout.Space(12f);
            var selected = flow.SelectedVersion;
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(selected == null ? "请选择版本" : "已选择任务内 v" + selected.VersionNo, sectionStyle, GUILayout.Height(30f));
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(busy || selected == null || !selected.IsReady))
                {
                    if (GUILayout.Button("查看二维码", buttonStyle, GUILayout.Width(112f), GUILayout.Height(ButtonHeight))) OpenQr(true);
                    if (PrimaryButton("下载 debug RPK", 144f)) DownloadVersionPackage(selected);
                }
            }
            GUILayout.Space(12f);
            showVersionDetails = EditorGUILayout.Foldout(showVersionDetails, "版本详情", true);
            if (showVersionDetails && selected != null)
            {
                GUILayout.Space(6f);
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label("版本 ID", mutedStyle, GUILayout.Width(65f));
                    EditorGUILayout.SelectableLabel(selected.SplitGameVersionId, bodyStyle, GUILayout.Height(20f));
                    if (GUILayout.Button("复制", buttonStyle, GUILayout.Width(50f), GUILayout.Height(22f)))
                        EditorGUIUtility.systemCopyBuffer = selected.SplitGameVersionId;
                }
                GUILayout.Label("版本基准：" + (selected.BaseSplitGameVersionId ?? job.BaseSplitGameVersionId ?? "无"), mutedStyle);
                GUILayout.Label("创建时间：" + (string.IsNullOrEmpty(selected.CreatedAt) ? "—" : FormatTime(selected.CreatedAt)), mutedStyle);
                GUILayout.Space(16f);
                DrawReleasePackageForm(selected, busy);
            }
        }

        void DrawReleasePackageForm(WasmSplitVersion version, bool busy)
        {
            // 同一任务内切换版本时保留已选的签名目录；换到其他任务才清空，避免沿用到无关构建。
            if (releaseSigningJobId != flow.Job.SplitJobId)
            {
                ClearReleaseSigningSelection();
                releaseSigningJobId = flow.Job.SplitJobId;
            }
            GUILayout.Label("release 发布包", sectionStyle);
            GUILayout.Space(6f);
            GUILayout.Label("选择 release 签名目录，为当前版本生成 release RPK。目录下须有 " +
                WasmSplitSigningMaterial.PrivateKeyFileName + " 和 " + WasmSplitSigningMaterial.CertificateFileName + "。", mutedStyle);
            using (new EditorGUI.DisabledScope(busy || !flow.IsConnected || !version.IsReady))
            {
                DrawReleaseSigningDirectory();
                string missing = WasmSplitSigningMaterial.DescribeMissingFiles(releaseSigningDirectory);
                if (!string.IsNullOrEmpty(releaseSigningDirectory) && missing != null)
                    EditorGUILayout.HelpBox(missing + "无法生成 release RPK，请选择其他目录。", MessageType.Warning);
                GUILayout.Space(8f);
                using (new EditorGUI.DisabledScope(missing != null))
                    if (PrimaryButton("生成并下载 release RPK", 200f)) DownloadReleaseVersionPackage(version);
            }
            GUILayout.Space(6f);
            GUILayout.Label("私钥 private.pem 和证书 certificate.pem 将通过 HTTPS 上传至小米分包服务进行签名。" +
                "按服务端接口约定，release 签名材料仅用于本次请求、不存储。下载后请自行上传至小米开发者后台发布。", mutedStyle);
        }

        void DrawReleaseSigningDirectory()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("签名目录", bodyStyle, GUILayout.Width(80f), GUILayout.Height(26f));
                EditorGUILayout.SelectableLabel(string.IsNullOrEmpty(releaseSigningDirectory)
                    ? "请选择包含 " + WasmSplitSigningMaterial.PrivateKeyFileName + " 和 " + WasmSplitSigningMaterial.CertificateFileName + " 的目录"
                    : releaseSigningDirectory, cellStyle, GUILayout.Height(26f));
                if (GUILayout.Button("选择…", buttonStyle, GUILayout.Width(64f), GUILayout.Height(26f)))
                {
                    string directory = string.IsNullOrEmpty(releaseSigningDirectory)
                        ? DefaultReleaseSigningDirectory() : releaseSigningDirectory;
                    string selected = EditorUtility.OpenFolderPanel("选择 release 签名目录", directory, string.Empty);
                    if (!string.IsNullOrEmpty(selected)) releaseSigningDirectory = selected;
                }
            }
        }

        // 尚未选择时，优先定位到本次构建在 BuildProfile 中配置的 release 子目录。
        string DefaultReleaseSigningDirectory()
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            if (!WasmSplitSigningMaterial.TryGetDirectory(buildSigningDirectory, false, out var releaseDirectory, out _))
                return projectRoot;
            return Directory.Exists(releaseDirectory) ? releaseDirectory : projectRoot;
        }

        void ClearReleaseSigningSelection()
        {
            releaseSigningJobId = releaseSigningDirectory = null;
        }

        void DrawVersionColumns(Rect rect, WasmSplitVersion version)
        {
            float versionWidth = Mathf.Max(90f, rect.width - 350f);
            var a = new Rect(rect.x + 12f, rect.y, versionWidth - 12f, rect.height);
            var b = new Rect(rect.x + versionWidth, rect.y, 110f, rect.height);
            var c = new Rect(rect.x + versionWidth + 110f, rect.y, 160f, rect.height);
            var d = new Rect(rect.xMax - 80f, rect.y, 80f, rect.height);
            var style = version == null ? mutedStyle : cellStyle;
            GUI.Label(a, version == null ? "任务内版本" : "v" + version.VersionNo, style);
            GUI.Label(b, version == null ? "来源" : SourceName(version.SourceType), style);
            GUI.Label(c, version == null ? "生成时间" : string.IsNullOrEmpty(version.CreatedAt) ? "—" : FormatTime(version.CreatedAt, true), style);
            GUI.Label(d, version == null ? "状态" : version.Disabled ? "已停用" : version.IsReady ? "可用" : version.Status, style);
        }

        void OpenQr(bool version)
        {
            if (qrWindow != null) qrWindow.Close();
            qrWindow = WasmSplitQrWindow.Open(flow, version);
            if (version) flow.FetchVersionQrCode(flow.SelectedVersionId);
            else flow.FetchCollectQrCode();
        }

        void DrawStatusBar(Rect rect, bool busy)
        {
            GUILayout.BeginArea(rect);
            using (new EditorGUILayout.HorizontalScope())
            {
                string message = flow.StatusMessage ?? "请通过 BuildProfile 构建 RPK，确认后开始分包。";
                string state = busy && flow.Pending != null ? flow.Pending.Label + "…" :
                    message.StartsWith("已连接 ", StringComparison.Ordinal) ? "服务已连接，可上传 RPK。" : message;
                Color previous = GUI.contentColor;
                if (flow.StatusIsError) GUI.contentColor = Error;
                GUILayout.Label(new GUIContent(state, message), mutedStyle, GUILayout.ExpandWidth(true), GUILayout.Height(22f));
                GUI.contentColor = previous;
                if (busy && flow.Pending != null)
                {
                    Rect progress = GUILayoutUtility.GetRect(120f, 18f, GUILayout.Width(120f));
                    EditorGUI.ProgressBar(progress, Mathf.Clamp01(flow.Pending.Progress), Mathf.RoundToInt(flow.Pending.Progress * 100f) + "%");
                }
                if (flow.StatusIsError && GUILayout.Button("错误详情", buttonStyle, GUILayout.Width(78f), GUILayout.Height(22f)))
                    EditorUtility.DisplayDialog("操作未完成", message, "关闭");
                if (busy)
                    if (GUILayout.Button(new GUIContent("停止等待", "只停止本地等待，不取消服务端任务。"),
                        buttonStyle, GUILayout.Width(78f), GUILayout.Height(22f))) flow.StopWaiting();
            }
            GUILayout.EndArea();
        }

        void DrawConnectionDetails()
        {
            EnsureStyles();
            GUILayout.Space(10f);
            GUILayout.Label("服务连接", sectionStyle);
            GUILayout.Space(12f);
            GUILayout.Label("服务地址", mutedStyle);
            EditorGUILayout.SelectableLabel(WasmSplitApiClient.ServiceBaseUrl, bodyStyle, GUILayout.Height(22f));
            GUILayout.Space(8f);
            GUILayout.Label(flow.IsConnected ? "服务已连接" : "服务未连接", mutedStyle);
            GUILayout.Space(14f);
            if (NeedsInsecureHttpAllowed(WasmSplitApiClient.ServiceBaseUrl))
            {
                EditorGUILayout.HelpBox("当前工程禁止 HTTP，无法连接本地服务。", MessageType.Warning);
                if (GUILayout.Button("允许编辑器与开发构建使用 HTTP", buttonStyle, GUILayout.Height(28f)))
                {
                    PlayerSettings.insecureHttpOption = InsecureHttpOption.DevelopmentOnly;
                    connectOnNextUpdate = true;
                }
            }
            else using (new EditorGUI.DisabledScope(flow.IsForegroundBusy))
                if (GUILayout.Button(flow.IsConnected ? "重新连接" : "重试连接", buttonStyle, GUILayout.Height(28f)))
                { connectOnNextUpdate = false; flow.Connect(); }
        }

        sealed class ConnectionPopup : PopupWindowContent
        {
            readonly WasmSplitWindow owner;
            public ConnectionPopup(WasmSplitWindow owner) { this.owner = owner; }
            public override Vector2 GetWindowSize() => new Vector2(360f, 240f);
            public override void OnGUI(Rect rect)
            {
                if (owner == null || owner.flow == null) { editorWindow.Close(); return; }
                GUILayout.BeginArea(new Rect(14f, 4f, rect.width - 28f, rect.height - 8f));
                owner.DrawConnectionDetails();
                GUILayout.EndArea();
            }
        }

        static string SourceName(string source)
        {
            switch (source)
            {
                case "FIRST_SPLIT": return "首次分包";
                case "MISS_RESPLIT": return "miss 更新";
                case "CMD5_INCREMENTAL": return "增量分包";
                case "IMPORT": return "导入";
                default: return string.IsNullOrEmpty(source) ? "—" : source;
            }
        }

        void EnsureStyles()
        {
            bool dark = EditorGUIUtility.isProSkin;
            if (bodyStyle != null && stylesAreDark == dark) return;
            stylesAreDark = dark;
            titleStyle = new GUIStyle(EditorStyles.boldLabel) { fontSize = 18, alignment = TextAnchor.MiddleLeft };
            sectionStyle = new GUIStyle(EditorStyles.boldLabel) { fontSize = 14, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
            bodyStyle = new GUIStyle(EditorStyles.label) { fontSize = 13, wordWrap = true, alignment = TextAnchor.MiddleLeft };
            mutedStyle = new GUIStyle(EditorStyles.label) { fontSize = 12, wordWrap = true, alignment = TextAnchor.MiddleLeft };
            mutedStyle.normal.textColor = MutedColor;
            metricStyle = new GUIStyle(EditorStyles.boldLabel) { fontSize = 22, alignment = TextAnchor.MiddleLeft };
            buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 12, padding = new RectOffset(10, 10, 3, 3) };
            primaryStyle = new GUIStyle(buttonStyle) { fontStyle = FontStyle.Bold };
            primaryStyle.normal.textColor = primaryStyle.hover.textColor = primaryStyle.active.textColor = Color.white;
            cellStyle = new GUIStyle(bodyStyle) { wordWrap = false };
        }

        static Color MutedColor => EditorGUIUtility.isProSkin ? new Color(0.66f, 0.69f, 0.73f) : new Color(0.40f, 0.44f, 0.49f);

        bool PrimaryButton(string text, float width)
        {
            Color previous = GUI.backgroundColor;
            GUI.backgroundColor = Accent;
            bool clicked = GUILayout.Button(text, primaryStyle, GUILayout.Width(width), GUILayout.Height(ButtonHeight));
            GUI.backgroundColor = previous;
            return clicked;
        }

        static void HelpIcon(string tooltip)
        {
            HelpIcon(GUILayoutUtility.GetRect(18f, 26f, GUILayout.Width(18f)), tooltip);
        }

        static void HelpIcon(Rect rect, string tooltip)
        {
            var icon = EditorGUIUtility.IconContent("_Help");
            if (icon.image != null)
                GUI.DrawTexture(new Rect(rect.x + 1f, rect.y + 5f, 16f, 16f), icon.image, ScaleMode.ScaleToFit, true);
            GUI.Label(rect, new GUIContent(icon.image == null ? "?" : string.Empty, tooltip));
        }

        void DrawMetric(Rect rect, string label, long? value, string displayText = null, string tooltip = null)
        {
            GUI.Label(new Rect(rect.x, rect.y, rect.width, 18f), new GUIContent(label, tooltip), mutedStyle);
            string text = displayText ?? (value.HasValue ? value.Value.ToString("N0") : "—");
            GUI.Label(new Rect(rect.x, rect.y + 18f, rect.width, 26f), new GUIContent(text, tooltip ?? text), metricStyle);
        }

        void DrawGuide(string number, string title, string detail)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(number, sectionStyle, GUILayout.Width(24f));
                using (new EditorGUILayout.VerticalScope())
                {
                    GUILayout.Label(title, bodyStyle);
                    GUILayout.Label(detail, mutedStyle);
                }
            }
            GUILayout.Space(20f);
        }

        void DrawInfo(string label, string value)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(label, mutedStyle, GUILayout.Width(80f));
                GUILayout.Label(new GUIContent(value ?? "—", value), bodyStyle);
            }
            GUILayout.Space(6f);
        }

        void DrawStatusTag(Rect rect, string status, bool disabled)
        {
            string text;
            switch (status)
            {
                case WasmSplitJobStatus.GeneratingCollectPackage: text = "生成采集包中"; break;
                case WasmSplitJobStatus.Collecting: text = "采集中"; break;
                case WasmSplitJobStatus.Splitting: text = "分包中"; break;
                case WasmSplitJobStatus.SplitSucceeded: text = "分包成功"; break;
                case WasmSplitJobStatus.GenerateFailed: text = "采集包生成失败"; break;
                case WasmSplitJobStatus.SplitFailed: text = "分包失败"; break;
                default: text = "未知状态"; break;
            }
            if (disabled) text = "已停用";
            Color color = disabled ? MutedColor : status == WasmSplitJobStatus.SplitSucceeded ? Success :
                (status == WasmSplitJobStatus.GenerateFailed || status == WasmSplitJobStatus.SplitFailed) ? Error : Accent;
            Rect r = new Rect(rect.x, rect.y, Mathf.Min(rect.width, text.Length * 14f + 22f), rect.height);
            EditorGUI.DrawRect(r, new Color(color.r, color.g, color.b, 0.14f));
            Color previous = GUI.contentColor;
            GUI.contentColor = color;
            GUI.Label(new Rect(r.x + 10f, r.y, r.width - 10f, r.height), text, bodyStyle);
            GUI.contentColor = previous;
        }

        static Rect Inset(Rect rect, float amount) => new Rect(rect.x + amount, rect.y + amount, rect.width - amount * 2f, rect.height - amount * 2f);

        static void DrawPanel(Rect rect)
        {
            Color border = EditorGUIUtility.isProSkin ? new Color(0.26f, 0.27f, 0.29f) : new Color(0.80f, 0.82f, 0.85f);
            Color fill = EditorGUIUtility.isProSkin ? new Color(0.20f, 0.21f, 0.23f) : new Color(0.97f, 0.98f, 0.99f);
            EditorGUI.DrawRect(rect, border);
            EditorGUI.DrawRect(Inset(rect, 1f), fill);
        }

        static void DrawSeparator()
        {
            Rect r = GUILayoutUtility.GetRect(0f, 1f, GUILayout.ExpandWidth(true));
            EditorGUI.DrawRect(r, EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.08f) : new Color(0f, 0f, 0f, 0.10f));
        }

        static string FormatTime(string value, bool compact)
        {
            DateTime time;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time)
                ? time.ToLocalTime().ToString(compact ? "MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss") : value;
        }

        void ApplyRpkPath(string path)
        {
            rpkPath = path;
            SavePref(PrefLastDir, Path.GetDirectoryName(path) ?? string.Empty);
            RefreshPackageInfo();
        }

        void RefreshPackageInfo()
        {
            string path = rpkPath;
            packageName = string.Empty;
            long sizeBytes;
            string error;
            if (!WasmSplitRpkReader.TryValidatePackage(path, out sizeBytes, out error))
            {
                packageSummary = string.Empty;
                manifestNotice = error;
                packageIsLarge = false;
                flow.SetHistoryPackage(null);
                return;
            }

            packageIsLarge = sizeBytes > WasmSplitRpkReader.LargePackageWarningBytes;
            packageSummary = "文件大小：" + FormatBytes(sizeBytes);

            WasmSplitManifest manifest;
            if (WasmSplitRpkReader.TryReadManifest(path, out manifest, out _))
            {
                packageName = manifest.Package ?? string.Empty;
                if (string.IsNullOrEmpty(developerVersion)) developerVersion = manifest.VersionName ?? string.Empty;
                manifestNotice = "包内信息：package=" + manifest.Package + "，versionName=" + manifest.VersionName;
            }
            else
            {
                manifestNotice = "暂未读取到包名，上传后由服务端校验 manifest.json。";
            }
            flow.SetHistoryPackage(packageName);
        }

        void DownloadCollectPackage()
        {
            string path = ChooseSavePath("保存采集包", "collect.game.rpk");
            if (!string.IsNullOrEmpty(path)) flow.DownloadCollectPackage(path);
        }

        void DownloadVersionPackage(WasmSplitVersion version)
        {
            string fingerprint = string.IsNullOrEmpty(flow.Job?.PackageSha256) ? "build" : ShortFingerprint(flow.Job.PackageSha256);
            string path = ChooseSavePath("保存 debug 分包 RPK（任务内 v" + version.VersionNo + "）", "game-" + fingerprint + "-v" + version.VersionNo + ".rpk");
            if (!string.IsNullOrEmpty(path)) flow.DownloadVersionPackage(version.SplitGameVersionId, path);
        }

        void DownloadReleaseVersionPackage(WasmSplitVersion version)
        {
            string fingerprint = string.IsNullOrEmpty(flow.Job?.PackageSha256) ? "build" : ShortFingerprint(flow.Job.PackageSha256);
            string path = ChooseSavePath("保存 release 分包 RPK（任务内 v" + version.VersionNo + "）",
                "game-" + fingerprint + "-v" + version.VersionNo + ".signed.rpk");
            if (!string.IsNullOrEmpty(path))
                flow.DownloadReleaseVersionPackage(version.SplitGameVersionId, releaseSigningDirectory, path);
        }

        string ChooseSavePath(string title, string defaultName)
        {
            string path = EditorUtility.SaveFilePanel(title, LoadPref(PrefLastDir, string.Empty), defaultName, "rpk");
            if (!string.IsNullOrEmpty(path)) SavePref(PrefLastDir, Path.GetDirectoryName(path) ?? string.Empty);
            return path;
        }

        void SaveFormPrefs()
        {
            SavePref(PrefDeveloperVersion, developerVersion);
        }

        static bool NeedsInsecureHttpAllowed(string url)
        {
            return !string.IsNullOrEmpty(url) &&
                   url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                   PlayerSettings.insecureHttpOption == InsecureHttpOption.NotAllowed;
        }

        bool IsUploadInputValid(out string error)
        {
            if (!UsesBuildOutput)
            {
                error = "请先在 BuildProfile 中勾选进行WASM分包并构建 RPK。";
                return false;
            }
            if (!hasBuildSigningContext)
            {
                error = "请通过 BuildProfile 重新构建，以读取本次构建类型和签名配置。";
                return false;
            }
            if (string.IsNullOrEmpty(buildOutputSha256))
            {
                error = "缺少本次构建的 RPK 内容指纹，请通过 BuildProfile 重新构建后上传。";
                return false;
            }
            if (!buildIsDebug)
            {
                error = "WASM 分包仅支持 debug RPK，请通过 BuildProfile 重新构建 debug 包。";
                return false;
            }
            if (rpkPath != buildOutputRpkPath)
            {
                error = "请使用本次构建的 RPK 产物。";
                return false;
            }
            if (string.IsNullOrEmpty(WasmSplitFlow.ProjectGameId))
            {
                error = "无法读取当前 Unity 工程 ID，暂不能创建分包任务。";
                return false;
            }
            long bytes;
            if (!WasmSplitRpkReader.TryValidatePackage(rpkPath, out bytes, out error)) return false;
            if (requireIncrementalBase && incrementalBaseVersion == null)
            {
                error = "请选择成功分包版本作为增量基准";
                return false;
            }
            if (incrementalBaseVersion != null && (string.IsNullOrEmpty(packageName) || packageName != incrementalPackageName))
            {
                error = "增量分包需要选择同一游戏的 RPK，包名应为 " + incrementalPackageName;
                return false;
            }
            if (!string.IsNullOrEmpty(developerVersion) && developerVersion.Length > 128)
            {
                error = "developerVersion 最长 128 个字符";
                return false;
            }
            return true;
        }

        static string FormatStat(long? value) => value.HasValue ? value.Value.ToString() : "—";

        static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L) return (bytes / (1024d * 1024d * 1024d)).ToString("0.##") + " GiB";
            if (bytes >= 1024L * 1024L) return (bytes / (1024d * 1024d)).ToString("0.##") + " MiB";
            if (bytes >= 1024L) return (bytes / 1024d).ToString("0.##") + " KiB";
            return bytes + " B";
        }

        static string FormatTime(string value)
        {
            DateTime utc;
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
                return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            return value;
        }

        static string LoadPref(string key, string fallback)
        {
            string value = EditorPrefs.GetString(ScopedKey(key), fallback);
            return string.IsNullOrEmpty(value) ? fallback : value;
        }

        static void SavePref(string key, string value)
        {
            EditorPrefs.SetString(ScopedKey(key), value ?? string.Empty);
        }

        static string ScopedKey(string key)
        {
            string projectPath = Path.GetDirectoryName(Application.dataPath) ?? string.Empty;
            return key + "." + ShortHash(projectPath);
        }

        static string ShortHash(string value)
        {
            using (var sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.UTF8.GetBytes(value));
                var builder = new StringBuilder(8);
                for (int index = 0; index < 4; index++) builder.Append(hash[index].ToString("x2"));
                return builder.ToString();
            }
        }
    }
}
