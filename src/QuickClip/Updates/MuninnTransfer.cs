using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Windows;
using Microsoft.Win32;

namespace QuickClip.Updates;

// The final QuickClip installer is a compatibility bridge for the old OTA worker.
// The real installation is the verified setup from the latest stable Muninn release.
internal static class MuninnTransfer
{
    private const string MuninnInstall = @"Software\Muninn\Install";
    private const string QuickClipUninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{90FB3786-4F27-41D1-B7D6-44E671DE28CA}_is1";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    internal static async Task<int> Offer()
    {
        string? work = null;
        try
        {
            if (!Updater.IsPersonalInstalledCopy || !AppProfile.UsesDefaultDataRoot ||
                !Shell.SingleInstance.TryBecomePrimary() || !PersonalInstaller.CanStartInstalledApp() ||
                PersonalInstaller.PendingRecoveryScript() != null)
                throw new InvalidOperationException("Finish the current update and close QuickClip before retrying.");
            // Holding the named object prevents a default-profile Muninn from starting during publication.
            using var muninn = new Mutex(false, @"Local\Muninn.Instance", out bool newMutex);
            if (!newMutex) throw new InvalidOperationException("Close Muninn before the upgrade and reopen QuickClip.");
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var targetSettings = Path.Combine(roaming, "Muninn");
            var targetLocal = Path.Combine(local, "Muninn");
            var root = Path.Combine(local, "Muninn Migration");
            PersonalInstaller.RequireOrdinaryPath(root);
            Directory.CreateDirectory(root);
            work = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
            bool hasLegacy = File.Exists(Path.Combine(AppProfile.SettingsDirectory, "settings.json"));
            bool conflict = Path.Exists(targetSettings) || Path.Exists(targetLocal);
            if (hasLegacy && conflict &&
                MessageBox.Show("Muninn already has settings or local data. To import your QuickClip library, the existing Muninn profile will be kept in backup folders next to its original location. Continue with the import?",
                    "Upgrade to Muninn", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return 0;

            string oldExe = Environment.ProcessPath!;
            string uninstaller = RegisteredUninstaller(oldExe);
            var status = new System.Windows.Controls.TextBlock { Text = "Downloading the verified Muninn installer...", Margin = new Thickness(18), TextWrapping = TextWrapping.Wrap };
            var window = new Window { Title = "Upgrading to Muninn", Width = 470, Height = 132,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize, Content = status };
            bool busy = true;
            window.Closing += (_, e) => e.Cancel = busy;
            window.Show();
            string exe;
            try
            {
                exe = await InstallMuninn(work);
                status.Text = "Moving your settings and library into Muninn. Your videos stay where they are.";
                if (hasLegacy)
                {
                    var candidate = await Task.Run(() => PrepareProfile(work, Path.GetDirectoryName(exe)!,
                        AppProfile.SettingsDirectory, AppProfile.LocalDirectory, AppProfile.ClipsDirectory));
                    await Task.Run(() => PublishProfile(candidate, targetSettings, targetLocal, conflict, work));
                }
                DisableLegacyStartup(oldExe);
                // The helper must run outside the old installation and wait for this process to exit.
                status.Text = "Finishing the upgrade. Muninn will open automatically.";
                StartRetirement(work, oldExe, uninstaller, exe);
            }
            finally { busy = false; window.Close(); }
            return 0;
        }
        catch (Exception ex)
        {
            if (work != null) try { File.WriteAllText(Path.Combine(work,"error.txt"),ex.GetBaseException().Message); } catch { }
            MessageBox.Show(ex.GetBaseException().Message + "\n\nQuickClip was not removed. Your original settings and recordings are safe. Close other copies and retry the upgrade.",
                "Upgrade to Muninn", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
    }

    private static string RegisteredUninstaller(string exe)
    {
        string folder = Path.GetDirectoryName(exe)!;
        using var key = Registry.CurrentUser.OpenSubKey(QuickClipUninstall);
        if (!string.Equals((key?.GetValue("InstallLocation") as string)?.TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Could not verify QuickClip's installed product registration.");
        string? uninstaller = (key?.GetValue("UninstallString") as string)?.Trim('"');
        if (uninstaller == null || !string.Equals(Path.GetDirectoryName(uninstaller), folder, StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(uninstaller), @"^unins\d+\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
            !File.Exists(uninstaller))
            throw new IOException("Could not verify QuickClip's uninstaller.");
        PersonalInstaller.RequireOrdinaryPath(uninstaller);
        return uninstaller;
    }

    private static async Task<string> InstallMuninn(string work)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("QuickClip-Muninn-Transfer");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var release = await MuninnTransferRelease.ReadLatestAsync(client, timeout.Token);
        using var current = Registry.CurrentUser.OpenSubKey(MuninnInstall);
        string? existing = current?.GetValue("Executable") as string;
        string destination = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Muninn");
        if (existing != null)
        {
            PersonalInstaller.RequireOrdinaryPath(existing);
            if (!File.Exists(existing) || !string.Equals(Path.GetFileName(existing), "Muninn.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The existing Muninn registration is invalid.");
            if (!Version.TryParse(FileVersionInfo.GetVersionInfo(existing).FileVersion?.Trim(), out var installed))
                throw new IOException("The existing Muninn version could not be verified.");
            if (installed >= Version.Parse(release.FileVersion)) return existing;
            destination = Path.GetDirectoryName(existing)!;
        }
        else if (Path.Exists(destination))
            throw new IOException("A Muninn installation folder already exists without a registered installer. No files were overwritten.");

        string setup = Path.Combine(work, release.Name);
        using (var download = await release.OpenInstallerAsync(client, timeout.Token))
        {
            download.EnsureSuccessStatusCode();
            using var input = await download.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new FileStream(setup, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (output.Length + read > release.Size) throw new InvalidDataException("Unexpected installer size.");
                await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }
            output.Position = 0;
            if (output.Length != release.Size || Convert.ToHexString(await SHA256.HashDataAsync(output, timeout.Token)) != release.Sha256)
                throw new InvalidDataException("Muninn installer verification failed.");
            output.Flush(true);
        }
        // Keep the verified bytes locked against changes while Setup opens and runs them.
        using var readLock = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(await SHA256.HashDataAsync(readLock, timeout.Token)) != release.Sha256)
            throw new InvalidDataException("Muninn installer changed before launch.");
        if (!release.MatchesInstaller(FileVersionInfo.GetVersionInfo(setup)))
            throw new InvalidDataException("The Muninn installer does not match the verified release.");
        var info = new ProcessStartInfo(setup) { UseShellExecute = false, WorkingDirectory = work };
        foreach (var arg in new[] { "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NOCANCEL", "/NORESTART",
            "/RESTARTEXITCODE=20", "/NOCLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS", "/DIR=" + destination, "/LOG=" + Path.Combine(work,"setup.log") })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Could not start Muninn Setup.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("Muninn Setup exited with code " + process.ExitCode);
        using var registered = Registry.CurrentUser.OpenSubKey(MuninnInstall);
        string exe = Path.Combine(destination, "Muninn.exe");
        if (!string.Equals(registered?.GetValue("Executable") as string, exe, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(exe) || FileVersionInfo.GetVersionInfo(exe).FileVersion?.Trim() != release.FileVersion)
            throw new IOException("Muninn installation could not be verified.");
        PersonalInstaller.RequireOrdinaryPath(exe);
        return exe;
    }
    internal static void CopyVerified(string source, string destination)
    {
        PersonalInstaller.RequireOrdinaryPath(source);
        PersonalInstaller.RequireOrdinaryPath(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
        input.Position = output.Position = 0;
        if (!SHA256.HashData(input).SequenceEqual(SHA256.HashData(output)))
            throw new IOException("Profile copy verification failed.");
    }

    private static void CopyTree(string source, string destination)
    {
        PersonalInstaller.RequireOrdinaryPath(source);
        PersonalInstaller.RequireOrdinaryPath(destination);
        Directory.CreateDirectory(destination);
        foreach (string item in Directory.EnumerateFileSystemEntries(source))
        {
            PersonalInstaller.RequireOrdinaryPath(item);
            string next = Path.Combine(destination, Path.GetFileName(item));
            if (Directory.Exists(item)) CopyTree(item, next);
            else CopyVerified(item, next);
        }
    }

    // Copy only the persistent library and settings inputs. Log files, thumbnails, old
    // installer state and shared-export folders are not inputs to the schema upgrade.
    // The original profile and every video remain available for rollback.
    internal static (string Settings, string Local, string EmptyShared) Snapshot(string work, string settings, string local)
    {
        string snapshot = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string outputSettings = Directory.CreateDirectory(Path.Combine(snapshot, "settings")).FullName;
        string outputLocal = Directory.CreateDirectory(Path.Combine(snapshot, "local")).FullName;
        string emptyShared = Directory.CreateDirectory(Path.Combine(work, "shared-placeholder")).FullName;
        CopyVerified(Path.Combine(settings,"settings.json"), Path.Combine(outputSettings,"settings.json"));
        string profiles = Path.Combine(settings,"game-recording-profiles.json");
        if (File.Exists(profiles)) CopyVerified(profiles, Path.Combine(outputSettings,Path.GetFileName(profiles)));
        foreach (var name in new[] { "clip-details", "editor-recovery" })
        {
            string input = Path.Combine(local,name);
            if (Directory.Exists(input)) CopyTree(input, Path.Combine(outputLocal,name));
        }
        foreach (var name in new[] { "clips.sqlite3", "clips.sqlite3-wal", "clips.sqlite3-journal" })
        {
            string input = Path.Combine(local,"library",name);
            if (File.Exists(input)) CopyVerified(input, Path.Combine(outputLocal,"library",name));
        }
        return (outputSettings, outputLocal, emptyShared);
    }

    // The bridge, not Muninn, owns this conversion. The raw verified snapshot
    // stays untouched for recovery; the new app upgrades its own library schema.
    internal static string PrepareProfile(string work, string assemblyFolder, string settings, string local, string clips)
    {
        var snapshot = Snapshot(work, settings, local);
        string target = Path.Combine(work, "activated");
        string targetSettings = Path.Combine(target, "settings");
        string targetLocal = Path.Combine(target, "local");
        if (Path.Exists(target)) throw new IOException("Migration candidate already exists.");
        CopyTree(snapshot.Settings, targetSettings);
        Directory.CreateDirectory(targetLocal);
        foreach (string name in new[] { "clip-details", "editor-recovery" })
        {
            string input = Path.Combine(snapshot.Local, name);
            if (Directory.Exists(input)) CopyTree(input, Path.Combine(targetLocal, name));
        }
        string file = Path.Combine(targetSettings, "settings.json");
        string raw = File.ReadAllText(file);
        using (var document = JsonDocument.Parse(raw))
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                document.RootElement.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() > 1))
                throw new InvalidDataException("The legacy settings file is not a unique JSON object.");
        }
        var json = JsonNode.Parse(raw)!.AsObject();
        if (!json.ContainsKey("ClipsFolder")) json["ClipsFolder"] = clips;
        void ValidateMediaRoot(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new InvalidDataException("A recording folder is not an absolute path.");
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            foreach (string profile in new[] { settings, local })
            {
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
                if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("A recording folder is inside the retired profile. Move those recordings to a normal recording folder first.");
            }
        }
        ValidateMediaRoot(json["ClipsFolder"]?.GetValue<string>());
        if (json["AdditionalClipSources"] is JsonArray additional)
            foreach (var path in additional) ValidateMediaRoot(path?.GetValue<string>());
        json["RecordingEnabled"] = false;
        json["ReplayOnboardingCompleted"] = false;
        json["GuidedSetupStep"] = 0;
        json["LegacyMigrationReview"] = true;
        File.WriteAllText(file, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        // Verify roundtrip without accessing or changing any live application settings.
        var result = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (result["RecordingEnabled"]!.GetValue<bool>() || !result["LegacyMigrationReview"]!.GetValue<bool>())
            throw new IOException("Migrated recording consent could not be verified.");

        string snapshotLibrary = Path.Combine(snapshot.Local, "library");
        if (Directory.Exists(snapshotLibrary))
        {
            string snapshotDb = Path.Combine(snapshotLibrary, "clips.sqlite3");
            if (!File.Exists(snapshotDb)) throw new InvalidDataException("The library journal has no database.");
            string working = Path.Combine(work, "library-working");
            CopyTree(snapshotLibrary, working);
            string destination = Path.Combine(Directory.CreateDirectory(Path.Combine(targetLocal, "library")).FullName, "clips.sqlite3");
            using var source = OpenSnapshot(Path.Combine(working, "clips.sqlite3"), false);
            var expected = InspectDatabase(source);
            using (var output = OpenSnapshot(destination, true)) source.BackupDatabase(output);
            using var verified = OpenSnapshot(destination, false);
            var actual = InspectDatabase(verified);
            if (actual.Count != expected.Count || expected.Any(p => !actual.TryGetValue(p.Key, out long count) || count != p.Value))
                throw new IOException("The migrated SQLite library does not match the snapshot.");
        }
        return target;
    }

    private static SqliteConnection OpenSnapshot(string path, bool create)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false, DefaultTimeout = 10
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static Dictionary<string, long> InspectDatabase(SqliteConnection connection)
    {
        object? Scalar(string query)
        {
            using var command = connection.CreateCommand();
            command.CommandText = query;
            return command.ExecuteScalar();
        }
        if (Convert.ToInt64(Scalar("PRAGMA application_id;")) != 0x51434C49 ||
            Convert.ToInt64(Scalar("PRAGMA user_version;")) is < 1 or > 17 ||
            !string.Equals(Scalar("PRAGMA quick_check;") as string, "ok", StringComparison.Ordinal))
            throw new InvalidDataException("The legacy SQLite library is invalid or unsupported.");
        using (var check = connection.CreateCommand())
        {
            check.CommandText = "PRAGMA foreign_key_check;";
            using var reader = check.ExecuteReader();
            if (reader.Read()) throw new InvalidDataException("The legacy library has foreign key violations.");
        }
        var names = new List<string>();
        using (var tables = connection.CreateCommand())
        {
            tables.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%';";
            using var reader = tables.ExecuteReader();
            while (reader.Read()) names.Add(reader.GetString(0));
        }
        return names.ToDictionary(name => name, name => Convert.ToInt64(Scalar("SELECT count(*) FROM \"" + name.Replace("\"", "\"\"") + "\";")),
            StringComparer.Ordinal);
    }

    internal static void PublishProfile(string candidate, string settings, string local, bool replaceExisting, string work,
        Action? afterFirst = null)
    {
        string id = Path.GetFileName(work);
        var pairs = new[] { (From: Path.Combine(candidate,"settings"), To: settings), (From: Path.Combine(candidate,"local"), To: local) };
        string Incoming(string path) => path + ".incoming-" + id;
        string Backup(string path) => path + ".before-" + id;
        var moved = new List<string>();
        var backedUp = new List<string>();
        foreach (var pair in pairs)
        {
            PersonalInstaller.RequireOrdinaryPath(pair.To);
            if (File.Exists(pair.To) || (!replaceExisting && Path.Exists(pair.To)) ||
                Path.Exists(Incoming(pair.To)) || Path.Exists(Backup(pair.To)))
                throw new IOException("An existing Muninn profile was not overwritten.");
            CopyTree(pair.From, Incoming(pair.To));
        }
        File.WriteAllText(Path.Combine(work,"publication.json"),System.Text.Json.JsonSerializer.Serialize(
            pairs.Select(p => new { Destination = p.To, Incoming = Incoming(p.To), Backup = Backup(p.To) })));
        try
        {
            foreach (var pair in pairs)
            {
                if (Directory.Exists(pair.To))
                {
                    if (!replaceExisting) throw new IOException("A Muninn profile appeared during migration.");
                    Directory.Move(pair.To, Backup(pair.To));
                    backedUp.Add(pair.To);
                }
                Directory.Move(Incoming(pair.To), pair.To);
                moved.Add(pair.To);
                if (moved.Count == 1) afterFirst?.Invoke();
            }
            File.WriteAllText(Path.Combine(work,"profile-published"),"verified");
        }
        catch
        {
            foreach (var p in moved.AsEnumerable().Reverse()) Directory.Move(p, Incoming(p));
            foreach (var p in backedUp.AsEnumerable().Reverse()) Directory.Move(Backup(p), p);
            File.WriteAllText(Path.Combine(work,"profile-rolled-back"),"restored");
            throw;
        }
    }

    private static void DisableLegacyStartup(string oldExe)
    {
        using var startup = Registry.CurrentUser.OpenSubKey(RunKey,true);
        if (startup?.GetValue("QuickClip Personal") is string command &&
            string.Equals(command, "\"" + oldExe + "\" --windows-startup", StringComparison.OrdinalIgnoreCase))
            startup.DeleteValue("QuickClip Personal", false);
    }

    private static void StartRetirement(string work, string oldExe, string uninstaller, string muninn)
    {
        string script = Path.Combine(work, "finish.ps1");
        using (var input = typeof(MuninnTransfer).Assembly.GetManifestResourceStream("QuickClip.MuninnRetirement.ps1") ??
            throw new InvalidOperationException("Retirement helper missing."))
        using (var output = new FileStream(script,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            input.CopyTo(output);
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32","WindowsPowerShell","v1.0","powershell.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
            "-BridgePid", Environment.ProcessId.ToString(), "-BridgeStart", Process.GetCurrentProcess().StartTime.ToFileTimeUtc().ToString(),
            "-OldExe", oldExe, "-Uninstaller", uninstaller, "-MuninnExe", muninn })
            info.ArgumentList.Add(arg);
        if (Process.Start(info) is not Process child) throw new IOException("Could not start the upgrade finalizer.");
        child.Dispose();
    }
}
