using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace miqgame.editor
{
    internal sealed class TextureEncodedMips
    {
        internal readonly byte[][] Png;
        internal readonly byte[][] Astc;
        internal readonly byte[][] Etc2;
        internal readonly byte[][] Dxt;

        internal TextureEncodedMips(int mipCount, bool blockVariants)
        {
            Png = new byte[mipCount][];
            Astc = new byte[mipCount][];
            if (blockVariants)
            {
                Etc2 = new byte[mipCount][];
                Dxt = new byte[mipCount][];
            }
        }

        private TextureEncodedMips(byte[][] png, byte[][] astc)
        {
            Png = png;
            Astc = astc;
        }

        internal TextureEncodedMips AstcAndPng()
        {
            return Etc2 == null ? this : new TextureEncodedMips(Png, Astc);
        }

        internal IEnumerable<byte[][]> Variants
        {
            get
            {
                yield return Png;
                yield return Astc;
                if (Etc2 != null)
                {
                    yield return Etc2;
                    yield return Dxt;
                }
            }
        }
    }

    internal sealed class TextureEncodingCache
    {
        // Bump when the encoder settings or the cache record format changes.
        private const int Revision = 1;
        private const int DigestSize = 32;
        private const int KeySize = DigestSize * 2;
        private readonly TextureCompressionSettings settings;
        private TextureAstcEncoder encoder;
        internal TextureAstcEncoder Encoder => encoder ?? (encoder = new TextureAstcEncoder(settings.AstcEncoderPath));

        internal TextureEncodingCache(TextureCompressionSettings settings)
        {
            this.settings = settings;
        }

        internal TextureEncodedMips GetOrEncode(string profile, byte[] pixels, int mipCount, bool supportsBlockVariants,
            bool needsAstcEncoder, Func<TextureEncodedMips, TextureEncodedMips> encode)
        {
            if (string.IsNullOrEmpty(settings.CacheDirectory))
                return encode(null);

            string key = Fingerprint(profile, pixels, mipCount, supportsBlockVariants, needsAstcEncoder);
            var cached = settings.ForceRebuild ? null : Read(key, mipCount, supportsBlockVariants);
            if (cached != null)
                return settings.AstcAndPngOnly ? cached.AstcAndPng() : cached;

            if (!supportsBlockVariants)
            {
                var encoded = encode(null);
                Write(key, encoded);
                return encoded;
            }

            // A preview build can seed a full build without running astcenc or encoding PNGs again.
            string previewKey = Fingerprint(profile, pixels, mipCount, false, needsAstcEncoder);
            var preview = settings.ForceRebuild ? null : Read(previewKey, mipCount, false);
            if (settings.AstcAndPngOnly && preview != null)
                return preview;

            var result = encode(preview);
            Write(settings.AstcAndPngOnly ? previewKey : key, result);
            return result;
        }

        private string Fingerprint(string profile, byte[] pixels, int mipCount, bool blockVariants, bool needsAstcEncoder)
        {
            string encoderHash = needsAstcEncoder ? Encoder.Digest : "native-astc";
            byte[] metadata = Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{Revision}|{mipCount}|{blockVariants}|{encoderHash}|{profile}\n"));
            using (var sha = SHA256.Create())
            {
                sha.TransformBlock(metadata, 0, metadata.Length, metadata, 0);
                sha.TransformBlock(pixels, 0, pixels.Length, pixels, 0);
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return TextureReleaseManifest.ToHex(sha.Hash);
            }
        }

        private TextureEncodedMips Read(string key, int mipCount, bool blockVariants)
        {
            string file = Path.Combine(settings.CacheDirectory, key + ".bin");
            if (!File.Exists(file))
                return null;

            try
            {
                using (var stream = File.OpenRead(file))
                using (var reader = new BinaryReader(stream))
                using (var sha = SHA256.Create())
                {
                    byte[] digest = reader.ReadBytes(DigestSize);
                    if (digest.Length != DigestSize || !sha.ComputeHash(stream).SequenceEqual(digest))
                        return null;

                    stream.Position = DigestSize;
                    if (Encoding.ASCII.GetString(reader.ReadBytes(KeySize)) != key)
                        return null;

                    var entry = new TextureEncodedMips(mipCount, blockVariants);
                    foreach (var mips in entry.Variants)
                    {
                        for (int level = 0; level < mipCount; level++)
                        {
                            int length = reader.ReadInt32();
                            if (length <= 0 || length > stream.Length - stream.Position)
                                return null;
                            mips[level] = reader.ReadBytes(length);
                        }
                    }
                    return stream.Position == stream.Length ? entry : null;
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                return null;
            }
        }

        private void Write(string key, TextureEncodedMips encoded)
        {
            string file = Path.Combine(settings.CacheDirectory, key + ".bin");
            string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using (var stream = File.Create(temporary))
                using (var writer = new BinaryWriter(stream))
                using (var sha = SHA256.Create())
                {
                    writer.Write(new byte[DigestSize]);
                    writer.Write(Encoding.ASCII.GetBytes(key));
                    foreach (var mips in encoded.Variants)
                    {
                        foreach (byte[] level in mips)
                        {
                            writer.Write(level.Length);
                            writer.Write(level);
                        }
                    }
                    writer.Flush();

                    stream.Position = DigestSize;
                    byte[] digest = sha.ComputeHash(stream);
                    stream.Position = 0;
                    writer.Write(digest);
                }

                try
                {
                    File.Move(temporary, file);
                }
                catch (IOException) when (File.Exists(file))
                {
                    File.Replace(temporary, file, null);
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is NotSupportedException)
            {
                // Encoding already succeeded. An unavailable cache must not block the export.
            }
            finally
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    // A stale temporary file cannot be loaded as a cache entry.
                }
            }
        }
    }
}
