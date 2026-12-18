using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using QuickClip.Recording;
using QuickClip.Shell;
using QuickClip.Themes;

namespace QuickClip;

public partial class App : Application
{
    /// <summary>Tray icon, hotkey and recorder; alive for the whole session.</summary>
    internal static AppHost? Host { get; private set; }
    internal ThemeResources Themes { get; } = new();

    private bool _quitting;

    // The window, tracked here rather than through Application.MainWindow, which WPF can point at another window
    // (and then a second QuickClip window would open beside this one).
    private QuickClip.MainWindow? _main;

    private async Task OfferTransferAsync() => Shutdown(await Updates.MuninnTransfer.Offer());

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnFatalException;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var args = e.Args;
        if (AppProfile.IsPersonal && args is ["--transfer-to-muninn"])
        {
            _ = OfferTransferAsync();
            return;
        }
        if (args.Length == 3 && args[0] == "--benchmark-video" && AppProfile.IsPersonal)
        {
            _ = BenchmarkAndQuitAsync(args[1], args[2]);
            return;
        }
        if (args.Length == 1 && args[0] == "--check-personal-runtime")
        {
            Shutdown(CheckPersonalRuntime());
            return;
        }
        if (args.Length > 0 && args[0] is "--register" or "--unregister")
        {
            if (AppProfile.IsPersonal)
            {
                Shutdown(1);
                return;
            }
            try
            {
                if (args[0] == "--register") ShellIntegration.Register();
                else ShellIntegration.Unregister();
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Log.Essential(DiagnosticCategory.General, "Shell registration command failed", ex);
                Shutdown(1);
            }
            return;
        }

        // The 1.3.3 installed Personal build is the terminal update bridge.
        // The original updater restarts this executable with no arguments.
        if (AppProfile.IsPersonal && AppProfile.UsesDefaultDataRoot && Updates.Updater.IsPersonalInstalledCopy)
        {
            if (args.Contains("--quit") || args.Contains("--save-clip"))
            {
                Shutdown(0);
                return;
            }
            _ = OfferTransferAsync();
            return;
        }

        bool renderTest = false;
#if DEBUG
        // Page renders run beside a normal QuickClip, without recording or touching its settings.
        renderTest = args.Any(a => a.StartsWith("--render=", StringComparison.Ordinal));
        if (renderTest)
        {
            AppSettings.SaveDisabled = true;
            AppSettings.Current.RecordingEnabled = false;
        }
#endif
        _renderOffscreen = renderTest;
        (AppProfile.IsPersonal ? AppSettings.Current.InterfaceScale ?? new() : new InterfaceScale(100, 100)).Apply(Resources);
        Themes.Attach(this);
        Themes.Apply(this, AppSettings.Current);

        if (!CanOpenDuringUpdate(args))
        {
            Shutdown(0);
            return;
        }

        // One QuickClip per user: a second launch (e.g. "Edit with QuickClip") hands its file to the first.
        if (!renderTest && !SingleInstance.TryBecomePrimary())
        {
            SingleInstance.SendToPrimary(args);
            Shutdown(0);
            return;
        }
        if (!CanOpenDuringUpdate(args) || args.Contains("--quit") || args.Contains("--save-clip"))
        {
            Shutdown(0); // nothing running to talk to
            return;
        }

        if (!renderTest || !AppProfile.UsesDefaultDataRoot) Log.StartDevelopmentDiagnostics(Dispatcher);

