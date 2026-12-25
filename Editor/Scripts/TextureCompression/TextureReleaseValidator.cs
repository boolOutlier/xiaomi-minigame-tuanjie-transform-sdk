using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace miqgame.editor
{
    internal static class TextureReleaseValidator
    {
        private static readonly Regex Sha256 = new Regex(@"\A[0-9a-f]{64}\z");

        internal static bool IsRunning { get; private set; }

        internal static void SelectManifest(string cdnRoot)
        {
            if (IsRunning)
                return;
            string path = EditorUtility.OpenFilePanel("选择 minigame/texture-release-check.json", "", "json");
            if (string.IsNullOrEmpty(path))
                return;
            if (Path.GetFileName(path) != TextureReleaseManifest.FileName)
            {
                Debug.LogError("请选择本次构建或独立处理生成的 texture-release-check.json。");
                return;
            }

            string json;
            try
            {
                json = File.ReadAllText(path);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Debug.LogError("无法读取纹理发布清单。" + error.Message);
                return;
            }

            IsRunning = true;
            var runner = new CoroutineRunner(() => IsRunning = false);
            runner.StartCoroutine(Verify(json, () => cdnRoot, null, error =>
            {
                if (error == null)
                    Debug.Log("远程纹理资源校验通过。" + path);
                else
                    Debug.LogError("远程纹理资源校验失败。" + error);
            }));
        }

        internal static IEnumerator Verify(string json, Func<string> projectCdnRoot,
            Action<string, float> progress, Action<string> result)
        {
            TextureReleaseManifest manifest = null;
            string error = null;
            try
            {
                manifest = ReadManifest(json, projectCdnRoot);
            }
            catch (Exception ex)
            {
                error = $"无法校验远程纹理发布清单。{ex.Message}";
            }

            if (manifest != null)
            {
                string releaseUrl = $"{manifest.cdnRoot}/{TextureReleaseManifest.ReleaseFolder}/{manifest.release}";
                for (var index = 0; index < manifest.files.Length; index++)
                {
                    var file = manifest.files[index];
                    string relativeUrl = string.Join("/", file.path.Split('/').Select(Uri.EscapeDataString));
                    yield return VerifyFile(releaseUrl + "/" + relativeUrl, file, message => error = message);
                    if (error != null)
                        break;

                    progress?.Invoke($"已校验远程纹理资源 {index + 1}/{manifest.files.Length} · {file.path}",
                        (index + 1f) / manifest.files.Length);
                }
            }

            TextureProcessReport.Verified(manifest, error);
            result(error);
        }

        private static TextureReleaseManifest ReadManifest(string json, Func<string> projectCdnRoot)
        {
            var manifest = JsonUtility.FromJson<TextureReleaseManifest>(json);
            if (manifest == null || manifest.version != TextureReleaseManifest.CurrentVersion ||
                !IsHash(manifest.release) || manifest.files == null || manifest.files.Length == 0)
                throw new InvalidDataException("远程纹理发布清单的版本或内容无效。");

            string cdnRoot = TextureReleaseManifest.NormalizeCdnRoot(projectCdnRoot());
            if (TextureReleaseManifest.NormalizeCdnRoot(manifest.cdnRoot) != cdnRoot)
                throw new InvalidDataException("发布清单的 CDN 根地址与当前项目的远程纹理设置不一致。");
            manifest.cdnRoot = cdnRoot;

            var paths = new HashSet<string>(StringComparer.Ordinal);
            bool hasManifest = false;
            foreach (var file in manifest.files)
            {
                if (file == null || !TextureReleaseManifest.IsResourcePath(file.path) || !paths.Add(file.path))
                    throw new InvalidDataException($"远程纹理资源路径无效或重复。{file?.path}");
                if (!IsHash(file.sha256) || file.bytes < 0)
                    throw new InvalidDataException($"远程纹理资源的大小或 SHA-256 无效。{file.path}");
                if (file.path == TextureReleaseManifest.ManifestFile && file.sha256 == manifest.release)
                    hasManifest = true;
            }

            if (!hasManifest)
                throw new InvalidDataException("远程纹理清单的 SHA-256 与发布版本不一致。");
            return manifest;
        }

        private static bool IsHash(string hash)
        {
            return hash != null && Sha256.IsMatch(hash);
        }

        private static IEnumerator VerifyFile(string url, TextureReleaseFile file, Action<string> result)
        {
            string error = null;
            using (var hash = SHA256.Create())
            {
                var download = new HashDownloadHandler(hash, file.bytes);
                using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET, download, null))
                {
                    request.redirectLimit = 0;
                    request.timeout = 60;
                    UnityWebRequestAsyncOperation operation = null;
                    try
                    {
                        operation = request.SendWebRequest();
                    }
                    catch (InvalidOperationException ex)
                    {
                        error = ex.Message;
                    }

                    if (operation != null)
                    {
                        while (!operation.isDone)
                            yield return null;
                        if (request.responseCode != 200 && request.responseCode > 0)
                            error = $"HTTP {request.responseCode}";
                        else if (download.TooLarge)
                            error = $"响应超过预期的 {file.bytes} 字节";
                        else if (!WebRequestUtils.Succeeded(request))
                            error = request.error ?? WebRequestUtils.DescribeResult(request);
                        else if (download.Length != file.bytes)
                            error = $"预期 {file.bytes} 字节，收到 {download.Length} 字节";
                        else
                        {
                            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            if (TextureReleaseManifest.ToHex(hash.Hash) != file.sha256)
                                error = "SHA-256 与导出记录不一致";
                        }
                    }
                }
            }

            result(error == null ? null : $"{file.path} 校验失败。{error}");
        }

        private sealed class HashDownloadHandler : DownloadHandlerScript
        {
            private readonly SHA256 hash;
            private readonly long expectedLength;

            internal HashDownloadHandler(SHA256 hash, long expectedLength) : base(new byte[32 * 1024])
            {
                this.hash = hash;
                this.expectedLength = expectedLength;
            }

            internal long Length { get; private set; }
            internal bool TooLarge { get; private set; }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (dataLength > expectedLength - Length)
                {
                    TooLarge = true;
                    return false;
                }

                if (dataLength > 0)
                    hash.TransformBlock(data, 0, dataLength, data, 0);
                Length += dataLength;
                return true;
            }
        }
    }
}
