using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Malx_AI.Agent
{
    /// <summary>Where the agent is allowed to operate.</summary>
    public sealed record AgentScope(string RootPath, bool EntireComputer)
    {
        public static AgentScope WholeComputer() => new(string.Empty, true);
        public static AgentScope Folder(string root) => new(root ?? string.Empty, false);

        /// <summary>The directory commands start in.</summary>
        public string WorkingDirectory =>
            !EntireComputer && Directory.Exists(RootPath)
                ? RootPath
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        /// <summary>
        /// True when a path may be touched. A folder scope confines the agent to that tree; the
        /// whole-computer scope confines nothing, which is the point of choosing it.
        /// </summary>
        public bool Allows(string absolutePath)
        {
            if (EntireComputer)
                return true;
            if (string.IsNullOrWhiteSpace(RootPath) || string.IsNullOrWhiteSpace(absolutePath))
                return false;

            try
            {
                string root = Path.GetFullPath(RootPath).TrimEnd(Path.DirectorySeparatorChar);
                string target = Path.GetFullPath(absolutePath);
                return target.Equals(root, StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Files and folders the user pointed the agent at: attachments (Axiom's stored copy and
        /// the original file) and absolute paths written in their own message. They may sit
        /// outside the project folder or on another drive; the user chose them, so the agent may
        /// read them (a folder: anything inside it), never write them.
        /// </summary>
        public IReadOnlyCollection<string> ReadableAttachments { get; init; } = Array.Empty<string>();

        /// <summary>Axiom's own files the agent may read outside its folder (its task tracker).</summary>
        public IReadOnlyCollection<string> ReadableInternal { get; init; } = Array.Empty<string>();

        // C:\..., D:/..., "quoted paths with spaces" and 'single-quoted' ones.
        private static readonly Regex NamedPathRegex = new(
            @"""(?<p>[A-Za-z]:[\\/][^""\r\n]+)""|'(?<p>[A-Za-z]:[\\/][^'\r\n]+)'|(?<![A-Za-z0-9_])(?<p>[A-Za-z]:[\\/][^\s""'`<>|*?]*)",
            RegexOptions.Compiled);

        /// <summary>Existing files and folders the user named by absolute path in their message.</summary>
        public static IReadOnlyList<string> PathsNamedIn(string? message)
        {
            var found = new List<string>();
            if (string.IsNullOrWhiteSpace(message))
                return found;
            foreach (Match match in NamedPathRegex.Matches(message))
            {
                string candidate = match.Groups["p"].Value.Trim().TrimEnd('.', ',', ';', ':', ')', ']', '}', '!', '?');
                // An unquoted path with spaces is cut at the first space: try it as written up to each later space too.
                foreach (string attempt in Extend(candidate, message, match))
                {
                    try
                    {
                        string full = Path.GetFullPath(attempt);
                        if ((File.Exists(full) || Directory.Exists(full)) && !found.Contains(full, StringComparer.OrdinalIgnoreCase))
                        {
                            found.Add(full);
                            break;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            return found;
        }

        private static IEnumerable<string> Extend(string candidate, string message, Match match)
        {
            yield return candidate;
            if (match.Value.StartsWith('"') || match.Value.StartsWith('\''))
                yield break;
            int end = match.Index + match.Length;
            string rest = message[end..];
            int lineEnd = rest.IndexOfAny(new[] { '\r', '\n' });
            if (lineEnd >= 0)
                rest = rest[..lineEnd];
            string[] words = rest.Split(' ');
            string longer = candidate;
            for (int i = 1; i < Math.Min(words.Length, 8); i++)
            {
                longer += " " + words[i];
                yield return longer.TrimEnd('.', ',', ';', ':', ')', ']', '}', '!', '?');
            }
        }

        public bool AllowsRead(string absolutePath)
        {
            if (Allows(absolutePath))
                return true;
            if (string.IsNullOrWhiteSpace(absolutePath))
                return false;
            foreach (string own in ReadableInternal)
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(own), Path.GetFullPath(absolutePath), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }
            if (ReadableAttachments.Count == 0)
                return false;

            try
            {
                string target = Path.GetFullPath(absolutePath);
                foreach (string attachment in ReadableAttachments)
                {
                    if (string.IsNullOrWhiteSpace(attachment))
                        continue;
                    string allowed = Path.GetFullPath(attachment).TrimEnd(Path.DirectorySeparatorChar);
                    if (string.Equals(allowed, target.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (Directory.Exists(allowed)
                        && target.StartsWith(allowed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }

        public string Describe() => EntireComputer
            ? "the entire computer"
            : string.IsNullOrWhiteSpace(RootPath) ? "no folder yet" : RootPath;
    }

    /// <summary>Runs the agent's tools against the real machine.</summary>
    public sealed class AgentToolExecutor
    {
        private const int MaxOutputChars = 32000;
        // Tool observations are capped at 6000 characters. Report the actual stopping line
        // here rather than silently losing most of a 60K read when it reaches the model.
        private readonly int _maxReadChars;
        private readonly string _screenshotDirectory;
        private const int DefaultTimeoutSeconds = 120;

        private readonly AgentScope _scope;
        private readonly AgentFileBackup? _backup;
        private readonly AgentBackgroundTaskManager _backgroundTasks;
        private readonly BrowserControlService _browserControl;
        private readonly Func<AgentToolCall, CancellationToken, Task<AgentToolResult?>>? _workplaceToolAsync;
        private readonly Func<int, CancellationToken, Task<(byte[] PngBytes, int Width, int Height)>>? _screenCaptureAsync;
        private readonly Func<string, int, CancellationToken, Task<AgentScreenshot>>? _windowCaptureAsync;

        /// <summary>The project's memory store, or null where project memory is not offered.</summary>
        public AgentMemoryStore? Memory { get; set; }

        private AgentToolResult ProjectMemory(AgentToolCall call)
        {
            if (Memory == null)
                return AgentToolResult.Fail("Project memory is only available when Agent Access works in a project folder.");
            string action = call.Arg("action").Trim().ToLowerInvariant();
            string name = call.Arg("name");
            try
            {
                switch (action)
                {
                    case "save":
                    case "update":
                        return AgentToolResult.Ok(Memory.Save(name, call.Arg("description"), call.Arg("content")));
                    case "read":
                        return Memory.Read(name) is { } text
                            ? AgentToolResult.Ok(text)
                            : AgentToolResult.Fail($"No note named \"{name}\". Notes: " + string.Join(", ", Memory.Entries().Select(e => e.Slug)));
                    case "forget":
                    case "delete":
                        return Memory.Forget(name)
                            ? AgentToolResult.Ok($"Forgot \"{name}\".")
                            : AgentToolResult.Fail($"No note named \"{name}\".");
                    case "list":
                        string index = Memory.IndexForPrompt();
                        return AgentToolResult.Ok(index.Length == 0 ? "No notes yet." : index);
                    default:
                        return AgentToolResult.Fail("action must be save, read, forget or list.");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return AgentToolResult.Fail(ex.Message);
            }
        }

        public AgentToolExecutor(
            AgentScope scope,
            AgentFileBackup? backup = null,
            AgentBackgroundTaskManager? backgroundTasks = null,
            BrowserControlService? browserControl = null,
            Func<int, CancellationToken, Task<(byte[] PngBytes, int Width, int Height)>>? screenCaptureAsync = null,
            Func<string, int, CancellationToken, Task<AgentScreenshot>>? windowCaptureAsync = null,
            int readBudgetChars = 5000,
            string? screenshotDirectory = null,
            Func<AgentToolCall, CancellationToken, Task<AgentToolResult?>>? workplaceToolAsync = null)
        {
            _scope = scope ?? AgentScope.WholeComputer();
            _backup = backup;
            _backgroundTasks = backgroundTasks ?? new AgentBackgroundTaskManager();
            _browserControl = browserControl ?? new BrowserControlService();
            _workplaceToolAsync = workplaceToolAsync;
            _screenCaptureAsync = screenCaptureAsync;
            _windowCaptureAsync = windowCaptureAsync;
            _maxReadChars = Math.Clamp(readBudgetChars, 256, 5000);
            _screenshotDirectory = screenshotDirectory ?? Path.Combine(Path.GetTempPath(), "AxiomScreenshots");
        }

        public AgentBackgroundTaskManager BackgroundTasks => _backgroundTasks;

        /// <summary>
        /// The running session's mid-run message box. A wait (a Start-Sleep command, or waiting
        /// on a background task) ends early when the user writes, so the model can answer.
        /// </summary>
        /// <remarks>
        /// Owner logs 2026-11-26: the model polled a long job with 9-10 minute sleeps, and two
        /// "any updates?" messages sat unanswered until the user pressed Stop.
        /// </remarks>
        public AgentUserMessageInbox? MessageInbox { get; set; }

        /// <summary>Waits longer than this inside run_command are cut short and the model is told to use a background task.</summary>
        internal const int MaxForegroundSleepSeconds = 60;

        private static readonly System.Text.RegularExpressions.Regex WaitCommand = new(
            @"(?i)(\bStart-Sleep\b|(^|[;\s|(])sleep\s+-?\d|\btimeout(\.exe)?\s+/t\b|\bWait-Process\b|\bWait-Job\b|\bThread\]::Sleep)",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex SleepCommand = new(
            @"(?i)(\bStart-Sleep\b|(^|[;\s|(])sleep\s+-?\d|\btimeout(\.exe)?\s+/t\b|\bThread\]::Sleep)",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>True for a command that sleeps for a fixed time (capped at <see cref="MaxForegroundSleepSeconds"/>).</summary>
        internal static bool IsSleepCommand(string? command)
            => !string.IsNullOrWhiteSpace(command) && SleepCommand.IsMatch(command);

        /// <summary>True for a command whose point is to wait (sleep / timeout / Wait-Process).</summary>
        internal static bool IsWaitCommand(string? command)
            => !string.IsNullOrWhiteSpace(command) && WaitCommand.IsMatch(command);

        /// <summary>
        /// A token cancelled when the user posts a mid-run message (or already has one waiting),
        /// linked to <paramref name="token"/>. Dispose the returned registration.
        /// </summary>
        private (CancellationTokenSource Source, IDisposable Subscription) LinkToUserMessages(CancellationToken token)
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            AgentUserMessageInbox? inbox = MessageInbox;
            if (inbox == null)
                return (source, new Unsubscriber(null));
            void OnPosted()
            {
                try { source.Cancel(); } catch (ObjectDisposedException) { }
            }
            inbox.MessagePosted += OnPosted;
            if (inbox.HasPending)
                OnPosted();
            return (source, new Unsubscriber(() => inbox.MessagePosted -= OnPosted));
        }

        private sealed class Unsubscriber(Action? undo) : IDisposable
        {
            public void Dispose() => undo?.Invoke();
        }

        internal const string InterruptedWaitNote =
            "Stopped waiting early because the user sent you a message. Answer them first (what is done, what is still running, "
            + "what is next), then carry on. Background tasks keep running.";

        public BrowserControlService BrowserControl => _browserControl;

        /// <summary>Copies a file that already existed before its first change; says where, if it did.</summary>
        private string BackupNote(string path)
        {
            string? copy = _backup?.BeforeChange(path);
            return copy == null ? string.Empty : $" The previous version was saved to {copy}.";
        }

        public async Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken token)
        {
            // Also enforce at the execution boundary: direct callers and background commands
            // must not bypass the session guard, even after approval.
            if ((call.Tool.Equals(AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
                    || call.Tool.Equals(AgentToolNames.StartBackgroundTask, StringComparison.OrdinalIgnoreCase))
                && AgentSession.IsUiFocusAutomationCommand(call.Arg("command")))
                return AgentToolResult.Fail(AgentSession.DesktopIsolationMessage);
            try
            {
                if (_workplaceToolAsync != null && call.Tool.ToLowerInvariant() is AgentToolNames.BrowserControl or AgentToolNames.UseSkill or AgentToolNames.TakeScreenshot or AgentToolNames.AskUser)
                {
                    AgentToolResult? result = await _workplaceToolAsync(call, token);
                    if (result != null)
                        return result;
                }
                return call.Tool.ToLowerInvariant() switch
                {
                    AgentToolNames.RecallContext => AgentToolResult.Ok(ConversationEvidence.Current?.Read(call.Arg("query"),
                        int.TryParse(call.Arg("offset"), out int offset) ? offset : 0, _maxReadChars - 128) ?? "No active conversation evidence archive."),
                    AgentToolNames.Memory => ProjectMemory(call),
                    AgentToolNames.RunCommand => await RunCommandAsync(call, token),
                    AgentToolNames.ReadFile => await ReadFileAsync(call, token),
                    AgentToolNames.WriteFile => WriteFile(call),
                    AgentToolNames.AppendFile => AppendFile(call),
                    AgentToolNames.EditFile => EditFile(call),
                    AgentToolNames.ListDirectory => ListDirectory(call),
                    AgentToolNames.FindFiles => FindFiles(call),
                    AgentToolNames.SearchText => SearchText(call),
                    AgentToolNames.StartBackgroundTask => await StartBackgroundTaskAsync(call, token),
                    AgentToolNames.CheckBackgroundTask => await CheckBackgroundTaskAsync(call, token),
                    AgentToolNames.StopBackgroundTask => StopBackgroundTask(call),
                    AgentToolNames.BrowserControl => await RunBrowserControlAsync(call, token),
                    AgentToolNames.UseSkill => AgentToolResult.Fail("No attached Skills are available in this session."),
                    AgentToolNames.TakeScreenshot => await TakeScreenshotAsync(call, token),
                    AgentToolNames.Finish => AgentToolResult.Ok("done"),
                    AgentToolNames.RunToolSteps => await RunToolStepsAsync(call, token),
                    AgentToolNames.AskUser => AgentToolResult.Ok("Questions are not available here. Make the most sensible choice, say which you chose, and carry on."),
                    _ => AgentToolResult.Fail($"Unknown tool '{call.Tool}'.")
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return AgentToolResult.Fail(ex.Message);
            }
        }

        /// <summary>
        /// run_tool_steps: several read-only calls in one request (ToolProgram). Each step runs
        /// through this executor's own checks, so scope rules apply exactly as for a single call.
        /// </summary>
        private async Task<AgentToolResult> RunToolStepsAsync(AgentToolCall call, CancellationToken token)
        {
            string stepsJson = call.Arguments.TryGetValue("steps", out string? raw) ? raw : string.Empty;
            List<string> allowed = AgentToolNames.Batchable.OrderBy(n => n, StringComparer.Ordinal).ToList();
            if (!ToolProgram.TryParse(stepsJson, allowed, out List<ToolProgram.Step> steps, out string error))
                return AgentToolResult.Fail(error.StartsWith("ERROR: ", StringComparison.Ordinal) ? error[7..] : error);

            var (text, _, _) = await ToolProgram.RunAsync(steps, async step =>
            {
                var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (var document = System.Text.Json.JsonDocument.Parse(step.ArgumentsJson))
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        arguments[property.Name] = property.Value.ValueKind == System.Text.Json.JsonValueKind.String
                            ? property.Value.GetString() ?? string.Empty
                            : property.Value.ToString();
                    }
                }

                AgentToolResult result = await ExecuteAsync(new AgentToolCall(step.Tool, arguments), token);
                return new ToolProgram.StepResult(result.Succeeded, result.Succeeded ? result.Output : "ERROR: " + result.Error);
            }, maxCharsPerStep: _maxReadChars);

            // A failed step is reported inside the text, with what ran before it, so the model keeps
            // that progress (errors as values): a failed result would show only the error.
            return AgentToolResult.Ok(text);
        }

        private async Task<AgentToolResult> RunCommandAsync(AgentToolCall call, CancellationToken token)
        {
            string command = call.Arg("command");
            if (string.IsNullOrWhiteSpace(command))
                return AgentToolResult.Fail("No command supplied.");

            command = NormalizeCommand(command);

            if (CommandScopeViolation(command) is { } scopeViolation)
                return AgentToolResult.Fail(scopeViolation);

            string requestedCwd = call.Arg("cwd");
            if (!string.IsNullOrWhiteSpace(requestedCwd) && !TryResolve(requestedCwd, out _, out string cwdError))
                return AgentToolResult.Fail(cwdError);

            string workingDirectory = ResolveWorkingDirectory(requestedCwd);

            if (ParseBool(call.Arg("background")))
                return await StartBackgroundTaskCoreAsync(command, workingDirectory, call.Arg("wake_seconds"), call.Arg("title"), waitForWake: false, token);

            int timeoutSeconds = int.TryParse(call.Arg("timeout_seconds"), out int parsed) && parsed > 0
                ? Math.Min(parsed, 600)
                : DefaultTimeoutSeconds;

            // A command that only waits is cut to MaxForegroundSleepSeconds and ends as soon as
            // the user writes: while it runs, the model cannot hear them.
            bool isWait = IsWaitCommand(command);
            bool isSleep = isWait && IsSleepCommand(command);
            if (isSleep)
                timeoutSeconds = Math.Min(timeoutSeconds, MaxForegroundSleepSeconds);
            (CancellationTokenSource waitSource, IDisposable waitSubscription) = isWait
                ? LinkToUserMessages(token)
                : (CancellationTokenSource.CreateLinkedTokenSource(token), new Unsubscriber(null));
            using CancellationTokenSource commandToken = waitSource;
            using IDisposable waitSubscriptionScope = waitSubscription;

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                // -NoProfile keeps a user's profile script from changing what the agent sees, and
                // -NonInteractive turns a prompt into an error instead of a hang nobody can answer.
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + EncodeForPowerShell(command),
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            PrepareShellEnvironment(startInfo);

            using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stdoutClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            process.Exited += (_, _) => exited.TrySetResult();
            process.OutputDataReceived += (_, e) => CollectOutput(e.Data, stdout, stdoutClosed);
            process.ErrorDataReceived += (_, e) => CollectOutput(e.Data, stderr, stderrClosed);

            var stopwatch = Stopwatch.StartNew();
            if (!process.Start())
                return AgentToolResult.Fail("The command could not be started.");

            AgentProcessOwnership.Claim(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            bool outputStillOpen = false;
            try
            {
                // WaitForExitAsync also waits for redirected output to close. A child launched
                // by PowerShell can retain those handles after PowerShell itself exits.
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), commandToken.Token);
                try
                {
                    await Task.WhenAll(stdoutClosed.Task, stderrClosed.Task).WaitAsync(TimeSpan.FromSeconds(1), commandToken.Token);
                }
                catch (TimeoutException)
                {
                    outputStillOpen = true;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // Only a wait command listens for user messages: one arrived.
                TryKill(process);
                stopwatch.Stop();
                string partialOutput = SnapshotOutput(stdout);
                RecordCommandOutput(partialOutput, SnapshotOutput(stderr));
                return AgentToolResult.Ok(
                    $"[Wait interrupted after {stopwatch.ElapsedMilliseconds / 1000}s] {InterruptedWaitNote}"
                    + (string.IsNullOrWhiteSpace(partialOutput) ? string.Empty : "\nOutput so far:\n" + partialOutput));
            }
            catch (TimeoutException) when (isSleep)
            {
                TryKill(process);
                stopwatch.Stop();
                string partialOutput = SnapshotOutput(stdout);
                RecordCommandOutput(partialOutput, SnapshotOutput(stderr));
                return AgentToolResult.Ok(
                    $"[Stopped after {timeoutSeconds}s] run_command waits are limited to {MaxForegroundSleepSeconds}s, because the user cannot "
                    + "reach you while a command runs. To wait for a long job, start it with start_background_task and use "
                    + "check_background_task with wake_seconds (a message from the user ends that wait early). "
                    + "Tell the user what you are waiting for and roughly how long it will take."
                    + (string.IsNullOrWhiteSpace(partialOutput) ? string.Empty : "\nOutput so far:\n" + partialOutput));
            }
            catch (TimeoutException)
            {
                TryKill(process);
                stopwatch.Stop();
                string partialOutput = SnapshotOutput(stdout);
                string partialError = SnapshotOutput(stderr);
                RecordCommandOutput(partialOutput, partialError);
                return AgentToolResult.Fail(
                    $"The command timed out after {timeoutSeconds}s ({stopwatch.ElapsedMilliseconds}ms) and was stopped.\n"
                    + Combine(partialOutput, CleanPowerShellErrorStream(partialError)));
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                RecordCommandOutput(SnapshotOutput(stdout), SnapshotOutput(stderr));
                throw;
            }

            stopwatch.Stop();
            long elapsedMs = stopwatch.ElapsedMilliseconds;

            string capturedOutput = SnapshotOutput(stdout);
            string rawError = SnapshotOutput(stderr);
            RecordCommandOutput(capturedOutput, rawError);
            string capturedError = CleanPowerShellErrorStream(rawError);
            string combined = Combine(capturedOutput, capturedError);
            if (outputStillOpen)
            {
                combined += "\n[An output stream remained open after the shell exited. "
                    + "Any later output from child processes is not included.]";
            }
            string exitPrefix = $"[Exit code: {process.ExitCode} | Duration: {elapsedMs}ms]";

            if (process.ExitCode == 0)
            {
                string body = string.IsNullOrWhiteSpace(combined)
                    ? "(Command completed successfully with no standard output)"
                    : combined;
                return AgentToolResult.Ok($"{exitPrefix}\n{body}");
            }
            else if (IsDirectoryAlreadyExistsScenario(command, capturedOutput, capturedError))
            {
                string body = $"Directory already exists and is ready for use.\n{combined}".Trim();
                return AgentToolResult.Ok($"[Exit code: 0 (Directory already exists) | Duration: {elapsedMs}ms]\n{body}");
            }
            else
            {
                string body = string.IsNullOrWhiteSpace(combined)
                    ? "(Command failed with no output)"
                    : combined;
                return AgentToolResult.Fail($"{exitPrefix}\n{body}{ShellMismatchHint(command)}{InlineScriptHint(command)}");
            }
        }

        private async Task<AgentToolResult> StartBackgroundTaskAsync(AgentToolCall call, CancellationToken token)
        {
            string command = call.Arg("command");
            if (string.IsNullOrWhiteSpace(command))
                return AgentToolResult.Fail("No command supplied for start_background_task.");

            command = NormalizeCommand(command);

            if (CommandScopeViolation(command) is { } scopeViolation)
                return AgentToolResult.Fail(scopeViolation);

            string requestedCwd = call.Arg("cwd");
            if (!string.IsNullOrWhiteSpace(requestedCwd) && !TryResolve(requestedCwd, out _, out string cwdError))
                return AgentToolResult.Fail(cwdError);

            string workingDirectory = ResolveWorkingDirectory(requestedCwd);
            bool waitForWake = ParseBool(call.Arg("wait"));
            return await StartBackgroundTaskCoreAsync(command, workingDirectory, call.Arg("wake_seconds"), call.Arg("title"), waitForWake, token);
        }

        private async Task<AgentToolResult> StartBackgroundTaskCoreAsync(
            string command,
            string workingDirectory,
            string wakeSecondsArg,
            string title,
            bool waitForWake,
            CancellationToken token)
        {
            int? parsedWake = int.TryParse(wakeSecondsArg, out int w) && w > 0 ? w : null;
            int wakeSeconds = AgentBackgroundTaskManager.ClampWakeSeconds(parsedWake);

            AgentBackgroundTaskSnapshot snap = _backgroundTasks.StartBackgroundTask(command, workingDirectory, wakeSeconds, title);
            if (waitForWake)
            {
                return await WaitOnTaskAsync(snap.Id, snap.WakeAfterSeconds, token).ConfigureAwait(false);
            }

            return AgentToolResult.Ok(
                $"Started background task '{snap.Id}' ({snap.Title}) with wake timer {snap.WakeAfterSeconds}s.\n"
                + $"Continue with other work (you will be notified when it completes or after {snap.WakeAfterSeconds}s), "
                + $"or call check_background_task(task_id='{snap.Id}', wake_seconds={snap.WakeAfterSeconds}) to pause and wait.");
        }

        /// <summary>Waits on a background task; a message from the user ends the wait early.</summary>
        private async Task<AgentToolResult> WaitOnTaskAsync(string taskId, int waitSeconds, CancellationToken token)
        {
            (CancellationTokenSource source, IDisposable subscription) = LinkToUserMessages(token);
            using (source)
            using (subscription)
            {
                try
                {
                    (AgentBackgroundTaskSnapshot? snap, _, string report) =
                        await _backgroundTasks.WaitForTaskOrWakeTimerAsync(taskId, waitSeconds, source.Token).ConfigureAwait(false);
                    return snap != null ? AgentToolResult.Ok(report) : AgentToolResult.Fail(report);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    AgentBackgroundTaskSnapshot? current = _backgroundTasks.GetTask(taskId);
                    string status = current == null
                        ? string.Empty
                        : "\n" + AgentBackgroundTaskManager.FormatTaskReport(current, wokeByTimer: false);
                    return AgentToolResult.Ok($"[Wait interrupted] {InterruptedWaitNote}{status}");
                }
            }
        }

        private async Task<AgentToolResult> CheckBackgroundTaskAsync(AgentToolCall call, CancellationToken token)
        {
            string taskId = call.Arg("task_id");
            if (string.IsNullOrWhiteSpace(taskId))
            {
                IReadOnlyList<AgentBackgroundTaskSnapshot> tasks = _backgroundTasks.ListTasks();
                if (tasks.Count == 0)
                    return AgentToolResult.Ok("No background tasks have been started in this session.");

                var sb = new StringBuilder();
                foreach (AgentBackgroundTaskSnapshot t in tasks)
                {
                    string state = t.WasStoppedByUser
                        ? "stopped"
                        : t.IsRunning ? "running" : $"finished (exit {t.ExitCode?.ToString() ?? "0"})";
                    sb.AppendLine($"- {t.Id}: {t.Title} [{state}, {Math.Max(0, (int)Math.Round(t.Elapsed.TotalSeconds))}s]");
                    if (!string.IsNullOrWhiteSpace(t.OutputTail))
                    {
                        string tail = t.OutputTail.Length <= 400 ? t.OutputTail : t.OutputTail[^400..];
                        sb.AppendLine("  Output: " + tail.Replace('\r', ' ').Replace('\n', ' '));
                    }
                }
                return AgentToolResult.Ok(sb.ToString().TrimEnd());
            }

            if (int.TryParse(call.Arg("wake_seconds"), out int waitSec) && waitSec > 0)
            {
                return await WaitOnTaskAsync(taskId, waitSec, token).ConfigureAwait(false);
            }

            AgentBackgroundTaskSnapshot? existing = _backgroundTasks.GetTask(taskId);
            if (existing == null)
                return AgentToolResult.Fail($"No background task found with id '{taskId}'.");

            return AgentToolResult.Ok(AgentBackgroundTaskManager.FormatTaskReport(existing, wokeByTimer: false));
        }

        private AgentToolResult StopBackgroundTask(AgentToolCall call)
        {
            string taskId = call.Arg("task_id");
            if (string.IsNullOrWhiteSpace(taskId))
                return AgentToolResult.Fail("No task_id supplied for stop_background_task.");

            (bool stopped, string message) = _backgroundTasks.StopTask(taskId);
            return stopped || message.Contains("already finished", StringComparison.OrdinalIgnoreCase)
                ? AgentToolResult.Ok(message)
                : AgentToolResult.Fail(message);
        }

        private async Task<AgentToolResult> RunBrowserControlAsync(AgentToolCall call, CancellationToken token)
        {
            string action = call.Arg("action", "detect");
            string urlOrQuery = call.Arg("url");
            string destination = call.Arg("destination");
            return await _browserControl.ExecuteAsync(
                action,
                urlOrQuery,
                string.IsNullOrWhiteSpace(destination) ? null : destination,
                _scope.WorkingDirectory,
                path => _scope.Allows(path),
                token).ConfigureAwait(false);
        }

        private async Task<AgentToolResult> TakeScreenshotAsync(AgentToolCall call, CancellationToken token)
        {
            string requestedUrl = call.Arg("url");
            if (string.IsNullOrWhiteSpace(requestedUrl) && _screenCaptureAsync == null && _windowCaptureAsync == null)
                return AgentToolResult.Fail("Screenshot capture is not available in this session.");

            int delayMs = int.TryParse(call.Arg("delay_ms"), out int parsedDelay)
                ? Math.Clamp(parsedDelay, 0, 5000)
                : 600;
            if (delayMs > 0)
                await Task.Delay(delayMs, token).ConfigureAwait(false);

            string requestedSavePath = call.Arg("save_path");
            string outputPath;
            if (!string.IsNullOrWhiteSpace(requestedSavePath))
            {
                if (!TryResolve(requestedSavePath, out outputPath, out string resolveError))
                    return AgentToolResult.Fail(resolveError);
            }
            else
            {
                string folder = _screenshotDirectory;
                Directory.CreateDirectory(folder);
                outputPath = Path.Combine(folder, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
            }

            // Which window the picture shows is said in words, every time. A model that cannot
            // tell whether it is looking at its own app or at something else in front of it has
            // no way to trust the image, and the logged run answered that doubt by refocusing the
            // browser with WScript.Shell and screenshotting again, forty times.
            string requestedWindow = call.Arg("window");
            string subject = "the screen";
            string windowList = string.Empty;
            byte[] pngBytes;
            int width;
            int height;
            if (!string.IsNullOrWhiteSpace(requestedUrl))
            {
                AgentScreenshot shot = await AgentPageCapture.CaptureAsync(requestedUrl, _scope, token).ConfigureAwait(false);
                (pngBytes, width, height, subject) = (shot.PngBytes, shot.Width, shot.Height, shot.Description);
            }
            else if (_windowCaptureAsync != null)
            {
                AgentScreenshot shot = await _windowCaptureAsync(requestedWindow, 1280, token).ConfigureAwait(false);
                windowList = AgentScreenshot.DescribeOpenWindows(shot.OpenWindows);
                if (shot.PngBytes == null || shot.PngBytes.Length == 0)
                {
                    return AgentToolResult.Fail(!string.IsNullOrWhiteSpace(shot.Description)
                        ? shot.Description + " " + windowList
                        : string.IsNullOrWhiteSpace(requestedWindow)
                        ? "Screenshot capture returned an empty image."
                        : $"No open window matches '{requestedWindow}'. {windowList} "
                          + "Call take_screenshot with window set to part of one of those titles.");
                }

                (pngBytes, width, height, subject) = (shot.PngBytes, shot.Width, shot.Height, shot.Description);
            }
            else
            {
                (pngBytes, width, height) = await _screenCaptureAsync!(1280, token).ConfigureAwait(false);
                if (pngBytes == null || pngBytes.Length == 0)
                    return AgentToolResult.Fail("Screenshot capture returned an empty image.");
            }

            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(outputPath, pngBytes, token).ConfigureAwait(false);

            // The saved file stays a PNG; what the model receives can be re-encoded smaller.
            string dataUrl = "data:image/png;base64," + Convert.ToBase64String(pngBytes);
            if (ModelImageEncoder != null)
            {
                try
                {
                    (byte[] bytes, string mime) = ModelImageEncoder(pngBytes);
                    if (bytes.Length > 0 && bytes.Length < pngBytes.Length)
                        dataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                }
                catch (Exception) { }
            }
            return AgentToolResult.Ok(
                $"Captured screenshot of {subject} ({width}x{height}) saved to {outputPath}. Inspect the attached image closely to verify visual layout, rendering, and state."
                + (windowList.Length == 0
                    ? string.Empty
                    : $" {windowList} If this is not the app you meant to check, call take_screenshot ONCE more with window set to part of its title. Never use AppActivate, SendKeys or WScript.Shell to bring a window forward: the window argument captures it wherever it is."),
                dataUrl, outputPath);
        }

        private static bool ParseBool(string value)
        {
            string normalized = (value ?? string.Empty).Trim();
            return normalized.Equals("true", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("1", StringComparison.Ordinal)
                || normalized.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Turns a binary document (PDF, Word, PowerPoint, Excel...) into plain text so
        /// read_file can show it. Without it those files read as unreadable bytes.
        /// </summary>
        public Func<string, CancellationToken, Task<string?>>? DocumentTextReader { get; set; }

        /// <summary>
        /// Re-encodes a screenshot for the model (JPEG in the app): a 1280-wide PNG of a desktop is
        /// often several times larger, and every byte is uploaded and decoded by the model's server
        /// on each step. Kept only when smaller.
        /// </summary>
        public Func<byte[], (byte[] Bytes, string Mime)>? ModelImageEncoder { get; set; }

        internal static bool IsBinaryDocument(string path) =>
            Path.GetExtension(path ?? string.Empty).ToLowerInvariant() is ".pdf" or ".docx" or ".pptx" or ".xlsx" or ".odt" or ".epub";

        private async Task<AgentToolResult> ReadFileAsync(AgentToolCall call, CancellationToken token)
        {
            string requested = call.Arg("path");
            bool archivedImage = ConversationEvidence.Current?.OwnsImage(requested) == true;
            string path = archivedImage ? requested : "";
            string error = "";
            if (!archivedImage && !TryResolve(requested, out path, out error, forRead: true))
                return AgentToolResult.Fail(error);
            if (!File.Exists(path))
                return AgentToolResult.Fail($"No such file: {path}");

            if (IsBinaryDocument(path))
            {
                if (DocumentTextReader == null)
                    return AgentToolResult.Fail($"'{Path.GetFileName(path)}' is a binary document and no text reader is available in this session.");

                string? text;
                try
                {
                    text = await DocumentTextReader(path, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return AgentToolResult.Fail($"Could not read the text of '{Path.GetFileName(path)}': {ex.Message}");
                }

                if (string.IsNullOrWhiteSpace(text))
                    return AgentToolResult.Fail($"'{Path.GetFileName(path)}' has no extractable text (it may be scanned images).");

                return AgentToolResult.Ok(SliceLines(text.Replace("\r\n", "\n").Split('\n'), call, "(empty document)"));
            }

            return ReadTextOrImage(call, path);
        }

        private AgentToolResult ReadTextOrImage(AgentToolCall call, string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string? imageMime = ext switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".gif" => "image/gif",
                _ => null
            };
            if (imageMime != null)
            {
                var info = new FileInfo(path);
                if (info.Length > 10 * 1024 * 1024)
                    return AgentToolResult.Fail($"Image file '{path}' is too large ({info.Length:N0} bytes; limit 10 MB).");

                byte[] bytes = File.ReadAllBytes(path);
                string dataUrl = $"data:{imageMime};base64,{Convert.ToBase64String(bytes)}";
                return AgentToolResult.Ok($"Loaded image '{path}' ({bytes.Length:N0} bytes) for visual inspection.", dataUrl);
            }

            return AgentToolResult.Ok(SliceLines(File.ReadAllLines(path), call, "(empty file)"));
        }

        private string SliceLines(string[] lines, AgentToolCall call, string emptyText)
        {
            int start = int.TryParse(call.Arg("start_line"), out int s) && s > 0 ? s : 1;
            int count = int.TryParse(call.Arg("line_count"), out int c) && c > 0 ? c : lines.Length;

            IEnumerable<string> slice = lines.Skip(start - 1).Take(count);
            var builder = new StringBuilder();
            int number = start;
            foreach (string line in slice)
            {
                if (builder.Length > 0 && builder.Length + line.Length + 16 > _maxReadChars)
                {
                    builder.AppendLine($"[Read stopped before line {number}; {lines.Length} total lines. Use search_text on this file to locate the relevant function, or start_line={number} to continue.]");
                    break;
                }
                builder.Append(number++).Append('\t').AppendLine(line);
                if (builder.Length > _maxReadChars)
                {
                    builder.Length = _maxReadChars;
                    builder.AppendLine($"\n[Line {number - 1} is longer than the output budget and was truncated. Use search_text to locate specific text.]");
                    break;
                }
            }

            return builder.Length == 0 ? emptyText : builder.ToString();
        }

        private AgentToolResult WriteFile(AgentToolCall call)
        {
            if (!TryResolve(call.Arg("path"), out string path, out string error))
                return AgentToolResult.Fail(error);

            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string content = call.Arg("content");
            string backupNote = BackupNote(path);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            var fileInfo = new FileInfo(path);
            int lineCount = CountLines(content);
            return AgentToolResult.Ok($"Successfully wrote {fileInfo.Length:N0} bytes ({lineCount} lines) to {path}. Verified on disk.{backupNote}{AgentSyntaxCheck.Note(path, content)}");
        }

        /// <summary>
        /// Adds text to the end of a file (creating it if needed). Lets a model write a large
        /// file in parts: one oversized write_file call is cut off at the model's output limit
        /// and arrives as broken JSON, which previously stalled the whole run.
        /// </summary>
        private AgentToolResult AppendFile(AgentToolCall call)
        {
            if (!TryResolve(call.Arg("path"), out string path, out string error))
                return AgentToolResult.Fail(error);

            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string content = call.Arg("content");
            string backupNote = BackupNote(path);
            File.AppendAllText(path, content, new UTF8Encoding(false));
            var fileInfo = new FileInfo(path);
            string full = File.ReadAllText(path);
            int lineCount = CountLines(full);
            return AgentToolResult.Ok($"Appended {content.Length:N0} characters. {path} is now {fileInfo.Length:N0} bytes ({lineCount} lines).{backupNote}{AgentSyntaxCheck.Note(path, full)}");
        }

        private AgentToolResult EditFile(AgentToolCall call)
        {
            if (!TryResolve(call.Arg("path"), out string path, out string error))
                return AgentToolResult.Fail(error);
            if (!File.Exists(path))
                return AgentToolResult.Fail($"No such file: {path}");

            string oldString = call.Arg("old_string");
            string newString = call.Arg("new_string");
            if (string.IsNullOrEmpty(oldString))
                return AgentToolResult.Fail("old_string was empty. Use write_file to replace a whole file.");

            string original = File.ReadAllText(path);
            AgentEditMatcher.Result match = AgentEditMatcher.Find(original, oldString, newString);
            if (!match.Found)
                return AgentToolResult.Fail(match.Error ?? "old_string was not found in the file. Read the file and copy the exact text.");

            string replaced = original[..match.Start] + match.Replacement + original[(match.Start + match.Length)..];
            string matchNote = match.Tier is "exact" or "line endings" ? "" : $" Matched {match.Tier}; check the result.";
            string backupNote = BackupNote(path);
            File.WriteAllText(path, replaced, new UTF8Encoding(false));
            var fileInfo = new FileInfo(path);
            int lineCount = CountLines(replaced);
            return AgentToolResult.Ok($"Successfully edited {path} ({fileInfo.Length:N0} bytes, {lineCount} lines). Verified on disk.{matchNote}{backupNote}{AgentSyntaxCheck.Note(path, replaced)}");
        }

        private AgentToolResult ListDirectory(AgentToolCall call)
        {
            if (!TryResolve(call.Arg("path", "."), out string path, out string error, forRead: true))
                return AgentToolResult.Fail(error);
            if (!Directory.Exists(path))
                return AgentToolResult.Fail($"No such directory: {path}");

            var builder = new StringBuilder();
            foreach (string directory in Directory.EnumerateDirectories(path).Take(400))
                builder.Append("dir   ").AppendLine(Path.GetFileName(directory));
            foreach (string file in Directory.EnumerateFiles(path).Take(400))
            {
                var info = new FileInfo(file);
                builder.Append("file  ").Append(info.Name).Append("  ").Append(info.Length).AppendLine(" bytes");
            }

            return AgentToolResult.Ok(builder.Length == 0 ? "(empty directory)" : builder.ToString());
        }

        private AgentToolResult FindFiles(AgentToolCall call)
        {
            string pattern = call.Arg("pattern", "*");
            if (!TryResolve(call.Arg("path", "."), out string root, out string error, forRead: true))
                return AgentToolResult.Fail(error);
            if (!Directory.Exists(root))
                return AgentToolResult.Fail($"No such directory: {root}");

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 12
            };

            List<string> matches = Directory
                .EnumerateFiles(root, pattern, options)
                .Where(file => !IsNoiseDirectory(file))
                .Take(300)
                .ToList();

            return AgentToolResult.Ok(matches.Count == 0
                ? "(no matching files)"
                : string.Join('\n', matches));
        }

        private AgentToolResult SearchText(AgentToolCall call)
        {
            string pattern = call.Arg("pattern");
            if (string.IsNullOrWhiteSpace(pattern))
                return AgentToolResult.Fail("No search pattern supplied.");
            if (!TryResolve(call.Arg("path", "."), out string root, out string error, forRead: true))
                return AgentToolResult.Fail(error);
            bool singleFile = File.Exists(root);
            if (!singleFile && !Directory.Exists(root))
                return AgentToolResult.Fail($"No such file or directory: {root}");

            string glob = call.Arg("file_pattern", "*");
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 12
            };

            var builder = new StringBuilder();
            int hits = 0;
            foreach (string file in singleFile ? new[] { root } : Directory.EnumerateFiles(root, glob, options))
            {
                if (hits >= 100 || IsNoiseDirectory(file) || !LooksTextual(file))
                    continue;

                int lineNumber = 0;
                foreach (string line in File.ReadLines(file))
                {
                    lineNumber++;
                    if (line.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        builder.Append(file).Append(':').Append(lineNumber).Append(": ")
                               .AppendLine(line.Trim().Length > 200 ? line.Trim()[..200] : line.Trim());
                        if (++hits >= 100)
                            break;
                    }
                }
            }

            return AgentToolResult.Ok(builder.Length == 0 ? "(no matches)" : builder.ToString());
        }

        private string ResolveWorkingDirectory(string requested)
        {
            if (!string.IsNullOrWhiteSpace(requested) && TryResolve(requested, out string resolved, out _) && Directory.Exists(resolved))
                return resolved;
            return _scope.WorkingDirectory;
        }

        /// <summary>
        /// Why a command may not run in a folder scope, or null. Files the user attached or named
        /// may be read by a command (a script that parses an attached spreadsheet), never written.
        /// </summary>
        private string? CommandScopeViolation(string command)
        {
            if (_scope.EntireComputer || string.IsNullOrWhiteSpace(_scope.RootPath))
                return null;
            if (!CommandSafetyReviewer.ReferencesPathOutsideScope(command, _scope.RootPath, out string? offendingPath, _scope.AllowsRead))
                return null;
            return offendingPath != null && _scope.AllowsRead(offendingPath)
                ? $"'{offendingPath}' was given to you to read, not change. Read it with read_file, and write results inside '{_scope.RootPath}'."
                : $"Strict project scope violation: command references '{offendingPath}', which is outside '{_scope.RootPath}'.";
        }

        private bool TryResolve(string requested, out string absolute, out string error, bool forRead = false)
        {
            absolute = string.Empty;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(requested))
            {
                error = "No path supplied.";
                return false;
            }

            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(requested.Trim().Trim('"'));
                absolute = Path.IsPathRooted(expanded)
                    ? Path.GetFullPath(expanded)
                    : Path.GetFullPath(Path.Combine(_scope.WorkingDirectory, expanded));
            }
            catch (Exception ex)
            {
                error = $"'{requested}' is not a usable path: {ex.Message}";
                return false;
            }

            if (forRead ? !_scope.AllowsRead(absolute) : !_scope.Allows(absolute))
            {
                error = $"'{absolute}' is outside the folder this agent is scoped to ({_scope.Describe()}).";
                return false;
            }

            return true;
        }

        private static bool IsNoiseDirectory(string path)
        {
            string lowered = path.ToLowerInvariant();
            return lowered.Contains(@"\node_modules\", StringComparison.Ordinal)
                || lowered.Contains(@"\.git\", StringComparison.Ordinal)
                || lowered.Contains(@"\bin\", StringComparison.Ordinal)
                || lowered.Contains(@"\obj\", StringComparison.Ordinal);
        }

        private static bool LooksTextual(string path)
        {
            try
            {
                return new FileInfo(path).Length <= 2_000_000;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Counts lines in text the same way a terminal counts them.</summary>
        internal static int CountLines(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            int newlines = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                    newlines++;
            }
            // A trailing newline (\n or \r\n) ends the last line rather than starting a new one.
            return text[^1] == '\n' ? newlines : newlines + 1;
        }

        private static void CollectOutput(string? line, StringBuilder output, TaskCompletionSource closed)
        {
            if (line == null)
            {
                closed.TrySetResult();
                return;
            }

            lock (output)
                output.AppendLine(line);
        }

        private static string SnapshotOutput(StringBuilder output)
        {
            lock (output)
                return output.ToString();
        }

        private static void RecordCommandOutput(string stdout, string stderr)
        {
            ConversationEvidence.Current?.Record("Full command stdout", stdout);
            ConversationEvidence.Current?.Record("Full command stderr", stderr);
        }

        private static string Combine(string stdout, string stderr)
        {
            var builder = new StringBuilder();
            builder.Append(stdout);
            if (stderr.Length > 0)
                builder.AppendLine().Append("[stderr]").AppendLine().Append(stderr);
            string text = builder.ToString().TrimEnd();
            return AgentOutputClip.HeadTail(text, MaxOutputChars);
        }

        private static readonly Regex UnixShellSyntaxRegex = new(
            @"(?:^|[\s;|])(?:ls|rm|cp|mv|mkdir)\s+-[a-zA-Z]{1,4}\b|/dev/null|(?:^|\s)/mnt/[a-z]\b|&&|\|\||(?:^|[\s;])(?:export\s+\w+=|touch\s|which\s|sudo\s|chmod\s|grep\s|cat\s+<<|head\s+-n|tail\s+-n)",
            RegexOptions.Compiled);

        /// <summary>
        /// A pointer back to PowerShell when a failed command was written for bash. Models trained
        /// mostly on Linux transcripts open with "ls -la /mnt/F 2>/dev/null", fail, and then
        /// guess again; one line naming the real shell settles it on the next step.
        /// </summary>
        internal static string ShellMismatchHint(string command) =>
            UnixShellSyntaxRegex.IsMatch(command ?? string.Empty)
                ? "\n[Hint: commands run in Windows PowerShell 5.1, not bash. Use PowerShell forms: Get-ChildItem -Force 'F:\\', Test-Path, New-Item, Select-String, ';' between commands (not '&&'), '2>$null' (not '2>/dev/null'), and Windows paths such as F:\\folder (not /mnt/f).]"
                : string.Empty;

        /// <summary>
        /// A pointer to a script file when an inline "python -c" / "node -e" command failed. The
        /// owner's logs (2026-11-23) show a run spending 40 steps on python -c one-liners whose
        /// nested quotes PowerShell mangled, and never writing the deliverable.
        /// </summary>
        internal static string InlineScriptHint(string command) =>
            InlineScriptRegex.IsMatch(command ?? string.Empty)
                ? "\n[Hint: inline scripts (python -c / node -e) break easily on PowerShell quoting. Write the script to a file with write_file (for example check.py) and run that file instead; the user can then reuse it.]"
                : string.Empty;

        private static readonly Regex InlineScriptRegex = new(@"(?i)\b(?:python3?|py|node)(?:\.exe)?\s+(?:-\S+\s+)*-(?:c|e)\s", RegexOptions.Compiled);

        /// <summary>
        /// Hands the command to PowerShell byte-for-byte as -EncodedCommand (UTF-16LE Base64).
        /// </summary>
        /// <remarks>
        /// The old form wrapped it as -Command "..." with inner quotes escaped as `" - but Windows
        /// splits the process command line before PowerShell sees it, and a backtick is not an
        /// escape there. Any command containing a double quote (every quoted path) arrived
        /// mangled: Start-Process "C:\site\index.html" became Start-Process `C:\... and failed with
        /// "cannot find the file specified", which sent agents into rewrite-and-retry loops.
        /// Progress output is silenced so PowerShell does not emit CLIXML progress records.
        /// </remarks>
        internal static string EncodeForPowerShell(string command) =>
            Convert.ToBase64String(Encoding.Unicode.GetBytes(
                "$ProgressPreference = 'SilentlyContinue'\n" + (command ?? string.Empty) + "\n" + ExitCodeTrailer));

        /// <summary>
        /// Runs after the command and settles the exit code. Windows PowerShell 5.1 turns any
        /// stderr line of a native program under 2>&amp;1 into a NativeCommandError and exits 1,
        /// even when the program returned 0 (git, pip and ssh write progress to stderr). Only
        /// that case becomes success; any other error still fails, and a native program's own
        /// exit code is passed through.
        /// </summary>
        private const string ExitCodeTrailer =
            "if ($?) { exit 0 }\n"
            + "$axOther = @($Error | Where-Object { \"$($_.FullyQualifiedErrorId)\" -notlike 'NativeCommandError*' })\n"
            + "if ($Error.Count -gt 0 -and $axOther.Count -eq 0 -and $global:LASTEXITCODE -eq 0) { exit 0 }\n"
            + "if ($global:LASTEXITCODE) { exit $global:LASTEXITCODE }\n"
            + "exit 1";

        /// <summary>wsl.exe writes UTF-16 unless asked otherwise, which reads as letters split by nulls.</summary>
        internal static void PrepareShellEnvironment(ProcessStartInfo startInfo) =>
            startInfo.Environment["WSL_UTF8"] = "1";

        private static readonly Regex ClixmlStringRegex = new(@"<S S=""(?:Error|Warning)"">(?<text>.*?)</S>", RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>
        /// PowerShell started with -EncodedCommand may write its error stream as CLIXML
        /// ("#&lt; CLIXML" plus XML). Turns that back into the plain text a model can read.
        /// </summary>
        internal static string CleanPowerShellErrorStream(string stderr)
        {
            if (string.IsNullOrEmpty(stderr) || !stderr.Contains("#< CLIXML", StringComparison.Ordinal))
                return stderr ?? string.Empty;

            var builder = new StringBuilder();
            foreach (Match match in ClixmlStringRegex.Matches(stderr))
            {
                string text = System.Net.WebUtility.HtmlDecode(match.Groups["text"].Value)
                    .Replace("_x000D__x000A_", "\n", StringComparison.Ordinal)
                    .Replace("_x000A_", "\n", StringComparison.Ordinal);
                builder.Append(text);
            }

            return builder.ToString().Trim();
        }

        /// <summary>
        /// Strips redundant outer powershell / powershell.exe / cmd /c invocations that models sometimes generate,
        /// avoiding nested quote escaping and backtick mangling.
        /// </summary>
        internal static string NormalizeCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return string.Empty;

            string trimmed = command.Trim();

            // Match outer shell wrappers like:
            // powershell -Command "..."
            // powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "..."
            // powershell -c "..."
            // cmd /c "..."
            var match = Regex.Match(
                trimmed,
                @"^(?:powershell(?:\.exe)?(?:\s+-(?:NoProfile|NonInteractive|ExecutionPolicy\s+\w+))*\s+-(?:Command|c)\s+|cmd(?:\.exe)?\s+/c\s+)(.*)$",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (match.Success)
            {
                string remainder = match.Groups[1].Value.Trim();
                if ((remainder.StartsWith("\"") && remainder.EndsWith("\"")) || (remainder.StartsWith("'") && remainder.EndsWith("'")))
                {
                    if (remainder.Length >= 2)
                        remainder = remainder.Substring(1, remainder.Length - 2).Trim();
                }
                trimmed = remainder;
            }

            return trimmed;
        }

        internal static bool IsDirectoryAlreadyExistsScenario(string command, string stdout, string stderr)
        {
            string cmd = command.ToLowerInvariant();
            if (cmd.Contains("new-item") || cmd.Contains("mkdir") || cmd.Contains("md "))
            {
                string err = (stderr + " " + stdout).ToLowerInvariant();
                if (err.Contains("already exists") || err.Contains("directoryexist") || err.Contains("resourceexists"))
                {
                    return true;
                }
            }
            return false;
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // The process already exited, or we lost the race with it. Nothing to recover.
            }
        }
    }
}
