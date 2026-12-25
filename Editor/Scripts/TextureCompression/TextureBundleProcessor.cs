using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AssetRipper.TextureDecoder.Astc;
using AssetRipper.TextureDecoder.Bc;
using AssetRipper.TextureDecoder.Dxt;
using AssetRipper.TextureDecoder.Etc;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace miqgame.editor
{
    public static class TextureBundleProcessor
    {
        private const int DefaultAstcBlockSize = 8;
        private const int MarkerSize = 37;
        private const int SerializedSrgbColorSpace = 1;
        private const string BundleFolder = "Bundles";
        private const string TextureFolder = "Assets/Textures";
        private static readonly uint[] CrcTable = CreateCrcTable();

        public static TextureCompressionManifest Build(TextureCompressionSettings settings,
            IReadOnlyList<TextureBundleInput> bundles, string releaseDirectory)
        {
            return Build(settings, bundles, releaseDirectory, null);
        }

        internal static TextureCompressionManifest BuildPlayerBundle(TextureCompressionSettings settings,
            TextureBundleInput bundle, string releaseDirectory, PlayerTextureLayout layout)
        {
            return Build(settings, new[] { bundle }, releaseDirectory, layout);
        }

        private static TextureCompressionManifest Build(TextureCompressionSettings settings,
            IReadOnlyList<TextureBundleInput> bundles, string releaseDirectory, PlayerTextureLayout playerLayout)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));
            if (bundles == null || bundles.Count == 0)
                throw new ArgumentException("Select at least one AssetBundle.", nameof(bundles));
            string release = Path.GetFullPath(releaseDirectory);
            if (Directory.Exists(release) || File.Exists(release))
                throw new IOException($"Choose a new release directory: {release}");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var addressablesLocations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in bundles)
            {
                if (input == null || !File.Exists(input.Path))
                    throw new FileNotFoundException("A selected AssetBundle was not found.", input?.Path);
                if (!TextureReleaseManifest.IsResourcePath(BundleFolder + "/" + input.OutputName))
                    throw new ArgumentException($"无效的 Bundle 相对路径：{input.OutputName}", nameof(bundles));
                if (!names.Add(input.OutputName))
                    throw new ArgumentException($"Duplicate AssetBundle filename: {input.Path}", nameof(bundles));
                if (input.AddressablesUrl != null && !addressablesLocations.Add(input.AddressablesUrl))
                    throw new ArgumentException($"多个 Bundle 使用同一个 Addressables 原始地址。{input.Path}", nameof(bundles));
            }

            var manifest = new TextureCompressionManifest();
            var cache = new TextureEncodingCache(settings);
            release = release.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string stage = release + ".staging-" + Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(Path.Combine(stage, BundleFolder));
                foreach (var input in bundles)
                    ProcessBundle(settings, cache, input, stage, manifest, playerLayout);

                File.WriteAllText(Path.Combine(stage, "texture-manifest.json"), JsonUtility.ToJson(manifest, true));
                Directory.Move(stage, release);
                return manifest;
            }
            finally
            {
                if (Directory.Exists(stage))
                    Directory.Delete(stage, true);
            }
        }

        public static byte[] CreateMarker(string id)
        {
            if (id == null || id.Length != 32)
                throw new ArgumentException("The texture ID must contain 32 characters.", nameof(id));
            return Encoding.ASCII.GetBytes("MHTX\x01" + id);
        }

        private static bool UsesRgbaPlaceholder(int width, int height)
        {
            return width % 4 != 0 || height % 4 != 0;
        }

        private static byte[] CreatePlaceholder(ExternalTexture texture, bool rgba)
        {
            var marker = CreateMarker(texture.id);
            if (!rgba && texture.mipCount == 1)
                return marker;

            var format = rgba ? TextureFormat.RGBA32 : TextureFormat.ETC2_RGB;
            int length = ChainBytes(texture.width, texture.height, texture.mipCount, format, 0);
            var data = new byte[length];
            marker.CopyTo(data, 0);
            int offset = LevelBytes(texture.width, texture.height, format, 0);
            for (int level = 1; level < texture.mipCount; level++)
            {
                int size = LevelBytes(MipDimension(texture.width, level), MipDimension(texture.height, level), format, 0);
                data[offset] = 0x4d;
                data[offset + 1] = 0x48;
                data[offset + 2] = 0x4c;
                data[offset + 3] = (byte)level;
                if (size >= 8)
                    Buffer.BlockCopy(marker, 5, data, offset + 4, 4);
                offset += size;
            }
            return data;
        }

        private static void ProcessBundle(TextureCompressionSettings settings, TextureEncodingCache cache, TextureBundleInput input,
            string stage, TextureCompressionManifest manifest, PlayerTextureLayout playerLayout)
        {
            string name = input.OutputName;
            string bundleUrl = BundleFolder + "/" + name;
            string textureSource = playerLayout == null ? bundleUrl : name;
            string output = Path.Combine(stage, bundleUrl);
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            var manager = new AssetsManager();
            bool changed = false;
            try
            {
                var bundle = manager.LoadBundleFile(Path.GetFullPath(input.Path), true);
                var entries = bundle.file.BlockAndDirInfo.DirectoryInfos;
                var resources = new TextureBundleStreamData(bundle.file);
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (!entry.IsSerialized)
                        continue;
                    if (playerLayout != null && (entry.Name.StartsWith("globalgamemanagers", StringComparison.Ordinal) ||
                        entry.Name.StartsWith("Resources/", StringComparison.Ordinal)))
                        continue;

                    var assets = manager.LoadAssetsFileFromBundle(bundle, i, false);
                    bool hasTypeTree = assets.file.Metadata.TypeTreeEnabled;
                    bool entryChanged = false;
                    foreach (var info in assets.file.GetAssetsOfType(AssetClassID.Texture2D))
                    {
                        var fields = hasTypeTree
                            ? manager.GetBaseField(assets, info) : playerLayout?.Read(assets.file, info);
                        if (fields == null)
                        {
                            manifest.skipped.Add(new SkippedTexture
                            {
                                bundle = textureSource, pathId = info.PathId, reason = "type-tree-layout"
                            });
                            continue;
                        }

                        string reason = SkipReason(input, fields, out int dataLength);
                        var stream = fields["m_StreamData"];
                        bool streamed = !stream.IsDummy &&
                            (stream["size"].AsUInt != 0 || !string.IsNullOrEmpty(stream["path"].AsString));
                        byte[] pixels = null;
                        if (reason == null)
                        {
                            var inline = fields["image data"].AsByteArray;
                            if (streamed)
                            {
                                pixels = inline.Length == 0 && hasTypeTree ? resources.Extract(stream, entry.Name, dataLength) : null;
                                if (pixels == null)
                                    reason = "streamed-data";
                            }
                            else if (inline.Length == dataLength)
                                pixels = inline;
                            else
                                reason = "pixel-data";
                        }
                        if (reason != null)
                        {
                            manifest.skipped.Add(new SkippedTexture
                            {
                                bundle = textureSource, pathId = info.PathId, name = fields["m_Name"].AsString, reason = reason
                            });
                            continue;
                        }

                        var texture = Encode(settings, cache, fields, pixels, info.PathId, stage, textureSource);
                        // Unity decodes ETC placeholders on the CPU when either dimension is not a multiple of four.
                        bool rgba = UsesRgbaPlaceholder(texture.width, texture.height);
                        var marker = CreatePlaceholder(texture, rgba);
                        fields["m_TextureFormat"].AsInt = (int)(rgba ? TextureFormat.RGBA32 : TextureFormat.ETC_RGB4);
                        fields["m_CompleteImageSize"].AsUInt = (uint)marker.Length;
                        fields["image data"].AsByteArray = marker;
                        if (streamed)
                        {
                            stream["size"].AsUInt = 0;
                            stream["offset"].AsULong = 0;
                            stream["path"].AsString = string.Empty;
                        }
                        info.SetNewData(fields);
                        manifest.textures.Add(texture);
                        entryChanged = true;
                    }

                    if (entryChanged)
                    {
                        entry.SetNewData(assets.file);
                        changed = true;
                    }
                }

                if (changed)
                {
                    resources.RemoveUnusedBytes(manager, bundle);
                    WriteCompressedBundle(bundle.file, output);
                }
                else
                    File.Copy(input.Path, output);
            }
            finally
            {
                manager.UnloadAll();
            }

            if (playerLayout != null)
                return;

            uint crc = ReadBundleCrc(output);
            uint addressablesCrc = input.AddressablesUrl != null ? ReadBundleCrc(input.Path) : 0;

            using (var bytes = File.OpenRead(output))
            using (var sha = SHA256.Create())
                manifest.bundles.Add(new RewrittenTextureBundle
                {
                    url = bundleUrl,
                    crc = crc,
                    hash = Hex(sha.ComputeHash(bytes), 32),
                    bytes = bytes.Length,
                    addressablesUrl = input.AddressablesUrl,
                    addressablesHash = input.AddressablesHash,
                    addressablesCrc = addressablesCrc
                });
        }

        private static string SkipReason(TextureBundleInput input, AssetTypeValueField fields, out int dataLength)
        {
            dataLength = 0;
            if (input.ExcludedTextureNames.Contains(fields["m_Name"].AsString))
                return "excluded";
            if (fields["m_IsReadable"].AsBool)
                return "readable";
            var streaming = fields["m_StreamingMipmaps"];
            var stripped = fields["m_MipsStripped"];
            if (!streaming.IsDummy && streaming.AsBool)
                return "streaming-mipmaps";
            if (!stripped.IsDummy && stripped.AsInt != 0)
                return "stripped-mipmaps";

            int width = fields["m_Width"].AsInt;
            int height = fields["m_Height"].AsInt;
            if (width <= 0 || height <= 0 || (long)width * height > int.MaxValue / 4 ||
                ((width + 3L) / 4) * ((height + 3L) / 4) * 8 < MarkerSize)
                return "dimensions";
            if (fields["m_TextureDimension"].AsInt != 2 || fields["m_ImageCount"].AsInt != 1)
                return "texture-type";

            int mipCount = fields["m_MipCount"].AsInt;
            int largestSide = Math.Max(width, height);
            int maxMipCount = 1;
            while ((largestSide >>= 1) > 0)
                maxMipCount++;
            if (mipCount <= 0 || mipCount > maxMipCount)
                return "mipmap-layout";

            if (UsesRgbaPlaceholder(width, height) && ChainBytes(width, height, mipCount, TextureFormat.RGBA32, 0) == 0)
                return "dimensions";

            var format = (TextureFormat)fields["m_TextureFormat"].AsInt;
            int astcBlockSize = GetAstcBlockSize(format);
            if (LevelBytes(width, height, format, astcBlockSize) == 0)
                return "input-format";
            dataLength = ChainBytes(width, height, mipCount, format, astcBlockSize);
            return dataLength == 0 ? "pixel-data" : null;
        }

        private static int MipDimension(int size, int level)
        {
            return Math.Max(1, size >> level);
        }

        private static int ChainBytes(int width, int height, int count, TextureFormat format, int astcBlockSize)
        {
            long total = 0;
            for (int level = 0; level < count; level++)
                total += LevelBytes(MipDimension(width, level), MipDimension(height, level), format, astcBlockSize);
            return total <= int.MaxValue ? (int)total : 0;
        }

        private static int LevelBytes(int width, int height, TextureFormat format, int astcBlockSize)
        {
            switch (format)
            {
                case TextureFormat.Alpha8:
                case TextureFormat.R8:
                    return width * height;
                case TextureFormat.R16:
                    return width * height * 2;
                case TextureFormat.RGBA32:
                    return width * height * 4;
                case TextureFormat.ETC2_RGB:
                case TextureFormat.DXT1:
                    return BlockBytes(width, height, 4, 8);
                case TextureFormat.ETC2_RGBA8:
                case TextureFormat.DXT5:
                case TextureFormat.BC7:
                    return BlockBytes(width, height, 4, 16);
                default:
                    return astcBlockSize > 0 ? BlockBytes(width, height, astcBlockSize, 16) : 0;
            }
        }

        private static int BlockBytes(int width, int height, int blockSize, int bytesPerBlock)
        {
            return checked((int)(((width + blockSize - 1L) / blockSize) *
                ((height + blockSize - 1L) / blockSize) * bytesPerBlock));
        }

        private static int GetAstcBlockSize(TextureFormat format)
        {
            switch (format)
            {
                case TextureFormat.ASTC_4x4: return 4;
                case TextureFormat.ASTC_5x5: return 5;
                case TextureFormat.ASTC_6x6: return 6;
                case TextureFormat.ASTC_8x8: return 8;
                default: return 0;
            }
        }

        private static ExternalTexture Encode(TextureCompressionSettings settings, TextureEncodingCache cache, AssetTypeValueField fields,
            byte[] pixels, long pathId, string stage, string bundleUrl)
        {
            int width = fields["m_Width"].AsInt;
            int height = fields["m_Height"].AsInt;
            var format = (TextureFormat)fields["m_TextureFormat"].AsInt;
            int colorSpace = fields["m_ColorSpace"].AsInt;
            bool srgb = PlayerSettings.colorSpace == ColorSpace.Linear &&
                colorSpace == SerializedSrgbColorSpace &&
                GraphicsFormatUtility.IsSRGBFormat(GraphicsFormatUtility.GetGraphicsFormat(format, true));
            int sourceAstcBlock = GetAstcBlockSize(format);
            int astcBlockSize = sourceAstcBlock == 0 ? DefaultAstcBlockSize : sourceAstcBlock;
            int mipCount = fields["m_MipCount"].AsInt;
            bool supportsBlockVariants = !UsesRgbaPlaceholder(width, height);
            bool buildBlockVariants = supportsBlockVariants && !settings.AstcAndPngOnly;
            string editor = $"{Application.unityVersion}|{Application.platform}|{EditorUserBuildSettings.activeBuildTarget}";
            string profile = FormattableString.Invariant(
                $"{editor}|{(int)PlayerSettings.colorSpace}|{width}x{height}|{(int)format}|{astcBlockSize}|{srgb}");
            var encoded = cache.GetOrEncode(profile, pixels, mipCount, supportsBlockVariants, sourceAstcBlock == 0,
                EncodeLevels);
            var astc = encoded.Astc;
            var png = encoded.Png;
            var etc2 = encoded.Etc2;
            var dxt = encoded.Dxt;

            string id;
            using (var sha = SHA256.Create())
            {
                for (int level = 0; level < mipCount; level++)
                {
                    foreach (var variant in encoded.Variants)
                    {
                        byte[] data = variant[level];
                        sha.TransformBlock(data, 0, data.Length, data, 0);
                    }
                }
                byte[] sampling = mipCount > 1 ? new byte[] { (byte)mipCount, srgb ? (byte)1 : (byte)0 } :
                    srgb ? new byte[] { 1 } : Array.Empty<byte>();
                sha.TransformFinalBlock(sampling, 0, sampling.Length);
                id = Hex(sha.Hash, 16);
            }

            string widthKey = (((width + 3L) / 4) * 4).ToString(CultureInfo.InvariantCulture);
            string pngPrefix = $"{TextureFolder}/png/{widthKey}/{id}";
            string astcUrl = $"{TextureFolder}/astc/{widthKey}/{id}.txt";
            for (int level = 0; level < mipCount; level++)
            {
                string suffix = level == 0 ? ".png" : "-mip-" + level.ToString(CultureInfo.InvariantCulture) + ".png";
                WriteVariant(stage, pngPrefix + suffix, png[level]);
            }

            var entry = new ExternalTexture
            {
                bundle = bundleUrl, pathId = pathId, name = fields["m_Name"].AsString, id = id,
                width = width, height = height, mipCount = mipCount, colorSpace = colorSpace, srgb = srgb,
                astcUrl = astcUrl, astcBytes = WriteMipVariant(stage, astcUrl, astc), astcBlockSize = astcBlockSize,
                pngUrl = pngPrefix + ".png", pngBytes = png[0].Length
            };
            if (buildBlockVariants)
            {
                entry.etc2Url = $"{TextureFolder}/etc2/{widthKey}/{id}.txt";
                entry.dxtUrl = $"{TextureFolder}/dxt/{widthKey}/{id}.txt";
                entry.etc2Bytes = WriteMipVariant(stage, entry.etc2Url, etc2);
                entry.dxtBytes = WriteMipVariant(stage, entry.dxtUrl, dxt);
            }
            return entry;

            TextureEncodedMips EncodeLevels(TextureEncodedMips cachedPreview)
            {
                var result = new TextureEncodedMips(mipCount, buildBlockVariants);
                int offset = 0;
                for (int level = 0; level < mipCount; level++)
                {
                    int w = MipDimension(width, level);
                    int h = MipDimension(height, level);
                    int sourceLength = LevelBytes(w, h, format, sourceAstcBlock);
                    byte[] source = pixels;
                    if (mipCount > 1)
                    {
                        source = new byte[sourceLength];
                        Buffer.BlockCopy(pixels, offset, source, 0, sourceLength);
                    }
                    offset += sourceLength;

                    byte[] rgba = Decode(source, format, w, h, sourceAstcBlock);
                    if (buildBlockVariants)
                    {
                        int length = BlockBytes(w, h, 4, 16);
                        result.Etc2[level] = format == TextureFormat.ETC2_RGBA8
                            ? source : EncodeGpuBlocks(rgba, w, h, TextureFormat.ETC2_RGBA8, length, srgb);
                        result.Dxt[level] = format == TextureFormat.DXT5
                            ? source : EncodeGpuBlocks(rgba, w, h, TextureFormat.DXT5, length, srgb);
                    }

                    if (cachedPreview != null)
                    {
                        result.Png[level] = cachedPreview.Png[level];
                        result.Astc[level] = cachedPreview.Astc[level];
                        continue;
                    }

                    // Match the row order of Unity's upload for each mip.
                    ReverseRows(rgba, w, h);
                    result.Png[level] = ImageConversion.EncodeArrayToPNG(
                        rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)w, (uint)h);
                    if (result.Png[level] == null || result.Png[level].Length == 0)
                        throw new InvalidDataException("Could not encode the texture's PNG fallback.");

                    result.Astc[level] = sourceAstcBlock == 0
                        ? EncodeAstc(cache.Encoder.Executable, stage, result.Png[level], srgb)
                        : WrapAstcBlocks(source, w, h, astcBlockSize);
                    ValidateAstc(result.Astc[level], w, h, astcBlockSize);
                }
                return result;
            }
        }

        private static byte[] EncodeGpuBlocks(byte[] rgba, int width, int height,
            TextureFormat format, int length, bool srgb)
        {
            int encoderWidth = (width + 3) & ~3;
            int encoderHeight = (height + 3) & ~3;
            if (encoderWidth != width || encoderHeight != height)
                rgba = PadBlockEdges(rgba, width, height, encoderWidth, encoderHeight);

            bool linear = PlayerSettings.colorSpace == ColorSpace.Linear && !srgb;
            var texture = new Texture2D(encoderWidth, encoderHeight, TextureFormat.RGBA32, false, linear);
            try
            {
                texture.LoadRawTextureData(rgba);
                EditorUtility.CompressTexture(texture, format, TextureCompressionQuality.Normal);
                byte[] data = texture.GetRawTextureData();
                if (texture.format != format || data.Length != length)
                    throw new InvalidDataException($"Failed to encode {width}×{height} {format}. The editor returned {texture.format} and {data.Length} bytes.");
                return data;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        private static byte[] PadBlockEdges(byte[] pixels, int width, int height, int paddedWidth, int paddedHeight)
        {
            var padded = new byte[checked(paddedWidth * paddedHeight * 4)];
            int rowBytes = width * 4;
            for (int y = 0; y < paddedHeight; y++)
            {
                int source = Math.Min(y, height - 1) * rowBytes;
                int target = y * paddedWidth * 4;
                Buffer.BlockCopy(pixels, source, padded, target, rowBytes);
                for (int x = width; x < paddedWidth; x++)
                    Buffer.BlockCopy(pixels, source + rowBytes - 4, padded, target + x * 4, 4);
            }
            return padded;
        }

        private static byte[] EncodeAstc(string executable, string stage, byte[] png, bool srgb)
        {
            string pngTemp = Path.Combine(stage, "encode.png");
            string astcTemp = Path.Combine(stage, "encode.astc");
            File.WriteAllBytes(pngTemp, png);
            RunEncoder(executable, pngTemp, astcTemp, srgb);
            byte[] astc = File.ReadAllBytes(astcTemp);
            File.Delete(pngTemp);
            File.Delete(astcTemp);
            return astc;
        }

        private static byte[] WrapAstcBlocks(byte[] blocks, int width, int height, int blockSize)
        {
            var astc = new byte[16 + blocks.Length];
            astc[0] = 0x13;
            astc[1] = 0xab;
            astc[2] = 0xa1;
            astc[3] = 0x5c;
            astc[4] = astc[5] = (byte)blockSize;
            astc[6] = 1;
            WriteUInt24(astc, 7, width);
            WriteUInt24(astc, 10, height);
            WriteUInt24(astc, 13, 1);
            Buffer.BlockCopy(blocks, 0, astc, 16, blocks.Length);
            return astc;
        }

        private static byte[] Decode(byte[] source, TextureFormat format, int width, int height, int astcBlockSize)
        {
            if (format == TextureFormat.RGBA32)
                return source;
            if (format == TextureFormat.Alpha8 || format == TextureFormat.R8 || format == TextureFormat.R16)
                return DecodeSingleChannel(source, format, width * height);

            byte[] bgra;
            int consumed;
            switch (format)
            {
                case TextureFormat.ETC2_RGB:
                    consumed = EtcDecoder.DecompressETC2(source, width, height, out bgra);
                    break;
                case TextureFormat.ETC2_RGBA8:
                    consumed = EtcDecoder.DecompressETC2A8(source, width, height, out bgra);
                    break;
                case TextureFormat.DXT1:
                    consumed = DxtDecoder.DecompressDXT1(source, width, height, out bgra);
                    break;
                case TextureFormat.DXT5:
                    consumed = DxtDecoder.DecompressDXT5(source, width, height, out bgra);
                    break;
                case TextureFormat.BC7:
                    consumed = Bc7.Decompress(source, width, height, out bgra);
                    break;
                default:
                    consumed = AstcDecoder.DecodeASTC(source, width, height, astcBlockSize, astcBlockSize, out bgra);
                    break;
            }
            if (consumed != source.Length || bgra.Length != checked(width * height * 4))
                throw new InvalidDataException("Texture decoder reported an unexpected byte count.");

            for (int i = 0; i < bgra.Length; i += 4)
            {
                byte blue = bgra[i];
                bgra[i] = bgra[i + 2];
                bgra[i + 2] = blue;
                if (format == TextureFormat.DXT1)
                    bgra[i + 3] = 255;
            }
            return bgra;
        }

        private static byte[] DecodeSingleChannel(byte[] source, TextureFormat format, int pixelCount)
        {
            var rgba = new byte[pixelCount * 4];
            bool alpha = format == TextureFormat.Alpha8;
            for (int pixel = 0; pixel < pixelCount; pixel++)
            {
                byte value = source[pixel];
                if (format == TextureFormat.R16)
                {
                    int offset = pixel * 2;
                    int red = source[offset] | source[offset + 1] << 8;
                    value = (byte)((red + 128) / 257);
                }

                int target = pixel * 4;
                rgba[target] = alpha ? (byte)255 : value;
                rgba[target + 1] = rgba[target + 2] = alpha ? (byte)255 : (byte)0;
                rgba[target + 3] = alpha ? value : (byte)255;
            }
            return rgba;
        }

        private static void ReverseRows(byte[] rgba, int width, int height)
        {
            int stride = checked(width * 4);
            var row = new byte[stride];
            for (int y = 0; y < height / 2; y++)
            {
                int first = y * stride;
                int last = (height - 1 - y) * stride;
                Buffer.BlockCopy(rgba, first, row, 0, stride);
                Buffer.BlockCopy(rgba, last, rgba, first, stride);
                Buffer.BlockCopy(row, 0, rgba, last, stride);
            }
        }

        private static void WriteCompressedBundle(AssetBundleFile bundle, string output)
        {
            string unpacked = Path.Combine(Path.GetDirectoryName(output), Path.GetRandomFileName());
            using (var writer = new AssetsFileWriter(unpacked))
                bundle.Write(writer);

            using (var reader = new AssetsFileReader(unpacked))
            using (var writer = new AssetsFileWriter(output))
            {
                var rewritten = new AssetBundleFile();
                rewritten.Read(reader);
                rewritten.Pack(writer, AssetBundleCompressionType.LZ4);
            }
            File.Delete(unpacked);
        }

        private static uint ReadBundleCrc(string path)
        {
            var manager = new AssetsManager();
            try
            {
                var bundle = manager.LoadBundleFile(path, true).file;
                long remaining = 0;
                foreach (var block in bundle.BlockAndDirInfo.BlockInfos)
                    remaining += block.DecompressedSize;

                // Unity validates CRC-32 over the uncompressed storage blocks.
                // BuildPipeline.GetCRCForAssetBundle reads the original build's sidecar manifest.
                var data = bundle.DataReader;
                data.Position = 0;
                var buffer = new byte[32768];
                uint crc = uint.MaxValue;
                while (remaining > 0)
                {
                    int count = data.BaseStream.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0)
                        throw new EndOfStreamException($"Incomplete AssetBundle storage: {path}");
                    for (int i = 0; i < count; i++)
                        crc = (crc >> 8) ^ CrcTable[(crc ^ buffer[i]) & 0xff];
                    remaining -= count;
                }
                return ~crc;
            }
            finally
            {
                manager.UnloadAll();
            }
        }

        private static uint[] CreateCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint value = i;
                for (int bit = 0; bit < 8; bit++)
                    value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320u : 0u);
                table[i] = value;
            }
            return table;
        }

        private static void RunEncoder(string executable, string input, string output, bool srgb)
        {
            if (!File.Exists(executable))
                throw new FileNotFoundException("Set the path to the astcenc executable.", executable);
            if (input.Contains("\"") || output.Contains("\""))
                throw new ArgumentException("The staging directory must not contain quotation marks.");

            var start = new ProcessStartInfo
            {
                FileName = Path.GetFullPath(executable),
                Arguments = $"{(srgb ? "-cs" : "-cl")} \"{input}\" \"{output}\" 8x8 -medium -silent",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var process = Process.Start(start))
            {
                if (process == null)
                    throw new IOException("Could not start astcenc.");
                if (!process.WaitForExit(120000))
                {
                    process.Kill();
                    process.WaitForExit();
                    throw new TimeoutException("astcenc did not finish within 120 seconds.");
                }
                if (process.ExitCode != 0)
                    throw new InvalidDataException($"astcenc exited with code {process.ExitCode}.");
            }
        }

        private static void ValidateAstc(byte[] astc, int width, int height, int blockSize)
        {
            long expected = 16L + BlockBytes(width, height, blockSize, 16);
            if (astc.LongLength != expected ||
                astc[0] != 0x13 || astc[1] != 0xab || astc[2] != 0xa1 || astc[3] != 0x5c ||
                astc[4] != blockSize || astc[5] != blockSize || astc[6] != 1 ||
                ReadUInt24(astc, 7) != width || ReadUInt24(astc, 10) != height || ReadUInt24(astc, 13) != 1)
                throw new InvalidDataException("astcenc output does not match the requested texture dimensions or block size.");
        }

        private static void WriteUInt24(byte[] bytes, int offset, int value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
            bytes[offset + 2] = (byte)(value >> 16);
        }

        private static int ReadUInt24(byte[] bytes, int offset)
        {
            return bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16;
        }

        private static void WriteVariant(string stage, string url, byte[] bytes)
        {
            string output = Path.Combine(stage, url);
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            if (!File.Exists(output))
                File.WriteAllBytes(output, bytes);
        }

        private static int WriteMipVariant(string stage, string url, byte[][] mips)
        {
            string output = Path.Combine(stage, url);
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            if (!File.Exists(output))
            {
                using (var stream = File.Create(output))
                    foreach (byte[] level in mips)
                        stream.Write(level, 0, level.Length);
            }
            return mips.Sum(level => level.Length);
        }

        private static string Hex(byte[] bytes, int count)
        {
            return BitConverter.ToString(bytes, 0, count).Replace("-", "").ToLowerInvariant();
        }
    }
}
