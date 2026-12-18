using System.Text.Json;
using QuickClip.Library;
using QuickClip.Updates;

namespace QuickClip.Tests;

public class MuninnTransferTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transfer_and_interrupted_publication(bool interrupt)
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw Xunit.Sdk.SkipException.ForSkip("Isolated hosted Windows only");
        var root = Directory.CreateTempSubdirectory("upgrade-").FullName;
        string Dir(string name) => Directory.CreateDirectory(Path.Combine(root,name)).FullName;
        string settings = Dir("settings"), local = Dir("local"), clips = Dir("clips"), shared = Dir("shared");
        string original = Path.Combine(settings, "settings.json");
        var json = JsonSerializer.Serialize(new {RecordingEnabled=true, ClipsFolder=clips, BufferSeconds=47});
        File.WriteAllText(original,json);
        string db = Path.Combine(Dir(@"local\library"),"clips.sqlite3");
        using (var c = new LibraryDatabase(db).Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO tags(name,name_key) VALUES ('Keep','KEEP')";
            cmd.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var old = File.ReadAllBytes(db);
        string destination = Path.Combine(root,"Transfer");
        Task<string> Run() => MuninnTransfer.Transfer(destination,settings,local,clips,shared,
            () => { if (interrupt) throw new IOException("test interruption"); });
        string data = Path.Combine(destination,"Muninn","Data");
        if (interrupt)
        {
            var failure = await Assert.ThrowsAsync<IOException>(Run);
            Assert.Equal("test interruption",failure.Message);
            Assert.False(Directory.Exists(data));
        }
        else
        {
            string app = await Run();
            Assert.True(File.Exists(Path.Combine(app,MuninnTransfer.Launcher)));
            using var profile = JsonDocument.Parse(File.ReadAllText(Path.Combine(data,"settings","settings.json")));
            Assert.False(profile.RootElement.GetProperty("RecordingEnabled").GetBoolean());
            Assert.Equal(47,profile.RootElement.GetProperty("BufferSeconds").GetInt32());
            Assert.Equal(clips,profile.RootElement.GetProperty("ClipsFolder").GetString());
            using var c = new Microsoft.Data.Sqlite.SqliteConnection("Data Source="+Path.Combine(data,@"local\library\clips.sqlite3")+";Mode=ReadOnly");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT name FROM tags WHERE name_key='KEEP'";
            Assert.Equal("Keep",cmd.ExecuteScalar());
            await Assert.ThrowsAsync<IOException>(Run);
        }
        Assert.Equal(json,File.ReadAllText(original));
        Assert.Equal(old,File.ReadAllBytes(db));
    }
}
