using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor.WasmSplit
{
    /// <summary>
    /// 窗口背后的操作流程：连接、创建任务、轮询状态、首次拆分、版本与下载。
    /// 服务端任务状态保存在 WasmSplitJob，本地等待状态（pending/自动轮询）单独维护，
    /// 网络错误不会改写服务端任务状态。
    /// </summary>
    public sealed class WasmSplitFlow : IDisposable
    {
        public const float GeneratingPollSeconds = 2f;
        public const float CollectingPollSeconds = 5f;
        public const float SplittingPollSeconds = 2f;
        public const float CompletedPollSeconds = 5f;

        // 生成/分包曾出现后台失败但查询不回传终态，需要等待上限；真机采集不设时限。
        public const double StageWaitTimeoutSeconds = 600d;

        public WasmSplitApiClient Client { get; } = new WasmSplitApiClient();

        // 工程已有的稳定 ID；普通上传和增量上传统一作为服务端必填 gameId，不按请求另造 ID。
        public static string ProjectGameId
        {
            get
            {
                var projectId = PlayerSettings.productGUID;
                return projectId == Guid.Empty ? null : projectId.ToString("N");
            }
        }

        public WasmSplitJob Job { get; private set; }
        public List<WasmSplitVersion> Versions { get; private set; }
        public string SelectedVersionId { get; private set; }
        public string StatusMessage { get; private set; }
        public bool StatusIsError { get; private set; }
        public WasmSplitRequest Pending { get; private set; }

        public bool IsBusy => Pending != null;
        public bool IsLoadingVersions => Pending != null && versionsOperation == currentOperation;

        // 后台轮询期间界面不应闪烁：只有用户发起的操作才算"忙"。
        public bool IsForegroundBusy => Pending != null && !pendingIsBackground;
        public bool IsAutoPolling { get; private set; }
        public bool IsConnected { get; private set; }
        public bool IsAwaitingSplitStatus { get; private set; }
        public bool IsAwaitingRetryStatus { get; private set; }
        public string HistoryPackageName { get; private set; }
        public List<WasmSplitHistoryVersion> HistoryVersions { get; private set; }
        public string HistoryNextCursor { get; private set; }
        public string HistoryError { get; private set; }
        public bool IsLoadingHistory { get; private set; }
        public string UploadBaseError { get; private set; }
        public long? CollectedFunctionCount => Job?.CollectedFuncNum ?? Job?.Stats?.CollectedFuncNum;
        // 首次分包（含增量任务）要求服务端在 COLLECTING 阶段返回已采集函数 >0。
        public bool CanStartFirstSplit => IsConnected && !IsForegroundBusy && !IsAwaitingSplitStatus && !IsAwaitingRetryStatus &&
            Job != null && !Job.Disabled && Job.Status == WasmSplitJobStatus.Collecting && Job.HasCollectPackage &&
            (CollectedFunctionCount ?? 0L) > 0L;
        public bool CanStartMissResplit => IsConnected && !IsForegroundBusy && !IsAwaitingSplitStatus && !IsAwaitingRetryStatus &&
            Job != null && !Job.Disabled && Job.Status == WasmSplitJobStatus.SplitSucceeded &&
            SelectedVersion != null && SelectedVersion.IsReady;
        public bool CanRetryTask => IsConnected && !IsForegroundBusy && !IsAwaitingSplitStatus && !IsAwaitingRetryStatus &&
            Job != null && !Job.Disabled && Job.IsFailed;
        public Texture2D CollectQrTexture { get; private set; }
        public Texture2D VersionQrTexture { get; private set; }
        public string CollectQrPayload { get; private set; }
        public string VersionQrPayload { get; private set; }
        public string VersionQrVersionId { get; private set; }

        readonly Action onChanged;

        int operationSerial;
        int currentOperation;
        int versionsOperation;
        string versionsReadJobId, versionsReadStatus;
        bool pendingIsBackground;
        double nextPollAt;
        double stageDeadline;
        string stageKey;
        bool disposed;
        bool selectNewestVersion;
        bool historyRequestLoadsMore;

        public WasmSplitFlow(Action onChanged)
        {
            this.onChanged = onChanged;
        }

        public WasmSplitVersion SelectedVersion
        {
            get
            {
                if (Versions == null || string.IsNullOrEmpty(SelectedVersionId)) return null;
                return Versions.Find(version => version.SplitGameVersionId == SelectedVersionId);
            }
        }

        public void Update()
        {
            if (disposed || !IsAutoPolling || IsBusy || Job == null) return;
            if (EditorApplication.timeSinceStartup < nextPollAt) return;
            RefreshJob(true);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            currentOperation = ++operationSerial;
            Client.Dispose();
            Pending = null;
            IsLoadingHistory = false;
            ClearCollectQrTexture();
            ClearVersionQrTexture();
        }

        // v2.0 全部接口匿名，连接只探活，不再签发凭证。
        public void Connect(string baseUrl = WasmSplitApiClient.ServiceBaseUrl)
        {
            if (!PrepareForeground()) return;

            string normalized;
            string error;
            if (!WasmSplitApiClient.TryNormalizeBaseUrl(baseUrl, out normalized, out error))
            {
                SetError(error);
                return;
            }

            bool changedServer = Client.BaseUrl != normalized;
            Client.SetBaseUrl(normalized);
            IsConnected = false;
            if (changedServer) ResetTask();

            int operation = BeginOperation("连接服务端");
            Pending = Client.Health(result =>
            {
                if (!IsCurrent(operation, result)) return;

                if (!result.IsSuccess)
                {
                    Pending = null;
                    SetError("探活失败：" + result.DescribeFailure());
                    return;
                }

                var health = WasmSplitApiClient.ParseJson<WasmSplitHealthResponse>(result);
                if (health == null || health.Status != "ok")
                {
                    Pending = null;
                    SetError("探活响应无法解析");
                    return;
                }

                Pending = null;
                IsConnected = true;
                SetInfo("已连接 " + Client.BaseUrl);
                if (Job != null) RefreshJob();
            });
        }

        public void CreateJob(string developerVersion, string packagePath,
            string baseSplitGameVersionId = null, Action<bool> completed = null,
            bool isDebugBuild = false, string signingDirectory = null, string expectedPackageSha256 = null)
        {
            if (!PrepareForeground() || !RequireConnection()) return;
            UploadBaseError = null;
            if (!isDebugBuild)
            {
                SetError("WASM 分包仅接受 BuildProfile 的 debug 构建产物；release RPK 请在分包版本详情中生成。");
                completed?.Invoke(false);
                return;
            }

            string gameId = ProjectGameId;
            if (string.IsNullOrEmpty(gameId))
            {
                SetError("无法读取当前 Unity 工程 ID，暂不能创建分包任务。");
                completed?.Invoke(false);
                return;
            }

            long sizeBytes;
            string error;
            if (!WasmSplitRpkReader.TryValidatePackage(packagePath, out sizeBytes, out error))
            {
                SetError(error);
                completed?.Invoke(false);
                return;
            }

            if (!string.IsNullOrEmpty(developerVersion) && developerVersion.Length > 128)
            {
                SetError("developerVersion 最长 128 个字符");
                completed?.Invoke(false);
                return;
            }

            if (string.IsNullOrEmpty(expectedPackageSha256))
            {
                SetError("缺少本次构建的 RPK 内容指纹，请通过 BuildProfile 重新构建后上传。");
                completed?.Invoke(false);
                return;
            }

            byte[] packageBytes;
            try
            {
                packageBytes = File.ReadAllBytes(packagePath);
            }
            catch (Exception exception)
            {
                SetError("读取 RPK 失败：" + exception.Message);
                completed?.Invoke(false);
                return;
            }

            // 对实际发送的字节核对构建指纹，避免检查后再读文件造成同路径覆盖的竞态。
            if (!string.Equals(WasmSplitRpkReader.ComputePackageSha256(packageBytes), expectedPackageSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                SetError("RPK 内容已被后续构建或其他操作替换，无法沿用当前上传信息和增量基准。请通过 BuildProfile 重新构建并进入分包流程。");
                completed?.Invoke(false);
                return;
            }

            WasmSplitSigningMaterial signingMaterial = null;
            if (!WasmSplitSigningMaterial.TryLoad(signingDirectory, isDebugBuild, out signingMaterial, out error))
            {
                Debug.LogWarning("[WasmSplit] 未取得 debug 签名材料，跳过签名上传并继续创建任务：" + error);
            }

            string fileName = Path.GetFileName(packagePath);
            // 先快照 RPK，签名上传等待期间重新构建也不会替换本次请求的输入。
            void UploadPackage()
            {
                int operation = BeginOperation(string.IsNullOrEmpty(baseSplitGameVersionId) ? "上传游戏包" : "上传增量构建");

                Pending = Client.CreateJob(gameId, developerVersion, packageBytes, fileName, result =>
                {
                    if (!IsCurrent(operation, result)) return;

                    if (!result.IsSuccess)
                    {
                        Pending = null;
                        SetError("创建任务失败：" + result.DescribeFailure());
                        completed?.Invoke(false);
                        return;
                    }

                    var job = WasmSplitApiClient.ParseJson<WasmSplitJob>(result);
                    if (job == null || string.IsNullOrEmpty(job.SplitJobId))
                    {
                        Pending = null;
                        SetError("创建任务响应无法解析");
                        completed?.Invoke(false);
                        return;
                    }

                    // 相同 RPK 可能复用先前任务；不能把基准不同的任务当成本次增量上传成功。
                    if (!string.Equals(baseSplitGameVersionId ?? string.Empty,
                        job.BaseSplitGameVersionId ?? string.Empty, StringComparison.Ordinal))
                    {
                        Pending = null;
                        UploadBaseError = "上次上传返回任务的增量基准与提交时的选择不一致，暂不进入任务。\n" +
                            "任务 ID：" + job.SplitJobId + "\n" +
                            "提交基准：" + (string.IsNullOrEmpty(baseSplitGameVersionId) ? "不使用基准" : baseSplitGameVersionId) + "\n" +
                            "任务基准：" + (string.IsNullOrEmpty(job.BaseSplitGameVersionId) ? "不使用基准" : job.BaseSplitGameVersionId) + "\n" +
                            (result.HttpStatus == 200
                                ? "同一 RPK 会复用已有任务，重复上传无法切换其基准。请重新构建新的 RPK，并在第一次上传前选定增量基准。"
                                : "请将以上信息反馈服务端，确认任务是否按所选基准创建。");
                        SetError("返回任务的增量基准不一致，请查看上传页提示。");
                        completed?.Invoke(false);
                        return;
                    }

                    Pending = null;
                    Versions = null;
                    versionsReadJobId = versionsReadStatus = null;
                    SelectedVersionId = null;
                    ClearCollectQrTexture();
                    ClearVersionQrTexture();
                    IsAwaitingSplitStatus = false;
                    IsAwaitingRetryStatus = false;
                    selectNewestVersion = true;
                    StopAutoPolling();
                    ApplyJob(job, result.HttpStatus == 200 ? "服务端已存在相同输入的任务，已复用" : "任务已创建");
                    completed?.Invoke(true);
                }, baseSplitGameVersionId);
            }

            if (signingMaterial == null)
            {
                UploadPackage();
                return;
            }

            int signatureOperation = BeginOperation("上传游戏签名");
            Pending = Client.UploadGameSignature(gameId, signingMaterial.PrivateKey, signingMaterial.Certificate, result =>
            {
                if (!IsCurrent(signatureOperation, result)) return;
                Pending = null;
                if (!result.IsSuccess)
                {
                    SetError("上传签名失败：" + result.DescribeFailure());
                    completed?.Invoke(false);
                    return;
                }
                var response = WasmSplitApiClient.ParseJson<WasmSplitSignatureResponse>(result);
                if (response == null || !string.Equals(response.GameId, gameId, StringComparison.Ordinal) ||
                    response.Status != "UPLOADED")
                {
                    SetError("签名上传响应无法确认当前游戏已配置签名，暂不创建分包任务。");
                    completed?.Invoke(false);
                    return;
                }
                UploadPackage();
            });
        }

        public void SetHistoryPackage(string packageName)
        {
            if (HistoryPackageName == packageName) return;
            HistoryPackageName = packageName;
            HistoryVersions = null;
            HistoryNextCursor = null;
            HistoryError = null;
            IsLoadingHistory = false;
            historyRequestLoadsMore = false;
            RaiseChanged();
        }

        public void LoadSplitHistory(bool loadMore = false)
        {
            if (!WasmSplitRpkReader.IsIdentifier(HistoryPackageName) ||
                (loadMore && string.IsNullOrEmpty(HistoryNextCursor)) || !PrepareForeground() || !RequireConnection()) return;
            string packageName = HistoryPackageName;
            string cursor = loadMore ? HistoryNextCursor : null;
            historyRequestLoadsMore = loadMore;
            HistoryError = null;
            string gameId = ProjectGameId;
            if (string.IsNullOrEmpty(gameId))
            {
                HistoryError = "无法读取当前 Unity 工程 ID，暂不能查询分包历史。";
                SetError(HistoryError);
                return;
            }
            IsLoadingHistory = true;
            int operation = BeginOperation("读取成功分包历史");
            Pending = Client.GetSplitHistory(gameId, packageName, cursor, result =>
            {
                if (!IsCurrent(operation, result)) return;
                Pending = null;
                IsLoadingHistory = false;
                if (HistoryPackageName != packageName) { RaiseChanged(); return; }
                var list = WasmSplitApiClient.ParseJson<WasmSplitHistoryVersionList>(result);
                if (!result.IsSuccess || list?.Items == null)
                {
                    HistoryError = result.IsSuccess ? "成功分包历史响应无法解析" : result.DescribeFailure();
                    SetError("读取历史失败：" + HistoryError);
                    return;
                }
                if (!loadMore || HistoryVersions == null) HistoryVersions = new List<WasmSplitHistoryVersion>();
                foreach (var item in list.Items)
                {
                    if (item == null || item.PackageName != packageName || string.IsNullOrEmpty(item.SplitGameVersionId)) continue;
                    if (!HistoryVersions.Exists(version => version.SplitGameVersionId == item.SplitGameVersionId))
                        HistoryVersions.Add(item);
                }
                HistoryNextCursor = list.NextCursor == cursor ? null : list.NextCursor;
                SetInfo("已读取 " + HistoryVersions.Count + " 个成功分包版本");
            });
        }

        public void RetrySplitHistory()
        {
            // 重试本次失败或取消的页，不能把第一页刷新误判为沿用旧游标加载更多。
            LoadSplitHistory(historyRequestLoadsMore);
        }

        void RestoreCanceledHistoryQuery()
        {
            if (!IsLoadingHistory) return;
            IsLoadingHistory = false;
            HistoryError = "已停止读取历史版本，可重新展开列表或重试读取。";
        }

        public void RetryTask()
        {
            if (!CanRetryTask || !PrepareForeground()) return;
            selectNewestVersion = true;
            int operation = BeginOperation(Job.Status == WasmSplitJobStatus.GenerateFailed ? "重新生成采集包" : "重试分包");
            IsAwaitingRetryStatus = true;
            Pending = Client.RetryJob(Job.SplitJobId, result =>
            {
                if (!IsCurrent(operation, result)) return;
                Pending = null;
                if (!result.IsSuccess)
                {
                    bool rejected = result.HttpStatus >= 400 && result.HttpStatus < 500 && result.HttpStatus != 408;
                    IsAwaitingRetryStatus = !rejected || result.ErrorCode == "NOT_RETRYABLE";
                    if (IsAwaitingRetryStatus) PollImmediately();
                    SetError("重试失败：" + result.DescribeFailure());
                    return;
                }
                selectNewestVersion = true;
                var response = WasmSplitApiClient.ParseJson<WasmSplitRetryResponse>(result);
                if (response != null && response.SplitJobId == Job.SplitJobId &&
                    (response.Status == WasmSplitJobStatus.GeneratingCollectPackage || response.Status == WasmSplitJobStatus.Splitting))
                {
                    IsAwaitingRetryStatus = false;
                    Job.Status = response.Status;
                    Job.FailureCode = Job.FailureMessage = null;
                    if (response.Status == WasmSplitJobStatus.GeneratingCollectPackage)
                    {
                        Job.CollectGamePath = null;
                        ClearCollectQrTexture();
                    }
                    ApplyJob(Job, response.Status == WasmSplitJobStatus.Splitting ? "已提交分包重试，服务端处理中…" : "已提交采集包重新生成…");
                }
                else SetInfo("重试已提交，正在确认服务端状态…");
                PollImmediately();
            });
        }

        void PollImmediately()
        {
            IsAutoPolling = true;
            stageKey = null;
            nextPollAt = EditorApplication.timeSinceStartup;
        }

        /// <param name="background">自动轮询为 true：不改状态文案，界面也不显示进度。</param>
        public void RefreshJob(bool background = false)
        {
            if (disposed || Job == null) return;
            if (background ? IsBusy : !PrepareForeground()) return;

            int operation;
            if (background)
            {
                currentOperation = ++operationSerial;
                operation = currentOperation;
            }
            else
            {
                operation = BeginOperation("查询任务");
            }

            pendingIsBackground = background;
            Pending = Client.GetJob(Job.SplitJobId, result => HandleJobResult(operation, result, background));
        }

        /// <summary>根据服务端成功版本记录恢复任务和所选版本；不需要重新上传 RPK。</summary>
        public void OpenJob(string jobId, string versionId = null)
        {
            if (string.IsNullOrEmpty(jobId) || !PrepareForeground() || !RequireConnection()) return;
            ResetTask();
            SelectedVersionId = versionId;
            selectNewestVersion = string.IsNullOrEmpty(versionId);
            int operation = BeginOperation("读取历史任务");
            Pending = Client.GetJob(jobId, result => HandleJobResult(operation, result, false));
        }

        public void StartFirstSplit()
        {
            if (!CanStartFirstSplit)
            {
                SetError("当前不能开始分包：请确认已连接、采集包就绪、已采集函数大于 0，且任务处于 COLLECTING 状态。");
                return;
            }
            if (!PrepareForeground()) return;

            int operation = BeginOperation("开始分包");
            IsAwaitingSplitStatus = true;
            Pending = Client.StartSplitFirst(Job.SplitJobId, result =>
            {
                if (!IsCurrent(operation, result)) return;

                if (!result.IsSuccess)
                {
                    Pending = null;
                    ResolveSplitFailure(result);
                    if (result.ErrorCode == "NO_COLLECT_DATA")
                        SetError("服务端还没有收到采集报告。请先在真机运行采集包完成采集，再点击开始分包。");
                    else if (result.ErrorCode == "NOT_COLLECTING")
                        SetError("任务已不在采集阶段，当前不能开始首次分包。");
                    else
                        SetError("开始分包失败：" + result.DescribeFailure());
                    return;
                }

                Pending = null;
                var response = WasmSplitApiClient.ParseJson<WasmSplitStartSplitResponse>(result);
                long reports = response != null ? response.CollectReports : 0;
                SetInfo("已提交分包，服务端正在处理；已冻结采集报告 " + reports + " 份。");
                selectNewestVersion = true;
                stageKey = null;
                IsAutoPolling = true;
                nextPollAt = EditorApplication.timeSinceStartup;
            });
        }

        /// <summary>基于 READY 版本做 miss 重拆分（需真机先上报过 miss）。</summary>
        public void StartMissResplit(string baseSplitGameVersionId)
        {
            if (!CanStartMissResplit || SelectedVersionId != baseSplitGameVersionId)
            {
                SetError("请在分包成功后选择一个可用的 READY 版本，再提交 miss 重拆分。");
                return;
            }
            if (!PrepareForeground()) return;

            int operation = BeginOperation("重新分包");
            IsAwaitingSplitStatus = true;
            Pending = Client.StartSplitWithBase(Job.SplitJobId, baseSplitGameVersionId, result =>
            {
                if (!IsCurrent(operation, result)) return;

                if (!result.IsSuccess)
                {
                    Pending = null;
                    ResolveSplitFailure(result);
                    if (result.ErrorCode == "NO_UNMERGED_MISS")
                        SetError("该版本没有未合并的 miss 上报，无法重拆分。请先在真机运行拆分包并等待 miss 回流。");
                    else if (result.ErrorCode == "BASE_VERSION_NOT_READY")
                        SetError("所选版本不是 READY 状态，无法作为重拆分基准。");
                    else if (result.ErrorCode == "NOT_SPLIT_SUCCEEDED")
                        SetError("任务不在 SPLIT_SUCCEEDED 状态，无法重拆分。");
                    else
                        SetError("重新分包失败：" + result.DescribeFailure());
                    return;
                }

                Pending = null;
                SetInfo("已提交重新分包，服务端处理中…");
                selectNewestVersion = true;
                stageKey = null;
                IsAutoPolling = true;
                nextPollAt = EditorApplication.timeSinceStartup;
            });
        }

        public void RefreshVersions()
        {
            RefreshVersions(false);
        }

        void RefreshVersions(bool background)
        {
            if (Job == null || (background ? IsBusy : !PrepareForeground())) return;

            string jobId = Job.SplitJobId;
            string status = Job.Status;
            int operation;
            if (background)
            {
                currentOperation = ++operationSerial;
                operation = currentOperation;
            }
            else operation = BeginOperation("查询分包版本");
            versionsOperation = operation;
            pendingIsBackground = background;
            Pending = Client.GetVersions(jobId, result =>
            {
                if (!IsCurrent(operation, result)) return;

                Pending = null;
                // 只记录已返回的查询；取消后保留下次查询机会，错误也不随每次状态轮询反复重发。
                versionsReadJobId = jobId;
                versionsReadStatus = status;
                if (!result.IsSuccess)
                {
                    if (Job.IsFailed)
                        SetError(DescribeFailedJob(Job) + "\n读取已有版本失败：" + result.DescribeFailure());
                    else HandleReadFailure(result);
                    return;
                }

                var list = WasmSplitApiClient.ParseJson<WasmSplitVersionList>(result);
                if (list == null || list.Versions == null)
                {
                    SetError((Job.IsFailed ? DescribeFailedJob(Job) + "\n" : string.Empty) + "暂时无法读取分包版本信息。");
                    return;
                }
                Versions = list.Versions;
                SelectDefaultVersion();

                if (Job.IsFailed)
                    SetError(DescribeFailedJob(Job));
                else if (!background)
                {
                    if (Versions.Count == 0)
                        SetInfo("当前任务还没有分包版本");
                    else if (SelectedVersion == null)
                        SetInfo("当前任务没有 READY 状态的版本");
                    else SetInfo("已获取 " + Versions.Count + " 个版本，当前选择任务内 v" + SelectedVersion.VersionNo);
                }
                RaiseChanged();
            });
        }

        public void SelectVersion(string versionId)
        {
            SelectedVersionId = versionId;
            if (VersionQrVersionId != versionId) ClearVersionQrTexture();
            RaiseChanged();
        }

        public void FetchCollectQrCode()
        {
            if (Job == null || !Job.HasCollectPackage || !PrepareForeground()) return;

            int operation = BeginOperation("获取采集包二维码");
            Pending = Client.GetPng(WasmSplitApiClient.CollectQrCodePath(Job.SplitJobId), "获取采集包二维码", result =>
            {
                if (!IsCurrent(operation, result)) return;

                Pending = null;
                if (!result.IsSuccess || result.BodyBytes == null || result.BodyBytes.Length == 0)
                {
                    SetError("获取采集包二维码失败：" + result.DescribeFailure());
                    return;
                }

                if (!WasmSplitQrCode.TryCreate(result.BodyBytes, out var texture, out var payload))
                {
                    SetError("二维码图片无法解码");
                    return;
                }

                DestroyImmediateTexture(CollectQrTexture);
                CollectQrTexture = texture;
                CollectQrPayload = payload;
                SetInfo("采集包二维码已更新");
            });
        }

        public void FetchVersionQrCode(string versionId)
        {
            if (Job == null || !IsReadyVersion(versionId) || !PrepareForeground()) return;

            int operation = BeginOperation("获取版本二维码");
            Pending = Client.GetPng(WasmSplitApiClient.VersionQrCodePath(Job.SplitJobId, versionId), "获取版本二维码", result =>
            {
                if (!IsCurrent(operation, result)) return;

                Pending = null;
                if (!result.IsSuccess || result.BodyBytes == null || result.BodyBytes.Length == 0)
                {
                    SetError("获取版本二维码失败：" + result.DescribeFailure());
                    return;
                }

                if (!WasmSplitQrCode.TryCreate(result.BodyBytes, out var texture, out var payload))
                {
                    SetError("二维码图片无法解码");
                    return;
                }

                DestroyImmediateTexture(VersionQrTexture);
                VersionQrTexture = texture;
                VersionQrPayload = payload;
                VersionQrVersionId = versionId;
                SetInfo("版本二维码已更新");
            });
        }

        public void DownloadCollectPackage(string destPath)
        {
            if (Job == null || !Job.HasCollectPackage || !PrepareForeground()) return;

            string partPath = CreateDownloadPartPath(destPath);
            int operation = BeginOperation("下载采集包");
            Pending = Client.DownloadCollectPackage(Job.SplitJobId, partPath, result =>
            {
                if (!IsCurrent(operation, result)) return;

                Pending = null;
                if (!result.IsSuccess)
                {
                    SetError("下载采集包失败：" + result.DescribeFailure());
                    return;
                }

                CommitDownload(partPath, destPath, "采集包");
            });
        }

        public void DownloadVersionPackage(string versionId, string destPath)
        {
            if (Job == null || !IsReadyVersion(versionId) || !PrepareForeground()) return;

            string partPath = CreateDownloadPartPath(destPath);
            int operation = BeginOperation("下载 debug 分包 RPK");
            Pending = Client.DownloadVersionPackage(Job.SplitJobId, versionId, partPath, result =>
            {
                if (!IsCurrent(operation, result)) return;

                Pending = null;
                if (!result.IsSuccess)
                {
                    SetError("下载 debug 分包 RPK 失败：" + result.DescribeFailure());
                    return;
                }

                CommitDownload(partPath, destPath, "debug 分包 RPK");
            });
        }

        public void DownloadReleaseVersionPackage(string versionId, string signingDirectory, string destPath)
        {
            if (Job == null || !IsReadyVersion(versionId) || !PrepareForeground() || !RequireConnection()) return;
            if (!WasmSplitSigningMaterial.TryLoadDirectory(signingDirectory, out var material, out var error))
            {
                SetError(error);
                return;
            }

            string partPath = CreateDownloadPartPath(destPath);
            int operation = BeginOperation("生成并下载 release RPK");
            // 材料仅用于这个版本的本次请求，不覆盖游戏级 debug 签名，也不改变任务或分包版本。
            Pending = Client.DownloadReleaseVersionPackage(Job.SplitJobId, versionId, material.PrivateKey, material.Certificate,
                partPath, result =>
                {
                    if (!IsCurrent(operation, result)) return;
                    Pending = null;
                    if (!result.IsSuccess)
                    {
                        SetError("生成 release RPK 失败：" + DescribeReleaseSigningFailure(result));
                        return;
                    }

                    CommitDownload(partPath, destPath, "release RPK");
                });
        }

        // release 发布包的签名材料来自版本详情中选择的目录，提示不指向 BuildProfile 签名目录。
        static string DescribeReleaseSigningFailure(WasmSplitApiResult result)
        {
            switch (result.ErrorCode)
            {
                case "SIGNING_KEY_MISSING": return "签名目录下缺少 " + WasmSplitSigningMaterial.PrivateKeyFileName + "。";
                case "SIGNING_CERT_MISSING": return "签名目录下缺少 " + WasmSplitSigningMaterial.CertificateFileName + "。";
                case "SIGNING_FILE_INVALID": return "签名目录下的 PEM 文件不可读取或超过 512 KiB。";
                case "SIGNING_UNAVAILABLE": return "服务端签名暂不可用，请稍后重试。";
                default: return result.DescribeFailure();
            }
        }

        static string CreateDownloadPartPath(string destPath) => destPath + "." + Guid.NewGuid().ToString("N") + ".part";

        // 临时文件与目标同目录；先验证包内容，再原子替换，不以删除旧文件作为替换的回退方案。
        void CommitDownload(string partPath, string destPath, string label)
        {
            // 标签以英文结尾时补一个空格，避免出现“RPK已保存到”。
            string gap = label.Length > 0 && label[label.Length - 1] < 0x80 ? " " : string.Empty;
            try
            {
                if (!WasmSplitRpkReader.TryValidateDownloadedPackage(partPath, out var error))
                {
                    SetError(label + gap + "校验失败：" + error + "（未替换目标文件，临时文件保留在 " + partPath + "）");
                    return;
                }
                if (File.Exists(destPath)) File.Replace(partPath, destPath, null);
                else File.Move(partPath, destPath);
                SetInfo(label + gap + "已保存到 " + destPath);
            }
            catch (Exception exception)
            {
                SetError(label + gap + "保存失败：" + exception.Message + "（临时文件保留在 " + partPath + "）");
            }
        }
        /// <summary>清空窗口中的任务上下文，不触碰服务端任务。</summary>
        public void ResetTask()
        {
            // 切换到新任务表单时，使旧任务的在途查询失效，避免旧回调重新填回摘要。
            RestoreCanceledHistoryQuery();
            currentOperation = ++operationSerial;
            Client.CancelAll();
            Pending = null;
            pendingIsBackground = false;
            Job = null;
            UploadBaseError = null;
            Versions = null;
            versionsReadJobId = versionsReadStatus = null;
            SelectedVersionId = null;
            IsAwaitingSplitStatus = false;
            IsAwaitingRetryStatus = false;
            selectNewestVersion = true;
            StopAutoPolling();
            ClearCollectQrTexture();
            ClearVersionQrTexture();
            StatusMessage = null;
            StatusIsError = false;
            RaiseChanged();
        }

        /// <summary>停止本地等待与自动轮询，不声称取消服务端任务。</summary>
        public void StopWaiting()
        {
            if (Pending != null)
            {
                RestoreCanceledHistoryQuery();
                currentOperation = ++operationSerial;
                Client.CancelAll();
                Pending = null;
            }

            StopAutoPolling();
            SetInfo("已停止本地等待。服务端任务不受影响。");
        }

        void HandleJobResult(int operation, WasmSplitApiResult result, bool background)
        {
            if (!IsCurrent(operation, result)) return;

            if (!result.IsSuccess)
            {
                Pending = null;
                // 失败后先停轮询，避免 nextPollAt 停在过去导致每帧重发。
                StopAutoPolling();
                HandleReadFailure(result);
                return;
            }

            var job = WasmSplitApiClient.ParseJson<WasmSplitJob>(result);
            if (job == null || string.IsNullOrEmpty(job.SplitJobId))
            {
                Pending = null;
                StopAutoPolling();
                SetError("暂时无法读取任务状态，请检查服务连接。");
                return;
            }

            Pending = null;
            bool wasAwaitingStatus = IsAwaitingSplitStatus || IsAwaitingRetryStatus;
            IsAwaitingSplitStatus = false;
            IsAwaitingRetryStatus = false;
            ApplyJob(job, wasAwaitingStatus ? "已确认任务状态：" + job.Status : null, background && !wasAwaitingStatus);
        }

        void ApplyJob(WasmSplitJob job, string message, bool preserveMessage = false)
        {
            bool sameJob = Job != null && Job.SplitJobId == job.SplitJobId;
            string previousStatus = Job != null ? Job.Status : null;
            string previousSplitGamePath = Job?.SplitGamePath;
            Job = job;

            if (job.IsFailed)
            {
                StopAutoPolling();
                if (!preserveMessage || previousStatus != job.Status)
                    SetError(DescribeFailedJob(job));
                // 重拆分失败不影响旧 READY 版本，重新打开任务也应能读取并下载它们。
                if (job.Status == WasmSplitJobStatus.SplitFailed &&
                    (versionsReadJobId != job.SplitJobId || versionsReadStatus != job.Status))
                    RefreshVersions(true);
                RaiseChanged();
                return;
            }

            if (job.Status == WasmSplitJobStatus.SplitSucceeded)
            {
                // 成功后仍有真机 miss 回流；持续刷新任务统计，产物变化时才重新读取版本。
                // 首次读取历史任务时没有旧产物，不应覆盖 OpenJob 指定的历史版本选择。
                bool artifactChanged = sameJob && !string.Equals(previousSplitGamePath, job.SplitGamePath, StringComparison.Ordinal);
                if (artifactChanged) selectNewestVersion = true;
                if (job.Disabled) StopAutoPolling();
                else ScheduleNextPoll(job.Status);
                if (previousStatus != job.Status || Versions == null || selectNewestVersion)
                    RefreshVersions(preserveMessage && previousStatus == job.Status && !artifactChanged);
                else if (!preserveMessage)
                    SetInfo(message ?? "任务状态已更新");
                RaiseChanged();
                return;
            }

            if (job.Status != WasmSplitJobStatus.GeneratingCollectPackage &&
                job.Status != WasmSplitJobStatus.Collecting &&
                job.Status != WasmSplitJobStatus.Splitting)
            {
                // 未识别状态保留原值，不默认成功，也不继续自动推进。
                StopAutoPolling();
                SetInfo("任务状态为 " + job.Status + "，暂无法继续处理。");
                return;
            }

            ScheduleNextPoll(job.Status);
            if (!preserveMessage || previousStatus != job.Status)
                SetInfo(message ?? DescribeJob(job));
            // 采集/生成/分包阶段也可能保留本任务的旧版本，进入任务和状态变化时读取。
            // 查询通过同一个 Pending 串行执行，不读取其他任务的 split-history。
            if (versionsReadJobId != job.SplitJobId || versionsReadStatus != job.Status || !preserveMessage)
                RefreshVersions(true);
            RaiseChanged();
        }

        static string DescribeFailedJob(WasmSplitJob job)
        {
            string failure = WasmSplitApiResult.DescribeServerFailure(job.FailureCode, job.FailureMessage) ?? "未知错误";
            return "服务端任务失败（" + job.Status + "）：" + failure;
        }

        string DescribeJob(WasmSplitJob job)
        {
            switch (job.Status)
            {
                case WasmSplitJobStatus.GeneratingCollectPackage:
                    return "服务端正在生成采集包…";
                case WasmSplitJobStatus.Collecting:
                    return job.HasCollectPackage
                        ? "采集包已就绪，可在真机运行采集；采集完成后点击开始分包"
                        : "服务端尚未返回采集包，请稍候。";
                case WasmSplitJobStatus.Splitting:
                    return "服务端正在分包…";
                default:
                    return "任务状态：" + job.Status;
            }
        }

        void ScheduleNextPoll(string status)
        {
            if (status != stageKey)
            {
                stageKey = status;
                // 真机采集和成功后的 miss 回流都没有阶段时限。
                stageDeadline = status == WasmSplitJobStatus.Collecting || status == WasmSplitJobStatus.SplitSucceeded
                    ? double.PositiveInfinity
                    : EditorApplication.timeSinceStartup + StageWaitTimeoutSeconds;
            }

            float interval;
            switch (status)
            {
                case WasmSplitJobStatus.GeneratingCollectPackage:
                    interval = GeneratingPollSeconds;
                    break;
                case WasmSplitJobStatus.Collecting:
                    interval = CollectingPollSeconds;
                    break;
                case WasmSplitJobStatus.Splitting:
                    interval = SplittingPollSeconds;
                    break;
                case WasmSplitJobStatus.SplitSucceeded:
                    interval = CompletedPollSeconds;
                    break;
                default:
                    StopAutoPolling();
                    return;
            }

            if (EditorApplication.timeSinceStartup >= stageDeadline)
            {
                StopAutoPolling();
                SetInfo("等待服务端处理超时。当前任务已保留，服务端任务不会被取消。");
                return;
            }

            IsAutoPolling = true;
            nextPollAt = EditorApplication.timeSinceStartup + interval;
        }

        void StopAutoPolling()
        {
            IsAutoPolling = false;
            stageKey = null;
            stageDeadline = 0d;
        }

        void SelectDefaultVersion()
        {
            if (Versions == null || Versions.Count == 0)
            {
                SelectedVersionId = null;
                return;
            }

            WasmSplitVersion best = null;
            foreach (var version in Versions)
            {
                if (!version.IsReady) continue;
                if (best == null || version.VersionNo > best.VersionNo) best = version;
            }

            if (best == null)
            {
                SelectedVersionId = null;
                return;
            }

            if (selectNewestVersion || SelectedVersion == null || !SelectedVersion.IsReady)
                SelectVersion(best.SplitGameVersionId);
            selectNewestVersion = false;
        }

        bool IsReadyVersion(string versionId)
        {
            var version = Versions?.Find(item => item.SplitGameVersionId == versionId);
            return version != null && version.IsReady;
        }

        // 用户操作优先于自动查询。先使旧回调失效，再取消后台请求，不能静默吞掉点击。
        bool PrepareForeground()
        {
            if (disposed || IsForegroundBusy) return false;
            if (Pending != null)
            {
                currentOperation = ++operationSerial;
                Client.CancelAll();
                Pending = null;
            }
            pendingIsBackground = false;
            return true;
        }

        bool RequireConnection()
        {
            if (IsConnected) return true;
            SetError("尚未连接服务端，请等待自动连接或点击重试连接。");
            return false;
        }

        void ResolveSplitFailure(WasmSplitApiResult result)
        {
            // 明确的业务拒绝没有改变状态；超时/5xx 则先查询，禁止盲目重发非幂等请求。
            bool rejected = result.HttpStatus >= 400 && result.HttpStatus < 500 && result.HttpStatus != 408;
            IsAwaitingSplitStatus = !rejected;
            if (!rejected)
            {
                selectNewestVersion = true;
                IsAutoPolling = true;
                stageKey = null;
                nextPollAt = EditorApplication.timeSinceStartup;
            }
        }

        void HandleReadFailure(WasmSplitApiResult result)
        {
            if (result.IsRateLimited)
                SetError("服务端请求繁忙（429），请稍后再试。");
            else if (result.IsServerError)
                SetError("服务端错误：" + result.DescribeFailure());
            else
                SetError(result.DescribeFailure());
        }

        int BeginOperation(string message)
        {
            currentOperation = ++operationSerial;
            pendingIsBackground = false;
            StatusMessage = message + "…";
            StatusIsError = false;
            RaiseChanged();
            return currentOperation;
        }

        bool IsCurrent(int operation, WasmSplitApiResult result)
        {
            if (operation != currentOperation) return false;
            if (result != null && result.IsCanceled)
            {
                RestoreCanceledHistoryQuery();
                Pending = null;
                RaiseChanged();
                return false;
            }
            return true;
        }

        void SetInfo(string message)
        {
            if (StatusMessage == message && !StatusIsError) return;
            StatusMessage = message;
            StatusIsError = false;
            RaiseChanged();
        }

        void SetError(string message)
        {
            if (StatusMessage == message && StatusIsError) return;
            StatusMessage = message;
            StatusIsError = true;
            RaiseChanged();
        }

        void RaiseChanged()
        {
            if (disposed) return;
            onChanged?.Invoke();
        }

        static void DestroyImmediateTexture(Texture2D texture)
        {
            if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
        }

        void ClearCollectQrTexture()
        {
            DestroyImmediateTexture(CollectQrTexture);
            CollectQrTexture = null;
            CollectQrPayload = null;
        }

        void ClearVersionQrTexture()
        {
            DestroyImmediateTexture(VersionQrTexture);
            VersionQrTexture = null;
            VersionQrPayload = null;
            VersionQrVersionId = null;
        }
    }
}
