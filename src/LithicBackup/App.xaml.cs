using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using LithicBackup.Core.Interfaces;
using LithicBackup.Infrastructure.Burning;
using LithicBackup.Infrastructure.Data;
using LithicBackup.Infrastructure.Deduplication;
using LithicBackup.Infrastructure.Diagnostics;
using LithicBackup.Infrastructure.FileSystem;
using LithicBackup.Services;
using LithicBackup.ViewModels;
using WinForms = System.Windows.Forms;

namespace LithicBackup;

public partial class App : Application
{
    private SqliteCatalogRepository? _catalog;
    private TrayService? _trayService;
    private DestinationSpaceMonitor? _destinationSpaceMonitor;

    /// <summary>Ends listening to what the background service is backing up.</summary>
    private readonly CancellationTokenSource _stopFollowingRuns = new();
    private WinForms.NotifyIcon? _notifyIcon;
    private WinForms.ToolStripMenuItem? _remindersItem;
    private UserSettings _settings = new();

    // --- Single-instance enforcement ---
    /// <summary>Shared name for the per-session single-instance primitives.</summary>
    private const string SingleInstanceName = "LithicBackup.SingleInstance";
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showInstanceEvent;
    private RegisteredWaitHandle? _showInstanceWait;
    private bool _ownsSingleInstance;

    // --- Opened export files (see OpenRequestQueue) ---
    private string[] _startupArgs = [];
    private MainViewModel? _mainViewModel;

    /// <summary>
    /// Offer <paramref name="ownFiles"/>, then every queued export file, as backup
    /// sets. Nothing until the main window exists; startup calls this again once
    /// it does.
    /// </summary>
    /// <param name="ownFiles">Export files this launch's command line named (a
    /// .lithic double-clicked in Explorer); none when a later launch woke us.</param>
    private void OfferOpenedFiles(IEnumerable<string>? ownFiles = null)
    {
        if (_mainViewModel is null)
            return;
        var files = ownFiles?.ToList() ?? [];
        files.AddRange(OpenRequestQueue.TakeAll());
        if (files.Count > 0)
            _ = _mainViewModel.OfferOpenedFilesAsync(files);
    }

    // --- Installer shutdown signal (IPC) ---
    // The upgrade installer needs the running GUI gone before its file-in-use
    // check (InstallValidate), or the upgrade fails with "The setup was unable to
    // automatically close all requested applications." Rather than have the
    // installer TERMINATE us (which fails when the GUI runs elevated: a
    // Medium-integrity installer custom action cannot kill a High-integrity
    // process), the installer just SIGNALS this named event and we close
    // ourselves gracefully. A process can always shut itself down regardless of
    // integrity level, so no elevation, taskkill, or Burn-bundle is needed — see
    // installer\Package.wxs (SignalLithicShutdown) and the MSI-upgrade entry in
    // known-issues.md.
    //
    // TWO names, for reach rather than for rights. For an ordinary double-click
    // the custom action runs impersonated as the invoking user in that user's own
    // session (measured: hosted in rundll32, session 1 — it logs this on every
    // run), so the unprefixed name below is all it strictly needs. The Global\ one
    // is published as well because it is the single name that resolves identically
    // from ANY session, which matters for a system-context deployment (SCCM and
    // friends) where the action really does run as SYSTEM in session 0.
    //
    // Do NOT re-derive a story here about session namespaces being the reason the
    // handshake used to fail. That was a wrong diagnosis, and it briefly replaced
    // these comments with the opposite of the truth. The handshake used to fail
    // because the custom action could not be LOADED at all — installer\CustomActions
    // was missing CustomAction.config, so SfxCA bound CLR 2.0 and threw
    // BadImageFormatException on the net472 assembly, which Return="ignore" then
    // silently swallowed. See known-issues.md.
    //
    // Both registrations are attempted independently and neither is required: if
    // one throws we log it and keep the other. (Empirically an unelevated GUI on
    // Windows 11 CAN create the Global\ name — the filtered token has no
    // SeCreateGlobalPrivilege, yet creation succeeds — but that is not relied on.)
    // Whatever happens here, Restart Manager remains the backstop for an
    // unelevated GUI; only an ELEVATED one depends on this handshake, because UIPI
    // blocks RM's unelevated client from closing a High-integrity window.
    // (The Worker service publishes the same kind of Global\ name — see
    // LithicBackup.Worker\ShutdownSignalListener.cs.)
    private const string ShutdownSignalName = "LithicBackup.Shutdown";
    private const string GlobalShutdownSignalName = @"Global\LithicBackup.Shutdown";
    private EventWaitHandle? _shutdownSignalEvent;
    private RegisteredWaitHandle? _shutdownSignalWait;
    private EventWaitHandle? _globalShutdownSignalEvent;
    private RegisteredWaitHandle? _globalShutdownSignalWait;

