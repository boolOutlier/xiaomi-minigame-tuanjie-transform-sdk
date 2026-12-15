using System.Collections.Generic;
using Newtonsoft.Json;

namespace miqgame.editor.WasmSplit
{
    // 字段名与小米《对外 API 接口文档》v2.0 保持一致。
    public static class WasmSplitJobStatus
    {
        public const string GeneratingCollectPackage = "GENERATING_COLLECT_PACKAGE";
        public const string Collecting = "COLLECTING";
        public const string Splitting = "SPLITTING";
        public const string SplitSucceeded = "SPLIT_SUCCEEDED";
        public const string GenerateFailed = "GENERATE_FAILED";
        public const string SplitFailed = "SPLIT_FAILED";
    }

    public static class WasmSplitVersionStatus
    {
        public const string Creating = "CREATING";
        public const string Ready = "READY";
        public const string Failed = "FAILED";
    }

    public sealed class WasmSplitHealthResponse
    {
        [JsonProperty("status")] public string Status;
        [JsonProperty("instanceId")] public string InstanceId;
        [JsonProperty("database")] public string Database;
        [JsonProperty("objectStore")] public string ObjectStore;
        [JsonProperty("tools")] public string Tools;
        [JsonProperty("time")] public string Time;
    }

    public sealed class WasmSplitSignatureResponse
    {
        [JsonProperty("gameId")] public string GameId;
        [JsonProperty("status")] public string Status;
        [JsonProperty("certificateSha256")] public string CertificateSha256;
    }

    public sealed class WasmSplitJobStats
    {
        [JsonProperty("totalFuncNum")] public long? TotalFuncNum;
        [JsonProperty("mainPkgFuncNum")] public long? MainPkgFuncNum;
        [JsonProperty("missFuncNum")] public long? MissFuncNum;
        [JsonProperty("collectedFuncNum")] public long? CollectedFuncNum;
        [JsonProperty("newFuncNum")] public long? NewFuncNum;
        [JsonProperty("historyFuncNum")] public long? HistoryFuncNum;
        [JsonProperty("statsVersion")] public long? StatsVersion;
    }

    public sealed class WasmSplitJob
    {
        [JsonProperty("splitJobId")] public string SplitJobId;
        [JsonProperty("packageName")] public string PackageName;
        [JsonProperty("gamePackageId")] public string GamePackageId;
        [JsonProperty("gamePackageKey")] public string GamePackageKey;
        [JsonProperty("packageSha256")] public string PackageSha256;
        [JsonProperty("developerVersion")] public string DeveloperVersion;
        [JsonProperty("baseSplitGameVersionId")] public string BaseSplitGameVersionId;
        [JsonProperty("status")] public string Status;
        [JsonProperty("disabled")] public bool Disabled;
        [JsonProperty("storageNamespace")] public string StorageNamespace;
        [JsonProperty("collectGamePath")] public string CollectGamePath;
        [JsonProperty("intermediatePath")] public string IntermediatePath;
        [JsonProperty("splitGamePath")] public string SplitGamePath;
        [JsonProperty("totalFuncNum")] public long? TotalFuncNum;
        [JsonProperty("mainPkgFuncNum")] public long? MainPkgFuncNum;
        [JsonProperty("missFuncNum")] public long? MissFuncNum;
        [JsonProperty("collectedFuncNum")] public long? CollectedFuncNum;
        [JsonProperty("newFuncNum")] public long? NewFuncNum;
        [JsonProperty("historyFuncNum")] public long? HistoryFuncNum;
        [JsonProperty("statsVersion")] public long? StatsVersion;
        [JsonProperty("lastUsedToolsVersion")] public string LastUsedToolsVersion;
        [JsonProperty("lastCollectTime")] public string LastCollectTime;
        [JsonProperty("failureCode")] public string FailureCode;
        [JsonProperty("failureMessage")] public string FailureMessage;
        [JsonProperty("createdAt")] public string CreatedAt;
        [JsonProperty("updatedAt")] public string UpdatedAt;
        [JsonProperty("stats")] public WasmSplitJobStats Stats;

