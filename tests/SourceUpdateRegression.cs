using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LxMusic.Bridge;
using LxMusic.Bridge.Online;

static class SourceUpdateRegression
{
    const string Subscription = "https://fixture.invalid/script?key=fixture-private-key";
    const string UpdateUrl = "https://fixture.invalid/script?key=FIXTURE-private-key";
    const string Old = "/* @version v27 */\n" +
        "lx.on(lx.EVENT_NAMES.request,()=> 'https://fixture.invalid/old');" +
        "lx.send(lx.EVENT_NAMES.inited,{sources:{tx:{type:'music',actions:['musicUrl'],qualitys:['flac']}}});";
    const string New = "/* @version v3 */\n" +
        "function f( x ) { /* source integrity */ return x; }\n" +
        "if(f.toString() !== 'function f( x ) { /* source integrity */ return x; }') throw new Error('source mismatch');\n" +
        "lx.on(lx.EVENT_NAMES.request,()=> f('https://fixture.invalid/new'));" +
        "lx.send(lx.EVENT_NAMES.inited,{sources:{tx:{type:'music',actions:['musicUrl'],qualitys:['flac']}}});";
    static int checks;
    static void Check(bool value, string reason) { ++checks; if (!value) throw new Exception(reason); }
    static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (InvalidOperationException ex)
        {
            Check(!ex.Message.Contains("fixture-private-key"), "private subscription leaked in an update error");
            return;
        }
        throw new Exception(reason);
    }

    internal static int Run(string directory)
    {
        checks = 0;
        LxSourceDescriptor oldDescriptor;
        using (var runtime = LxSourceRuntime.Create(Old, "old-update", TimeSpan.FromSeconds(5))) oldDescriptor = runtime.Descriptor;
        for (int scenario = 0; scenario < 9; ++scenario)
        {
            var profile = Path.Combine(directory, "update-case-" + scenario);
            AppPaths.Initialize(profile);
            var store = new OnlineSourceStore();
            store.Save(scenario == 7 ? "" : Subscription, Old, oldDescriptor, "custom display");
            var id = store.State.Id;
            var source = store.Find(id);
            var revision = OnlineSourceStore.Revision(source);
            var file = Path.Combine(profile, "online-source.json");
            var before = File.ReadAllBytes(file);
            var repository = new OnlineMusicRepository(store, new OnlineAccountStore());
            var requests = new List<string>();
            var notice = new SourceUpdateNotice { Message = "New source version", Url = UpdateUrl };
            Func<StoredOnlineSource, SourceUpdateNotice> check = s => scenario == 3
                ? throw new InvalidOperationException("old runtime failed") : notice;
            Func<string, string> download = url =>
            {
                requests.Add(url);
                if (scenario == 1 && url == UpdateUrl || scenario == 7) return "<!DOCTYPE html><html>Update page</html>";
                if (scenario == 4 || scenario == 5 && url == UpdateUrl) return "throw new Error('fixture-private-key');";
                if (scenario == 8) throw new IOException("failed: " + Subscription);
                if (scenario == 6) store.ReplaceScript(id, revision, Old + "\n// user edit", oldDescriptor);
                return New;
            };
            if (scenario == 2) notice.Url = "";
            if (scenario == 4 || scenario == 6 || scenario == 8)
            {
                Reject(() => repository.UpdateSource(id, revision, null, check, download), "failed update reported success");
                if (scenario == 6)
                {
                    Check(store.Find(id).Script == Old + "\n// user edit", "update overwrote concurrent user edit");
                    Check(requests.Count == 1, "storage conflict was retried against another URL");
                }
                else Check(File.ReadAllBytes(file).SequenceEqual(before), "failed update changed the original library");
                continue;
            }
            var result = repository.UpdateSource(id, revision, null, check, download);
            if (scenario == 7)
            {
                Check(result.Notice == notice && result.Descriptor == null, "human-facing page notice was lost");
                Check(File.ReadAllBytes(file).SequenceEqual(before), "web page replaced source script");
                continue;
            }
            Check(result.Notice == null && result.Descriptor.Version == "v3", "v27 to v3 update did not complete");
            var after = store.Find(id);
            Check(store.State.Id == id && after.Url == source.Url && after.Origin == source.Origin &&
                after.DisplayName == source.DisplayName && after.Script == New, "update changed identity, subscription or selection");
            if (scenario == 1 || scenario == 5)
                Check(requests.SequenceEqual(new[] { UpdateUrl, Subscription }), "failed notice URL blocked the original subscription");
            if (scenario == 2 || scenario == 3)
                Check(requests.SequenceEqual(new[] { Subscription }), "self-check failure/message-only alert blocked update");
            using (var runtime = LxSourceRuntime.Create(after.Script, "updated-playback", TimeSpan.FromSeconds(5)))
                Check(runtime.InvokeAsync("musicUrl", "tx", "{}", TimeSpan.FromSeconds(5)).GetAwaiter().GetResult()
                    .Contains("fixture.invalid/new"), "saved new script could not resolve playback");
        }
        return checks;
    }
}
