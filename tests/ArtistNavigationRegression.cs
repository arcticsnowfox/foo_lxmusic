using System;
using System.Collections.Generic;
using LxMusic.Bridge.Online;

static class ArtistNavigationRegression
{
    internal static int Run()
    {
        int checks = 0;
        Action<bool, string> check = (ok, reason) => { ++checks; if (!ok) throw new Exception(reason); };
        var track = new OnlineTrack { Platform = OnlinePlatform.Qq, Artist = "歌手甲、歌手乙",
            MusicInfoJson = "{\"artists\":[{\"mid\":\"artist-mid\",\"id\":1,\"name\":\"歌手甲\"}]}" };
        var result = ArtistCatalog.FromTrack(track, (p, q, n, l) => { throw new Exception("metadata ID unnecessarily searched"); });
        check(result.Id == "artist-mid" && result.Title == "歌手甲", "QQ artist MID or collaboration credit lost");
        track.Platform = OnlinePlatform.Apple;
        track.MusicInfoJson = "{\"artistId\":123}";
        check(ArtistCatalog.FromTrack(track).Id == "123", "Apple artist ID lost");
        track.Platform = OnlinePlatform.Kugou;
        track.MusicInfoJson = "{\"artistId\":[3520,123]}";
        check(ArtistCatalog.FromTrack(track).Id == "3520", "Kugou singer ID array was sent as an ID");
        track.MusicInfoJson = "{\"artistId\":\"[3520,123]\"}";
        check(ArtistCatalog.FromTrack(track).Id == "3520", "legacy serialized singer ID array was not normalized");
        track.MusicInfoJson = "{}";
        result = ArtistCatalog.FromTrack(track, (p, q, n, l) => new OnlineCollectionPage {
            Collections = new List<OnlineCollection> {
                new OnlineCollection { Platform = p, Id = "wrong", Title = q + "翻唱" },
                new OnlineCollection { Platform = p, Id = "exact", Title = q } } });
        check(result.Id == "exact", "legacy track matched an unrelated artist");
        bool rejected = false;
        try { ArtistCatalog.FromTrack(track, (p,q,n,l) => new OnlineCollectionPage {
            Collections = new List<OnlineCollection> { new OnlineCollection { Id = "wrong", Title = "其他人" } } }); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "missing exact artist silently selected the first search result");
        rejected = false;
        try { ArtistCatalog.FromTrack(track, (p,q,n,l) => new OnlineCollectionPage {
            Collections = new List<OnlineCollection> { new OnlineCollection { Id = "a", Title = q }, new OnlineCollection { Id = "b", Title = q } } }); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "ambiguous artist was silently selected");
        return checks;
    }
}