        [JsonIgnore] public bool HasCollectPackage => !string.IsNullOrEmpty(CollectGamePath);

        [JsonIgnore]
        public bool IsFailed => Status == WasmSplitJobStatus.GenerateFailed || Status == WasmSplitJobStatus.SplitFailed;
    }

    public sealed class WasmSplitVersion
    {
        [JsonProperty("splitGameVersionId")] public string SplitGameVersionId;
        [JsonProperty("splitJobId")] public string SplitJobId;
        [JsonProperty("versionNo")] public int VersionNo;
        [JsonProperty("sourceType")] public string SourceType;
        [JsonProperty("baseSplitGameVersionId")] public string BaseSplitGameVersionId;
        [JsonProperty("splitGamePath")] public string SplitGamePath;
        [JsonProperty("originalCollectKey")] public string OriginalCollectKey;
        [JsonProperty("totalFuncNum")] public long TotalFuncNum;
        [JsonProperty("mainPkgFuncNum")] public long MainPkgFuncNum;
        [JsonProperty("wasmSha256Tool")] public string WasmSha256Tool;
        [JsonProperty("toolsVersion")] public string ToolsVersion;
        [JsonProperty("disabled")] public bool Disabled;
        [JsonProperty("status")] public string Status;
        [JsonProperty("createdAt")] public string CreatedAt;

        [JsonIgnore] public bool IsReady => Status == WasmSplitVersionStatus.Ready && !Disabled;
    }

    public sealed class WasmSplitVersionList
    {
        [JsonProperty("versions")] public List<WasmSplitVersion> Versions;
    }

    public sealed class WasmSplitHistoryVersion
    {
        [JsonProperty("splitGameVersionId")] public string SplitGameVersionId;
        [JsonProperty("splitJobId")] public string SplitJobId;
        [JsonProperty("versionNo")] public int VersionNo;
        [JsonProperty("sourceType")] public string SourceType;
        [JsonProperty("baseSplitGameVersionId")] public string BaseSplitGameVersionId;
        [JsonProperty("packageName")] public string PackageName;
        [JsonProperty("packageSha256")] public string PackageSha256;
        [JsonProperty("packageSha256Short")] public string PackageSha256Short;
        [JsonProperty("developerVersion")] public string DeveloperVersion;
        [JsonProperty("totalFuncNum")] public long? TotalFuncNum;
        [JsonProperty("collectedFuncNum")] public long? CollectedFuncNum;
        [JsonProperty("toolsVersion")] public string ToolsVersion;
        [JsonProperty("createdAt")] public string CreatedAt;
    }

    public sealed class WasmSplitHistoryVersionList
    {
        [JsonProperty("items")] public List<WasmSplitHistoryVersion> Items;
        [JsonProperty("nextCursor")] public string NextCursor;
    }

    public sealed class WasmSplitRetryResponse
    {
        [JsonProperty("splitJobId")] public string SplitJobId;
        [JsonProperty("status")] public string Status;
        [JsonProperty("retryStage")] public string RetryStage;
        [JsonProperty("baseSplitGameVersionId")] public string BaseSplitGameVersionId;
    }

    public sealed class WasmSplitStartSplitResponse
    {
        [JsonProperty("splitJobId")] public string SplitJobId;
        [JsonProperty("status")] public string Status;
        [JsonProperty("collectReports")] public long CollectReports;
        [JsonProperty("sourceType")] public string SourceType;
        [JsonProperty("baseSplitGameVersionId")] public string BaseSplitGameVersionId;
        [JsonProperty("missFunctions")] public long MissFunctions;
    }

    public sealed class WasmSplitErrorBody
    {
        [JsonProperty("error")] public WasmSplitErrorDetail Error;
    }

    public sealed class WasmSplitErrorDetail
    {
        [JsonProperty("code")] public string Code;
        [JsonProperty("message")] public string Message;
    }

    public sealed class WasmSplitManifest
    {
        [JsonProperty("package")] public string Package;
        [JsonProperty("versionName")] public string VersionName;
        [JsonProperty("versionCode")] public string VersionCode;
    }
}
