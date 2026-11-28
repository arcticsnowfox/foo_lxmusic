using System;
using System.IO;
using System.Linq;
using LxMusic.Bridge.Online;

static class AppleQualityRegression
{
    static int checks;
    static void Check(bool value, string reason) { ++checks; if (!value) throw new Exception(reason); }
    static void Reject(Action action, string reason)
    {
        bool rejected = false;
        try { action(); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, reason);
    }

    internal static int Run()
    {
        var lines = new[] {
            "#EXTM3U", "#EXT-X-STREAM-INF:BANDWIDTH=128000,CODECS=\"mp4a.40.2\"", "aac128.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=256000,CODECS=\"mp4a.40.2\"", "aac256.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=1500000,CODECS=\"alac\"", "lossless.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=768000,CODECS=\"ec-3\"", "atmos.m3u8" };
        Func<OnlineQuality, string> select = q => ApplePlaybackQuality.SelectVariant("https://example.invalid/master.m3u8", lines, q);
        Check(select(OnlineQuality.High).EndsWith("aac256.m3u8"), "AAC selected the highest-bandwidth ALAC stream");
        Check(select(OnlineQuality.Standard).EndsWith("aac128.m3u8"), "128K selected 256K");
        Check(select(OnlineQuality.Lossless).EndsWith("lossless.m3u8"), "lossless selected a lossy stream");
        Check(select(OnlineQuality.Premium).EndsWith("atmos.m3u8"), "Atmos selected stereo");
        Reject(() => ApplePlaybackQuality.SelectVariant("https://example.invalid/master.m3u8", lines.Take(5).ToArray(), OnlineQuality.Lossless),
            "AAC-only playlist accepted a lossless request");
        Reject(() => ApplePlaybackQuality.CheckResponse(OnlineQuality.Lossless, "320k"), "backend downgrade was accepted");
        ApplePlaybackQuality.CheckResponse(OnlineQuality.HiRes, "flac24bit");
        ++checks;
        ApplePlaybackQuality.CheckCodec(OnlineQuality.High, "mp4a", 44100, 16);
        ApplePlaybackQuality.CheckCodec(OnlineQuality.Lossless, "alac", 44100, 16);
        ApplePlaybackQuality.CheckCodec(OnlineQuality.HiRes, "alac", 96000, 24);
        checks += 3;
        Reject(() => ApplePlaybackQuality.CheckCodec(OnlineQuality.Lossless, "mp4a", 44100, 16), "AAC was labeled lossless");
        Reject(() => ApplePlaybackQuality.CheckCodec(OnlineQuality.High, "alac", 44100, 16), "ALAC was labeled AAC");
        Reject(() => ApplePlaybackQuality.CheckCodec(OnlineQuality.HiRes, "alac", 44100, 16), "16-bit CD audio was labeled Hi-Res");

        var cache = Path.GetTempFileName();
        try
        {
            var sample = new byte[28];
            sample[19] = 16;
            AppleMp4.PutU32(sample, 24, 44100L << 16);
            var count = new byte[4]; count[3] = 1;
            var clock = new byte[20]; AppleMp4.PutU32(clock, 12, 44100);
            var moov = AppleMp4.MakeBox("moov", AppleMp4.MakeBox("mvhd", clock),
                AppleMp4.MakeBox("trak", AppleMp4.MakeBox("mdia", AppleMp4.MakeBox("mdhd", clock),
                    AppleMp4.MakeBox("minf", AppleMp4.MakeBox("stbl", AppleMp4.FullBox("stsd", count,
                        AppleMp4.MakeBox("mp4a", sample)))))));
            File.WriteAllBytes(cache, AppleMp4.MakeBox("ftyp", new byte[16]).Concat(moov)
                .Concat(AppleMp4.MakeBox("mdat", new byte[20000])).ToArray());
            Check(AppleHlsPlayback.IsUsableCache(cache, OnlineQuality.High), "valid AAC cache was rejected");
            Check(!AppleHlsPlayback.IsUsableCache(cache, OnlineQuality.Lossless), "mislabeled AAC cache was reused for lossless");
            File.WriteAllBytes(cache, AppleMp4.MakeBox("ftyp", new byte[20000]));
            Check(!AppleHlsPlayback.IsUsableCache(cache, OnlineQuality.High), "ftyp-only corrupt cache was reused");
        }
        finally { File.Delete(cache); }
        return checks;
    }
}