    // --- Forced-shutdown watchdog ---
    // A graceful Application.Shutdown() can be blocked indefinitely by ANY open
    // modal — the owner-less "Destination Drive Full" MessageBox (which can hide
    // behind other windows or sit on a second monitor), a crash-handler dialog, an
    // About/Settings/editor dialog — or by a wedged/busy dispatcher. That keeps
    // LithicBackup.exe locked past the installer's bounded wait and resurrects the
    // "The setup was unable to automatically close all requested applications"
    // upgrade failure. When the upgrade signals us to close we still try a clean
    // shutdown first, but also arm this watchdog on a plain background thread: if
    // the process is still alive after a short grace period, hard-exit so the .exe
    // is released. A process can always terminate ITSELF regardless of integrity
    // level, so this needs no elevation. Only armed for a forced shutdown (installer
    // signal / session end), never for a user File > Exit, so it can never cut short
    // a normal quit or its unsaved-changes prompt.
    private const double ForcedShutdownGraceSeconds = 5.0;
    private int _forcedShutdownWatchdogArmed;

    /// <summary>
    /// Set when the user chooses Exit from the tray menu.
    /// Allows <see cref="MainWindow.OnClosing"/> to distinguish
    /// a real shutdown from the X button (which minimizes to tray).
    /// </summary>
    internal bool IsExiting { get; private set; }

    /// <summary>
    /// Set when the shutdown is driven by the upgrade installer's Restart-Manager
    /// signal or a Windows session end (log off / shutdown), as opposed to a
    /// user-initiated File &gt; Exit / tray Exit. During such a forced shutdown no
    /// window may show a blocking modal prompt: the upgrade installer waits only a
    /// bounded time for LithicBackup.exe to exit, so a modal (e.g. the backup-set
    /// editor's "save unsaved changes?" dialog) would stall <see cref="Application.Shutdown()"/>,
    /// keep the .exe locked, and make the upgrade fail with "unable to close all
    /// requested applications." Windows still lets a real File &gt; Exit prompt the
    /// user, since that path leaves this flag false.
    /// </summary>
    internal bool IsForcedShutdown { get; private set; }

