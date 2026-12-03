using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using LxMusic.Bridge;
using LxMusic.Bridge.Online;
using Newtonsoft.Json.Linq;

static class KugouPlaylistRegression
{
    internal static int Run(string root, bool live = false)
    {
        var checks = 0;
        Action<bool, string> check = (ok, message) => { checks++; if (!ok) throw new Exception(message); };
        Action<Action, string> rejects = (action, message) =>
        {
            var rejected = false;
            try { action(); } catch (InvalidOperationException) { rejected = true; }
            check(rejected, message);
        };
        var directory = Path.Combine(root, "kugou");
        AppPaths.Initialize(directory);
        foreach (var input in new[] {
            "https://www.kugou.com/yy/special/single/12345.html",
            "https://m.kugou.com/songlist/collection_3_123456_1_0/",
            "https://m.kugou.com/songlist/gcid_abcdef012345/",
            "https://m3ws.kugou.com/share/index.php?global_collection_id=gcid_abcdef012345" })
            check(OnlinePlaylistInputParser.ParseUrl(input)?.Platform == OnlinePlatform.Kugou, "Kugou share link not recognized");
        check(OnlinePlaylistInputParser.ParseUrl("https://kugou.com.evil.invalid/songlist/12345") == null &&
            OnlinePlaylistInputParser.ParseUrl("https://notkugou.com/songlist/12345") == null &&
            OnlinePlaylistInputParser.ParseUrl("https://user@kugou.com/songlist/12345") == null, "lookalike/userinfo share host accepted");
        check(OnlinePlaylistInputParser.ParseUrl("https://m.kugou.com/songlist/7b5c3e3eabcdef/")?.Id == "7b5c3e3eabcdef",
            "short link was truncated to its numeric prefix");
        var text = "分享我的我喜欢：https://m.kugou.com/songlist/gcid_abcdef012345/。快来听听";
        check(OnlinePlaylistInputParser.ExtractUrls(text).Single() == "https://m.kugou.com/songlist/gcid_abcdef012345/", "share text punctuation leaked into URL");
        check(KugouPlaylistApi.SharePageId("window.$output = {\"info\":{\"listinfo\":{\"global_collection_id\":\"collection_3_123456_1_0\",\"name\":\"a}b\"}}};")
            == "collection_3_123456_1_0", "short-link HTML playlist identity was lost");
        check(KugouPlaylistApi.SharePageId("{\"encode_gic\":\"gcid_abcdef012345\"}") == "gcid_abcdef012345" &&
            KugouPlaylistApi.SharePageId("unrelated collection_3_999_1_0 recommendation") == null,
            "share page matched an unrelated collection instead of its declared ID");
        var store = new OnlineAccountStore();
        var repository = new OnlineMusicRepository(new OnlineSourceStore(), store);
        CheckPublicUsers(check, rejects);
        rejects(() => new OnlinePlaylistService(repository).LookupInput("QQ号：12345678", OnlinePlatform.Kugou), "QQ-prefixed number was accepted by Kugou lookup");
        rejects(() => new OnlinePlaylistService(repository).LookupInput("https://y.qq.com/n/ryqq/playlist/12345", OnlinePlatform.Kugou), "Kugou import accepted QQ playlist");
        rejects(() => KugouAccountApi.Playlists(null), "account playlists accepted logged-out state");

        var login = new JObject { ["status"] = 4, ["userid"] = "12345678", ["token"] = "fixture-token", ["nickname"] = "测试账号" };
        KugouAccountApi.SaveLogin(login, "fixture-mid", store);
        var account = store.Account(OnlinePlatform.Kugou);
        var accountPath = Path.Combine(directory, "online-accounts.json");
        var protectedBytes = File.ReadAllBytes(accountPath);
        check(protectedBytes[0] == 1 && !Encoding.UTF8.GetString(protectedBytes).Contains("fixture-token"), "login token was saved without DPAPI encryption");
        check(new OnlineAccountStore().Account(OnlinePlatform.Kugou).Cookie.Contains("fixture-token"), "saved login could not be read in another bridge process");
        var invalidLogin = (JObject)login.DeepClone();
        invalidLogin["status"] = 2;
        rejects(() => KugouAccountApi.SaveLogin(invalidLogin, "mid", store), "unconfirmed scan overwrote account");
        invalidLogin["status"] = 4;
        invalidLogin["token"] = "token; userid=999";
        rejects(() => KugouAccountApi.SaveLogin(invalidLogin, "mid", store), "cookie injection accepted");
        check(File.ReadAllBytes(accountPath).SequenceEqual(protectedBytes), "invalid/cancelled authorization changed existing login");
        using (var held = new FileStream(accountPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rejects(() => store.Save(OnlinePlatform.Kugou, "token=new; userid=12345678", "12345678", "new"), "credential write failure was swallowed");
            rejects(() => store.Remove(OnlinePlatform.Kugou), "logout write failure was swallowed");
            check(store.Account(OnlinePlatform.Kugou).Cookie == account.Cookie, "failed persistence changed in-memory login");
        }
        check(File.ReadAllBytes(accountPath).SequenceEqual(protectedBytes) && Directory.GetFiles(directory, "*.tmp").Length == 0,
            "failed credential write damaged prior login or left temporary file");

        Func<int, JObject> playlist = id => new JObject { ["listid"] = id, ["type"] = id == 2 ? 1 : 0,
            ["name"] = id == 1 ? "我喜欢" : "歌单 " + id, ["count"] = id + 1 };
        var pages = 0;
        var lists = KugouAccountApi.Playlists(account, page =>
        {
            pages++;
            return new JObject { ["total"] = 101, ["lists"] = page == 1
                ? new JArray(Enumerable.Range(1, 100).Select(playlist)) : new JArray(playlist(100), playlist(101)) };
        });
        check(pages == 2 && lists.Count == 101, "account pagination lost/duplicated a playlist");
        check(KugouAccountApi.Playlists(account, page => new JObject { ["total"] = 3, ["info"] = page == 1
            ? new JArray(playlist(1), playlist(2)) : new JArray(playlist(3)) }).Count == 3,
            "server page-size cap silently truncated account playlists");
        check(lists[0].Title == "我喜欢" && lists[0].Id == "account:12345678:1:0" && lists[1].Id.EndsWith(":2:1"),
            "liked/collected playlist identity was lost");
        check(lists.All(item => item.AccountScoped && item.Platform == OnlinePlatform.Kugou), "account lists routed through public API");
        var encoded = PayloadCodec.FromCollection(lists[0], "playlist", "flac");
        check(PayloadCodec.Parse(encoded).ToCollection().Id == lists[0].Id && !PayloadCodec.DecodeText(encoded).Contains("fixture-token"),
            "playlist payload lost account identity or exposed token");
        rejects(() => KugouAccountApi.Playlists(account, page => new JObject { ["info"] = new JArray(Enumerable.Range(1, 100).Select(playlist)) }),
            "repeated playlist page did not stop");
        rejects(() => KugouAccountApi.Playlists(account, page => new JObject { ["info"] = new JArray(new JObject { ["name"] = "broken" }) }),
            "malformed list was silently dropped");
        check(KugouAccountApi.Playlists(account, page => new JObject { ["info"] = new JArray(), ["total"] = 0 }).Count == 0,
            "empty account was rejected");
        rejects(() => KugouAccountApi.Playlists(account, page => new JObject { ["info"] = new JArray(), ["total"] = 5 }),
            "incomplete account playlist response was reported as empty account");
        var other = new OnlineCollection { Platform = OnlinePlatform.Kugou, Id = "account:87654321:1:0" };
        rejects(() => KugouAccountApi.Tracks(other, account, 1), "another account's private list was requested with current token");
        other.Id = "account:12345678:../invalid:0";
        rejects(() => KugouAccountApi.Tracks(other, account, 1), "invalid account playlist ID accepted");

        var songs = new JObject { ["total"] = 101, ["info"] = new JArray(
            new JObject { ["name"] = "歌手乙 - 第二首.mp3", ["hash"] = "hash-two", ["timelen"] = 230000 },
            new JObject { ["name"] = "歌手甲 - 第一首.mp3", ["hash"] = "hash-one", ["timelen"] = 180000 }) };
        var first = KugouAccountApi.TrackPage(songs, 1);
        check(first.Tracks.Select(track => track.Id).SequenceEqual(new[] { "hash-two", "hash-one" }), "cloud playlist original song order changed");
        check(first.Tracks[0].Title == "第二首" && first.Tracks[0].Artist == "歌手乙" && first.Tracks[0].DurationMs == 230000,
            "cloud filename or duration was not normalized");
        check(first.HasNext && first.TotalPages == 2 && first.TotalKnown, "cloud song pagination not exposed to UI");
        songs["info"] = new JArray(((JArray)songs["info"])[0].DeepClone());
        var last = KugouAccountApi.TrackPage(songs, 2);
        check(last.Tracks.Count == 1 && !last.HasNext && last.Total == 101, "last cloud song page was truncated/repeated");
        var service = new OnlinePlaylistService(repository);
        var expanded = service.AllTracks(lists[0], number => number == 1 ? first : last);
        check(expanded.Tracks.Select(track => track.Id).SequenceEqual(new[] { "hash-two", "hash-one", "hash-two" }),
            "opening a playlist lost later pages, original order or legitimate repeated songs");
        rejects(() => service.AllTracks(lists[0], number => first), "playlist expansion did not stop a repeated page");
        rejects(() => service.AllTracks(lists[0], number => new OnlineSearchPage { HasNext = true }), "incomplete empty page was accepted");
        rejects(() => service.AllTracks(lists[0], number => number == 1 ? first : throw new InvalidOperationException("fixture page failed")),
            "later-page failure was reported as a complete playlist");
        rejects(() => KugouAccountApi.TrackPage(new JObject(), 1), "missing API data treated as empty playlist");
        rejects(() => KugouAccountApi.ResponseData(new OnlineHttpResponse { StatusCode = 200, Body = "{\"status\":0,\"error_code\":20010}" }),
            "expired login was accepted as an empty account");
        check(KugouAccountApi.ResponseData(new OnlineHttpResponse { StatusCode = 200, Body = "{\"status\":1,\"error_code\":0,\"data\":{\"status\":2}}" })
            .Value<int>("status") == 2, "pending phone confirmation was lost");

        using (var png = new MemoryStream())
        using (var original = new Bitmap(20, 20))
        {
            original.Save(png, ImageFormat.Png);
            using (var image = KugouLoginDialog.DecodeImage("data:image/png;base64," + Convert.ToBase64String(png.ToArray())))
                check(image.Width == 20 && image.Height == 20, "official PNG QR image could not be decoded");
        }
        rejects(() => KugouLoginDialog.DecodeImage("https://example.invalid/qr.png"), "login dialog accepted an external QR image URL");

        var source = Path.Combine(directory, "kg-source.js");
        File.WriteAllText(source, "lx.on(lx.EVENT_NAMES.request,()=>Promise.resolve('https://fixture.invalid/song')); lx.send(lx.EVENT_NAMES.inited,{sources:{kg:{type:'music',actions:['musicUrl'],qualitys:['128k']}}});");
        repository.ImportLocalFile(source, "Kugou only");
        var output = Console.Out;
        var captured = new StringWriter();
        try
        {
            Console.SetOut(captured);
            Program.EmitPlaylists(repository, new List<OnlineCollection> { lists[0], lists[0] });
            check(captured.ToString().Split('\n').Count(line => line.StartsWith("ITEM\t")) == 1, "Kugou-only source was blocked or duplicate list emitted");
            rejects(() => Program.EmitPlaylists(repository, new List<OnlineCollection> { new OnlineCollection { Platform = OnlinePlatform.Qq, Id = "1" } }),
                "unsupported playlist platform was accepted");
        }
        finally { Console.SetOut(output); }
        store.Save(OnlinePlatform.Qq, "uin=12345; skey=fixture", "12345", "QQ fixture");
        store.Remove(OnlinePlatform.Kugou);
        check(new OnlineAccountStore().Account(OnlinePlatform.Kugou) == null && new OnlineAccountStore().Account(OnlinePlatform.Qq) != null,
            "logout retained Kugou credentials or removed another platform");
        var corrupt = new byte[] { 0, 123, 63 };
        File.WriteAllBytes(accountPath, corrupt);
        rejects(() => new OnlineAccountStore().Save(OnlinePlatform.Kugou, "token=fixture", "123", "fixture"), "unreadable account file was overwritten");
        check(File.ReadAllBytes(accountPath).SequenceEqual(corrupt), "corrupt account file was destroyed");

        if (live)
        {
            var mid = Guid.NewGuid().ToString("N");
            var qr = KugouAccountApi.BeginLogin(mid);
            using (var image = KugouLoginDialog.DecodeImage(qr.Value<string>("qrcode_img")))
                check(image.Width > 100, "live QR response had no image");
            var status = KugouAccountApi.PollLogin(qr.Value<string>("qrcode"), mid).Value<int?>("status");
            check(status == 1, "fresh live QR did not wait for scan");
            var featured = OnlineCatalogBrowser.FeaturedPlaylists(OnlinePlatform.Kugou, 1, 2);
            var publicService = new OnlinePlaylistService(new OnlineMusicRepository(new OnlineSourceStore(), new OnlineAccountStore()));
            var shared = publicService.LookupInput("https://www.kugou.com/yy/special/single/" + featured.Collections.First().Id + ".html",
                OnlinePlatform.Kugou).Single();
            var tracks = publicService.Tracks(shared, 1);
            check(tracks.Tracks.Count > 0, "live public Kugou playlist had no playable metadata");
            var byNumber = publicService.LookupInput("酷狗号：2132041455", OnlinePlatform.Kugou);
            check(byNumber.Count > 0 && byNumber.All(item => item.Platform == OnlinePlatform.Kugou && !item.AccountScoped),
                "anonymous Kugou-number lookup failed or used account-scoped IDs");
            var many = publicService.LookupInput("520032090", OnlinePlatform.Kugou);
            check(many.Count > 100 && many.Select(item => item.Id).Distinct().Count() == many.Count,
                "live public user pagination did not read beyond the first page");
            var favorites = many.Single(item => item.Id == "collection_3_520032090_2_0");
            check(favorites.Title == "我喜欢", "live public favorites identity was lost");
            var favoriteTracks = publicService.AllTracks(favorites);
            check(favoriteTracks.Tracks.Count > 100, "live public favorites did not expand all pages");
            check(File.ReadAllBytes(accountPath).SequenceEqual(corrupt), "anonymous user lookup accessed or changed account credentials");
            Console.WriteLine("Anonymous Kugou user lookup passed: " + many.Count + " public playlists, " +
                favoriteTracks.Tracks.Count + " public favorite tracks. QR creation/polling and share links passed; authenticated account still requires a real phone scan.");
        }
        return checks;
    }

    private static void CheckPublicUsers(Action<bool, string> check, Action<Action, string> rejects)
    {
        foreach (var input in new[] { "12345678", " 酷狗号：12345678 ", "酷狗账号: 12345678", "KuGou:12345678", "0012345678" })
            check(OnlinePlaylistInputParser.KugouNumber(input) == "12345678", "Kugou number format was not normalized");
        foreach (var input in new[] { "", "0", "0000", "QQ号:12345678", "nickname", "12 345678", "-12345678", "1e8", "１２３４５６７８", "1234567890123456789", "https://m.kugou.com/songlist/12345678" })
            check(OnlinePlaylistInputParser.KugouNumber(input) == null, "invalid Kugou number was accepted");
        Func<string, string, JObject> row = (id, title) => new JObject
        {
            ["global_collection_id"] = id, ["name"] = title, ["source"] = 1, ["is_pri"] = 0,
            ["count"] = 12, ["pic"] = "http://img.kugou.com/{size}.jpg", ["list_create_username"] = "A &amp; B"
        };
        Func<int, int, JArray, JObject> page = (next, more, items) => new JObject
        {
            ["userid"] = 12345678, ["info"] = items, ["has_more"] = more, ["next_offset"] = next
        };
        var favorite = row("collection_3_12345678_2_0", "我喜欢");
        favorite["ifpublish"] = 0;
        favorite["is_def"] = 2;
        var collected = row("collection_3_12345678_54_0", "收藏的歌单");
        collected["list_create_gid"] = "collection_3_87654321_3_0";
        collected["type"] = 1;
        var hidden = row("collection_3_12345678_3_0", "私密");
        hidden["is_pri"] = 1;
        var album = row("collection_3_12345678_4_0", "专辑");
        album["source"] = 2;
        var deleted = row("collection_3_12345678_5_0", "已删除");
        deleted["is_del"] = 1;
        var offsets = new List<int>();
        var lists = KugouAccountApi.PublicPlaylists("12345678", offset =>
        {
            offsets.Add(offset);
            return offset == 0 ? page(7, 1, new JArray(favorite, hidden, album, deleted))
                : page(9, 0, new JArray(favorite, collected));
        });
        check(offsets.SequenceEqual(new[] { 0, 7 }), "public pagination guessed page numbers instead of using the returned cursor");
        check(lists.Select(item => item.Id).SequenceEqual(new[] { "collection_3_12345678_2_0", "collection_3_87654321_3_0" }),
            "public lists lost favorites, included private/album/deleted entries, or used the collected alias");
        check(lists[0].Title == "我喜欢" && lists[0].TrackCount == 12 && lists[0].Subtitle.Contains("A & B") &&
            lists[0].ArtworkUrl == "https://img.kugou.com/400.jpg" && lists.All(item => !item.AccountScoped),
            "public playlist metadata incorrectly depends on login or publishing status");
        rejects(() => KugouAccountApi.PublicPlaylists("0", _ => throw new Exception("invalid ID reached fetch")), "zero user ID accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => page(0, 0, new JArray())), "empty public library was reported as a successful import");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => page(0, 0, new JArray(hidden))), "private-only library imported");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => page(1, 1, new JArray())), "incomplete empty public page was accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => page(0, 1, new JArray(favorite))), "non-advancing public cursor accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", offset => page(offset + 1, 1, new JArray(favorite))), "repeated public page was accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => new JObject { ["userid"] = 87654321, ["info"] = new JArray(), ["has_more"] = 0 }), "wrong user's response accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => new JObject { ["userid"] = 12345678, ["has_more"] = 0 }), "missing public list treated as empty");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => page(1, 2, new JArray(favorite))), "invalid has_more value accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => page(1, 0, new JArray(1))), "malformed public row accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", _ => page(1, 0, new JArray(row("../bad", "bad")))), "invalid global playlist ID accepted");
        rejects(() => KugouAccountApi.PublicPlaylists("12345678", offset => offset == 0
            ? page(7, 1, new JArray(favorite)) : throw new InvalidOperationException("later page failed")), "partial public library returned on later failure");
        try
        {
            KugouAccountApi.ResponseData(new OnlineHttpResponse { StatusCode = 200, Body = "{\"status\":0,\"error_code\":30202}" }, publicLookup: true);
            check(false, "public API failure ignored");
        }
        catch (InvalidOperationException error)
        {
            check(error.Message.Contains("30202") && !error.Message.Contains("扫码"), "anonymous lookup error incorrectly required login");
        }
    }
}
