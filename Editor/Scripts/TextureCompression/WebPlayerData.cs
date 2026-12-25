using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace miqgame.editor
{
    internal sealed class WebPlayerData
    {
        private const string UnitySignature = "UnityWebData1.0\0";
        private const string TuanjieSignature = "TuanjieWebData1.0\0";
        private readonly Stream source;
        private readonly byte[] signature;
        private readonly uint directorySize;
        private readonly List<Entry> entries;
        private readonly Entry bundle;

        private WebPlayerData(Stream source, byte[] signature, uint directorySize, List<Entry> entries, Entry bundle)
        {
            this.source = source;
            this.signature = signature;
            this.directorySize = directorySize;
            this.entries = entries;
            this.bundle = bundle;
        }

        internal string BundleName => bundle.Name;

        internal static WebPlayerData Read(Stream source)
        {
            using (var reader = new BinaryReader(source, Encoding.UTF8, true))
            {
                byte[] prefix = ReadSignature(reader);
                string bundleName = Encoding.ASCII.GetString(prefix) == UnitySignature ? "data.unity3d" : "data.tj3d";
                uint directorySize = reader.ReadUInt32();
                if (directorySize < source.Position || directorySize > source.Length)
                    throw new InvalidDataException("Invalid Web player data directory size.");

                var entries = new List<Entry>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                while (source.Position < directorySize)
                {
                    if (directorySize - source.Position < 12)
                        throw new InvalidDataException("Incomplete Web player data directory entry.");
                    uint offset = reader.ReadUInt32();
                    uint size = reader.ReadUInt32();
                    uint nameLength = reader.ReadUInt32();
                    if (nameLength == 0 || nameLength > directorySize - source.Position ||
                        offset < directorySize || (long)offset + size > source.Length)
                        throw new InvalidDataException("Invalid Web player data directory entry.");

                    byte[] name = reader.ReadBytes(checked((int)nameLength));
                    var entry = new Entry(name, offset, size);
                    if (!names.Add(entry.Name))
                        throw new InvalidDataException($"Duplicate item in Web player data: {entry.Name}");
                    entries.Add(entry);
                }

                long previousEnd = directorySize;
                foreach (var item in entries.Where(entry => entry.Size != 0).OrderBy(entry => entry.Offset))
                {
                    if (item.Offset < previousEnd)
                        throw new InvalidDataException($"Overlapping items in Web player data: {item.Name}");
                    previousEnd = (long)item.Offset + item.Size;
                }
                var bundle = entries.SingleOrDefault(entry => entry.Name == bundleName);
                if (bundle == null || bundle.Size == 0)
                    throw new InvalidDataException($"Web player data is missing {bundleName}.");

                return new WebPlayerData(source, prefix, directorySize, entries, bundle);
            }
        }

        private static byte[] ReadSignature(BinaryReader reader)
        {
            var prefix = new List<byte>(TuanjieSignature.Length);
            while (prefix.Count < TuanjieSignature.Length)
            {
                var next = reader.ReadByte();
                prefix.Add(next);
                if (next == 0)
                    break;
            }

            var bytes = prefix.ToArray();
            string value = Encoding.ASCII.GetString(bytes);
            if (value != UnitySignature && value != TuanjieSignature)
                throw new InvalidDataException("Unsupported Web player data format.");
            return bytes;
        }

        internal void ExtractBundle(Stream output)
        {
            source.Position = bundle.Offset;
            CopyBytes(source, output, bundle.Size, new byte[64 * 1024]);
        }

        internal void Write(Stream output, Stream newBundle)
        {
            long offset = directorySize;
            using (var writer = new BinaryWriter(output, Encoding.UTF8, true))
            {
                writer.Write(signature);
                writer.Write(directorySize);
                foreach (var entry in entries)
                {
                    long size = entry == bundle ? newBundle.Length : entry.Size;
                    if (size + offset > uint.MaxValue)
                        throw new InvalidDataException("Web player data is too large for its directory format.");

                    writer.Write((uint)offset);
                    writer.Write((uint)size);
                    writer.Write((uint)entry.NameBytes.Length);
                    writer.Write(entry.NameBytes);
                    offset += size;
                }
            }

            var buffer = new byte[64 * 1024];
            foreach (var entry in entries)
            {
                if (entry == bundle)
                {
                    newBundle.Position = 0;
                    CopyBytes(newBundle, output, newBundle.Length, buffer);
                }
                else
                {
                    source.Position = entry.Offset;
                    CopyBytes(source, output, entry.Size, buffer);
                }
            }
        }

        private static void CopyBytes(Stream input, Stream output, long size, byte[] buffer)
        {
            while (size > 0)
            {
                int count = input.Read(buffer, 0, (int)Math.Min(size, buffer.Length));
                if (count == 0)
                    throw new EndOfStreamException("Incomplete Web player data entry.");
                output.Write(buffer, 0, count);
                size -= count;
            }
        }

        private sealed class Entry
        {
            internal readonly long Offset;
            internal readonly long Size;
            internal readonly byte[] NameBytes;
            internal readonly string Name;

            internal Entry(byte[] name, uint offset, uint size)
            {
                NameBytes = name;
                Name = Encoding.UTF8.GetString(name);
                Offset = offset;
                Size = size;
            }
        }
    }
}