    /// <summary>
    /// Set by a test harness before it constructs the App, when all it wants is
    /// the App's resources and flags. WPF's Application constructor queues
    /// OnStartup for the first dispatcher pump whether or not Run() is called,
    /// and this OnStartup starts the whole application: the single-instance lock,
    /// the real catalog, a main window, a tray icon, background monitors and an
    /// update check. With Lithic Backup already open, it instead pulls that window
    /// to the front and shuts the harness down. (tools\editor_save_test hit both.)
    /// </summary>
    internal static bool SkipStartupForTests { get; set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (SkipStartupForTests)
            return;

        _startupArgs = e.Args;

        // --- Crash diagnostics ---
        // Install process-global exception capture as the very first thing, so
        // even a failure during startup is recorded. Writes full stack traces +
        // environment context to C:\ProgramData\LithicBackup\logs.
        CrashLogger.Initialize("gui");

        // Best-effort: register Windows Error Reporting local dumps so native
        // crashes (access violations, corrupted-state faults, COM/interop
        // crashes) that the managed handlers below can't catch still leave a
        // .dmp under C:\ProgramData\LithicBackup\logs\dumps. Writing the keys
        // needs admin, so this typically no-ops for the unelevated GUI and is
        // instead performed by the LocalSystem service; it's attempted here too
        // in case the GUI is ever run elevated.
        NativeCrashDumps.TryEnableLocalDumps();

        // Page Up/Down/Home/End scroll the list under the mouse. Registered as
        // a class handler here rather than opted into per control, because
        // there are nineteen views and the next list added would be forgotten.
        // It defers to focused text editors and focused lists, so it only ever
        // fills in behaviour that was previously absent.
        Behaviors.ListPagingKeys.Install();

        DispatcherUnhandledException += (_, args) =>
        {
            CrashLogger.LogFatal(args.Exception, "Dispatcher.UnhandledException");
            try
            {
                MessageBox.Show(
                    "Lithic Backup hit an unexpected error and may be in an unstable state.\n\n" +
                    "A crash report has been written to:\n" +
                    CatalogLocation.LogsDirectory() + "\n\n" +
                    args.Exception.Message,
                    "Lithic Backup \u2014 Unexpected Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // Never let the error dialog throw.
            }
            // Leave args.Handled at its default (false): WPF's default policy
            // still applies, but the crash is now durably recorded.
        };

        try
        {
            await StartupCoreAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.LogFatal(ex, "OnStartup initialization failed");
            try
            {
                MessageBox.Show(
                    "Lithic Backup failed to start.\n\n" +
                    "A crash report has been written to:\n" +
                    CatalogLocation.LogsDirectory() + "\n\n" +
                    ex.Message,
                    "Lithic Backup \u2014 Startup Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { }
            Shutdown();
        }
    }

    /// <summary>
    /// Core startup logic (composition root + window creation), wrapped by
    /// <see cref="OnStartup"/> in crash diagnostics so an initialization failure
    /// is logged rather than silently terminating the process.
    /// </summary>
    private async Task StartupCoreAsync()
    {
        // --- Single-instance enforcement ---
        // Only one LithicBackup UI may run per user session.  Acquire a named
        // mutex; if it's already held, we're a second launch — signal the
        // running instance to surface its window, then exit immediately.
        // The names are unprefixed, so they live in the session-local
        // namespace (one instance per logged-in session, no cross-session
        // permission concerns).
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceName, out _ownsSingleInstance);
        _showInstanceEvent = new EventWaitHandle(
            false, EventResetMode.AutoReset, SingleInstanceName + ".ShowWindow");

        if (!_ownsSingleInstance)
        {
            // Another instance owns the mutex — hand it any export files this
            // launch was asked to open (it offers them when it wakes), then wake
            // it and bow out before any windows or services are created.
            OpenRequestQueue.Enqueue(OpenRequestQueue.FilesFromArguments(_startupArgs));
            _showInstanceEvent.Set();
            Shutdown();
            return;
        }

        // We're the primary instance.  Listen for future launches asking us
        // to bring the window forward, and to offer the files they handed over.
        // The callback marshals onto the UI dispatcher; ShowMainWindow tolerates
        // a not-yet-created window, and files queued before the main window
        // exists are picked up when startup finishes.
        _showInstanceWait = ThreadPool.RegisterWaitForSingleObject(
            _showInstanceEvent,
            (_, _) => Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                ShowMainWindow();
                OfferOpenedFiles();
            })),
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);

        // Listen for the upgrade installer's "please close" signal (see the
        // ShutdownSignalName field comment). Grant Authenticated Users the right to
        // signal + wait on the event so the installer's custom action — which runs
        // as the invoking user, at Medium integrity — can Set it even when this GUI
        // is running elevated (High). Without an explicit label the event is Medium
        // integrity, so a Medium signaller is not blocked by no-write-up. When set,
        // we perform the same graceful shutdown as a Restart Manager close, which
        // releases LithicBackup.exe so the upgrade can replace it.
        // The Global\ name additionally reaches a signaller in another session (a
        // system-context install). Not required, and not always creatable, so a
        // failure here is logged and shrugged off rather than treated as fatal.
        if (!TryRegisterShutdownSignal(
                GlobalShutdownSignalName,
                out _globalShutdownSignalEvent,
                out _globalShutdownSignalWait,
                out var globalError))
        {
            CrashLogger.Log(null,
                "Cross-session upgrade shutdown listener not registered (" + globalError +
                "). Harmless: the session-local listener below still covers an ordinary " +
                "interactive install, and Restart Manager remains the backstop.");
        }

        if (!TryRegisterShutdownSignal(
                ShutdownSignalName,
                out _shutdownSignalEvent,
                out _shutdownSignalWait,
                out var localError))
        {
            // A missing shutdown listener only degrades upgrade UX (the installer
            // falls back to its wait/RestartManager handling); it must never stop
            // the app from starting.
            CrashLogger.Log(null,
                "Failed to register installer shutdown signal listener: " + localError);
        }

        // Show splash screen immediately while services initialize.
        var splash = new SplashWindow();
        splash.Show();

        // Yield so the splash window renders before heavy initialization begins.
        await System.Windows.Threading.Dispatcher.Yield(
            System.Windows.Threading.DispatcherPriority.Background);

        // --- Composition root: wire up services ---

