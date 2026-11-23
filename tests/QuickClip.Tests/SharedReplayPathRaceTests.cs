using System.Runtime.InteropServices;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class SharedReplayPathRaceTests
{
    [Fact]
    public async Task Project_metadata_save_cannot_truncate_pool_source_after_destination_is_replaced()
    {
        using var fixture = new SharedPlaybackFixture();
        var pooled = await fixture.CreateAsync("metadata");
        var project = ProjectLibrary.Create(fixture.Root, "Example project");
        string metadata = Directory.GetFiles(project.Folder, "*.json").Single();
        byte[] before = File.ReadAllBytes(pooled.Source);
        using (var original = LibraryFiles.OpenMedia(pooled.Source))
            Assert.StartsWith(@"\\?\Volume{", LibraryFiles.StablePath(original));

        Exception? error = Record.Exception(() => ProjectLibrary.Save(project, () =>
        {
            File.Delete(metadata);
            Assert.True(CreateHardLinkW(metadata, pooled.Source, IntPtr.Zero));
        }));

        // Refuse the substituted alias; even a successful atomic replacement must never truncate its bytes.
        Assert.NotNull(error);
        Assert.Equal(before, File.ReadAllBytes(pooled.Source));
        Assert.Single(SharedReplayManifest.Read(pooled.Clip).ResolveSources(
            pooled.Clip, new AppSettings { ClipsFolder = fixture.Root }));
    }

    [Fact]
    public void Successful_project_metadata_save_publishes_complete_json_without_staging_debris()
    {
        using var fixture = new SharedPlaybackFixture();
        var project = ProjectLibrary.Create(fixture.Root, "Safe project");
        ProjectLibrary.Save(project);
        ProjectLibrary.Save(project);
        Assert.Empty(Directory.GetFiles(project.Folder, ".quickclip-project-*.tmp"));
        Assert.NotEmpty(Directory.GetFiles(project.Folder, "*.json"));
    }

    [Fact]
    public async Task Mapped_drive_alias_is_not_embedded_in_playback_edl_and_parent_is_pinned()
    {
        using var fixture = new SharedPlaybackFixture();
        var shared = await fixture.CreateAsync("stable");
        var settings = new AppSettings { ClipsFolder = fixture.Root };
        using var file = LibraryFiles.OpenMedia(shared.Source);
        string canonical = LibraryFiles.StablePath(file);
        Assert.StartsWith(@"\\?\Volume{", canonical);

        var opened = SharedReplayManifest.Read(shared.Clip).OpenMpvEdl(shared.Clip, settings);
        try
        {
            Assert.Contains(canonical, opened.Input);
            Assert.DoesNotContain(shared.Source, opened.Input);
            string folder = Path.GetDirectoryName(shared.Source)!;
            Assert.ThrowsAny<IOException>(() => Directory.Move(folder, folder + "-renamed"));
        }
        finally { opened.Sources.Dispose(); }
    }


    [Fact]
    public void Already_loaded_project_refuses_a_replaced_directory_identity()
    {
        using var fixture = new SharedPlaybackFixture();
        var project = ProjectLibrary.Create(fixture.Root, "Original");
        string relocated = project.Folder + "-old";
        Directory.Move(project.Folder, relocated);
        Directory.CreateDirectory(project.Folder);
        Assert.Throws<IOException>(() => ProjectLibrary.Save(project));
        Assert.False(File.Exists(Path.Combine(project.Folder, "project.json")));
        Assert.True(File.Exists(Path.Combine(relocated, "project.json")));
    }

    [Fact]
    public async Task Project_save_does_not_remove_a_substituted_staging_alias()
    {
        using var fixture = new SharedPlaybackFixture();
        var pooled = await fixture.CreateAsync("alias");
        var project = ProjectLibrary.Create(fixture.Root, "Alias test");
        var before = File.ReadAllBytes(pooled.Source);
        string? altered = null;
        Assert.Throws<IOException>(() => ProjectLibrary.Save(project, () =>
        {
            string staged = Assert.Single(Directory.GetFiles(project.Folder, ".quickclip-project-*.tmp"));
            File.Move(staged, staged + ".saved");
            Assert.True(CreateHardLinkW(staged, pooled.Source, IntPtr.Zero));
            altered = staged;
        }));
        Assert.NotNull(altered);
        Assert.True(File.Exists(altered));
        Assert.Equal(before, File.ReadAllBytes(pooled.Source));
        Assert.Single(SharedReplayManifest.Read(pooled.Clip).ResolveSources(
            pooled.Clip, new AppSettings { ClipsFolder = fixture.Root }));
    }

    [Fact]
    public void Failed_project_serialization_only_cleans_its_own_stage()
    {
        using var fixture = new SharedPlaybackFixture();
        var project = ProjectLibrary.Create(fixture.Root, "Serialization test");
        string metadata = Path.Combine(project.Folder, "project.json");
        var previous = File.ReadAllBytes(metadata);
        Assert.Throws<InvalidOperationException>(() => ProjectMetadataWrite.Commit(
            metadata, stream =>
            {
                stream.WriteByte(42);
                throw new InvalidOperationException("Synthetic serializer failure.");
            }, null, project.StableDirectory, project.DirectoryIdentity));
        Assert.Equal(previous, File.ReadAllBytes(metadata));
        Assert.Empty(Directory.GetFiles(project.Folder, ".quickclip-project-*.tmp"));
    }
    [Fact]
    public async Task Destructive_edit_guard_refuses_shared_sources_and_remappable_device_names()
    {
        using var fixture = new SharedPlaybackFixture();
        var shared = await fixture.CreateAsync("protect");
        Assert.Throws<QuickClip.Media.ExportException>(
            () => SharedReplaySourceProtection.RequireStableDestructivePath(shared.Source));
        string imported = Path.Combine(fixture.Root, "imported.mkv");
        File.Copy(shared.Source, imported);
        SharedReplaySourceProtection.RequireStableDestructivePath(imported);
        Assert.True(SharedReplaySourceProtection.IsPhysicalDiskDevice(@"\Device\HarddiskVolume42"));
        Assert.False(SharedReplaySourceProtection.IsPhysicalDiskDevice(@"\??\C:\Clips"));
        Assert.False(SharedReplaySourceProtection.IsPhysicalDiskDevice(@"\Device\Mup"));
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
}
