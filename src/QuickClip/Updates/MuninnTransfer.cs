using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using Microsoft.Win32;

namespace QuickClip.Updates;

// Only the final Personal update offers this command. Muninn does not depend on it.
internal static class MuninnTransfer
{
    private const string Url = "https://github.com/Yosef13103/Muninn/releases/download/v0.0.1/Muninn-0.0.1-win-x64.zip";
    private const long Bytes = 248995253;
    private const string Digest = "B55EB7CD39AF91C48417B974A2A161D1D44F54C534B981C4489C0922C8A2D4EC";
    internal const string Launcher = "Launch-Muninn-Portable.cmd";

    internal static async Task<int> Offer()
    {
        try
        {
            if (!Updater.IsPersonalInstalledCopy || !AppProfile.UsesDefaultDataRoot || !Shell.SingleInstance.TryBecomePrimary() ||
                !PersonalInstaller.CanStartInstalledApp() || !File.Exists(Path.Combine(AppProfile.SettingsDirectory, "settings.json")))
                throw new InvalidOperationException("Exit QuickClip from the tray and finish any pending update. An installed Personal profile is required.");
            using var startup = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (startup?.GetValue("QuickClip Personal") != null)
                throw new InvalidOperationException("Please disable QuickClip startup in Settings before transferring. This avoids two recorders at sign-in.");
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = Path.Combine(local, "Muninn Transfer");
            var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Muninn (transferred).lnk");
            if (Path.Exists(root) || Path.Exists(shortcut))
                throw new IOException("A transfer folder or shortcut already exists. No files were replaced.");
            if (MessageBox.Show("Download Muninn 0.0.1 (249 MB) and copy your settings and library into a separate portable profile?\n\n" +
                "Your recordings stay in place. Both apps can edit the same media. QuickClip and any installed Muninn profile stay separate. " +
                "Recording starts off. Close both apps and their installers before continuing.\n\nDestination: " + root,
                "Transfer to Muninn", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return 0;
            var progress = new Window { Title = "Transfer to Muninn", Width = 460, Height = 145,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize,
                Content = new System.Windows.Controls.TextBlock { Text = "Downloading and checking Muninn, then copying your library.\nYour original files will stay in place.", Margin = new Thickness(18) } };
            bool busy = true;
            progress.Closing += (_,e) => e.Cancel = busy;
            progress.Show();
            string app;
            try
            {
                app = await Transfer(root, AppProfile.SettingsDirectory, AppProfile.LocalDirectory,
                    AppProfile.ClipsDirectory, AppProfile.SharedDirectory);
            }
            finally { busy = false; progress.Close(); }
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            dynamic link = shell.CreateShortcut(shortcut);
            link.TargetPath = Path.Combine(app, Launcher);
            link.WorkingDirectory = app;
            link.IconLocation = Path.Combine(app, "Muninn.exe") + ",0";
            link.Save();
            MessageBox.Show("Open Muninn (transferred) from Start to review recording permissions. To go back, exit Muninn and reopen QuickClip. Changes made in either library will not sync.", "Transfer complete");
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.GetBaseException().Message + "\n\nYour original QuickClip profile was not replaced. Keep any transfer folder for recovery.", "Transfer to Muninn");
            return 1;
        }
    }

    internal static async Task<string> Transfer(string root, string settings, string local, string clips, string shared, Action? beforePublish = null)
    {
        if (Path.Exists(root)) throw new IOException("Transfer destination already exists.");
        var work = Path.GetTempPath();
        string zip = Path.Combine(work, $"muninn-{Guid.NewGuid():N}.zip");
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var input = await client.GetStreamAsync(Url, timeout.Token);
        using var file = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (file.Length + read > Bytes) throw new InvalidDataException("Unexpected download size.");
            await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
        }
        file.Position = 0;
        if (file.Length != Bytes || Convert.ToHexString(await SHA256.HashDataAsync(file, timeout.Token)) != Digest)
            throw new InvalidDataException("Muninn download verification failed.");
        file.Position = 0;
        return await Task.Run(() =>
        {
            if (Path.Exists(root)) throw new IOException("Transfer destination already exists.");
            Directory.CreateDirectory(root);
            PersonalInstaller.RequireOrdinaryPath(root);
            string stage = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
            string app = Path.Combine(root, "Muninn");
            ZipFile.ExtractToDirectory(file, root, false);
            if (!File.Exists(Path.Combine(app, Launcher)) || !File.Exists(Path.Combine(app, "Muninn.exe")))
                throw new InvalidDataException("Missing portable launcher.");

            // The pinned release contains the exact schema upgrader for v0.0.1.
            // Keep this version-specific adapter out of subsequent Muninn packages.
            var assembly = Assembly.LoadFrom(Path.Combine(app, "Muninn.dll"));
            Type Api(string name) => assembly.GetType("QuickClip.Updates." + name, true)!;
            var api = Api("PersonalProfileMigration");
            var request = Activator.CreateInstance(Api("PersonalProfileMigrationRequest"))!;
            string target = Path.Combine(app, "Data");
            void Set(string name, object value) => request.GetType().GetProperty(name)!.SetValue(request, value);
            Set("SourceSettingsDirectory", settings);
            Set("SourceLocalDirectory", local);
            Set("LegacyDefaultClipsDirectory", clips);
            Set("LegacySharedDirectory", shared);
            Set("StagingRoot", stage);
            Set("TargetSettingsDirectory", Path.Combine(target, "settings"));
            Set("TargetLocalDirectory", Path.Combine(target, "local"));
            Set("SourceQuiescenceConfirmed", true);
            // The separate portable edition takes over no registry entries.
            Set("LegacyRegistrationsConfirmedResolved", true);
            object active = api.GetMethod("ActivatePortable")!.Invoke(null, [request, CancellationToken.None])!;
            try
            {
                api.GetMethod("ReadPortableActivation")!.Invoke(null, [stage, target]);
                beforePublish?.Invoke();
                return app;
            }
            catch
            {
                api.GetMethod("RollbackPortable")!.Invoke(null, [stage, active, true]);
                throw;
            }
        });
    }
}
