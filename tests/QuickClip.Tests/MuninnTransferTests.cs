using System.Net;
using System.Net.Http;
using System.Text.Json;
using QuickClip.Updates;

namespace QuickClip.Tests;

public class MuninnTransferTests
{
    [Theory]
    [InlineData("0.1.1")]
    [InlineData("0.1.2")]
    [InlineData("12.34.56")]
    public async Task Resolves_the_official_latest_setup_without_a_pinned_Muninn_version(string version)
    {
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal("https://api.github.com/repos/Yosef13103/Muninn/releases/latest", request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.OK) { Content = new StringContent(ReleaseJson(version)) };
        }));
        var release = await MuninnTransferRelease.ReadLatestAsync(client, default);
        Assert.Equal(version + ".0", release.FileVersion);
        Assert.Equal($"Muninn-{version}-setup.exe", release.Name);
        Assert.Equal($"https://github.com/Yosef13103/Muninn/releases/download/v{version}/{release.Name}", release.Url);
        Assert.Equal(123L, release.Size);
        Assert.Equal(new string('A', 64), release.Sha256);
    }

    [Fact]
    public void Rejects_unverifiable_installers_and_nonstable_releases()
    {
        Assert.Throws<InvalidDataException>(() => MuninnTransferRelease.Parse(ReleaseJson("0.1.2", draft: true)));
        Assert.Throws<InvalidDataException>(() => MuninnTransferRelease.Parse(ReleaseJson("0.1.2", prerelease: true)));
        Assert.Throws<InvalidDataException>(() => MuninnTransferRelease.Parse(ReleaseJson("0.1.2-rc1")));
        Assert.Throws<InvalidDataException>(() => MuninnTransferRelease.Parse(ReleaseJson("0.1.2", digest: "missing")));
        Assert.Throws<InvalidDataException>(() => MuninnTransferRelease.Parse(ReleaseJson("0.1.2", host: "example.com")));
        Assert.Throws<InvalidDataException>(() => MuninnTransferRelease.Parse(ReleaseJson("0.1.2", assetCount: 2)));
        Assert.Throws<InvalidDataException>(() => MuninnTransferRelease.Parse(ReleaseJson("0.1.2", assetCount: 0)));
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com/test", true)]
    [InlineData("https://example.com/test", false)]
    [InlineData("http://release-assets.githubusercontent.com/test", false)]
    public async Task Installer_redirect_is_limited_to_GitHub_release_assets(string redirect, bool allowed)
    {
        var release = MuninnTransferRelease.Parse(ReleaseJson("0.1.2"));
        var requests = new List<string>();
        using var client = new HttpClient(new Handler(request =>
        {
            string uri = request.RequestUri!.AbsoluteUri;
            requests.Add(uri);
            return uri == release.Url
                ? new(HttpStatusCode.Found) { Headers = { Location = new Uri(redirect) } }
                : new(HttpStatusCode.OK);
        }));
        if (allowed)
        {
            using var response = await release.OpenInstallerAsync(client, default);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => release.OpenInstallerAsync(client, default));
        Assert.Equal(allowed ? [release.Url, redirect] : new[] { release.Url }, requests);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private static string ReleaseJson(string version, bool draft = false, bool prerelease = false,
        string? digest = null, string host = "github.com", int assetCount = 1) =>
        JsonSerializer.Serialize(new
        {
            tag_name = "v" + version, html_url = $"https://github.com/Yosef13103/Muninn/releases/tag/v{version}",
            draft, prerelease,
            assets = Enumerable.Repeat(new
            {
                name = $"Muninn-{version}-setup.exe", size = 123, state = "uploaded",
                digest = digest ?? "sha256:" + new string('a', 64),
                browser_download_url = $"https://{host}/Yosef13103/Muninn/releases/download/v{version}/Muninn-{version}-setup.exe",
            }, assetCount)
        });

    [Fact]
    public void Snapshot_ignores_logs_and_keeps_original_media()
    {
        var root = Directory.CreateTempSubdirectory("muninn-snapshot-").FullName;
        try
        {
            string Dir(string name) => Directory.CreateDirectory(Path.Combine(root,name)).FullName;
            string settings=Dir("old-settings"), local=Dir("old-local"), shared=Dir("shared"), work=Dir("work");
            File.WriteAllText(Path.Combine(settings,"settings.json"),"{\"BufferSeconds\":47}");
            File.WriteAllText(Path.Combine(settings,"game-recording-profiles.json"),"{}");
            File.WriteAllText(Path.Combine(local,"quickclip.log"),"old log");
            File.WriteAllText(Path.Combine(Dir(@"old-local\library"),"clips.sqlite3"),"library");
            File.WriteAllText(Path.Combine(Dir(@"old-local\thumbs"),"cache"),"regenerable");
            for (int i=0;i<5;i++) File.WriteAllText(Path.Combine(shared,i+".mp4"),"fixture "+i);
            var snapshot=MuninnTransfer.Snapshot(work,settings,local);
            Assert.Equal("{\"BufferSeconds\":47}",File.ReadAllText(Path.Combine(snapshot.Settings,"settings.json")));
            Assert.Equal("library",File.ReadAllText(Path.Combine(snapshot.Local,"library","clips.sqlite3")));
            Assert.False(File.Exists(Path.Combine(snapshot.Local,"quickclip.log")));
            Assert.False(Directory.Exists(Path.Combine(snapshot.Local,"thumbs")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(snapshot.EmptyShared));
            Assert.Equal(5,Directory.GetFiles(shared).Length);
            Assert.Equal("old log",File.ReadAllText(Path.Combine(local,"quickclip.log")));
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public void PrepareProfile_is_independent_of_Muninn_assembly_and_preserves_verified_database()
    {
        var root = Directory.CreateTempSubdirectory("muninn-bridge-").FullName;
        try
        {
            string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            string settings = Dir("settings"), local = Dir("local"), work = Dir("work"), clips = Dir("clips");
            string original = "{\"RecordingEnabled\":true,\"EnableReplayOnStartup\":true,\"BufferSeconds\":47,\"UnknownLegacyValue\":17}";
            File.WriteAllText(Path.Combine(settings, "settings.json"), original);
            var db = new QuickClip.Library.LibraryDatabase(Path.Combine(Dir(@"local\library"), "clips.sqlite3"));
            using (var connection = db.Open())
            using (var sql = connection.CreateCommand())
            {
                sql.CommandText = "INSERT INTO tags(name,name_key) VALUES ('Keep','KEEP')";
                sql.ExecuteNonQuery();
            }
            string candidate = MuninnTransfer.PrepareProfile(work, Dir("no-muninn-assembly"), settings, local, clips);
            var migrated = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(candidate, "settings", "settings.json")))!;
            Assert.False(migrated["RecordingEnabled"]!.GetValue<bool>());
            Assert.True(migrated["LegacyMigrationReview"]!.GetValue<bool>());
            Assert.True(migrated["EnableReplayOnStartup"]!.GetValue<bool>());
            Assert.Equal(47, migrated["BufferSeconds"]!.GetValue<int>());
            Assert.Equal(17, migrated["UnknownLegacyValue"]!.GetValue<int>());
            Assert.Equal(clips, migrated["ClipsFolder"]!.GetValue<string>());
            Assert.Equal(original, File.ReadAllText(Path.Combine(settings, "settings.json")));
            using var migratedDb = new QuickClip.Library.LibraryDatabase(Path.Combine(candidate, "local", "library", "clips.sqlite3")).Open();
            using var check = migratedDb.CreateCommand();
            check.CommandText = "SELECT count(*) FROM tags WHERE name='Keep'";
            Assert.Equal(1L, (long)check.ExecuteScalar()!);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public void Publication_preserves_existing_profile_and_rolls_back(bool existing,bool fail)
    {
        var root=Directory.CreateTempSubdirectory("muninn-publication-").FullName;
        try
        {
            string Dir(string name)=>Directory.CreateDirectory(Path.Combine(root,name)).FullName;
            string candidate=Dir("candidate"), work=Dir("transaction");
            File.WriteAllText(Path.Combine(Dir(@"candidate\settings"),"settings.json"),"new settings");
            File.WriteAllText(Path.Combine(Dir(@"candidate\local"),"library"),"new library");
            string settings=Path.Combine(root,"settings"), local=Path.Combine(root,"local");
            if (existing)
            {
                File.WriteAllText(Path.Combine(Dir("settings"),"settings.json"),"old settings");
                File.WriteAllText(Path.Combine(Dir("local"),"library"),"old library");
                Assert.Throws<IOException>(()=>MuninnTransfer.PublishProfile(candidate,settings,local,false,work));
            }
            void Publish()=>MuninnTransfer.PublishProfile(candidate,settings,local,existing,work,
                ()=>{if(fail) throw new IOException("injected publication failure");});
            if (fail)
            {
                Assert.Throws<IOException>(Publish);
                Assert.Equal(existing,Directory.Exists(settings));
                Assert.Equal(existing,Directory.Exists(local));
                if (existing)
                {
                    Assert.Equal("old settings",File.ReadAllText(Path.Combine(settings,"settings.json")));
                    Assert.Equal("old library",File.ReadAllText(Path.Combine(local,"library")));
                }
                Assert.True(File.Exists(Path.Combine(work,"profile-rolled-back")));
            }
            else
            {
                Publish();
                Assert.Equal("new settings",File.ReadAllText(Path.Combine(settings,"settings.json")));
                Assert.Equal("new library",File.ReadAllText(Path.Combine(local,"library")));
                if (existing)
                {
                    Assert.Equal("old settings",File.ReadAllText(Path.Combine(settings+".before-transaction","settings.json")));
                    Assert.Equal("old library",File.ReadAllText(Path.Combine(local+".before-transaction","library")));
                }
            }
            Assert.Equal("new settings",File.ReadAllText(Path.Combine(candidate,"settings","settings.json")));
        }
        finally { Directory.Delete(root,true); }
    }
}