        var missing = new List<string>();
        if (!Deps.HasLibMpv) missing.Add("libmpv-2.dll (video preview)");
        if (Deps.FFmpeg == null) missing.Add("ffmpeg.exe (export)");
        if (Deps.FFprobe == null) missing.Add("ffprobe.exe (reading files)");
        if (missing.Count > 0)
        {
            MessageBox.Show(
                "QuickClip is missing some of its components:\n\n  • " + string.Join("\n  • ", missing) +
                "\n\nRun scripts\\get-deps.ps1 from the QuickClip source folder and rebuild, or reinstall QuickClip.",
                "QuickClip", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        bool windowsStartup = AppProfile.IsPersonal && args.Contains(Shell.Startup.WindowsStartupArgument);
        if (windowsStartup && (!Shell.Startup.IsAvailable || !Shell.Startup.IsEnabled))
        {
            Shutdown(0);
            return;
        }
        if (AppProfile.IsPersonal && args.Contains("--reset-theme", StringComparer.OrdinalIgnoreCase)) ResetTheme();
        bool tray = args.Contains("--tray") || (windowsStartup && AppSettings.Current.StartInTray);
        string? file = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
#if DEBUG
        // Test runs: point clips at a scratch folder without touching the saved settings.
        string? clipsArg = args.FirstOrDefault(a => a.StartsWith("--clips=", StringComparison.Ordinal));
        if (clipsArg != null)
        {
            AppSettings.SaveDisabled = true;
            AppSettings.Current.ClipsFolder = clipsArg["--clips=".Length..];
        }
        if (args.FirstOrDefault(a => a.StartsWith("--render=", StringComparison.Ordinal)) is { } render)
        {
            AppSettings.SaveDisabled = true;
            // Renders make projects and exports, and show the gallery: never in the real clips folder.
            if (clipsArg == null)
            {
                AppSettings.Current.ClipsFolder = Path.Combine(render["--render=".Length..], "clips");
                Directory.CreateDirectory(AppSettings.Current.ClipsFolder);
            }
            ShowMain();

            var window = _main!;
            Dispatcher.BeginInvoke(async () =>
            {
                try { await window.RenderPagesAsync(render["--render=".Length..], file); }
                catch (Exception ex) { Log.Essential(DiagnosticCategory.General, "render failed", ex); }
                Quit();
            }, DispatcherPriority.ApplicationIdle);
            return;
        }
#endif
        if (!AppSettings.SaveDisabled) AppSettings.Current.ApplyReplayStartupPreference();
        _ = Task.Run(Media.MediaStaging.Recover);
        Host = new AppHost();
        Host.OpenRequested += () => ShowMain();
        Host.CanRefresh = () => _main is { IsVisible: true, CanRefreshVisiblePage: true };
        Host.RefreshRequested += () => _main?.RefreshVisiblePage();
        Host.UpdateRequested += () =>
        {
            ShowMain();
            _main?.ShowUpdateSettings();
        };
        Host.RecordingSettingsRequested += () =>
        {
            ShowMain();
            _main?.ShowSettings();
        };
        Host.QuitRequested += Quit;
        Host.Start();
        SingleInstance.Listen(a => Dispatcher.BeginInvoke(() => HandleArgs(a)));

        if (!tray || file != null) ShowMain(file);
        else TrimMemorySoon();
    }

    /// <summary>
    /// Start-up (theme parsing, device probing) leaves a lot of garbage that the GC may not collect for a long
    /// time in a mostly idle tray app; collect it and hand the pages back once things have settled.
    /// </summary>
    private void TrimMemorySoon() =>
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(6000);
            if (_main == null) TrimMemory();
        });

    private static void TrimMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
    }

    /// <summary>Arguments from a later launch: a file to edit, or a command for the running QuickClip.</summary>
    private void HandleArgs(string[] args)
    {
        if (_quittingForUpdate) return;
        if (AppProfile.IsPersonal && args.Contains(Shell.Startup.WindowsStartupArgument)) return;
        if (AppProfile.IsPersonal && args.Contains("--reset-theme", StringComparer.OrdinalIgnoreCase))
        {
            ResetTheme();
            return;
        }
        if (args.Contains("--quit"))
        {
            Quit();
            return;
        }
        if (args.Contains("--save-clip"))
        {
            _ = Recorder.Instance.SaveClipAsync();
            return;
        }
        string? file = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (args.Contains("--tray") && file == null) return;
        ShowMain(file);
    }

    private void ResetTheme()
    {
        var settings = AppSettings.Current;
        settings.Theme = nameof(ThemeChoice.Dark);
        Themes.Apply(this, settings);
        settings.Save();
    }

    private bool _renderOffscreen;

    private async Task BenchmarkAndQuitAsync(string input, string output)
    {
        try { Shutdown(await VideoBenchmark.RunAsync(input, output)); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); Shutdown(1); }
    }

    private static int CheckPersonalRuntime()
    {
        try
        {
            if (!AppProfile.IsPersonal || Updates.Updater.Repository != Updates.Updater.PersonalRepository)
                throw new InvalidOperationException("Expected QuickClip Personal with its own release repository.");
            if (!CaptureEngine.IsAvailable || !Deps.HasLibMpv)
                throw new InvalidOperationException("QuickClipCapture.dll and libmpv-2.dll must be bundled.");
            CaptureEngine.Initialize();
            var endpoints = CaptureEngine.EnumAudioEndpoints();
            IntPtr mpv = Mpv.MpvNative.mpv_create();
            if (mpv == IntPtr.Zero) throw new InvalidOperationException("libmpv could not create a context.");
            Mpv.MpvNative.mpv_terminate_destroy(mpv);
            Console.WriteLine($"Native capture and libmpv loaded. Windows reported {endpoints.Count} active audio endpoints.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>Shows (or recreates) the window, optionally opening a file in the editor.</summary>
    internal void ShowMain(string? file = null)
    {
        if (_quitting) return;
        if (_main is not { IsLoaded: true } window)
        {
            window = _main = new QuickClip.MainWindow();
            MainWindow = window;
            // Use the primary monitor's work area in DIPs, not saved window coordinates
            // or the custom chrome's outer rectangle. Debug offscreen renders override this.
            if (AppProfile.IsPersonal)
            {
                var work = SystemParameters.WorkArea;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Width = Math.Min(window.Width, work.Width);
                window.Height = Math.Min(window.Height, work.Height);
                window.Left = work.Left + Math.Max(0, (work.Width - window.Width) / 2);
                window.Top = work.Top + Math.Max(0, (work.Height - window.Height) / 2);
            }
            if (_renderOffscreen)
            {
                // Page renders don't need to be seen: off the screen, without taking focus from whatever's in front.
                window.ShowActivated = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -32000;
                window.Top = 0;
            }
            window.Show();
        }
        else
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        }
        if (!_renderOffscreen) window.Activate();
        if (file != null) _ = window.OpenInEditorAsync(file);
    }

    /// <summary>Called when the window closes: keep running in the tray, or quit.</summary>
    internal void OnMainWindowClosed(QuickClip.MainWindow window)
    {
        if (window != _main) return; // not the window QuickClip is using
        _main = null;
        MainWindow = null;
        if (_quitting || !AppSettings.Current.CloseToTray)
        {
            Quit();
            return;
        }
        // Give back the memory the window used; the recorder carries on.
        TrimMemorySoon();
    }

    internal async void Quit() => await QuitAsync();

    /// <summary>
    /// Closes the window, stops recording and exits. <paramref name="beforeExit"/> runs only once the exit is certain
    /// (it's how an update gets installed). Returns false if the user kept the window open.
    /// </summary>
    internal async Task<bool> QuitAsync(Action? beforeExit = null)
    {
        if (_quitting) return true;
        _quitting = true;
        if (_main is { IsLoaded: true } window && !await window.RequestCloseAsync())
        {
            _quitting = false; // the user kept the window open
            return false;
        }
        using var quit = Log.Begin(DiagnosticCategory.General, "Application quit");
        ClipSharing.IgnorePendingClipboardCopies();
        await Media.MediaJobs.Current.StopAsync();
        await Recorder.Instance.StopAsync();
        Host?.Dispose();
        AppSettings.Current.Save();
        ShellClipboard.KeepAfterExit();
        try { beforeExit?.Invoke(); }
        catch (Exception ex) when (_quittingForUpdate)
        {
            Log.Write("Could not hand off the approved update: " + ex.Message);
            MessageBox.Show("The update could not start. Open QuickClip to continue using the current version.\n\n" + ex.Message,
                "QuickClip Personal update", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        quit?.Complete();
        quit?.Dispose();
        await Log.StopDevelopmentDiagnosticsAsync();
        Shutdown(0);
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException -= OnFatalException;
        Log.Shutdown();
        base.OnExit(e);
    }

    private static void OnFatalException(object sender, UnhandledExceptionEventArgs e) =>
        Log.Essential(DiagnosticCategory.General, "Unhandled process exception", e.ExceptionObject as Exception, crash: true);

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Essential(DiagnosticCategory.General, "Unhandled dispatcher exception", e.Exception, crash: true);
        Views.ModalDialog.Show(_main, e.Exception.Message, "QuickClip – unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr process);
}
