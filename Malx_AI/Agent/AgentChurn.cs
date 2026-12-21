using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Malx_AI.Agent
{
    /// <summary>
    /// Spots a run that keeps re-tuning the same file: change it, look at it, change it again.
    /// A live Hybrid run on 2026-12-16 made a working 3D page in 25 minutes, then spent another
    /// 85 minutes and about 100 steps nudging one beam's position with inline edits and
    /// screenshots. Each change looked like progress, so no other guard stopped it.
    /// Pure: no WPF, no disk.
    /// </summary>
    public sealed class AgentChurn
    {
        private readonly Dictionary<string, int> _cycles = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _changedSinceCheck = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _nudged = new(StringComparer.OrdinalIgnoreCase);

        public AgentChurn(int threshold) => Threshold = Math.Max(0, threshold);

        /// <summary>Change-and-check cycles on one file before the run is told to stop tuning; 0 is off.</summary>
        public int Threshold { get; }

        /// <summary>Set once a file reaches twice the threshold: the run should close.</summary>
        public string? StopReason { get; private set; }

        /// <summary>Cycles per effort: lighter effort means less room to polish.</summary>
        public static int ThresholdFor(EffortLevel effort) => effort switch
        {
            EffortLevel.Light => 3,
            EffortLevel.Medium => 5,
            EffortLevel.High => 8,
            EffortLevel.ExtraHigh => 12,
            _ => 16
        };

        private static readonly Regex WriteVerb = new(
            @"writeFileSync|writeFile\(|Set-Content|Add-Content|Out-File|WriteAllText|WriteAllLines|\bsed\s+-i\b|(?<![<>=!-])>\s*['""]?[A-Za-z]:[\\/]|\bopen\([^)]*['""]w",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex WindowsPath = new(
            @"[A-Za-z]:(?:[\\/]{1,2}[^\\/\s'""`;|,()<>]+)+\.[A-Za-z0-9]{1,8}\b",
            RegexOptions.Compiled);

        /// <summary>True when a shell command writes a file (any of the write forms above).</summary>
        public static bool CommandWrites(string? command) => WriteVerb.IsMatch(command ?? string.Empty);

        /// <summary>Files a shell command writes in place, by the paths it names. Empty for commands that only read.</summary>
        public static IReadOnlyList<string> FilesWrittenByCommand(string? command)
        {
            string text = command ?? string.Empty;
            if (!WriteVerb.IsMatch(text))
                return Array.Empty<string>();
            return WindowsPath.Matches(text)
                .Select(m => Normalize(m.Value))
                .Where(p => !IsScriptFile(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>True for a shell command that only reads or searches files, which read_file, search_text and list_directory do without PowerShell.</summary>
        public static bool IsFileReadingCommand(string? command)
        {
            string text = (command ?? string.Empty).TrimStart();
            if (text.Length == 0 || WriteVerb.IsMatch(text))
                return false;
            return Regex.IsMatch(text, @"^(?:\(?\s*Get-Content|Select-String|Get-ChildItem|gc\s|cat\s|type\s|dir\b|ls\b|findstr\b)", RegexOptions.IgnoreCase);
        }

        /// <summary>Records a file change. Returns a note for the model when this change starts to look like tuning.</summary>
        public string? NoteChange(string? path)
        {
            if (Threshold == 0 || string.IsNullOrWhiteSpace(path))
                return null;
            string file = Normalize(path);
            if (!_changedSinceCheck.Add(file))
                return null;
            int cycles = _cycles.TryGetValue(file, out int n) ? n : 0;
            if (cycles >= Threshold * 2)
            {
                StopReason ??= $"{Path.GetFileName(file)} had been adjusted and re-checked {cycles} times";
                return null;
            }
            if (cycles >= Threshold && _nudged.Add(file))
            {
                return $"\n[WRAP UP: You have changed {Path.GetFileName(file)} and checked it {cycles} times in this run. "
                    + "If it now does what the user asked, stop adjusting it: give your final summary and name anything they may want tuned. "
                    + "Keep going only to fix something that is broken or to finish a part of the request that is missing.]";
            }
            return null;
        }

        /// <summary>A look at the result (a screenshot, a run, a check): every file changed since then completes one cycle.</summary>
        public void NoteCheck()
        {
            foreach (string file in _changedSinceCheck)
                _cycles[file] = (_cycles.TryGetValue(file, out int n) ? n : 0) + 1;
            _changedSinceCheck.Clear();
        }

        private static string Normalize(string path) =>
            Regex.Replace(path.Trim().Trim('"', '\'').Replace('/', '\\'), @"\\{2,}", "\\");

        // A helper script the agent writes and runs is not the deliverable it is tuning.
        private static bool IsScriptFile(string path) =>
            Path.GetFileName(path).StartsWith("_", StringComparison.Ordinal);
    }
}
