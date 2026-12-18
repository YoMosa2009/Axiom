using System.Configuration;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace Malx_AI
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private static int _criticalShutdownDone;

        private static readonly bool IsUpdateHelperProcess = UpdateApplyService.IsUpdaterInvocation(
            Environment.GetCommandLineArgs());

        // Set only on the relaunch TryRestartInstalledCopy triggers automatically after a failed
        // update -- see the constant's own doc comment in UpdateApplyService for why the blocking
        // "already running" dialog must not run for this one relaunch attempt.
        private static readonly bool IsSilentRestart = Environment.GetCommandLineArgs()
            .Any(arg => string.Equals(arg, UpdateApplyService.SilentRestartArgument, StringComparison.OrdinalIgnoreCase));

        public App()
        {
            // The staged updater runs this executable only as a lightweight file-swap helper.
            // Do not initialize CUDA, Python, OAuth, notifications, or app services in that mode.
            if (IsUpdateHelperProcess)
                return;

            try
            {
                // GPU contention note: WPF renders its UI through Direct3D and WebView2 (Chromium)
                // through its own GPU process, both of which can compete with the llama.cpp CUDA
                // decode on a single, VRAM-saturated card. We DELIBERATELY do NOT force all of WPF
                // to software rendering here: that made the whole UI (Settings panel fade, shadows,
                // every animation) render on the CPU and lag badly on every machine, while NOT
                // reliably preventing the crash. Instead, GPU-inference stability is guaranteed by
                // the crash-ledger safety net (NativeCrashLedger): a model that ever dies under CUDA
                // is automatically loaded on CPU — where there is zero GPU contention — until the
                // user explicitly retries GPU. That keeps the UI smooth and GPU-accelerated for
                // everyone whose hardware can sustain it, and makes the app self-heal everywhere
                // else. WebView2 panes still render static HTML and gain nothing from the GPU, so
                // they stay pinned to software rendering (cheap, no animation cost) as a lightweight
                // way to leave more of the GPU to inference.
                Environment.SetEnvironmentVariable(
                    "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
                    "--disable-gpu --disable-gpu-compositing");

                // Configure native LLamaSharp backend FIRST — before any LLama types are loaded.
                // This must happen before MainWindow, HardwareProfiler, or any ModelParams usage.
                NativeBackendInit.Configure();

                // OAuth app credentials (client id/secret) are machine-shared across Debug/Release
                // profiles so Connectors work the same in VS and published builds.
                try { Mcp.McpOAuthConfig.EnsureSharedCredentialsHydrated(); }
                catch (Exception oauthEx) { Debug.WriteLine($"OAuth hydrate: {oauthEx.Message}"); }

                // Initialize portable embedded Python runtime in background for sandbox tools.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var py = new PythonExecutionService();
                        await py.InitializeAsync();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Python runtime initialization error: {ex.Message}");
                        await BackendLogService.LogErrorAsync("App.PythonInit", ex);
                    }
                });

                AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
                DispatcherUnhandledException += App_DispatcherUnhandledException;

                // The app fires many deliberate fire-and-forget tasks (logging, persistence,
                // usage refresh). A faulted one must be observed and recorded, never allowed
                // to vanish silently or (on older runtimes/policies) escalate.
                TaskScheduler.UnobservedTaskException += (_, args) =>
                {
                    args.SetObserved();
                    _ = BackendLogService.LogErrorAsync("App.UnobservedTaskException", args.Exception);
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"App initialization error: {ex}");
            }
        }

        // A second Axiom instance shares the same SQLite database and JSON session files as the
        // first; whichever saves last silently clobbers the other's chats and workplace state.
        // A named mutex makes the app single-instance, with a clear message instead of quiet
        // state corruption.
        private static Mutex? _singleInstanceMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            if (IsUpdateHelperProcess)
            {
                base.OnStartup(e);
                UpdateApplyResult result = UpdateApplyService.ApplyUpdateAndRestart(e.Args);
                if (!result.Succeeded)
                {
                    MessageBox.Show(
                        "Axiom could not finish the update. The previous installation was preserved or restored.\n\n" +
                        result.ErrorMessage +
                        $"\n\nDetails were written to:\n{Path.Combine(AppDataPaths.Logs, "update.log")}",
                        "Axiom update failed",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }

                Shutdown(result.Succeeded ? 0 : 1);
                return;
            }

            try
            {
                _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\Axiom_SingleInstance", out bool isFirstInstance);
                if (!isFirstInstance)
                {
                    if (IsSilentRestart)
                    {
                        // TryRestartInstalledCopy relaunches unconditionally after a failed
                        // update, with no way to know in advance whether the previous instance
                        // actually finished closing. Showing this dialog here needs a user to see
                        // and dismiss it for the process to ever exit -- if that never happens
                        // (buried behind another window, no one at the keyboard right then), this
                        // relaunch itself becomes exactly the kind of orphaned instance an update
                        // then has to fight through. A real Axiom is already running either way,
                        // so silently step aside instead.
                        Debug.WriteLine("Silent post-update restart found Axiom already running; exiting quietly.");
                    }
                    else
                    {
                        MessageBox.Show(
                            "Axiom is already running.\n\nUse the existing window — running two copies at once would overwrite each other's chats and settings.",
                            "Axiom",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }

                    Shutdown();
                    return;
                }
            }
            catch (Exception ex)
            {
                // A mutex problem must never block startup — worst case we run without the guard.
                Debug.WriteLine($"Single-instance guard error: {ex.Message}");
            }

            AppFonts.Apply(Resources);
            WindowsToastNotificationService.Initialize();
            // Optional per-model sampling overrides (see ModelSettingsRegistry); absent by default.
            OpenRouterChatService.ModelSettingsUserFilePath = Path.Combine(AppDataPaths.Root, "model_settings.json");
            CloudToolReliability.UseStoragePath(Path.Combine(AppDataPaths.Root, "cloud_tool_reliability.json"));
            if (!IsUpdateHelperProcess)
                DiagnosticsService.Start("start");
            base.OnStartup(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (IsUpdateHelperProcess)
            {
                base.OnExit(e);
                return;
            }

            PerformCriticalShutdown();
            base.OnExit(e);
        }

        /// <summary>
        /// Work that must complete before this process dies, however it dies. Idempotent.
        /// </summary>
        /// <remarks>
        /// OnExit was measured entering and never returning, so nothing important may depend on it
        /// alone: MainWindow calls this as the window closes, and the exit watchdog is then free to
        /// terminate a stuck process without skipping anything that mattered.
        ///
        /// WindowsToastNotificationService.Shutdown() is deliberately absent. Its
        /// AppNotificationManager.Unregister() is a WinApp SDK COM call with no value at process
        /// exit — Windows reclaims the registration when the process ends — and it is one of the
        /// candidates for blocking shutdown in the first place.
        /// </remarks>
        internal static void PerformCriticalShutdown()
        {
            if (IsUpdateHelperProcess || Interlocked.Exchange(ref _criticalShutdownDone, 1) != 0)
                return;

            // A native llama.cpp abort fail-fasts the process and never gets here. So clear any
            // in-flight decode marker now: a turn the user interrupted by simply closing the app
            // while it was still generating must NOT be misread as a GPU crash on the next launch
            // (that false strike would pin the model to CPU even though the GPU is healthy —
            // see NativeDecodeForensics.MarkCleanShutdown).
            try { NativeDecodeForensics.MarkCleanShutdown(); } catch { }

            // Unsent diagnostics are saved to disk, not sent: no network wait at exit.
            try { DiagnosticsService.SaveOnExit(); } catch { }

            // The embedded CPython interpreter's threads genuinely can outlive the UI, so it is
            // told to stop. It bounds its own wait internally.
            try { PythonExecutionService.ShutdownRuntime(); } catch { }

            try
            {
                _singleInstanceMutex?.ReleaseMutex();
                _singleInstanceMutex?.Dispose();
            }
            catch
            {
                // Never fail shutdown over mutex cleanup.
            }
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            if (this.MainWindow is Malx_AI.MainWindow mainWindow)
                mainWindow.PrepareForSystemShutdown();
            base.OnSessionEnding(e);
        }

        private static string BuildUserFacingErrorText(Exception ex, bool critical)
        {
            // End users get a readable summary and the log location; the full stack trace goes
            // to backend-errors.log, not the dialog.
            string headline = critical
                ? "Axiom hit a critical error and may need to restart."
                : "Axiom hit an unexpected error. The app will keep running.";
            return headline
                + $"\n\nDetails: {ex.Message}"
                + $"\n\nA full technical report was saved to:\n{AppDataPaths.Logs}\\backend-errors.log"
                + "\n\nIf this keeps happening, please attach that file to a GitHub issue.";
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            Debug.WriteLine($"Unhandled dispatcher exception: {e.Exception}");
            DiagnosticsService.RecordCrash("App.DispatcherUnhandledException", e.Exception);
            _ = BackendLogService.LogErrorAsync("App.DispatcherUnhandledException", e.Exception);
            AxiomDialog.Show(BuildUserFacingErrorText(e.Exception, critical: false), "Axiom — Error", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        }

        private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            Exception ex = (Exception)e.ExceptionObject;
            Debug.WriteLine($"Unhandled domain exception: {ex}");
            DiagnosticsService.RecordCrash("App.CurrentDomainUnhandledException", ex);
            _ = BackendLogService.LogErrorAsync("App.CurrentDomainUnhandledException", ex);
            MessageBox.Show(BuildUserFacingErrorText(ex, critical: true), "Axiom — Critical Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

    }
}
