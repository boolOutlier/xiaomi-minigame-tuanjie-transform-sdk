using System;
using System.Text;
using UnityEngine.Networking;

namespace miqgame.editor
{
    public static class WebRequestUtils
    {
        internal static bool Succeeded(UnityWebRequest request)
        {
#if UNITY_2020_1_OR_NEWER
            return request.result == UnityWebRequest.Result.Success;
#else
            return request.isDone && !request.isNetworkError && !request.isHttpError &&
                string.IsNullOrEmpty(request.error);
#endif
        }

        internal static string DescribeResult(UnityWebRequest request)
        {
#if UNITY_2020_1_OR_NEWER
            return request.result.ToString();
#else
            return request.error ?? (request.isDone ? $"HTTP {request.responseCode}" : "InProgress");
#endif
        }

        public static UnityWebRequest PostJson(Uri url, string json)
        {
            byte[] jsonToSend = Encoding.UTF8.GetBytes(json);
            UnityWebRequest request = new UnityWebRequest(url, "POST");
            request.uploadHandler = new UploadHandlerRaw(jsonToSend);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            return request;
        }
    }
}