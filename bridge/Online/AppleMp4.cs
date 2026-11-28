using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace LxMusic.Bridge.Online
{
    internal sealed class AppleMp4Box
    {
        internal string Type;
        internal int Start;
        internal long End;
        internal int Header;
        internal int Body;
        internal int EndInt => checked((int)End);
    }

    internal sealed class AppleTrexInfo
    {
        internal long DefaultSampleSize;
        internal long DefaultSampleDuration;
    }

    internal sealed class AppleSubsample
    {
        internal int ClearBytes;
        internal long ProtectedBytes;
    }

    internal sealed class AppleFragmentSample
    {
        internal long Offset;
        internal long Size;
        internal long Duration;
    }

    internal sealed class AppleFragmentInfo
    {
        internal long TrackId;
        internal int MoofStart;
        internal int PayloadStart;
        internal long PayloadSize;
        internal List<AppleFragmentSample> Samples = new List<AppleFragmentSample>();
        internal List<List<AppleSubsample>> Subsamples = new List<List<AppleSubsample>>();
    }

    internal static class AppleMp4
    {
        private static readonly HashSet<string> Containers = new HashSet<string>(StringComparer.Ordinal)
        {
            "moov", "trak", "mdia", "minf", "stbl", "edts", "dinf", "mvex", "sinf", "schi"
        };
        private static readonly byte[] PiffSencUuid =
        {
            0xa2, 0x39, 0x4f, 0x52, 0x5a, 0x9b, 0x4f, 0x14,
            0xa2, 0x44, 0x6c, 0x42, 0x7c, 0x64, 0x8d, 0xf4
        };

        internal static AppleMp4Box ReadBox(byte[] data, int start, int limit = -1, bool headerOnly = false)
        {
            if (limit < 0) limit = data.Length;
            Require(limit >= 0 && limit <= data.Length, "MP4 盒边界无效");
            Require(start >= 0 && start <= limit - 8, "MP4 盒头不完整");
            var size32 = U32(data, start, limit);
            var type = Encoding.GetEncoding(28591).GetString(data, start + 4, 4);
            long size = size32;
            var header = 8;
            if (size32 == 1)
            {
                Require(start <= limit - 16, type + " 扩展盒头不完整");
                size = checked((long)U64(data, start + 8, limit));
                Require(size >= 0, type + " 盒长度超出支持范围");
                header = 16;
            }
            else if (size32 == 0) size = limit - start;
            Require(size >= header, type + " 盒长度越界");
            var end = (long)start + size;
            Require(headerOnly || end <= limit, type + " 盒长度越界");
            return new AppleMp4Box
            {
                Type = type, Start = start, End = end, Header = header, Body = start + header
            };
        }

        internal static List<AppleMp4Box> Children(byte[] data, AppleMp4Box parent, int from = -1)
        {
            if (from < 0) from = parent.Body;
            Require(parent.End <= data.Length, parent.Type + " 容器不完整");
            Require(from >= 0 && from <= parent.End, parent.Type + " 子盒起点无效");
            var result = new List<AppleMp4Box>();
            var position = from;
            while (parent.End - position >= 8)
            {
                var child = ReadBox(data, position, parent.EndInt);
                result.Add(child);
                position = child.EndInt;
            }
            return result;
        }

        internal static bool IsContainer(string type) => Containers.Contains(type);

        internal static byte[] MakeBox(string type, params byte[][] parts)
        {
            Require(type != null && type.Length == 4, "MP4 盒类型无效");
            long bodySize = parts.Sum(part => (long)(part?.Length ?? 0));
            var size = checked(8L + bodySize);
            Require(size <= int.MaxValue, "MP4 盒过大");
            var output = new byte[(int)size];
            PutU32(output, 0, size);
            Encoding.GetEncoding(28591).GetBytes(type).CopyTo(output, 4);
            var offset = 8;
            foreach (var part in parts.Where(item => item != null))
            {
                Buffer.BlockCopy(part, 0, output, offset, part.Length);
                offset += part.Length;
            }
            return output;
        }

        internal static byte[] FullBox(string type, params byte[][] parts) =>
            MakeBox(type, new[] { new byte[4] }.Concat(parts ?? Array.Empty<byte[]>()).ToArray());

        internal static List<AppleMp4Box> FindBoxes(byte[] data, AppleMp4Box parent, string type, int from = -1)
        {
            var result = new List<AppleMp4Box>();
            foreach (var child in Children(data, parent, from))
            {
                if (child.Type == type) result.Add(child);
                if (IsContainer(child.Type) || child.Type == "stsd" || child.Type == "enca")
                {
                    var nestedFrom = child.Type == "stsd" ? child.Body + 8 :
                        child.Type == "enca" ? child.Body + 28 : child.Body;
                    result.AddRange(FindBoxes(data, child, type, nestedFrom));
                }
            }
            return result;
        }

        internal static Dictionary<long, AppleTrexInfo> ReadTrex(byte[] data, AppleMp4Box moov)
        {
            var result = new Dictionary<long, AppleTrexInfo>();
            foreach (var trex in FindBoxes(data, moov, "trex"))
            {
                var limit = trex.EndInt;
                RequireBytes(data, trex.Body, 20, limit);
                result[U32(data, trex.Body + 4, limit)] = new AppleTrexInfo
                {
                    DefaultSampleDuration = U32(data, trex.Body + 12, limit),
                    DefaultSampleSize = U32(data, trex.Body + 16, limit)
                };
            }
            return result;
        }

        internal static AppleFragmentInfo ParseFragment(byte[] data, AppleMp4Box moof,
            Dictionary<long, AppleTrexInfo> trex, int ivSize, long baseOffset)
        {
            Require(moof.Type == "moof", "Apple Music 分片起点不是 moof");
            Require(ivSize >= 0 && baseOffset >= 0, "MP4 分片参数无效");
            var next = ReadBox(data, moof.EndInt, data.Length, true);
            while (next.Type == "emsg" || next.Type == "prft")
                next = ReadBox(data, next.EndInt, data.Length, true);
            Require(next.Type == "mdat", "moof 后缺少 mdat");

            var samples = new List<AppleFragmentSample>();
            var subsamples = new List<List<AppleSubsample>>();
            long trackId = 0;
            foreach (var traf in Children(data, moof).Where(item => item.Type == "traf"))
            {
                var info = ParseTraf(data, traf, trex, ivSize);
                if (info.Truns.Count == 0) continue;
                trackId = info.TrackId;
                var sampleIndex = 0;
                foreach (var trun in info.Truns)
                {
                    var origin = info.BaseDataOffset ?? checked(baseOffset + moof.Start);
                    var offset = checked(origin + trun.DataOffset - baseOffset);
                    foreach (var source in trun.Samples)
                    {
                        samples.Add(new AppleFragmentSample
                        {
                            Offset = offset, Size = source.Size, Duration = source.Duration
                        });
                        subsamples.Add(sampleIndex < info.Subsamples.Count
                            ? info.Subsamples[sampleIndex] : new List<AppleSubsample>());
                        sampleIndex++;
                        offset = checked(offset + source.Size);
                    }
                }
            }
            return new AppleFragmentInfo
            {
                TrackId = trackId, MoofStart = moof.Start, PayloadStart = next.Body,
                PayloadSize = next.End - next.Body, Samples = samples, Subsamples = subsamples
            };
        }

        internal static byte[] TransformInit(byte[] data, AppleMp4Box parent)
        {
            if (parent.Type == "pssh") return Array.Empty<byte>();
            if (parent.Type == "sbgp" || parent.Type == "sgpd")
            {
                var type = ReadType(data, parent, parent.Body + 4);
                if (type == "seam" || type == "seig") return Array.Empty<byte>();
            }
            if (parent.Type == "enca")
            {
                RequireBytes(data, parent.Body, 28, parent.EndInt);
                var format = "mp4a";
                var parts = new List<byte[]>();
                foreach (var child in Children(data, parent, parent.Body + 28))
                {
                    if (child.Type == "sinf")
                    {
                        var frma = FindBoxes(data, child, "frma").FirstOrDefault();
                        if (frma != null) format = ReadType(data, frma, frma.Body);
                    }
                    else parts.Add(TransformInit(data, child));
                }
                var header = new byte[28];
                Buffer.BlockCopy(data, parent.Body, header, 0, header.Length);
                return MakeBox(format, new[] { header }.Concat(parts).ToArray());
            }
            if (parent.Type == "stsd")
            {
                RequireBytes(data, parent.Body, 8, parent.EndInt);
                var entries = Children(data, parent, parent.Body + 8);
                Require(entries.Count > 0, "stsd 没有样本描述");
                var header = new byte[8];
                Buffer.BlockCopy(data, parent.Body, header, 0, 4);
                PutU32(header, 4, entries.Count);
                return MakeBox("stsd", new[] { header }.Concat(
                    entries.Select(item => TransformInit(data, item))).ToArray());
            }
            if (IsContainer(parent.Type))
                return MakeBox(parent.Type,
                    Children(data, parent).Select(item => TransformInit(data, item)).ToArray());
            var output = new byte[parent.EndInt - parent.Start];
            Buffer.BlockCopy(data, parent.Start, output, 0, output.Length);
            return output;
        }

        internal static int ReadIvSize(byte[] data, AppleMp4Box moov)
        {
            var tenc = FindBoxes(data, moov, "tenc").FirstOrDefault();
            if (tenc == null) return 0;
            RequireBytes(data, tenc.Body, 8, tenc.EndInt);
            var version = data[tenc.Body];
            if (version > 0 && (data[tenc.Body + 5] & 15) != 0)
                throw new InvalidOperationException("暂不支持跳块加密的 Apple Music 码流");
            return data[tenc.Body + 7] & 255;
        }

        internal static long ReadTimescale(byte[] data, AppleMp4Box moov, string type)
        {
            var box = type == "mvhd" ? Children(data, moov).FirstOrDefault(item => item.Type == type) :
                FindBoxes(data, moov, type).FirstOrDefault();
            if (box == null) return 0;
            RequireBytes(data, box.Body, 1, box.EndInt);
            var version = data[box.Body];
            return U32(data, box.Body + (version == 1 ? 20 : 12), box.EndInt);
        }

        internal static string ReadType(byte[] data, AppleMp4Box box, int at)
        {
            RequireBytes(data, at, 4, box.EndInt);
            return Encoding.GetEncoding(28591).GetString(data, at, 4);
        }

        internal static long U16(byte[] data, int at, int limit = -1)
        {
            if (limit < 0) limit = data.Length;
            RequireBytes(data, at, 2, limit);
            return ((long)data[at] << 8) | data[at + 1];
        }

        internal static long U32(byte[] data, int at, int limit = -1)
        {
            if (limit < 0) limit = data.Length;
            RequireBytes(data, at, 4, limit);
            return ((long)data[at] << 24) | ((long)data[at + 1] << 16) |
                ((long)data[at + 2] << 8) | data[at + 3];
        }

        internal static ulong U64(byte[] data, int at, int limit = -1)
        {
            if (limit < 0) limit = data.Length;
            RequireBytes(data, at, 8, limit);
            ulong value = 0;
            for (var i = 0; i < 8; i++) value = (value << 8) | data[at + i];
            return value;
        }

        internal static void PutU32(byte[] data, int at, long value)
        {
            Require(value >= 0 && value <= uint.MaxValue && at >= 0 && at <= data.Length - 4, "MP4 32 位字段越界");
            data[at] = (byte)(value >> 24); data[at + 1] = (byte)(value >> 16);
            data[at + 2] = (byte)(value >> 8); data[at + 3] = (byte)value;
        }

        internal static void PutU64(byte[] data, int at, long value)
        {
            Require(value >= 0 && at >= 0 && at <= data.Length - 8, "MP4 64 位字段越界");
            for (var i = 0; i < 8; i++) data[at + i] = (byte)(value >> (56 - i * 8));
        }

        internal static void RequireBytes(byte[] data, int at, int count, int limit)
        {
            Require(at >= 0 && count >= 0 && limit <= data.Length && at <= limit && count <= limit - at,
                "MP4 字段不完整");
        }

        internal static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private sealed class MutableSample
        {
            internal long Size, Duration;
        }
        private sealed class TrunInfo
        {
            internal int DataOffset;
            internal List<MutableSample> Samples = new List<MutableSample>();
        }
        private sealed class TrafInfo
        {
            internal long TrackId;
            internal long? BaseDataOffset;
            internal long DefaultSampleSize, DefaultSampleDuration;
            internal List<TrunInfo> Truns = new List<TrunInfo>();
            internal List<List<AppleSubsample>> Subsamples = new List<List<AppleSubsample>>();
        }

        private static TrafInfo ParseTraf(byte[] data, AppleMp4Box traf,
            Dictionary<long, AppleTrexInfo> trex, int ivSize)
        {
            var info = new TrafInfo();
            AppleMp4Box senc = null;
            foreach (var child in Children(data, traf))
            {
                var limit = child.EndInt;
                switch (child.Type)
                {
                    case "tfhd":
                    {
                        var flags = U32(data, child.Body, limit) & 0xffffff;
                        info.TrackId = U32(data, child.Body + 4, limit);
                        var at = child.Body + 8;
                        if ((flags & 1) != 0) { info.BaseDataOffset = checked((long)U64(data, at, limit)); at += 8; }
                        if ((flags & 2) != 0) at += 4;
                        if ((flags & 8) != 0) { info.DefaultSampleDuration = U32(data, at, limit); at += 4; }
                        if ((flags & 16) != 0) info.DefaultSampleSize = U32(data, at, limit);
                        break;
                    }
                    case "trun":
                    {
                        var flags = U32(data, child.Body, limit) & 0xffffff;
                        var count = U32(data, child.Body + 4, limit);
                        var at = child.Body + 8;
                        var trun = new TrunInfo();
                        if ((flags & 1) != 0) { trun.DataOffset = (int)U32(data, at, limit); at += 4; }
                        if ((flags & 4) != 0) at += 4;
                        var fieldBytes = new[] { 0x100, 0x200, 0x400, 0x800 }.Count(flag => (flags & flag) != 0) * 4;
                        var maximum = fieldBytes == 0 ? (long)data.Length : (limit - at) / fieldBytes;
                        Require(count <= maximum && count <= int.MaxValue, "trun 样本数越界");
                        for (var i = 0; i < count; i++)
                        {
                            var sample = new MutableSample();
                            if ((flags & 0x100) != 0) { sample.Duration = U32(data, at, limit); at += 4; }
                            if ((flags & 0x200) != 0) { sample.Size = U32(data, at, limit); at += 4; }
                            if ((flags & 0x400) != 0) at += 4;
                            if ((flags & 0x800) != 0) at += 4;
                            trun.Samples.Add(sample);
                        }
                        info.Truns.Add(trun);
                        break;
                    }
                    case "senc":
                        senc = child;
                        break;
                    case "uuid":
                        RequireBytes(data, child.Body, 16, limit);
                        if (data.Skip(child.Body).Take(16).SequenceEqual(PiffSencUuid)) senc = child;
                        break;
                }
            }
            trex.TryGetValue(info.TrackId, out var defaults);
            if (info.DefaultSampleSize == 0) info.DefaultSampleSize = defaults?.DefaultSampleSize ?? 0;
            if (info.DefaultSampleDuration == 0) info.DefaultSampleDuration = defaults?.DefaultSampleDuration ?? 0;
            foreach (var sample in info.Truns.SelectMany(trun => trun.Samples))
            {
                if (sample.Size == 0) sample.Size = info.DefaultSampleSize;
                if (sample.Duration == 0) sample.Duration = info.DefaultSampleDuration;
            }
            var sampleCount = info.Truns.Sum(trun => trun.Samples.Count);
            info.Subsamples = senc == null ? EmptySubsamples(sampleCount) : ParseSenc(data, senc, sampleCount, ivSize);
            return info;
        }

        private static List<List<AppleSubsample>> ParseSenc(byte[] data, AppleMp4Box box, int count, int ivSize)
        {
            var at = box.Body + (box.Type == "uuid" ? 16 : 0);
            var limit = box.EndInt;
            var flags = U32(data, at, limit) & 0xffffff;
            Require(U32(data, at + 4, limit) == count, "senc 与 trun 样本数不一致");
            if ((flags & 2) == 0) return EmptySubsamples(count);
            var bytes = data.Skip(at + 8).Take(limit - at - 8).ToArray();
            foreach (var candidate in new[] { ivSize, 0, 8, 16 }.Distinct())
            {
                var offset = 0;
                var result = new List<List<AppleSubsample>>();
                var valid = true;
                for (var i = 0; i < count; i++)
                {
                    if (candidate > bytes.Length - offset) { valid = false; break; }
                    offset += candidate;
                    if (bytes.Length - offset < 2) { valid = false; break; }
                    var patterns = (int)U16(bytes, offset);
                    offset += 2;
                    if (patterns > (bytes.Length - offset) / 6) { valid = false; break; }
                    var list = new List<AppleSubsample>();
                    for (var n = 0; n < patterns; n++)
                    {
                        list.Add(new AppleSubsample
                        {
                            ClearBytes = (int)U16(bytes, offset),
                            ProtectedBytes = U32(bytes, offset + 2)
                        });
                        offset += 6;
                    }
                    result.Add(list);
                }
                if (valid && offset == bytes.Length) return result;
            }
            throw new InvalidOperationException("senc 子样本信息解析失败");
        }

        private static List<List<AppleSubsample>> EmptySubsamples(int count) =>
            Enumerable.Range(0, count).Select(_ => new List<AppleSubsample>()).ToList();
    }
}
