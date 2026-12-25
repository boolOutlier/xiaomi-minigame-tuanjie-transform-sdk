using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine.Networking;

namespace miqgame.editor.WasmSplit
{
    public sealed class WasmSplitApiResult
    {
        public long HttpStatus;
        public bool IsSuccess;
        public bool IsCanceled;
        public string TransportError;
        public string BodyText;
        public byte[] BodyBytes;
        public string ErrorCode;
        public string ErrorMessage;

        public bool IsRateLimited => HttpStatus == 429;
        public bool IsServerError => HttpStatus >= 500 && HttpStatus <= 599;

        public string DescribeFailure()
        {
            if (IsCanceled) return "已停止等待";
            if (!string.IsNullOrEmpty(TransportError)) return "网络错误：" + TransportError;
            return DescribeServerFailure(ErrorCode, ErrorMessage) ?? "HTTP " + HttpStatus;
        }

        public static string DescribeServerFailure(string code, string message)
        {
            // 已识别错误只展示本地说明，避免服务端原文中的接口路径进入窗口或日志。
            string hint = FailureHint(code);
            if (!string.IsNullOrEmpty(hint)) return hint;
            if (!string.IsNullOrEmpty(code))
                return string.IsNullOrEmpty(message) ? code : code + "：" + message;
            return string.IsNullOrEmpty(message) ? null : message;
        }

        static string FailureHint(string code)
        {
            switch (code)
            {
                case "SYMBOLS_MISSING": return "RPK 缺少 symbol 文件，请在构建中保留符号文件后重新上传。";
                case "PACKAGE_INVALID": return "本次产物不是可读取的 RPK，请在 BuildProfile 重新构建整包。";
                case "PACKAGE_ALREADY_SPLIT": return "该 RPK 已经过分包，请在 BuildProfile 重新构建原始整包。";
                case "PACKAGE_MANIFEST_INVALID": return "服务端未能从 RPK 的 manifest.json 读取包名。";
                case "PACKAGE_NAME_INVALID": return "manifest 中的 package 不符合服务端包名规则。";
                case "BASE_VERSION_NOT_READY": return "基准版本已不可用，请重新选择成功分包版本。";
                case "BASE_VERSION_PACKAGE_MISMATCH": return "本次构建与增量基准的包名不同，请重新选择同包名的基准版本。";
                case "BASE_VERSION_NO_COLLECT": return "基准版本缺少原始采集快照，请选择其他成功分包版本。";
                case "NOT_RETRYABLE": return "任务状态已变化，当前不能重试；正在重新确认任务状态。";
                case "RETRY_NOT_POSSIBLE": return "当前任务缺少可用于重试的采集数据或增量基线。";
                case "NO_UNMERGED_MISS": return "当前版本没有待合并的 miss 上报。";
                case "GAME_BOUND_TO_OTHER_PACKAGE": return "当前工程 ID 已绑定其他游戏包名，请检查 BuildProfile 的包名配置。";
                case "SIGNING_KEY_MISSING": return "签名材料缺少 private.pem，请检查 BuildProfile 的签名目录。";
                case "SIGNING_CERT_MISSING": return "签名材料缺少 certificate.pem，请检查 BuildProfile 的签名目录。";
                case "SIGNING_FILE_INVALID": return "签名文件不可读取或超过 512 KiB，请检查 BuildProfile 的签名目录。";
                case "INVALID_SIGNING_MATERIAL": return "签名私钥或证书无效，请确认 PEM 格式、RSA 私钥及证书公钥匹配。";
                case "SIGNING_MATERIAL_REQUIRED": return "服务端要求当前游戏的签名材料，请在 BuildProfile 配置签名文件目录并重新构建。";
                case "SIGNING_UNAVAILABLE": return "服务端尚未启用签名上传能力，请联系服务端处理。";
                default: return null;
            }
        }
    }

    public sealed class WasmSplitRequest
    {
        public UnityWebRequest Request;
        public string Label;
        public bool IsDone;
        public bool IsCanceled;