        // Shared, account-independent catalog path (ProgramData) so the GUI and
        // the Windows Service (LocalSystem) open the SAME database. See
        // CatalogLocation for the rationale.
        var catalogPath = CatalogLocation.Resolve();
        _catalog = new SqliteCatalogRepository(catalogPath);

        // Volume-identity + destination resolution: lets backup sets follow
        // their destination drive across Windows drive-letter reassignments.
        IVolumeResolver volumeResolver = new Win32VolumeResolver();
        IDestinationResolver destinationResolver = new DestinationResolver(volumeResolver);
        ISourceResolver sourceResolver = new SourceResolver(volumeResolver);

        // --test-mode: enable the testing features (simulated burner + the
        // non-functional directory stub mode). The features are not engaged just
        // by passing the flag — it reveals opt-in checkboxes in the UI. The
        // burner is wrapped so that, even in test mode, real hardware is used
        // until the user ticks "use simulated burner".
        var args = Environment.GetCommandLineArgs();
        bool testMode = args.Any(a => a.Equals("--test-mode", StringComparison.OrdinalIgnoreCase));
        IDiscBurner burner = testMode
            ? new SwitchableDiscBurner(new Imapi2DiscBurner(), new SimulatedDiscBurner())
            : new Imapi2DiscBurner();
        var scanner = new FileScanner(_catalog);
        var packer = new BinPacker();
        var zipHandler = new ZipHandler();
        var sessionStrategy = new DiscSessionStrategy(burner);

        // Block-level deduplication engine. Deduplicates directly against the
        // destination's content-addressed _blocks store (no catalog index).
        IDeduplicationEngine deduplicationEngine = new BlockDeduplicationEngine();

        // Filesystem monitor — shared between TrayService (background monitoring)
        // and BackupOrchestrator (live change detection during burns).
        var fileSystemMonitor = new FileSystemMonitorImpl();

        // A second monitor instance for the orchestrator's LiveBurnCoordinator,
        // since each IFileSystemMonitor tracks its own set of watched directories.
        var burnMonitor = new FileSystemMonitorImpl();

        var orchestrator = new BackupOrchestrator(
            _catalog, burner, scanner, packer,
            zipHandler, sessionStrategy,
            fileSystemMonitor: burnMonitor);

        // Restore service.
        var restoreService = new RestoreService(_catalog, destinationResolver);

        // Catalog-free (disaster-recovery) restore service — reconstructs files
        // from a backup destination tree alone, no catalog required.
        var catalogFreeRestoreService = new CatalogFreeRestoreService();

        // Tray/background monitoring service.
        _trayService = new TrayService(fileSystemMonitor, _catalog);

        // Version retention service (available for use in consolidation workflows).
        var retentionService = new VersionRetentionService(_catalog);

        // Shared file-hash cache — dedup analysis pre-computes hashes that
        // the backup service reuses to avoid redundant I/O.
        var fileHashCache = new FileHashCache();

        // Directory backup service.
        var directoryBackupService = new DirectoryBackupService(
            _catalog, scanner, retentionService, deduplicationEngine, fileHashCache);

        // --- Settings. This user's preferences are loaded for the view model; the
        // settings that govern backups are read where they are used. They are
        // carried over from this account's file if there is no machine file yet,
        // since that is where they were kept before. ---
        _settings = UserSettings.Load();
        MachineSettings.CarryOverIfMissing();
        if (File.Exists(MachineSettings.DefaultPath) && _settings.ForgetBackupSettings())
            _settings.Save();

        var mainViewModel = new MainViewModel(
            _catalog, burner, scanner, orchestrator, restoreService, catalogFreeRestoreService,
            directoryBackupService, _trayService,
            fileHashCache, destinationResolver, _settings, sourceResolver);
        var mainWindow = new MainWindow { DataContext = mainViewModel };

        // --- System tray icon ---
        SetupNotifyIcon(mainWindow);

        // Wire up tray service to show balloon tips when changes accumulate.
        _trayService.BackupSuggested += reason =>
        {
            if (_settings.SuppressBackupSuggestions)
                return;

            Current.Dispatcher.Invoke(() =>
            {
                _notifyIcon?.ShowBalloonTip(
                    5000,
                    "Lithic Backup \u2014 Backup Suggested",
                    reason + "\n\nClick to stop future reminders. You can re-enable them from the tray icon\u2019s right-click menu.",
                    WinForms.ToolTipIcon.Info);
            });
        };

