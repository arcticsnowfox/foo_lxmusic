using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    /// <summary>
    /// Public Apple Music catalog adapter. The request and response shapes are
    /// compatible with the MIT-licensed Kunyin Apple provider. Playback URLs
    /// remain the responsibility of the imported LX source. Preview metadata
    /// is retained for compatibility but is never substituted for full playback.
    /// </summary>
    public static class AppleMusicCatalog
    {
        private const string ApiOrigin = "https://c.wwwweb.top";

        public static OnlineSearchPage SearchTracks(string query, int page, int limit)
        {
            var root = Search(query, "song", page, limit);
            return Page(root, page, limit,
                Rows(root).Select(ParseTrack).Where(item => item != null).ToList());
        }

        public static OnlineCollectionPage SearchAlbums(string query, int page, int limit)
        {
            var root = Search(query, "album", page, limit);
            return CollectionPage(root, page, limit,
                Rows(root).Select(ParseAlbum).Where(item => item != null).ToList());
        }

        public static OnlineCollectionPage SearchArtists(string query, int page, int limit)
        {
            var root = Search(query, "artist", page, limit);
            return CollectionPage(root, page, limit,
                Rows(root).Select(ParseArtist).Where(item => item != null).ToList());
        }

        public static OnlineSearchPage AlbumTracks(OnlineCollection album, int page, int limit)
        {
            if (album == null || string.IsNullOrWhiteSpace(album.Id))
                throw new InvalidOperationException("Apple Music 专辑标识无效");
            var root = Post("/music/album", new JObject
            {
                ["source"] = "am",
                ["musicId"] = album.Id,
                ["page"] = Math.Max(1, page),
                ["limit"] = Math.Max(1, Math.Min(100, limit))
            });
            return Page(root, page, limit,
                Rows(root).Select(ParseTrack).Where(item => item != null).ToList());
        }

        public static OnlineSearchPage ArtistTracks(OnlineCollection artist, int page, int limit)
        {
            if (artist == null || string.IsNullOrWhiteSpace(artist.Id))
                throw new InvalidOperationException("Apple Music 歌手标识无效");
            var root = Post("/music/artist", new JObject
            {
                ["source"] = "am",
                ["musicId"] = artist.Id,
                ["view"] = "songs",
                ["page"] = Math.Max(1, page),
                ["limit"] = Math.Max(1, Math.Min(100, limit))
            });
            return Page(root, page, limit,
                Rows(root).Select(ParseTrack).Where(item => item != null).ToList());
        }

        public static string Lyric(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            var data = Post("/music/lyric", new JObject
            {
                ["source"] = "am",
                ["musicId"] = id
            })["data"] as JObject;
            var text = data?.Value<string>("lyric");
            if (string.IsNullOrWhiteSpace(text)) return null;
            // TTML from Apple is useful to the mobile client but not to the
            // current foobar lyric dialog. Only return timed LRC here.
            return text.IndexOf('[') >= 0 ? text : null;
        }

        public static OnlineCollectionPage ArtistAlbums(OnlineCollection artist, int page, int limit)
        {
            if (artist == null || string.IsNullOrWhiteSpace(artist.Id))
                throw new InvalidOperationException("Apple Music 歌手标识无效");
            var root = Post("/music/artist", new JObject
            {
                ["source"] = "am", ["musicId"] = artist.Id, ["view"] = "albums",
                ["page"] = Math.Max(1, page), ["limit"] = Math.Max(1, Math.Min(100, limit))
            });
            return CollectionPage(root, page, limit,
                Rows(root).Select(ParseAlbum).Where(item => item != null).ToList());
        }

        public static OnlineTrack ParseTrack(JObject item)
        {
            if (item == null) return null;
            var id = Text(item, "songId", "songMid", "id");
            var title = Text(item, "songName", "name", "title");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) return null;

            var artist = Text(item, "artistName", "artist");
            if (string.IsNullOrWhiteSpace(artist))
            {
                artist = string.Join("、", (item["artists"] as JArray ?? new JArray())
                    .OfType<JObject>().Select(value => Text(value, "name"))
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            }
            var album = Text(item, "albumName", "album");
            var cover = Text(item, "coverUrl", "cover");
            var preview = Text(item, "previewUrl");
            var durationText = Text(item, "duration", "durationInMillis");

            var qualityObject = item["quality"] as JObject;
            var qualities = new List<OnlineQuality>();
            if (qualityObject != null)
            {
                foreach (var property in qualityObject.Properties())
                {
                    var quality = OnlineQuality.FromId(property.Name);
                    if (quality != null && !qualities.Contains(quality)) qualities.Add(quality);
                }
            }
            foreach (var trait in (item["audioTraits"] as JArray ?? new JArray()).Values<string>())
            {
                var quality = trait == "lossless" ? OnlineQuality.Lossless :
                    trait == "atmos" || trait == "spatial" ? OnlineQuality.Premium :
                    trait == "lossy-stereo" ? OnlineQuality.High : null;
                if (quality != null && !qualities.Contains(quality)) qualities.Add(quality);
            }
            if (qualities.Count == 0) qualities.Add(OnlineQuality.High);

            var types = new JObject();
            foreach (var quality in qualities)
                types[quality.Id] = new JObject { ["id"] = id, ["quality"] = quality.Id };

            long numericId;
            var idToken = long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out numericId)
                ? new JValue(numericId) : new JValue(id);
            var musicInfo = new JObject
            {
                ["source"] = "am",
                ["id"] = idToken.DeepClone(),
                ["songId"] = idToken.DeepClone(),
                ["songmid"] = id,
                ["adamId"] = idToken.DeepClone(),
                ["name"] = title,
                ["title"] = title,
                ["singer"] = artist,
                ["artist"] = artist,
                ["artistId"] = item["artistId"]?.DeepClone() ?? JValue.CreateNull(),
                ["artists"] = item["artists"]?.DeepClone() ?? new JArray(),
                ["albumName"] = album,
                ["albumId"] = item["albumId"]?.DeepClone() ?? JValue.CreateNull(),
                ["albumArtist"] = OnlineCollectionSearch.AlbumArtistFromInfo(item),
                ["interval"] = Math.Max(0, DurationSeconds(durationText)),
                ["trackNumber"] = item["trackNumber"]?.DeepClone() ?? JValue.CreateNull(),
                ["discNumber"] = item["discNumber"]?.DeepClone() ?? JValue.CreateNull(),
                ["isrc"] = Text(item, "isrc"),
                ["previewUrl"] = preview,
                ["audioTraits"] = item["audioTraits"]?.DeepClone() ?? new JArray(),
                ["quality"] = qualityObject?.DeepClone() ?? new JObject(),
                ["_types"] = types
            };

            return new OnlineTrack
            {
                Platform = OnlinePlatform.Apple,
                Id = id,
                Title = title,
                Artist = artist,
                Album = album,
                DurationMs = (long)Math.Round(Math.Max(0, DurationSeconds(durationText)) * 1000.0,
                    MidpointRounding.AwayFromZero),
                ArtworkUrl = cover,
                AvailableQualities = qualities,
                MusicInfoJson = musicInfo.ToString(Formatting.None)
            };
        }

        public static OnlineCollection ParseAlbum(JObject item)
        {
            if (item == null) return null;
            var id = Text(item, "id", "albumId");
            var title = Text(item, "name", "title", "albumName");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) return null;
            return new OnlineCollection
            {
                Platform = OnlinePlatform.Apple,
                Id = id,
                Title = title,
                Subtitle = Text(item, "artist", "artistName"),
                ArtworkUrl = Text(item, "cover", "coverUrl"),
                Kind = OnlineCollectionKind.Album,
                TrackCount = Number(item, "total", "trackCount")
            };
        }

        public static OnlineCollection ParseArtist(JObject item)
        {
            if (item == null) return null;
            var id = Text(item, "id", "artistId");
            var title = Text(item, "name", "artistName", "title");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) return null;
            return new OnlineCollection
            {
                Platform = OnlinePlatform.Apple,
                Id = id,
                Title = title,
                Subtitle = "Apple Music",
                ArtworkUrl = Text(item, "cover", "coverUrl", "avatar"),
                Kind = OnlineCollectionKind.Category,
                TrackCount = Number(item, "songCount", "musicCount")
            };
        }

        private static JObject Search(string query, string type, int page, int limit)
        {
            var clean = (query ?? string.Empty).Trim();
            if (clean.Length == 0) throw new InvalidOperationException("请输入搜索内容");
            return Post("/music/search", new JObject
            {
                ["source"] = "am",
                ["keyword"] = clean,
                ["type"] = type,
                ["page"] = Math.Max(1, page),
                ["limit"] = Math.Max(1, Math.Min(50, limit))
            });
        }

        private static JObject Post(string path, JObject body)
        {
            var response = OnlineHttp.Execute(ApiOrigin + path, "POST",
                new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json",
                    ["Accept"] = "application/json"
                }, Encoding.UTF8.GetBytes(body.ToString(Formatting.None)),
                timeoutMs: 20000, maxBytes: 8 * 1024 * 1024, useSystemProxy: true);
            if (!response.Ok) throw new InvalidOperationException("Apple Music 服务返回 HTTP " + response.StatusCode);
            var root = OnlineMusicRepository.SafeParse(response.Body);
            if (!string.Equals(root.Value<string>("code"), "200", StringComparison.Ordinal) &&
                root.Value<int?>("code") != 200)
                throw new InvalidOperationException(root.Value<string>("message") ?? "Apple Music 服务请求失败");
            return root;
        }

        private static List<JObject> Rows(JObject root) =>
            (root["data"] as JArray ?? new JArray()).OfType<JObject>().ToList();

        private static OnlineSearchPage Page(JObject root, int page, int limit, List<OnlineTrack> tracks)
        {
            var result = new OnlineSearchPage { Tracks = tracks };
            var count = Rows(root).Count;
            return result.WithPagination(page, Math.Max(1, Math.Min(100, limit)),
                root.Value<int?>("total"), count, root.Value<bool?>("hasNext"));
        }

        private static OnlineCollectionPage CollectionPage(JObject root, int page, int limit,
            List<OnlineCollection> collections)
        {
            var result = new OnlineCollectionPage { Collections = collections };
            var count = Rows(root).Count;
            return result.WithPagination(page, Math.Max(1, Math.Min(50, limit)),
                root.Value<int?>("total"), count, root.Value<bool?>("hasNext"));
        }

        private static string Text(JObject item, params string[] keys)
        {
            if (item == null) return string.Empty;
            foreach (var key in keys)
            {
                var value = item[key];
                if (value == null || value.Type == JTokenType.Null) continue;
                var text = value.ToString().Trim();
                if (text.Length > 0) return text;
            }
            return string.Empty;
        }

        private static int Number(JObject item, params string[] keys)
        {
            foreach (var key in keys)
            {
                var value = item?[key];
                if (value == null || value.Type == JTokenType.Null) continue;
                int parsed;
                if (int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    return Math.Max(0, parsed);
            }
            return 0;
        }

        private static double DurationSeconds(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0;
            if (value.IndexOf(':') >= 0)
            {
                double total = 0;
                foreach (var part in value.Split(':'))
                {
                    double number;
                    if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                        return 0;
                    total = total * 60 + number;
                }
                return total;
            }
            double numberValue;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out numberValue)) return 0;
            return numberValue > 1000 ? numberValue / 1000.0 : numberValue;
        }
    }
}
