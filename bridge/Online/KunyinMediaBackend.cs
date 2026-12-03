using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    /// <summary>
    /// ikun/Kunyin's private app media endpoint. The web/plugin endpoint
    /// (/music/url) was retired in favour of /app/getUrl with the subscription
    /// key in the JSON "authst" field.
    /// </summary>
    internal static class KunyinMediaBackend
    {
        private static readonly Regex ApiUrlPattern = new Regex(
            @"(?im)^\s*(?:const|let|var)\s+API_URL\s*=\s*[""']([^""']+)[""']",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex ApiKeyPattern = new Regex(
            @"(?im)^\s*(?:const|let|var)\s+API_KEY\s*=\s*[""']([^""']+)[""']",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal sealed class Endpoints
        {
            internal string Origin;
            internal string Key;
        }

        internal static Endpoints EndpointsFor(StoredOnlineSource source)
        {
            var script = source?.Script ?? string.Empty;
            var url = ApiUrlPattern.Match(script).Groups[1].Value.Trim();
            var key = ApiKeyPattern.Match(script).Groups[1].Value.Trim();
            if (url.Length == 0 || key.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
                return null;
            return new Endpoints
            {
                Origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/'),
                Key = key
            };
        }

        internal static bool CanResolve(OnlineSourceState source, StoredOnlineSource stored) =>
            EndpointsFor(stored) != null && IsKunyinSource(source, stored);

        internal static bool Handles(OnlineTrack track) =>
            ReferenceEquals(track?.Platform, OnlinePlatform.Qq) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Kugou) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Netease) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Kuwo) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Apple);

        internal static ResolvedOnlineMedia Resolve(
            OnlineTrack track, OnlineQuality quality, Endpoints endpoints)
        {
            if (track == null) throw new ArgumentNullException(nameof(track));
            if (endpoints == null) throw new ArgumentNullException(nameof(endpoints));
            var response = RequestMedia(track.Platform, track.Id, track.MusicInfoJson,
                QualityId(quality), endpoints);
            var url = response.Value<string>("url") ?? string.Empty;
            if (url.Length == 0) throw new InvalidOperationException("ikun 播放接口没有返回地址");
            if (IsEncryptedContainer(url))
            {
                var ekey = response.Value<string>("ekey");
                if (string.IsNullOrWhiteSpace(ekey))
                    throw new InvalidOperationException("QQ Music 加密媒体缺少 ekey");
                var local = PrepareEncrypted(track, quality, url, ekey);
                return new ResolvedOnlineMedia
                {
                    Url = local,
                    Quality = quality ?? OnlineQuality.High,
                    SourceQuality = (quality ?? OnlineQuality.High).Id,
                    MimeType = OnlineMusicRepository.MimeTypeFromUrl(local)
                };
            }
            url = OnlineHttp.ValidatePublicHttpUrl(url);
            return new ResolvedOnlineMedia
            {
                Url = url,
                Quality = OnlineQuality.FromId(response.Value<string>("quality")) ?? quality,
                SourceQuality = response.Value<string>("quality") ?? quality?.Id,
                MimeType = OnlineMusicRepository.MimeTypeFromUrl(url)
            };
        }

        internal static JObject RequestMedia(OnlinePlatform platform, string musicId,
            string musicInfoJson, string quality, Endpoints endpoints)
        {
            var mappedId = MusicId(platform, musicId, musicInfoJson);
            if (mappedId.Length == 0)
                throw new InvalidOperationException("歌曲缺少 ikun 播放标识");
            var body = new JObject
            {
                ["platform"] = PlatformId(platform),
                ["musicId"] = mappedId,
                ["quality"] = QualityId(quality),
                ["authst"] = endpoints.Key
            };
            var response = OnlineHttp.Execute(
                endpoints.Origin + "/app/getUrl",
                method: "POST",
                headers: new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json",
                    ["Accept"] = "",
                    ["Accept-Encoding"] = "gzip",
                    ["User-Agent"] = "okhttp/5.5.1"
                },
                body: Encoding.UTF8.GetBytes(body.ToString(Newtonsoft.Json.Formatting.None)),
                timeoutMs: 45000,
                maxBytes: 1024 * 1024,
                useSystemProxy: true);
            if (!response.Ok) throw new InvalidOperationException("ikun 播放接口 HTTP " + response.StatusCode);
            JObject root;
            try { root = JObject.Parse(response.Body.TrimStart('\uFEFF')); }
            catch (Exception ex) { throw new InvalidOperationException("ikun 播放接口响应无效", ex); }
            var code = root.Value<int?> ("code") ?? 0;
            if (code == 401 || code == 403)
                throw new InvalidOperationException("ikun 卡密无效或已过期");
            if (code != 200)
                throw new InvalidOperationException("ikun 播放接口未能获取地址");
            return root;
        }

        private static bool IsKunyinSource(OnlineSourceState source, StoredOnlineSource stored)
        {
            var text = string.Join(" ", source?.Name ?? string.Empty,
                source?.Descriptor?.Author ?? string.Empty, stored?.Url ?? string.Empty).ToLowerInvariant();
            return text.Contains("ikun") || text.Contains("iqon") || text.Contains("kunyin") ||
                text.Contains("c.wwwweb.top");
        }

        private static string PlatformId(OnlinePlatform platform) =>
            ReferenceEquals(platform, OnlinePlatform.Qq) ? "qq" :
            ReferenceEquals(platform, OnlinePlatform.Kugou) ? "kugou" :
            ReferenceEquals(platform, OnlinePlatform.Netease) ? "wyy" :
            ReferenceEquals(platform, OnlinePlatform.Kuwo) ? "kuwo" :
            ReferenceEquals(platform, OnlinePlatform.Apple) ? "apple" : string.Empty;

        private static string QualityId(string quality) => OnlineQuality.FromId(quality)?.Id ?? "320k";

        private static string QualityId(OnlineQuality quality)
        {
            quality = quality ?? OnlineQuality.High;
            if (ReferenceEquals(quality, OnlineQuality.Standard)) return "128k";
            if (ReferenceEquals(quality, OnlineQuality.High)) return "320k";
            if (ReferenceEquals(quality, OnlineQuality.Lossless)) return "flac";
            if (ReferenceEquals(quality, OnlineQuality.HiRes)) return "hires";
            if (ReferenceEquals(quality, OnlineQuality.Premium)) return "atmos";
            if (ReferenceEquals(quality, OnlineQuality.Master)) return "master";
            return "320k";
        }

        private static string MusicId(OnlinePlatform platform, string fallback, string musicInfoJson)
        {
            JObject info;
            try { info = OnlineMusicRepository.SafeParse(musicInfoJson); }
            catch { info = new JObject(); }
            string value;
            if (ReferenceEquals(platform, OnlinePlatform.Kugou))
                value = info.Value<string>("hash") ?? info.Value<string>("filehash") ??
                    info.Value<string>("FileHash") ?? fallback;
            else if (ReferenceEquals(platform, OnlinePlatform.Qq))
                value = info.Value<string>("songmid") ?? info.Value<string>("songId") ?? fallback;
            else
                value = info.Value<string>("songId") ?? info.Value<string>("id") ?? fallback;
            value = (value ?? string.Empty).Trim();
            if (ReferenceEquals(platform, OnlinePlatform.Kuwo) &&
                value.StartsWith("MUSIC_", StringComparison.OrdinalIgnoreCase))
                value = value.Substring(6);
            return value;
        }

        private static string PrepareEncrypted(OnlineTrack track, OnlineQuality quality,
            string url, string ekey)
        {
            var directory = AppPaths.File("qq-audio");
            Directory.CreateDirectory(directory);
            var safeId = Regex.Replace(track.Id ?? string.Empty, "[^0-9A-Za-z_-]", "_");
            if (safeId.Length == 0) safeId = TextUtil.Md5Hex(url);
            var qualityId = (quality ?? OnlineQuality.High).Id;
            var existing = Directory.GetFiles(directory, safeId + "-" + qualityId + ".*")
                .FirstOrDefault();
            if (existing != null && new FileInfo(existing).Length > 1024) return existing;

            var response = OnlineHttp.Execute(
                OnlineHttp.ValidatePublicHttpUrl(url),
                headers: new Dictionary<string, string>
                {
                    ["Accept"] = "*/*",
                    ["User-Agent"] = "okhttp/5.5.1"
                },
                timeoutMs: 60000,
                maxBytes: 32 * 1024 * 1024,
                useSystemProxy: true);
            if (!response.Ok) throw new InvalidOperationException("QQ Music 加密音频下载失败 HTTP " + response.StatusCode);
            if (response.BodyBytes.Length < 16) throw new InvalidOperationException("QQ Music 加密音频为空");
            var decrypted = new MflacCrypto(ekey).Decrypt(response.BodyBytes);
            var extension = MflacCrypto.DetectExtension(decrypted);
            if (extension == ".audio") throw new InvalidOperationException("QQ Music 解密后无法识别音频格式");
            var finalPath = Path.Combine(directory, safeId + "-" + qualityId + extension);
            var temporary = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, decrypted);
                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(temporary, finalPath);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
            try
            {
                foreach (var old in new DirectoryInfo(directory).GetFiles()
                    .Where(item => DateTime.UtcNow - item.LastWriteTimeUtc > TimeSpan.FromDays(30)))
                    old.Delete();
            }
            catch { }
            return finalPath;
        }

        private static bool IsEncryptedContainer(string url)
        {
            var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
            return new[] { ".mflac", ".mgg", ".mgg0", ".mgg1", ".qmc0", ".qmc2", ".qmc3", ".qmcflac" }
                .Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        }
    }
}