        // Warn if a continuous set's destination drive is full. The Worker that
        // runs continuous backups is headless, so a full destination would
        // otherwise fail silently — new versions just never get written. This
        // GUI-side monitor polls destination free space and raises DestinationFull
        // the moment a continuous destination can no longer accept writes.
        _destinationSpaceMonitor = new DestinationSpaceMonitor(_catalog, destinationResolver);
        _destinationSpaceMonitor.DestinationFull += alert =>
        {
            // A tray balloon self-dismisses after a few seconds, so an
            // away-from-keyboard user would miss it. Use a modal dialog that stays
            // up until acknowledged. BeginInvoke (not Invoke) so the monitor's poll
            // thread isn't blocked while the dialog is open — that lets a second
            // drive filling up still be detected and reported. The monitor's own
            // per-drive hysteresis guarantees this fires only once per fill event
            // (re-arming only after the drive recovers), so the dialog won't
            // reappear unless space is freed and that drive fills again, or a
            // different continuous destination fills.
            var monitor = _destinationSpaceMonitor;
            Current.Dispatcher.BeginInvoke(() =>
            {
                // Re-check before interrupting: BeginInvoke can run much later
                // than the observation (busy dispatcher, another modal already
                // up), and a drive that has recovered in the gap must not be
                // announced as full — that turns a correct warning into one the
                // user can immediately disprove in Explorer. See
                // DestinationSpaceMonitor.IsStillFull.
                if (monitor is null || !monitor.IsStillFull(alert.Root))
                    return;

                MessageBox.Show(
                    alert.Message,
                    "Lithic Backup \u2014 Destination Drive Full",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            });
        };

        // Persistent per-row "destination full" status. The same sweep that
        // drives the continuous-set balloon also reports the live full/not-full
        // state of every set's destination; push it onto the home-screen rows so
        // a full destination is visible at a glance (and clears when space is
        // freed). Marshalled to the UI thread — the event fires on a pool thread.
        _destinationSpaceMonitor.StatusUpdated += statuses =>
            Current.Dispatcher.BeginInvoke(() =>
                mainViewModel.ApplyDestinationSpaceStatus(statuses));

        // What the background service is backing up, on the rows of its sets: its
        // backups are not this process's, so nothing else here knows of them.
        _ = BackgroundRunPipe.FollowAsync(
            runs => Dispatcher.BeginInvoke(() => mainViewModel.ApplyBackgroundRuns(runs)),
            _stopFollowingRuns.Token);

        // Swap splash for main window.
        // Explicitly set MainWindow so MinimizeToTray and other
        // callers of Application.MainWindow reference the real window
        // (WPF auto-assigns it to the first Window instantiated, which
        // was the splash).
        MainWindow = mainWindow;
        mainWindow.Show();
        splash.Close();

        // Closing the splash doesn't reliably transfer foreground activation to
        // the newly shown main window, so it can come up behind other windows.
        // Force it to the front with the same activation dance (Activate + brief
        // Topmost toggle) the tray "Open" path uses.
        ShowMainWindow();

        // Export files this launch was asked to open (a .lithic double-clicked
        // in Explorer), and any a second launch handed over while this one was
        // still starting: offer each as a backup set.
        _mainViewModel = mainViewModel;
        OfferOpenedFiles(OpenRequestQueue.FilesFromArguments(_startupArgs));

        // Start background monitoring if there are existing backup sets.
        _ = StartBackgroundMonitoringAsync();

        // Start watching destination drives for a full disk (fires an initial
        // sweep immediately, then on a short cadence). The sweep is cheap — a
        // local catalog read plus one free-space query per connected
        // destination — so a 30-second interval keeps the per-row "destination
        // full" status responsive without meaningful cost.
        _destinationSpaceMonitor.Start(TimeSpan.FromSeconds(30));

        // Quietly check GitHub for a newer release (opt-out via settings). Runs
        // in the background so it never delays showing the window; surfaces an
        // in-window banner only if a new, non-dismissed version is available.
        if (_settings.CheckForUpdates)
            _ = mainViewModel.CheckForUpdatesAsync(userInitiated: false);
    }

