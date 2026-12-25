using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace miqgame.editor
{
    internal sealed class TextureBundleStreamData
    {
        private readonly AssetBundleFile bundle;
        private readonly Dictionary<int, List<Range>> replaced = new Dictionary<int, List<Range>>();

        internal TextureBundleStreamData(AssetBundleFile bundle)
        {
            this.bundle = bundle;
        }

        internal byte[] Extract(AssetTypeValueField stream, string assetsName, int expectedLength)
        {
            string path = stream["path"].AsString;
            string prefix = $"archive:/{assetsName}/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                return null;

            string name = path.Substring(prefix.Length);
            if (name.IndexOfAny(new[] { '/', '\\' }) >= 0 || !name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                return null;

            int index = bundle.GetFileIndex(name);
            if (index < 0 || bundle.BlockAndDirInfo.DirectoryInfos[index].IsSerialized)
                return null;

            bundle.GetFileRange(index, out long start, out long length);
            ulong offset = stream["offset"].AsULong;
            if (stream["size"].AsUInt != expectedLength ||
                length < expectedLength || offset > (ulong)(length - expectedLength))
                return null;

            bundle.DataReader.Position = start + (long)offset;
            byte[] data = bundle.DataReader.ReadBytes(expectedLength);
            if (data.Length != expectedLength)
                throw new EndOfStreamException($"Incomplete streamed texture data: {path}");

            if (!replaced.TryGetValue(index, out var ranges))
            {
                ranges = new List<Range>();
                replaced.Add(index, ranges);
            }
            ranges.Add(new Range((long)offset, (long)offset + expectedLength));
            return data;
        }

        internal void RemoveUnusedBytes(AssetsManager manager, BundleFileInstance bundleInstance)
        {
            if (replaced.Count == 0)
                return;

            var entries = bundle.BlockAndDirInfo.DirectoryInfos;
            var live = replaced.ToDictionary(item => entries[item.Key].Name, _ => new List<Range>(),
                StringComparer.OrdinalIgnoreCase);
            // Without every type tree we cannot prove that these byte ranges are unused.
            if (!CollectLiveRanges(manager, bundleInstance, live))
                return;

            foreach (var item in replaced)
            {
                int index = item.Key;
                var entry = entries[index];
                var kept = live[entry.Name];
                var discard = Subtract(Merge(item.Value), Merge(kept)).ToList();
                if (discard.Count == 0)
                    continue;

                bundle.GetFileRange(index, out long start, out long length);
                // Preserve the offsets of all live references. LZ4 compresses the cleared ranges.
                entry.Replacer = new MaskedResource(bundle.DataReader.BaseStream, start, length, discard);
            }
        }

        private static bool CollectLiveRanges(AssetsManager manager, BundleFileInstance bundle,
            Dictionary<string, List<Range>> live)
        {
            var entries = bundle.file.BlockAndDirInfo.DirectoryInfos;
            for (int index = 0; index < entries.Count; index++)
            {
                if (!entries[index].IsSerialized)
                    continue;

                var assets = manager.LoadAssetsFileFromBundle(bundle, index, false);
                if (!assets.file.Metadata.TypeTreeEnabled)
                    return false;

                var candidates = new Dictionary<int, bool>();
                foreach (var info in assets.file.AssetInfos)
                {
                    if (!candidates.TryGetValue(info.TypeIdOrIndex, out bool canReferenceResource))
                    {
                        var template = manager.GetTemplateBaseField(assets, info);
                        if (template == null)
                            return false;
                        canReferenceResource = CanReferenceResource(template);
                        candidates.Add(info.TypeIdOrIndex, canReferenceResource);
                    }
                    if (canReferenceResource)
                        CollectLiveRanges(manager.GetBaseField(assets, info), live);
                }
            }

            return true;
        }

        private static bool CanReferenceResource(AssetTypeTemplateField template)
        {
            return template.Type == "StreamingInfo" || template.Type == "StreamedResource" ||
                template.Children.Any(CanReferenceResource);
        }

        private static void CollectLiveRanges(AssetTypeValueField field, Dictionary<string, List<Range>> live)
        {
            if (field.TypeName == "StreamingInfo")
                AddLiveRange(live, field["path"].AsString, field["offset"].AsULong, field["size"].AsUInt);
            else if (field.TypeName == "StreamedResource")
                AddLiveRange(live, field["m_Source"].AsString, field["m_Offset"].AsULong, field["m_Size"].AsULong);
            else
                foreach (var child in field.Children)
                    CollectLiveRanges(child, live);
        }

        private static void AddLiveRange(Dictionary<string, List<Range>> live, string path, ulong offset, ulong size)
        {
            if (string.IsNullOrEmpty(path) || size == 0)
                return;

            int slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            if (live.TryGetValue(path.Substring(slash + 1), out var ranges))
            {
                long start = (long)Math.Min(offset, (ulong)long.MaxValue);
                long end = start + (long)Math.Min(size, (ulong)(long.MaxValue - start));
                ranges.Add(new Range(start, end));
            }
        }

        private static List<Range> Merge(IEnumerable<Range> ranges)
        {
            var merged = new List<Range>();
            foreach (var next in ranges.OrderBy(range => range.Start))
            {
                int last = merged.Count - 1;
                if (last >= 0 && next.Start <= merged[last].End)
                    merged[last] = new Range(merged[last].Start, Math.Max(merged[last].End, next.End));
                else
                    merged.Add(next);
            }
            return merged;
        }

        private static IEnumerable<Range> Subtract(List<Range> replaced, List<Range> live)
        {
            int index = 0;
            foreach (var range in replaced)
            {
                long start = range.Start;
                while (index < live.Count && live[index].Start < range.End)
                {
                    var kept = live[index];
                    if (kept.Start > start)
                        yield return new Range(start, kept.Start);
                    start = Math.Max(start, kept.End);
                    if (start >= range.End)
                        break;
                    index++;
                }
                if (start < range.End)
                    yield return new Range(start, range.End);
            }
        }

        private readonly struct Range
        {
            internal readonly long Start;
            internal readonly long End;

            internal Range(long start, long end)
            {
                Start = start;
                End = end;
            }
        }

        private sealed class MaskedResource : IContentReplacer
        {
            private readonly Stream source;
            private readonly long start;
            private readonly long length;
            private readonly List<Range> discarded;

            internal MaskedResource(Stream source, long start, long length, List<Range> discarded)
            {
                this.source = source;
                this.start = start;
                this.length = length;
                this.discarded = discarded;
            }

            public void Write(AssetsFileWriter writer, bool finalWrite)
            {
                var buffer = new byte[32 * 1024];
                var zeros = new byte[buffer.Length];
                long offset = 0;
                foreach (var range in discarded)
                {
                    Copy(writer, buffer, offset, range.Start - offset);
                    long remaining = range.End - range.Start;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(remaining, zeros.Length);
                        writer.Write(zeros, 0, count);
                        remaining -= count;
                    }
                    offset = range.End;
                }
                Copy(writer, buffer, offset, length - offset);
            }

            private void Copy(AssetsFileWriter writer, byte[] buffer, long offset, long remaining)
            {
                source.Position = start + offset;
                while (remaining > 0)
                {
                    int count = source.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0)
                        throw new EndOfStreamException("Incomplete AssetBundle resource stream.");
                    writer.Write(buffer, 0, count);
                    remaining -= count;
                }
            }

            public bool HasPreview() => false;
            public Stream GetPreviewStream() => throw new NotSupportedException();
            public ContentReplacerType GetReplacerType() => ContentReplacerType.AddOrModify;
            public long GetSize() => length;
        }
    }
}
