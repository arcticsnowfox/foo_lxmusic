using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LxMusic.Bridge.Online
{
    internal static class ApplePlaybackQuality
    {
        internal static string Label(OnlineQuality quality) =>
            quality == OnlineQuality.Lossless ? "ALAC 无损" :
            quality == OnlineQuality.HiRes ? "ALAC Hi-Res" :
            quality == OnlineQuality.Premium ? "Dolby Atmos" :
            quality == OnlineQuality.Standard ? "AAC 128K" : "AAC 256K";

        internal static void CheckResponse(OnlineQuality requested, string returned)
        {
            if (!string.IsNullOrWhiteSpace(returned) && OnlineQuality.FromId(returned) != requested)
                throw new InvalidOperationException("Apple Music 未返回所选的 " + Label(requested) + "，请手动选择其他格式");
        }

        internal static void CheckCodec(OnlineQuality quality, string codec, int sampleRate, int bitDepth)
        {
            var lossless = string.Equals(codec, "alac", StringComparison.OrdinalIgnoreCase);
            var aac = string.Equals(codec, "mp4a", StringComparison.OrdinalIgnoreCase);
            var hires = lossless && (sampleRate > 48000 || bitDepth > 16);
            var matches = quality == OnlineQuality.HiRes ? hires :
                quality == OnlineQuality.Lossless ? lossless :
                quality == OnlineQuality.High || quality == OnlineQuality.Standard ? aac :
                quality == OnlineQuality.Premium && string.Equals(codec, "ec-3", StringComparison.OrdinalIgnoreCase);
            if (!matches)
                throw new InvalidOperationException("Apple Music 实际音轨为 " + codec +
                    "，与所选 " + Label(quality) + " 不符，请选择其他格式");
        }

        // A master playlist can contain AAC, ALAC and Atmos at once. Bandwidth
        // alone cannot identify the requested format.
        internal static string SelectVariant(string url, string[] lines, OnlineQuality quality)
        {
            var variants = new List<Tuple<string, string, long>>();
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase)) continue;
                var attributes = line.Substring(line.IndexOf(':') + 1);
                var codec = Regex.Match(attributes, "(?:^|,)CODECS=\"([^\"]+)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                long.TryParse(Regex.Match(attributes, @"(?:^|,)BANDWIDTH=(\d+)").Groups[1].Value, out var bandwidth);
                for (var n = i + 1; n < lines.Length; n++)
                {
                    var candidate = lines[n].Trim();
                    if (candidate.Length == 0) continue;
                    if (!candidate.StartsWith("#", StringComparison.Ordinal))
                        variants.Add(Tuple.Create(new Uri(new Uri(url), candidate).AbsoluteUri, codec, bandwidth));
                    break;
                }
            }
            if (variants.Count == 0) return null;
            var wanted = quality == OnlineQuality.Lossless || quality == OnlineQuality.HiRes ? "alac" :
                quality == OnlineQuality.Premium ? "ec-3" : "mp4a";
            var matching = variants.Where(item => item.Item2.Split(',').Any(codec =>
                codec.Trim().StartsWith(wanted, StringComparison.OrdinalIgnoreCase))).ToList();
            // Some servers omit CODECS; the initialization segment is checked
            // before any samples are downloaded or a cache entry is accepted.
            if (matching.Count == 0) matching = variants.Where(item => item.Item2.Length == 0).ToList();
            if (matching.Count == 0) throw new InvalidOperationException("Apple Music 清单没有 " + Label(quality) + " 音轨");
            return (quality == OnlineQuality.Standard ? matching.OrderBy(item => item.Item3) :
                matching.OrderByDescending(item => item.Item3)).First().Item1;
        }
    }
}
