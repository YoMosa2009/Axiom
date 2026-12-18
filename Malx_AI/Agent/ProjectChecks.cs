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
    /// <summary>How a project's build or type-check output is read.</summary>
    public enum ProjectCheckKind
    {
        DotNet,
        TypeScript,
        Cargo,
        Go,
        Ruff
    }

    /// <summary>The check Axiom found for a project: what to run, where, and for which edited files.</summary>
    public sealed record ProjectCheckCommand(
        string Label,
        ProjectCheckKind Kind,
        string FileName,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory,
        IReadOnlyList<string> Extensions)
    {
        public string Display => Label;

        /// <summary>Only worth running when the agent changed a file this check reads.</summary>
        public bool Covers(IEnumerable<string> changedFiles) =>
            changedFiles.Any(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
    }

    public sealed record ProjectCheckError(string File, int Line, string Message);

    public enum ProjectCheckOutcome
    {
        Passed,
        Failed,
        Unavailable,
        TimedOut
    }

    public sealed record ProjectCheckResult(ProjectCheckCommand Command, ProjectCheckOutcome Outcome, IReadOnlyList<ProjectCheckError> Errors, TimeSpan Took, string? Note = null)
    {
        /// <summary>The same errors twice in a row mean the fixes are not working: stop sending the run back.</summary>
        public string Fingerprint => string.Join("\n", Errors.Select(e => $"{Path.GetFileName(e.File)}|{e.Message}").OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>
    /// Runs the project's own build or type check after the agent edits, and gives the errors
    /// back to it (Aider's lint loop, OpenCode's and Roo's "new problems" in the edit result).
    /// No harness the research found detects the command itself; Axiom reads the usual marker
    /// files: a solution or project for dotnet build, a typecheck script or tsconfig for tsc,
    /// Cargo.toml, go.mod, and a ruff configuration. Errors only, capped, files the agent changed
    /// first; at most a few rounds per run, ending early when the errors stop changing.
    /// </summary>
    public static class ProjectChecks
    {
        public const int MaxErrorsPerFile = 20;
        public const int MaxFiles = 5;
        public const int MaxMessageChars = 4000;
        public const int MaxRoundsPerRun = 3;
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(180);

        /// <summary>The check for <paramref name="folder"/>, or null when Axiom knows none for it.</summary>
        public static ProjectCheckCommand? Detect(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return null;

            string[] files;
            try { files = Directory.GetFiles(folder); }
            catch { return null; }
            string? Find(params string[] patterns) => files
                .Where(f => patterns.Any(p => Path.GetFileName(f).EndsWith(p, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();

            string? solution = Find(".slnx", ".sln");
            string[] projects = files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)).ToArray();
            string? target = solution ?? (projects.Length == 1 ? projects[0] : null);
            if (target != null)
            {
                return new ProjectCheckCommand($"dotnet build {Path.GetFileName(target)}", ProjectCheckKind.DotNet, "dotnet",
                    ["build", target, "-nologo", "-v:q", "-clp:NoSummary;ErrorsOnly", "-p:TreatWarningsAsErrors=false"],
                    folder, [".cs", ".fs", ".vb", ".csproj", ".fsproj", ".vbproj", ".props", ".targets", ".xaml", ".razor", ".cshtml"]);
            }

            string packageJson = Path.Combine(folder, "package.json");
            if (File.Exists(packageJson))
            {
                string text = SafeRead(packageJson);
                string[] webExtensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".svelte"];
                foreach (string script in new[] { "typecheck", "type-check", "check-types", "tsc" })
                {
                    if (Regex.IsMatch(text, "\"" + Regex.Escape(script) + "\"\\s*:"))
                        return new ProjectCheckCommand($"npm run {script}", ProjectCheckKind.TypeScript, "cmd.exe",
                            ["/d", "/c", "npm", "run", script, "--silent"], folder, webExtensions);
                }
                if (File.Exists(Path.Combine(folder, "tsconfig.json")))
                {
                    return new ProjectCheckCommand("tsc --noEmit", ProjectCheckKind.TypeScript, "cmd.exe",
                        ["/d", "/c", "npx", "--no-install", "tsc", "--noEmit", "--pretty", "false"], folder, webExtensions);
                }
            }

            if (File.Exists(Path.Combine(folder, "Cargo.toml")))
                return new ProjectCheckCommand("cargo check", ProjectCheckKind.Cargo, "cargo",
                    ["check", "--message-format", "short", "--quiet"], folder, [".rs", ".toml"]);

            if (File.Exists(Path.Combine(folder, "go.mod")))
                return new ProjectCheckCommand("go build ./...", ProjectCheckKind.Go, "go", ["build", "./..."], folder, [".go", ".mod"]);

            bool ruff = File.Exists(Path.Combine(folder, "ruff.toml")) || File.Exists(Path.Combine(folder, ".ruff.toml"))
                || (File.Exists(Path.Combine(folder, "pyproject.toml")) && SafeRead(Path.Combine(folder, "pyproject.toml")).Contains("[tool.ruff", StringComparison.Ordinal));
            if (ruff)
                return new ProjectCheckCommand("ruff check", ProjectCheckKind.Ruff, "ruff",
                    ["check", "--output-format", "concise", "--quiet", "."], folder, [".py", ".pyi", ".toml"]);

            return null;
        }

        private static string SafeRead(string path)
        {
            try { return File.ReadAllText(path); }
            catch { return string.Empty; }
        }

        private static readonly Regex ParenStyle = new(
            @"^\s*(?<file>(?:[A-Za-z]:)?[^:(\r\n]+?)\((?<line>\d+)(?:,\d+)?(?:,\d+,\d+)?\)\s*:\s*(?:\w+\s+)?error\s+(?<code>[A-Z]+\d+)\s*:\s*(?<msg>.+?)(?:\s+\[[^\]]+\])?\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly Regex ColonStyle = new(
            @"^\s*(?<file>(?:[A-Za-z]:)?[^:\r\n]+?):(?<line>\d+):(?:\d+:)?\s*(?<msg>.+?)\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

        /// <summary>The errors in a check's output (warnings are left out, as OpenCode does).</summary>
        public static IReadOnlyList<ProjectCheckError> ParseErrors(ProjectCheckKind kind, string output, string workingDirectory)
        {
            var errors = new List<ProjectCheckError>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string file, string line, string message)
            {
                string full = file.Trim();
                try
                {
                    if (!Path.IsPathRooted(full))
                        full = Path.GetFullPath(Path.Combine(workingDirectory, full));
                }
                catch { }
                int.TryParse(line, out int number);
                string msg = message.Trim();
                // MSBuild prints each error once per project that sees it.
                if (seen.Add($"{full}|{number}|{msg}"))
                    errors.Add(new ProjectCheckError(full, number, msg));
            }

            switch (kind)
            {
                case ProjectCheckKind.DotNet:
                case ProjectCheckKind.TypeScript:
                    foreach (Match m in ParenStyle.Matches(output))
                        Add(m.Groups["file"].Value, m.Groups["line"].Value, $"{m.Groups["code"].Value}: {m.Groups["msg"].Value}");
                    break;
                case ProjectCheckKind.Cargo:
                    foreach (Match m in ColonStyle.Matches(output))
                    {
                        string msg = m.Groups["msg"].Value;
                        if (msg.StartsWith("error", StringComparison.Ordinal))
                            Add(m.Groups["file"].Value, m.Groups["line"].Value, msg);
                    }
                    break;
                case ProjectCheckKind.Go:
                case ProjectCheckKind.Ruff:
                    foreach (Match m in ColonStyle.Matches(output))
                    {
                        string file = m.Groups["file"].Value;
                        if (file.StartsWith('#') || file.Contains(' '))
                            continue;
                        Add(file, m.Groups["line"].Value, m.Groups["msg"].Value);
                    }
                    break;
            }
            return errors;
        }

        /// <summary>
        /// What the model reads: errors in the files it changed first, capped per file and in
        /// total, then a count of the rest, which may predate its work.
        /// </summary>
        public static string FormatForModel(ProjectCheckResult result, IReadOnlyCollection<string> changedFiles, int round)
        {
            var mine = new HashSet<string>(changedFiles.Select(Full), StringComparer.OrdinalIgnoreCase);
            var groups = result.Errors.GroupBy(e => e.File, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => mine.Contains(Full(g.Key)))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var text = new StringBuilder();
            text.AppendLine($"Not finished yet - `{result.Command.Display}` reports {result.Errors.Count} error{(result.Errors.Count == 1 ? "" : "s")} (check {round} of {MaxRoundsPerRun}):");
            int shownFiles = 0;
            foreach (var group in groups)
            {
                if (shownFiles == MaxFiles || text.Length > MaxMessageChars)
                    break;
                shownFiles++;
                bool changed = mine.Contains(Full(group.Key));
                text.AppendLine($"{group.Key}{(changed ? " (you changed this file)" : "")}:");
                foreach (ProjectCheckError error in group.Take(MaxErrorsPerFile))
                    text.AppendLine($"  line {error.Line}: {error.Message}");
                if (group.Count() > MaxErrorsPerFile)
                    text.AppendLine($"  and {group.Count() - MaxErrorsPerFile} more in this file");
            }
            int hidden = groups.Skip(shownFiles).Sum(g => g.Count());
            if (hidden > 0)
                text.AppendLine($"and {hidden} more error{(hidden == 1 ? "" : "s")} in other files.");
            text.Append("Fix the errors your changes caused, then finish. If an error was already there before your work and is unrelated, leave it and say so in your summary.");
            string message = text.ToString();
            return message.Length <= MaxMessageChars + 600 ? message : message[..(MaxMessageChars + 600)] + "\n…";
        }

        /// <summary>The one line the run card shows.</summary>
        public static string Describe(ProjectCheckResult result) => result.Outcome switch
        {
            ProjectCheckOutcome.Passed => $"Build check passed: {result.Command.Display} ({Seconds(result.Took)})",
            ProjectCheckOutcome.Failed => $"Build check found {result.Errors.Count} error{(result.Errors.Count == 1 ? "" : "s")}: {result.Command.Display}. Fixing them",
            ProjectCheckOutcome.TimedOut => $"Build check took too long and was stopped: {result.Command.Display}",
            _ => $"Build check could not run: {result.Command.Display}{(string.IsNullOrWhiteSpace(result.Note) ? "" : $" ({result.Note})")}"
        };

        private static string Seconds(TimeSpan span) => span.TotalSeconds < 10 ? $"{span.TotalSeconds:0.0}s" : $"{span.TotalSeconds:0}s";

        private static string Full(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        /// <summary>Runs the check with a time limit. Never throws for a failing build; that is a result.</summary>
        public static async Task<ProjectCheckResult> RunAsync(ProjectCheckCommand command, TimeSpan timeout, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            var start = new ProcessStartInfo(command.FileName)
            {
                WorkingDirectory = command.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in command.Arguments)
                start.ArgumentList.Add(arg);
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["NO_COLOR"] = "1";

            Process? process;
            try
            {
                process = Process.Start(start);
            }
            catch (Exception ex)
            {
                return new ProjectCheckResult(command, ProjectCheckOutcome.Unavailable, [], clock.Elapsed, ex.Message);
            }
            if (process == null)
                return new ProjectCheckResult(command, ProjectCheckOutcome.Unavailable, [], clock.Elapsed, "did not start");

            using (process)
            {
                var output = new StringBuilder();
                process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(timeout);
                try
                {
                    await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch { }
                    token.ThrowIfCancellationRequested();
                    return new ProjectCheckResult(command, ProjectCheckOutcome.TimedOut, [], clock.Elapsed);
                }

                string text;
                lock (output) text = output.ToString();
                IReadOnlyList<ProjectCheckError> errors = ParseErrors(command.Kind, text, command.WorkingDirectory);
                if (errors.Count > 0)
                    return new ProjectCheckResult(command, ProjectCheckOutcome.Failed, errors, clock.Elapsed);
                if (process.ExitCode == 0)
                    return new ProjectCheckResult(command, ProjectCheckOutcome.Passed, [], clock.Elapsed);
                // A non-zero exit with nothing we can read (tool missing, restore needed): never
                // send the run back over that, just say the check could not run.
                string firstLine = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? $"exit code {process.ExitCode}";
                return new ProjectCheckResult(command, ProjectCheckOutcome.Unavailable, [], clock.Elapsed,
                    firstLine.Length > 140 ? firstLine[..140] + "…" : firstLine);
            }
        }
    }
}
