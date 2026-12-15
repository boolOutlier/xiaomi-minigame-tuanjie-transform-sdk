using System;
using System.Collections.Generic;
using UnityEngine;
using ZXing;
using ZXing.Common;

namespace miqgame.editor.WasmSplit
{
    /// <summary>把服务端 PNG 还原为等宽模块，保留二维码内容及四模块白边。</summary>
    public static class WasmSplitQrCode
    {
        public const int PixelsPerModule = 8;
        const int QuietZone = 4;

        public static bool TryCreate(byte[] png, out Texture2D texture, out string payload)
        {
            texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            payload = null;
            if (!texture.LoadImage(png))
            {
                UnityEngine.Object.DestroyImmediate(texture);
                texture = null;
                return false;
            }
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;

            var pixels = texture.GetPixels32();
            int width = texture.width, height = texture.height;
            int left = width, right = -1, bottom = height, top = -1;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (!IsDark(pixels[y * width + x])) continue;
                left = Math.Min(left, x); right = Math.Max(right, x);
                bottom = Math.Min(bottom, y); top = Math.Max(top, y);
            }
            if (right <= left || top <= bottom) return true;

            var reader = new BarcodeReader
            {
                AutoRotate = true,
                Options = new DecodingOptions
                {
                    TryHarder = true, PureBarcode = true,
                    PossibleFormats = new[] { BarcodeFormat.QR_CODE }
                }
            };
            // PNG 可能把模块缩放成不等宽像素。按定位图案估计版本，再逐个验证邻近网格。
            int finderWidth = 0;
            while (left + finderWidth <= right && IsDark(pixels[top * width + left + finderWidth])) finderWidth++;
            int estimated = finderWidth == 0 ? 57 : Mathf.RoundToInt((right - left + 1) * 7f / finderWidth);
            int nearest = Mathf.Clamp(Mathf.RoundToInt((estimated - 21) / 4f), 0, 39);
            for (int distance = 0; distance <= 4; distance++)
            for (int direction = -1; direction <= 1; direction += 2)
            {
                if (distance == 0 && direction == 1) continue;
                int versionIndex = nearest + distance * direction;
                if (versionIndex < 0 || versionIndex > 39) continue;
                int modules = 21 + 4 * versionIndex;
                int side = (modules + QuietZone * 2) * PixelsPerModule;
                var normalized = new Color32[side * side];
                var white = new Color32(255, 255, 255, 255);
                var black = new Color32(0, 0, 0, 255);
                for (int index = 0; index < normalized.Length; index++) normalized[index] = white;
                for (int y = 0; y < modules; y++)
                for (int x = 0; x < modules; x++)
                {
                    int sourceX = left + Mathf.FloorToInt((x + 0.5f) * (right - left + 1) / modules);
                    int sourceY = bottom + Mathf.FloorToInt((y + 0.5f) * (top - bottom + 1) / modules);
                    if (!IsDark(pixels[sourceY * width + sourceX])) continue;
                    for (int dy = 0; dy < PixelsPerModule; dy++)
                    for (int dx = 0; dx < PixelsPerModule; dx++)
                        normalized[((y + QuietZone) * PixelsPerModule + dy) * side +
                            (x + QuietZone) * PixelsPerModule + dx] = black;
                }

                var decoded = reader.Decode(normalized, side, side);
                if (decoded == null || string.IsNullOrEmpty(decoded.Text)) continue;
                // 只采用经过解码验证的网格，不自行拼接、缩短或替换下载链接。
                payload = decoded.Text;
                // 屏幕展示用标准 M 纠错重新编码，降低长下载链接的网格密度。
                var matrix = ZXing.QrCode.Internal.Encoder.encode(payload,
                    ZXing.QrCode.Internal.ErrorCorrectionLevel.M,
                    new Dictionary<EncodeHintType, object> { { EncodeHintType.CHARACTER_SET, "UTF-8" } }).Matrix;
                side = (matrix.Width + QuietZone * 2) * PixelsPerModule;
                normalized = new Color32[side * side];
                for (int index = 0; index < normalized.Length; index++) normalized[index] = white;
                for (int y = 0; y < matrix.Height; y++)
                for (int x = 0; x < matrix.Width; x++)
                {
                    if (matrix[x, y] != 1) continue;
                    for (int dy = 0; dy < PixelsPerModule; dy++)
                    for (int dx = 0; dx < PixelsPerModule; dx++)
                        normalized[((matrix.Height - 1 - y + QuietZone) * PixelsPerModule + dy) * side +
                            (x + QuietZone) * PixelsPerModule + dx] = black;
                }
                UnityEngine.Object.DestroyImmediate(texture);
                texture = new Texture2D(side, side, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
                };
                texture.SetPixels32(normalized);
                texture.Apply(false, false);
                return true;
            }
            // 无法可靠还原时保留原图，浮窗仍提供完整白底及整数倍像素显示。
            var original = reader.Decode(pixels, width, height);
            payload = original?.Text;
            return true;
        }

        static bool IsDark(Color32 pixel) => pixel.a > 127 && pixel.r + pixel.g + pixel.b < 384;

        public static float DisplaySize(Texture2D texture, float maxSize, float pixelsPerPoint)
        {
            pixelsPerPoint = Mathf.Max(1f, pixelsPerPoint);
            int units = texture.width % PixelsPerModule == 0 && texture.width > 256
                ? texture.width / PixelsPerModule : texture.width;
            int scale = Mathf.Max(1, Mathf.FloorToInt(maxSize * pixelsPerPoint / units));
            return units * scale / pixelsPerPoint;
        }
    }
}
