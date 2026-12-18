using QuickClip.Updates;

namespace QuickClip.Tests;

public class MuninnTransferTests
{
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