    /// <summary>
    /// Load the app's monolith icon (packed <c>Assets\LithicBackup.ico</c>) at
    /// the system small-icon size for the tray, falling back to the generic
    /// application icon if the resource can't be read.
    /// </summary>
    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/LithicBackup.ico");
            if (System.Windows.Application.GetResourceStream(uri)?.Stream is { } stream)
            {
                using (stream)
                    return new System.Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize);
            }
        }
        catch
        {
            // Fall through to the system default below.
        }
        return System.Drawing.SystemIcons.Application;
    }

    private void SetupNotifyIcon(Window mainWindow)
    {
        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "Lithic Backup \u2014 Incremental Backup",
            Visible = true,
        };

        var contextMenu = new WinForms.ContextMenuStrip();
        contextMenu.Items.Add("Open Lithic Backup", null, (_, _) => ShowMainWindow());

        var remindersItem = new WinForms.ToolStripMenuItem("Backup reminders")
        {
            Checked = !_settings.SuppressBackupSuggestions,
            CheckOnClick = true,
        };
        remindersItem.CheckedChanged += (_, _) =>
        {
            _settings.SuppressBackupSuggestions = !remindersItem.Checked;
            _settings.Save();
        };
        contextMenu.Items.Add(remindersItem);
        _remindersItem = remindersItem;

        contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        contextMenu.Items.Add("Exit", null, (_, _) => ExitApplication());
        _notifyIcon.ContextMenuStrip = contextMenu;

        // Double-click tray icon to restore the window.
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();

        // Clicking the balloon tip suppresses future reminders immediately.
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            _settings.SuppressBackupSuggestions = true;
            _settings.Save();
            remindersItem.Checked = false;
        };
    }

    /// <summary>
    /// Perform a real application shutdown (File &gt; Exit or tray Exit).
    /// Sets <see cref="IsExiting"/> so <see cref="MainWindow.OnClosing"/>
    /// allows the window to close instead of minimizing to tray.
    /// </summary>
    internal void ExitApplication()
    {
        // Open editors first, while their close can still be refused: one with
        // unsaved changes asks as it always does, and its Yes saves - or keeps the
        // editor open, when the save is refused or fails - as at any other time.
        // Once Shutdown has begun nothing can stay open, and an edit that could not
        // be saved would be lost. An editor still open after this keeps the app
        // running: Cancel, or Yes, whose save goes on after the prompt and calls
        // this again once it has closed the editor (ClosingEditorsForExit tells it
        // that an exit asked). One already closing - its own prompt open - throws
        // when closed again, and is waited for the same way.
        foreach (var editor in Windows.OfType<Views.BackupSetEditorWindow>().ToList())
        {
            ClosingEditorsForExit = true;
            try
            {
                editor.Close();
            }
            catch (InvalidOperationException)
            {
                return;
            }
            finally
            {
                ClosingEditorsForExit = false;
            }
            if (Windows.OfType<Views.BackupSetEditorWindow>().Contains(editor))
                return;
        }
        if (EndApplicationOverride is { } end)
        {
            end();
            return;
        }
        IsExiting = true;
        Shutdown();
    }

    /// <summary>
    /// What <see cref="ExitApplication"/> does instead of shutting down, once no
    /// editor stands in its way; null in the app. A test harness sets it, so that
    /// testing an exit does not end the harness.
    /// </summary>
    internal Action? EndApplicationOverride { get; set; }

    /// <summary>
    /// True while <see cref="ExitApplication"/> is closing an editor, so that a Yes
    /// at its "save before closing?" prompt carries the exit on after the save.
    /// </summary>
    internal bool ClosingEditorsForExit { get; private set; }

    /// <summary>
    /// A session-end request — Windows logging off/shutting down, OR an installer's
    /// Restart Manager asking us to close so it can replace our files (this is what
    /// the MSI upgrade sends). Treat it as a real exit: without this, the main
    /// window's OnClosing would cancel the close and minimize to tray, leaving the
    /// process alive and holding LithicBackup.exe locked — which is what makes an
    /// upgrade fail with "Setup was unable to automatically close the application."
    /// Flag the real shutdown so OnClosing lets the window close.
    ///
    /// Note: WPF only raises this for session messages delivered to its own hidden
    /// management window. The MSI's util:CloseApplication posts WM_QUERYENDSESSION/
    /// WM_ENDSESSION straight to the visible main window's HWND, which does NOT
    /// route through here — <see cref="MainWindow"/> hooks its WndProc and calls
    /// <see cref="ShutdownForRestartManager"/> to cover that path.
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsExiting = true;
        IsForcedShutdown = true;
        ArmForcedShutdownWatchdog();
        Shutdown();
        base.OnSessionEnding(e);
    }

    /// <summary>
    /// Approve a pending session-end/Restart-Manager close (WM_QUERYENDSESSION):
    /// flag the real exit so a subsequent close is allowed to proceed instead of
    /// minimizing to tray. Does not shut down yet — the session end could still be
    /// vetoed, in which case <see cref="AbortRestartManagerExit"/> undoes this.
    /// </summary>
    internal void MarkRestartManagerExit() => IsExiting = true;

    /// <summary>
    /// The session end was cancelled (WM_ENDSESSION with wParam = FALSE): keep the
    /// app running in the tray by clearing the pending-exit flag.
    /// </summary>
    internal void AbortRestartManagerExit() => IsExiting = false;

    /// <summary>
    /// Actually tear the process down in response to a Restart Manager / session
    /// end (WM_ENDSESSION with wParam = TRUE). Because <c>ShutdownMode</c> is
    /// <see cref="ShutdownMode.OnExplicitShutdown"/>, closing the window is not
    /// enough to end the process — we must call <see cref="Application.Shutdown()"/>
    /// so LithicBackup.exe is released and the installer can replace it.
    /// </summary>
    internal void ShutdownForRestartManager()
    {
        IsExiting = true;
        IsForcedShutdown = true;
        ArmForcedShutdownWatchdog();
        Shutdown();
    }

    /// <summary>
    /// Create one named "please close yourself" event and start listening on it.
    /// Returns false (with <paramref name="error"/> set) instead of throwing, because
    /// one of the two names is EXPECTED to fail on an unelevated run — see the
    /// comment on <see cref="GlobalShutdownSignalName"/>.
    /// </summary>
    /// <remarks>
    /// The DACL grants Authenticated Users <see cref="EventWaitHandleRights.Modify"/>
    /// so the installer can Set the event even though it runs at a different
    /// integrity level (and, for the Global\ name, in a different session). Without
    /// an explicit label the event is Medium integrity, so a Medium signaller is not
    /// blocked by no-write-up. The only capability this grants anyone is "ask the
    /// backup GUI to close", which is what the upgrade needs.
    /// </remarks>
    private bool TryRegisterShutdownSignal(
        string name,
        out EventWaitHandle? handle,
        out RegisteredWaitHandle? registration,
        out string error)
    {
        handle = null;
        registration = null;
        error = "";

        try
        {
            var security = new EventWaitHandleSecurity();
            security.AddAccessRule(new EventWaitHandleAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                AccessControlType.Allow));

            handle = EventWaitHandleAcl.Create(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: name,
                createdNew: out _,
                eventSecurity: security);

            registration = ThreadPool.RegisterWaitForSingleObject(
                handle,
                (_, _) =>
                {
                    // Runs on a thread-pool thread, so it fires even if the UI
                    // dispatcher is wedged. Arm the hard-exit watchdog FIRST, then
                    // request the graceful shutdown — the watchdog only fires if that
                    // graceful path hasn't ended the process within the grace window.
                    ArmForcedShutdownWatchdog();
                    Current?.Dispatcher.BeginInvoke(new Action(ShutdownForRestartManager));
                },
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: true);

            return true;
        }
        catch (Exception ex)
        {
            handle?.Dispose();
            handle = null;
            registration = null;
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Guarantee the process (and its lock on LithicBackup.exe) is released for an
    /// upgrade even if the graceful <see cref="Application.Shutdown()"/> is blocked
    /// by an open modal or a busy/wedged dispatcher. Starts a one-shot background
    /// thread that hard-exits after <see cref="ForcedShutdownGraceSeconds"/> if the
    /// process is still alive; a clean shutdown that completes first makes it moot
    /// (the process is already gone before the timer elapses). Idempotent — safe to
    /// call from every forced-shutdown entry point. See the field-level comment on
    /// <see cref="_forcedShutdownWatchdogArmed"/> for why this needs no elevation.
    /// </summary>
    private void ArmForcedShutdownWatchdog()
    {
        if (Interlocked.Exchange(ref _forcedShutdownWatchdogArmed, 1) != 0)
            return; // already armed by an earlier forced-shutdown entry point

        var watchdog = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(ForcedShutdownGraceSeconds));
            // If the graceful shutdown already ran, the process is gone and this
            // line never executes. Otherwise force the .exe free for the upgrade.
            CrashLogger.Log(null,
                "Forced-shutdown watchdog: graceful shutdown did not complete within " +
                ForcedShutdownGraceSeconds + "s (likely blocked by a modal); hard-exiting to release the executable for the upgrade.");
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "ForcedShutdownWatchdog",
        };
        watchdog.Start();
    }

    /// <summary>
    /// Open the application settings dialog (memory budget, reminders).
    /// Keeps the tray reminders checkbox in sync with any change made here.
    /// </summary>
    internal void OpenSettings(Window owner)
    {
        var dialog = new Views.SettingsDialog(_settings) { Owner = owner };
        if (dialog.ShowDialog() == true && _remindersItem is not null)
            _remindersItem.Checked = !_settings.SuppressBackupSuggestions;
    }

    /// <summary>
    /// Hide the main window to the system tray and show a notification.
    /// Called by the title bar's tray button.
    /// </summary>
    internal void MinimizeToTray()
    {
        MainWindow?.Hide();
        bool anyAutomated = _mainViewModel?.BackupSets.Any(r => r.Model.RunsAutomatically()) ?? true;
        _ = ShowTrayBalloonAsync(anyAutomated);
    }

    /// <summary>
    /// Show <see cref="TrayBalloonText"/> once the service's state is known.
    /// Asked off the UI thread: the answer comes from sc.exe, which can take a
    /// while, and the window is already hidden.
    /// </summary>
    private async Task ShowTrayBalloonAsync(bool anySetRunsAutomatically)
    {
        var state = await Task.Run(Services.WorkerServiceHelper.GetStatus);
        var (text, icon) = TrayBalloonText(state, anySetRunsAutomatically);
        _notifyIcon?.ShowBalloonTip(1500, "Lithic Backup", text, icon);
    }

    /// <summary>
    /// What to say on minimizing to the tray: whether automated backups go on.
    /// Only the Worker service runs them. What the app itself keeps doing in the
    /// tray is suggesting a backup when files change and warning when a
    /// destination fills up.
    /// </summary>
    /// <param name="state">The Worker service's state.</param>
    /// <param name="anySetRunsAutomatically">Whether any set is one the service
    /// backs up on its own (<see cref="Core.Models.BackupSet.RunsAutomatically"/>).</param>
    internal static (string Text, WinForms.ToolTipIcon Icon) TrayBalloonText(
        Services.ServiceState state, bool anySetRunsAutomatically) => state switch
    {
        Services.ServiceState.Running or Services.ServiceState.StartPending when anySetRunsAutomatically =>
            ("Minimized to tray. The background service keeps running your automated backups.",
             WinForms.ToolTipIcon.Info),
        Services.ServiceState.Running or Services.ServiceState.StartPending =>
            ("Minimized to tray. No backup set runs automatically: none has a schedule turned on, "
             + "or each waits for you to run a backup in the app first.",
             WinForms.ToolTipIcon.Info),
        Services.ServiceState.Stopped or Services.ServiceState.StopPending =>
            ("Minimized to tray. The background service is stopped, so no automated backups will run "
             + "until you start it (in the main window).",
             WinForms.ToolTipIcon.Warning),
        Services.ServiceState.NotInstalled =>
            ("Minimized to tray. The background service is not installed, so no automated backups will run "
             + "until you install it (in the main window).",
             WinForms.ToolTipIcon.Warning),
        _ => ("Minimized to tray.", WinForms.ToolTipIcon.Info),
    };

    private void ShowMainWindow()
    {
        var window = MainWindow;
        if (window is null) return;

        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();

        // Force the window to the foreground even when the activation request
        // comes from another process (a second launch).  Windows suppresses
        // SetForegroundWindow for non-foreground callers, so briefly toggling
        // Topmost reliably raises the window above the requesting process.
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    private async Task StartBackgroundMonitoringAsync()
    {
        if (_catalog is null || _trayService is null)
            return;

        try
        {
            var sets = await _catalog.GetAllBackupSetsAsync();
            if (sets.Count > 0)
            {
                var directories = sets
                    .SelectMany(s => s.SourceRoots)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(Directory.Exists)
                    .ToList();

                if (directories.Count > 0)
                {
                    _trayService.Start(directories, TimeSpan.FromMinutes(5));
                }
            }
        }
        catch
        {
            // Non-fatal — monitoring is optional.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _notifyIcon?.Dispose();
        _trayService?.Dispose();
        _destinationSpaceMonitor?.Dispose();
        _stopFollowingRuns.Cancel();
        _catalog?.Dispose();

        // Release the installer shutdown-signal listeners (both names).
        _shutdownSignalWait?.Unregister(null);
        _shutdownSignalEvent?.Dispose();
        _globalShutdownSignalWait?.Unregister(null);
        _globalShutdownSignalEvent?.Dispose();

        // Release single-instance primitives.
        _showInstanceWait?.Unregister(null);
        _showInstanceEvent?.Dispose();
        if (_ownsSingleInstance)
            _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();

        base.OnExit(e);
    }
}
