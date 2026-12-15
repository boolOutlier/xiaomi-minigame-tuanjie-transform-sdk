using System;
using UnityEditor;
using UnityEngine;

namespace miqgame.editor.WasmSplit
{
    /// <summary>独立扫码窗口；显式绘制图片，避免 Label 仅扩大布局而未放大图像。</summary>
    public sealed class WasmSplitQrWindow : EditorWindow
    {
        WasmSplitFlow flow;
        bool version;
        string jobId, versionId;

        public static WasmSplitQrWindow Open(WasmSplitFlow flow, bool version)
        {
            var window = CreateInstance<WasmSplitQrWindow>();
            window.flow = flow;
            window.version = version;
            window.jobId = flow.Job?.SplitJobId;
            window.versionId = version ? flow.SelectedVersionId : null;
            window.titleContent = new GUIContent(version ? "发布包二维码" : "采集包二维码");
            window.minSize = window.maxSize = new Vector2(520f, 590f);
            window.ShowUtility();
            return window;
        }

        void OnGUI()
        {
            if (flow == null || flow.Job?.SplitJobId != jobId || (version && flow.SelectedVersionId != versionId))
            { Close(); return; }
            var title = new GUIStyle(EditorStyles.boldLabel) { fontSize = 15 };
            var label = new GUIStyle(EditorStyles.label) { fontSize = 12, wordWrap = true };
            GUI.Label(new Rect(24f, 18f, 472f, 24f), version ? "扫码下载发布 RPK" : "扫码下载采集 RPK", title);
            var texture = version ? flow.VersionQrTexture : flow.CollectQrTexture;
            var payload = version ? flow.VersionQrPayload : flow.CollectQrPayload;
            var area = new Rect(20f, 56f, 480f, 480f);
            EditorGUI.DrawRect(area, Color.white);
            if (texture != null)
            {
                float ppp = Mathf.Max(1f, EditorGUIUtility.pixelsPerPoint);
                float size = WasmSplitQrCode.DisplaySize(texture, 440f, ppp);
                float x = Mathf.Round((area.center.x - size / 2f) * ppp) / ppp;
                float y = Mathf.Round((area.center.y - size / 2f) * ppp) / ppp;
                Color previous = GUI.color;
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(x, y, size, size), texture, ScaleMode.StretchToFill, false);
                GUI.color = previous;
            }
            else
                GUI.Label(new Rect(44f, 272f, 432f, 60f), flow.StatusIsError ? flow.StatusMessage : "正在获取二维码…", label);

            GUI.Label(new Rect(24f, 540f, 340f, 38f), "手机需能访问服务地址。安装与运行请使用对应的快游戏宿主。", label);
            using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(payload)))
                if (GUI.Button(new Rect(378f, 548f, 118f, 28f), "复制下载链接"))
                {
                    EditorGUIUtility.systemCopyBuffer = payload;
                    ShowNotification(new GUIContent("下载链接已复制"));
                }
        }
    }
}