        public float Progress
        {
            get
            {
                if (Request == null || IsDone) return 0f;
                float progress = Request.method == UnityWebRequest.kHttpVerbGET
                    ? Request.downloadProgress
                    : Request.uploadProgress;
                return progress > 0f ? progress : 0f;
            }
        }
    }

    /// <summary>
    /// 小米 WASM 分包服务的 HTTP 客户端。所有请求经 UnityWebRequest 发出，
    /// 完成回调在编辑器主线程触发，调用方无需自建调度器。
    /// </summary>
    public sealed class WasmSplitApiClient : IDisposable
    {
        public const string ServiceBaseUrl = "https://production-unity-wasm-split.s.migames.com";
        public const string ApiPrefix = "/api/wasm-split";
        public const string HealthPath = "/healthz";
        public const string JobsPath = ApiPrefix + "/jobs";
        public const string SplitHistoryPath = ApiPrefix + "/split-history";

        const int JsonTimeoutSeconds = 60;
        const int UploadTimeoutSeconds = 1800;
        const int DownloadTimeoutSeconds = 1800;
        const int MaxErrorBodyBytes = 4096;

        readonly List<WasmSplitRequest> activeRequests = new List<WasmSplitRequest>();

        public string BaseUrl { get; private set; }
        public static bool TryNormalizeBaseUrl(string raw, out string normalized, out string error)
        {
            normalized = null;
            error = null;

            string value = (raw ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                error = "请填写服务端地址";
                return false;
            }

            if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                error = "地址需以 http:// 或 https:// 开头";
                return false;
            }

            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host))
            {
                error = "地址格式不正确";
                return false;
            }

            normalized = value.TrimEnd('/');
            return true;
        }

        public void SetBaseUrl(string baseUrl)
        {
            BaseUrl = baseUrl;
        }

        // 以下是服务端端点与当前操作的一一映射，路径前缀统一在 BuildUrl 中拼接。
        public static string JobPath(string jobId)
        {
            return JobsPath + "/" + Escape(jobId);
        }

        public static string StartSplitPath(string jobId)
        {
            return JobPath(jobId) + "/start-split";
        }

        public static string VersionsPath(string jobId)
        {
            return JobPath(jobId) + "/versions";
        }

        public static string CollectPackagePath(string jobId)
        {
            return JobPath(jobId) + "/collect-package";
        }

        public static string CollectQrCodePath(string jobId)
        {
            return JobPath(jobId) + "/collect-qrcode.png";
        }

        public static string VersionPackagePath(string jobId, string versionId)
        {
            return VersionsPath(jobId) + "/" + Escape(versionId) + "/package";
        }

        public static string ReleaseVersionPackagePath(string jobId, string versionId)
        {
            return VersionsPath(jobId) + "/" + Escape(versionId) + "/release-package";
        }

        public static string VersionQrCodePath(string jobId, string versionId)
        {
            return VersionsPath(jobId) + "/" + Escape(versionId) + "/qrcode.png";
        }

        public WasmSplitRequest Health(Action<WasmSplitApiResult> done)
        {
            var request = UnityWebRequest.Get(BuildUrl(HealthPath));
            request.timeout = JsonTimeoutSeconds;
            return Dispatch(request, "服务探活", done, FinishJson);
        }

        public WasmSplitRequest RetryJob(string jobId, Action<WasmSplitApiResult> done)
        {
            var request = new UnityWebRequest(BuildUrl(JobPath(jobId) + "/retry"), UnityWebRequest.kHttpVerbPOST);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.timeout = JsonTimeoutSeconds;
            return Dispatch(request, "重试任务", done, FinishJson);
        }

        public WasmSplitRequest GetSplitHistory(string gameId, string packageName, string cursor, Action<WasmSplitApiResult> done)
        {
            if (string.IsNullOrWhiteSpace(gameId))
                throw new ArgumentException("查询分包历史必须提供当前工程的 gameId", nameof(gameId));
            string path = SplitHistoryPath + "?gameId=" + Escape(gameId) + "&packageName=" + Escape(packageName) + "&limit=20";
            if (!string.IsNullOrEmpty(cursor)) path += "&cursor=" + Escape(cursor);
            return GetJson(path, "读取成功分包历史", done);
        }

        public WasmSplitRequest UploadGameSignature(string gameId, byte[] privateKey, byte[] certificate,
            Action<WasmSplitApiResult> done)
        {
            if (string.IsNullOrWhiteSpace(gameId))
                throw new ArgumentException("上传签名必须提供当前工程的 gameId", nameof(gameId));
            var sections = CreateSigningSections(privateKey, certificate);
            var request = UnityWebRequest.Post(BuildUrl(ApiPrefix + "/games/" + Escape(gameId) + "/signature"), sections);
            request.timeout = JsonTimeoutSeconds;
            return Dispatch(request, "上传游戏签名", done, FinishJson);
        }

        public WasmSplitRequest CreateJob(string gameId, string developerVersion, byte[] packageBytes,
            string packageFileName, Action<WasmSplitApiResult> done, string baseSplitGameVersionId = null)
        {
            if (string.IsNullOrWhiteSpace(gameId))
                throw new ArgumentException("创建分包任务必须提供当前工程的 gameId", nameof(gameId));
            var sections = new List<IMultipartFormSection>
            {
                new MultipartFormDataSection("gameId", gameId),
            };
            if (!string.IsNullOrEmpty(developerVersion))
                sections.Add(new MultipartFormDataSection("developerVersion", developerVersion));
            if (!string.IsNullOrEmpty(baseSplitGameVersionId))
                sections.Add(new MultipartFormDataSection("baseSplitGameVersionId", baseSplitGameVersionId));
            sections.Add(new MultipartFormFileSection("package", packageBytes, packageFileName,
                "application/octet-stream"));

            var request = UnityWebRequest.Post(BuildUrl(JobsPath), sections);
            request.timeout = UploadTimeoutSeconds;
            return Dispatch(request, "上传游戏包", done, FinishJson);
        }

        public WasmSplitRequest GetJob(string jobId, Action<WasmSplitApiResult> done)
        {
            return GetJson(JobPath(jobId), "查询任务", done);
        }

        public WasmSplitRequest StartSplitFirst(string jobId, Action<WasmSplitApiResult> done)
        {
            // start-split 不幂等，只在用户明确点击时调用一次。
            var request = new UnityWebRequest(BuildUrl(StartSplitPath(jobId)), UnityWebRequest.kHttpVerbPOST);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.timeout = JsonTimeoutSeconds;
            return Dispatch(request, "开始分包", done, FinishJson);
        }

        public WasmSplitRequest StartSplitWithBase(string jobId, string baseSplitGameVersionId,
            Action<WasmSplitApiResult> done)
        {
            // miss 重拆分：body 指定基准版本，要求该版本 READY 且存在未合并 miss。
            string body = JsonConvert.SerializeObject(new { baseSplitGameVersionId });
            var request = new UnityWebRequest(BuildUrl(StartSplitPath(jobId)), UnityWebRequest.kHttpVerbPOST);
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = JsonTimeoutSeconds;
            return Dispatch(request, "重新分包", done, FinishJson);
        }

        public WasmSplitRequest GetVersions(string jobId, Action<WasmSplitApiResult> done)
        {
            return GetJson(VersionsPath(jobId), "查询分包版本", done);
        }

        public WasmSplitRequest GetPng(string path, string label, Action<WasmSplitApiResult> done)
        {
            var request = UnityWebRequest.Get(BuildUrl(path));
            request.timeout = JsonTimeoutSeconds;
            return Dispatch(request, label, done, FinishJson);
        }

        public WasmSplitRequest DownloadCollectPackage(string jobId, string destPath, Action<WasmSplitApiResult> done)
        {
            return DownloadToFile(CollectPackagePath(jobId), destPath, "下载采集包", done);
        }

        public WasmSplitRequest DownloadVersionPackage(string jobId, string versionId, string destPath,
            Action<WasmSplitApiResult> done)
        {
            return DownloadToFile(VersionPackagePath(jobId, versionId), destPath, "下载 debug 分包 RPK", done);
        }

        public WasmSplitRequest DownloadReleaseVersionPackage(string jobId, string versionId, byte[] privateKey,
            byte[] certificate, string destPath, Action<WasmSplitApiResult> done)
        {
            var request = UnityWebRequest.Post(BuildUrl(ReleaseVersionPackagePath(jobId, versionId)),
                CreateSigningSections(privateKey, certificate));
            // POST 的默认内存下载器替换为文件下载器，发布包不整包驻留内存。
            request.downloadHandler.Dispose();
            return DownloadToFile(request, destPath, "生成并下载 release RPK", done);
        }

        static List<IMultipartFormSection> CreateSigningSections(byte[] privateKey, byte[] certificate)
        {
            if (privateKey == null || privateKey.Length == 0 || privateKey.Length > WasmSplitSigningMaterial.MaxPemBytes)
                throw new ArgumentException("签名私钥必须非空且不超过 512 KiB", nameof(privateKey));
            if (certificate == null || certificate.Length == 0 || certificate.Length > WasmSplitSigningMaterial.MaxPemBytes)
                throw new ArgumentException("签名证书必须非空且不超过 512 KiB", nameof(certificate));
            return new List<IMultipartFormSection>
            {
                new MultipartFormFileSection("privateKey", privateKey, "private.pem", "application/x-pem-file"),
                new MultipartFormFileSection("certificate", certificate, "certificate.pem", "application/x-pem-file"),
            };
        }

        public static T ParseJson<T>(WasmSplitApiResult result) where T : class
        {
            if (result == null || !result.IsSuccess || string.IsNullOrEmpty(result.BodyText)) return null;
            try
            {
                return JsonConvert.DeserializeObject<T>(result.BodyText);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public void CancelAll()
        {
            foreach (var handle in activeRequests.ToArray())
            {
                handle.IsCanceled = true;
                if (handle.Request != null) handle.Request.Abort();
            }
            activeRequests.Clear();
        }

        public void Dispose()
        {
            CancelAll();
        }

        WasmSplitRequest GetJson(string path, string label, Action<WasmSplitApiResult> done)
        {
            var request = UnityWebRequest.Get(BuildUrl(path));
            request.timeout = JsonTimeoutSeconds;
            return Dispatch(request, label, done, FinishJson);
        }

        WasmSplitRequest DownloadToFile(string path, string destPath, string label, Action<WasmSplitApiResult> done)
        {
            var request = new UnityWebRequest(BuildUrl(path), UnityWebRequest.kHttpVerbGET);
            return DownloadToFile(request, destPath, label, done);
        }

        WasmSplitRequest DownloadToFile(UnityWebRequest request, string destPath, string label, Action<WasmSplitApiResult> done)
        {
            request.downloadHandler = new DownloadHandlerFile(destPath);
            request.timeout = DownloadTimeoutSeconds;

            return Dispatch(request, label, result =>
            {
                if (!result.IsSuccess) DeleteFileQuietly(destPath);
                done?.Invoke(result);
            }, (req, result) =>
            {
                if (result.IsCanceled)
                {
                    DeleteFileQuietly(destPath);
                    return result;
                }

                string contentType = (req.GetResponseHeader("Content-Type") ?? string.Empty).Trim();
                bool isErrorDocument = contentType.IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                    contentType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0;
                bool codeOk = result.HttpStatus == 200 && string.IsNullOrEmpty(result.TransportError) &&
                    !isErrorDocument;
                if (!codeOk)
                {
                    // DownloadHandlerFile 会把错误正文写进目标文件，解析后删除，避免落成假 RPK。
                    result.BodyText = ReadFilePrefix(destPath, MaxErrorBodyBytes);
                    FillError(result, result.BodyText);
                    if (result.HttpStatus == 200 && isErrorDocument)
                        result.ErrorMessage = "服务端返回了文本或错误文档，未下载到有效 RPK。";
                    DeleteFileQuietly(destPath);
                }

                // 这里只判定传输结果；调用方在请求释放文件句柄后验证 ZIP/RPK，再替换正式文件。
                result.IsSuccess = codeOk;
                return result;
            });
        }

        WasmSplitRequest Dispatch(UnityWebRequest request, string label,
            Action<WasmSplitApiResult> done, Func<UnityWebRequest, WasmSplitApiResult, WasmSplitApiResult> finish)
        {
            var handle = new WasmSplitRequest { Request = request, Label = label };
            activeRequests.Add(handle);

            UnityWebRequestAsyncOperation operation;
            try
            {
                operation = request.SendWebRequest();
            }
            catch (Exception exception)
            {
                handle.IsDone = true;
                activeRequests.Remove(handle);
                request.Dispose();
                var failure = new WasmSplitApiResult { TransportError = exception.Message };
                // 保持异步回调，避免 Pending = Dispatch(...) 覆盖同步失败处理的结果。
                CompleteOnNextEditorUpdate(() => done?.Invoke(failure));
                return handle;
            }
            operation.completed += _ =>
            {
                handle.IsDone = true;
                activeRequests.Remove(handle);

                var result = new WasmSplitApiResult
                {
                    HttpStatus = request.responseCode,
                    IsCanceled = handle.IsCanceled,
                };

                if (!handle.IsCanceled)
                {
                    var unityResult = request.result;
                    if (unityResult == UnityWebRequest.Result.ConnectionError ||
                        unityResult == UnityWebRequest.Result.DataProcessingError)
                        result.TransportError = request.error;
                }

                try
                {
                    finish?.Invoke(request, result);
                }
                finally
                {
                    request.Dispose();
                }

                CompleteOnNextEditorUpdate(() => done?.Invoke(result));
            };

            return handle;
        }

        static void CompleteOnNextEditorUpdate(Action complete)
        {
            // delayCall 依赖 Inspector 更新，浮动窗口/后台编辑器可能已收到响应却迟迟不执行。
            // update 不依赖 Inspector，仍延迟一个回合，保证调用方已保存 Pending。
            EditorApplication.CallbackFunction nextUpdate = null;
            nextUpdate = () =>
            {
                EditorApplication.update -= nextUpdate;
                complete();
            };
            EditorApplication.update += nextUpdate;
        }

        static WasmSplitApiResult FinishJson(UnityWebRequest request, WasmSplitApiResult result)
        {
            var buffer = request.downloadHandler as DownloadHandlerBuffer;
            if (buffer != null)
            {
                result.BodyText = buffer.text;
                result.BodyBytes = buffer.data;
            }

            bool codeOk = result.HttpStatus >= 200 && result.HttpStatus < 300;
            result.IsSuccess = codeOk && string.IsNullOrEmpty(result.TransportError) && !result.IsCanceled;

            if (!result.IsSuccess && !result.IsCanceled)
                FillError(result, result.BodyText);

            return result;
        }

        static void FillError(WasmSplitApiResult result, string bodyText)
        {
            if (string.IsNullOrEmpty(bodyText))
            {
                if (string.IsNullOrEmpty(result.TransportError) && string.IsNullOrEmpty(result.ErrorMessage))
                    result.ErrorMessage = "HTTP " + result.HttpStatus;
                return;
            }

            try
            {
                var body = JsonConvert.DeserializeObject<WasmSplitErrorBody>(bodyText);
                if (body != null && body.Error != null && !string.IsNullOrEmpty(body.Error.Code))
                {
                    result.ErrorCode = body.Error.Code;
                    result.ErrorMessage = body.Error.Message;
                    return;
                }
            }
            catch (JsonException)
            {
                // 非 JSON 错误正文按短文本展示，不吞掉原始信息。
            }

            result.ErrorMessage = bodyText.Length > 300 ? bodyText.Substring(0, 300) : bodyText;
        }

        string BuildUrl(string path)
        {
            if (string.IsNullOrEmpty(BaseUrl))
                throw new InvalidOperationException("服务端地址未设置");
            return BaseUrl + path;
        }

        static string Escape(string value)
        {
            return Uri.EscapeDataString(value ?? string.Empty);
        }

        static string ReadFilePrefix(string path, int maxBytes)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var buffer = new byte[Math.Min(maxBytes, (int)Math.Min(maxBytes, stream.Length))];
                    int read = stream.Read(buffer, 0, buffer.Length);
                    return read > 0 ? Encoding.UTF8.GetString(buffer, 0, read) : string.Empty;
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        static void DeleteFileQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // 删除失败不覆盖原始错误，临时文件残留可人工清理。
            }
        }
    }
}
