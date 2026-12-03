using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    internal static class KugouAccountApi
    {
        internal const int PageSize = 100;

        internal static List<OnlineCollection> PublicPlaylists(string userId, Func<int, JObject> fetchOffset = null)
        {
            userId = OnlinePlaylistInputParser.KugouNumber(userId)
                ?? throw new InvalidOperationException("请输入有效的数字酷狗号");
            var result = new List<OnlineCollection>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pages = new HashSet<string>(StringComparer.Ordinal);
            var offset = 0;
            // shortcut: cap at 100 pages; add user-controlled paging for larger public libraries.
            for (var page = 0; page < 100; page++)
            {
                var data = fetchOffset != null ? fetchOffset(offset) : PublicPlaylistPage(userId, offset);
                if (data?.Value<string>("userid") != userId || !(data["info"] is JArray raw))
                    throw new InvalidOperationException("酷狗没有返回这个账号的有效公开歌单，请稍后重试");
                if (raw.Any(item => !(item is JObject)))
                    throw new InvalidOperationException("酷狗返回了无法识别的公开歌单，请稍后重试");
                var fingerprint = string.Join("\n", raw.Select(item =>
                    item.Value<string>("global_collection_id") ?? item.Value<string>("listid")));
                if (raw.Count > 0 && !pages.Add(fingerprint))
                    throw new InvalidOperationException("酷狗重复返回了同一页公开歌单，已停止读取，请稍后重试");
                foreach (var item in raw.OfType<JObject>())
                {
                    if ((item.Value<int?>("is_pri") ?? 0) != 0 || (item.Value<int?>("is_del") ?? 0) != 0 ||
                        (item.Value<int?>("source") ?? 1) != 1) continue;
                    // Collected lists have a local alias; the creator's global ID opens the public original.
                    var id = item.Value<string>("list_create_gid");
                    if (string.IsNullOrWhiteSpace(id)) id = item.Value<string>("global_collection_id");
                    var title = TextUtil.HtmlDecode(item.Value<string>("name"));
                    if (!Regex.IsMatch(id ?? string.Empty, "^(?:collection_|gcid_)[A-Za-z0-9_-]+$") ||
                        string.IsNullOrWhiteSpace(title))
                        throw new InvalidOperationException("酷狗返回了无法识别的公开歌单，请稍后重试");
                    if (!seen.Add(id)) continue;
                    var count = Math.Max(0, item.Value<int?>("count") ?? item.Value<int?>("songcount") ?? 0);
                    var owner = TextUtil.HtmlDecode(item.Value<string>("list_create_username"));
                    result.Add(new OnlineCollection
                    {
                        Platform = OnlinePlatform.Kugou, Id = id, Title = title,
                        Subtitle = (string.IsNullOrWhiteSpace(owner) ? "酷狗号 " + userId : owner) + " · " + count + " 首 · 公开歌单",
                        ArtworkUrl = (item.Value<string>("pic") ?? string.Empty)
                            .Replace("{size}", "400").Replace("http://", "https://"),
                        Kind = OnlineCollectionKind.Playlist, TrackCount = count
                    });
                }
                var more = data.Value<int?>("has_more");
                if (more == 0)
                {
                    if (result.Count == 0)
                        throw new InvalidOperationException("未读取到这个酷狗号的公开歌单，请核对酷狗号并确认歌单已公开；也可使用分享链接导入");
                    return result;
                }
                var next = data.Value<int?>("next_offset");
                if (more != 1 || raw.Count == 0 || !next.HasValue || next.Value <= offset)
                    throw new InvalidOperationException("酷狗公开歌单分页数据异常，未导入不完整结果，请稍后重试");
                offset = next.Value;
            }
            throw new InvalidOperationException("公开歌单数量超过本次读取上限，请使用分享链接导入指定歌单");
        }

        private static JObject PublicPlaylistPage(string userId, int offset)
        {
            var query = Parameters(Guid.NewGuid().ToString("N"));
            query["plat"] = 1;
            query["userid"] = 0;
            query["token"] = string.Empty;
            var body = new JObject
            {
                ["t_userid"] = long.Parse(userId, CultureInfo.InvariantCulture), ["offset"] = offset,
                ["pagesize"] = PageSize, ["type"] = 2, ["ret_empty_list"] = 0, ["change_default_name"] = 1,
                ["support_per"] = 1, ["support_theme"] = 1, ["support_pub"] = 1, ["support_set"] = 1
            }.ToString(Formatting.None);
            query["signature"] = KugouPlaylistApi.AndroidSignature(
                string.Join("&", query.Select(pair => pair.Key + "=" + pair.Value)), body);
            return ResponseData(OnlineHttp.Execute(OnlineHttp.Query(
                "https://gateway.kugou.com/cloudlist.service/v1/get_other_offset_list", query), "POST",
                new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json",
                    ["User-Agent"] = "Android15-1070-11083-46-0-DiscoveryDRADProtocol-wifi"
                }, Encoding.UTF8.GetBytes(body), maxBytes: 8 * 1024 * 1024, followMax: 0), publicLookup: true);
        }

        internal static JObject BeginLogin(string mid, OnlineHttpRequestHandle handle = null)
        {
            return LoginRequest("qrcode", mid, new Dictionary<string, object>
            {
                ["appid"] = 1001, ["type"] = 1,
                ["qrcode_txt"] = "https://h5.kugou.com/apps/loginQRCode/html/index.html?appid=1005&"
            }, handle);
        }

        internal static JObject PollLogin(string key, string mid, OnlineHttpRequestHandle handle = null)
        {
            if (!Regex.IsMatch(key ?? string.Empty, "^[A-Za-z0-9_-]{16,128}$"))
                throw new InvalidOperationException("酷狗登录二维码无效，请刷新二维码");
            return LoginRequest("get_userinfo_qrcode", mid,
                new Dictionary<string, object> { ["qrcode"] = key }, handle);
        }

        private static JObject LoginRequest(string action, string mid, Dictionary<string, object> extra,
            OnlineHttpRequestHandle handle)
        {
            var query = Parameters(mid);
            query["plat"] = 4;
            query["srcappid"] = 2919;
            foreach (var pair in extra) query[pair.Key] = pair.Value;
            query["signature"] = KugouPlaylistApi.Signature(query);
            return ResponseData(OnlineHttp.Execute(OnlineHttp.Query("https://login-user.kugou.com/v2/" + action, query),
                timeoutMs: 10000, maxBytes: 512 * 1024, followMax: 0, handle: handle));
        }

        internal static OnlineAccountSummary SaveLogin(JObject data, string mid, OnlineAccountStore accounts)
        {
            var userId = data?.Value<string>("userid");
            var token = data?.Value<string>("token");
            if (data?.Value<int?>("status") != 4 || !Numeric(userId) || userId == "0" ||
                string.IsNullOrWhiteSpace(token) || token.Length > 8192 || token.Any(c => char.IsWhiteSpace(c) || c == ';'))
                throw new InvalidOperationException("酷狗没有返回有效的登录凭据，请重新扫码");
            return accounts.Save(OnlinePlatform.Kugou, "userid=" + userId + "; token=" + token + "; mid=" + mid,
                userId, TextUtil.HtmlDecode(data.Value<string>("nickname") ?? data.Value<string>("username") ?? "酷狗用户 " + userId));
        }

        internal static List<OnlineCollection> Playlists(StoredOnlineAccount account, Func<int, JObject> fetchPage = null)
        {
            var credentials = Credentials(account);
            var result = new List<OnlineCollection>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // shortcut: cap at 100 pages; add user-controlled paging if accounts exceed this limit.
            for (var page = 1; page <= 100; page++)
            {
                var data = fetchPage != null ? fetchPage(page) : CloudRequest("/v7/get_all_list", credentials,
                    new JObject { ["total_ver"] = 979, ["type"] = 2, ["page"] = page, ["pagesize"] = PageSize });
                var raw = List(data);
                var added = 0;
                foreach (var item in raw.OfType<JObject>())
                {
                    var id = item.Value<string>("listid");
                    var type = item.Value<int?>("type") ?? 0;
                    var title = TextUtil.HtmlDecode(item.Value<string>("name") ?? item.Value<string>("listname"));
                    if (!Numeric(id) || type < 0 || string.IsNullOrWhiteSpace(title))
                        throw new InvalidOperationException("酷狗返回了无法识别的账号歌单，请更新组件后重试");
                    var key = "account:" + credentials["userid"] + ":" + id + ":" + type;
                    if (!seen.Add(key)) continue;
                    var count = Math.Max(0, item.Value<int?>("count") ?? item.Value<int?>("songcount") ?? 0);
                    result.Add(new OnlineCollection
                    {
                        Platform = OnlinePlatform.Kugou, Id = key, Title = title,
                        Subtitle = (type == 1 ? "收藏的歌单" : account.Summary.DisplayName) + " · " + count + " 首",
                        ArtworkUrl = (item.Value<string>("pic") ?? item.Value<string>("imgurl") ?? string.Empty)
                            .Replace("{size}", "400").Replace("http://", "https://"),
                        Kind = OnlineCollectionKind.Playlist, TrackCount = count, AccountScoped = true
                    });
                    added++;
                }
                var total = data.Value<int?>("total") ?? data.Value<int?>("total_count");
                if (raw.Count == 0 && total.HasValue && result.Count < total.Value)
                    throw new InvalidOperationException("酷狗歌单尚未读完但接口返回空页，请稍后重试");
                if (raw.Count == 0 || (total.HasValue ? result.Count >= total.Value : raw.Count < PageSize)) return result;
                if (added == 0) throw new InvalidOperationException("酷狗重复返回了同一页歌单，请稍后重试");
            }
            throw new InvalidOperationException("酷狗歌单数量超过本次读取上限，请使用分享链接导入指定歌单");
        }

        internal static OnlineSearchPage Tracks(OnlineCollection collection, StoredOnlineAccount account, int page)
        {
            var credentials = Credentials(account);
            var parts = (collection.Id ?? string.Empty).Split(':');
            if (parts.Length != 4 || parts[0] != "account" || !Numeric(parts[2]) ||
                !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var type) || type < 0)
                throw new InvalidOperationException("酷狗账号歌单标识无效，请重新打开“我的歌单”");
            if (parts[1] != credentials["userid"])
                throw new InvalidOperationException("此歌单属于另一个酷狗账号，请切换账号或重新打开“我的歌单”");
            page = Math.Max(1, page);
            var data = CloudRequest("/v4/get_list_all_file_v3", credentials, new JObject
            {
                ["listid"] = parts[2], ["type"] = type,
                ["page"] = page, ["pagesize"] = PageSize, ["area_code"] = 1, ["allplatform"] = 1, ["show_cover"] = 1
            });
            return TrackPage(data, page);
        }

        internal static OnlineSearchPage TrackPage(JObject data, int page)
        {
            var raw = List(data);
            var tracks = new List<OnlineTrack>();
            foreach (var item in raw.OfType<JObject>())
            {
                var song = (JObject)item.DeepClone();
                // Cloud lists put the full "artist - title" filename in name and duration in timelen (ms).
                if (song["filename"] == null && song["name"] != null && song["songname"] == null)
                {
                    song["filename"] = song["name"];
                    song.Remove("name");
                }
                if (song["timelength"] == null) song["timelength"] = song["timelen"];
                var track = OnlineMusicRepository.ParseKugouTrack(song);
                if (track != null) tracks.Add(track);
            }
            if (raw.Count > 0 && tracks.Count == 0)
                throw new InvalidOperationException("酷狗没有返回可识别的歌曲信息，请稍后重试");
            var total = data.Value<int?>("total") ?? data.Value<int?>("count") ?? data.Value<int?>("total_count");
            return new OnlineSearchPage { Tracks = tracks }.WithPagination(page, PageSize, total, raw.Count,
                raw.Count > 0 && (total.HasValue ? (long)page * PageSize < total.Value : raw.Count >= PageSize));
        }

        private static JArray List(JObject data)
        {
            return data?["info"] as JArray ?? data?["lists"] as JArray ?? data?["list"] as JArray
                ?? throw new InvalidOperationException("酷狗没有返回歌单数据，请重新登录后重试");
        }

        private static Dictionary<string, string> Credentials(StoredOnlineAccount account)
        {
            if (account == null) throw new InvalidOperationException("请先点击“扫码登录”授权酷狗账号");
            var cookies = OnlineAccountCookies.Parse(account.Cookie);
            var userId = OnlineAccountCookies.Value(cookies, "userid");
            var token = OnlineAccountCookies.Value(cookies, "token");
            if (!Numeric(userId) || userId == "0" || userId != account.Summary.UserId || string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("酷狗登录信息不完整，请重新扫码登录");
            return cookies;
        }

        private static JObject CloudRequest(string path, Dictionary<string, string> credentials, JObject data)
        {
            var query = Parameters(OnlineAccountCookies.Value(credentials, "mid"));
            query["plat"] = 1;
            query["userid"] = credentials["userid"];
            query["token"] = credentials["token"];
            data["userid"] = long.Parse(credentials["userid"], CultureInfo.InvariantCulture);
            data["token"] = credentials["token"];
            var body = data.ToString(Formatting.None);
            query["signature"] = KugouPlaylistApi.AndroidSignature(
                string.Join("&", query.Select(pair => pair.Key + "=" + pair.Value)), body);
            return ResponseData(OnlineHttp.Execute(OnlineHttp.Query("https://gateway.kugou.com" + path, query),
                "POST", new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json", ["x-router"] = "cloudlist.service.kugou.com",
                    ["User-Agent"] = "Android15-1070-11083-46-0-DiscoveryDRADProtocol-wifi"
                }, Encoding.UTF8.GetBytes(body), maxBytes: 8 * 1024 * 1024, followMax: 0));
        }

        private static Dictionary<string, object> Parameters(string mid) => new Dictionary<string, object>
        {
            ["appid"] = 1005, ["clientver"] = 20489, ["clienttime"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["dfid"] = "-", ["mid"] = string.IsNullOrEmpty(mid) ? "0" : mid, ["uuid"] = "-"
        };

        internal static JObject ResponseData(OnlineHttpResponse response, bool publicLookup = false)
        {
            if (!response.Ok) throw new InvalidOperationException("酷狗服务返回 HTTP " + response.StatusCode + "，请稍后重试");
            var root = OnlineMusicRepository.SafeParse(response.Body);
            var error = root.Value<int?>("error_code") ?? root.Value<int?>("errcode") ?? -1;
            if (root.Value<int?>("status") != 1 || error != 0)
                throw new InvalidOperationException(publicLookup
                    ? "酷狗公开歌单读取失败（错误码 " + error + "），请核对酷狗号或分享链接、确认歌单已公开或稍后重试"
                    : "酷狗请求失败（错误码 " + error + "），请重新扫码登录后重试");
            return root["data"] as JObject ?? throw new InvalidOperationException("酷狗没有返回有效数据，请稍后重试");
        }

        private static bool Numeric(string value) => !string.IsNullOrEmpty(value) && value.Length <= 18 &&
            value.All(c => c >= '0' && c <= '9');
    }
}
