using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Malx_AI.Agent
{
    /// <summary>One definition in a file: the line that declares it.</summary>
    public sealed record RepoMapSymbol(string Name, int Line, string Signature);

    /// <summary>
    /// A short map of a project's files and the symbols they define, ranked by how much the rest
    /// of the code uses them, for the start of an agent run (Aider's repo map). The model sees
    /// where things live without reading whole folders first.
    /// </summary>
    /// <remarks>
    /// Aider extracts symbols with tree-sitter and ranks files with personalised PageRank over
    /// "file A uses a name file B defines", weighting names the request mentions (x10), long
    /// specific names (x10) and down-weighting private ones and names defined in many files
    /// (x0.1), then fits the result to a token budget (1,024 by default). This keeps that
    /// ranking with regular-expression extraction for the common languages, which needs no
    /// native parser in a WPF app. Files are cached by size and write time. Pure apart from
    /// reading the folder.
    /// </remarks>
    public static class RepoMap
    {
        public const int MaxFiles = 1500;
        public const long MaxFileBytes = 400 * 1024;
        private const int MaxSignatureChars = 100;

        private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".hg", ".svn", ".vs", ".idea", ".vscode", "bin", "obj", "node_modules", "dist", "build", "out", "target",
            ".next", ".nuxt", ".venv", "venv", "env", "__pycache__", ".mypy_cache", ".pytest_cache", "packages", "coverage",
            ".gradle", "vendor", ".axiom", "artifacts", "TestResults"
        };

        private sealed record Language(string Name, Regex[] Definitions);

        // Patterns are written with \s for readability but must never cross a line: a declaration
        // is one line, and "^\s*" spanning blank lines put symbols on the wrong line.
        private static Regex R(string pattern) => new(
            pattern.Replace(@"[\w<>\[\],.?\s]", @"[\w<>\[\],.? \t]").Replace(@"\s", @"[ \t]"),
            RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly Language CSharp = new("csharp",
        [
            R(@"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|sealed|abstract|partial|readonly|unsafe|file|new)\s+)*(?:class|interface|struct|enum|record(?:\s+(?:class|struct))?)\s+(?<name>[A-Za-z_]\w*)"),
            R(@"^\s*(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|extern|unsafe|new|partial)\s+)+[\w<>\[\],.?\s]+?\s+(?<name>[A-Za-z_]\w*)\s*(?:<[^>]*>)?\s*\((?!.*=>\s*$)")
        ]);
        private static readonly Language Script = new("script",
        [
            R(@"^\s*(?:export\s+(?:default\s+)?)?(?:async\s+)?function\*?\s+(?<name>[A-Za-z_$][\w$]*)"),
            R(@"^\s*(?:export\s+(?:default\s+)?)?(?:abstract\s+)?class\s+(?<name>[A-Za-z_$][\w$]*)"),
            R(@"^\s*(?:export\s+)?(?:interface|type|enum)\s+(?<name>[A-Za-z_$][\w$]*)"),
            R(@"^\s*export\s+(?:const|let|var)\s+(?<name>[A-Za-z_$][\w$]*)"),
            R(@"^\s*(?:const|let)\s+(?<name>[A-Za-z_$][\w$]*)\s*=\s*(?:async\s*)?(?:\([^)]*\)|[A-Za-z_$][\w$]*)\s*=>")
        ]);
        private static readonly Language Python = new("python",
        [
            R(@"^(?:\s*)(?:async\s+)?def\s+(?<name>[A-Za-z_]\w*)"),
            R(@"^(?:\s*)class\s+(?<name>[A-Za-z_]\w*)")
        ]);
        private static readonly Language Go = new("go",
        [
            R(@"^func\s+(?:\([^)]*\)\s*)?(?<name>[A-Za-z_]\w*)"),
            R(@"^type\s+(?<name>[A-Za-z_]\w*)")
        ]);
        private static readonly Language Rust = new("rust",
        [
            R(@"^\s*(?:pub(?:\([^)]*\))?\s+)?(?:async\s+)?(?:unsafe\s+)?fn\s+(?<name>[A-Za-z_]\w*)"),
            R(@"^\s*(?:pub(?:\([^)]*\))?\s+)?(?:struct|enum|trait|type|mod)\s+(?<name>[A-Za-z_]\w*)")
        ]);
        private static readonly Language Jvm = new("jvm",
        [
            R(@"^\s*(?:(?:public|private|protected|static|final|abstract|sealed|open|data|internal)\s+)*(?:class|interface|enum|object|record)\s+(?<name>[A-Za-z_]\w*)"),
            R(@"^\s*(?:(?:public|private|protected|static|final|abstract|synchronized|override|suspend)\s+)+(?:fun\s+)?[\w<>\[\],.?\s]*?(?<name>[A-Za-z_]\w*)\s*\(")
        ]);

        private static readonly Dictionary<string, Language> ByExtension = new(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = CSharp,
            [".ts"] = Script, [".tsx"] = Script, [".js"] = Script, [".jsx"] = Script, [".mjs"] = Script, [".cjs"] = Script, [".mts"] = Script, [".vue"] = Script, [".svelte"] = Script,
            [".py"] = Python,
            [".go"] = Go,
            [".rs"] = Rust,
            [".java"] = Jvm, [".kt"] = Jvm, [".kts"] = Jvm
        };

        private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
        {
            "if", "else", "for", "while", "return", "new", "var", "let", "const", "function", "class", "public", "private", "static",
            "void", "string", "int", "bool", "true", "false", "null", "this", "self", "def", "import", "from", "using", "namespace",
            "async", "await", "export", "default", "Main", "main", "get", "set", "value", "init", "constructor", "ToString", "Equals"
        };

        private static readonly HashSet<string> CommonRequestWords = new(StringComparer.Ordinal)
        {
            "please", "could", "would", "should", "about", "there", "their", "which", "where", "these", "those", "thing",
            "things", "make", "build", "create", "change", "update", "write", "files", "every", "would", "after", "before",
            "using", "without", "really", "still", "other", "first", "again", "being", "doing"
        };

        private static readonly Regex Identifier = new(@"\b[A-Za-z_][A-Za-z0-9_]{2,}\b", RegexOptions.Compiled);

        private sealed record FileFacts(DateTime WriteTimeUtc, long Length, IReadOnlyList<RepoMapSymbol> Symbols, IReadOnlyDictionary<string, int> References);

        private static readonly ConcurrentDictionary<string, FileFacts> Cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Token budget for the map by model tier and context window (Aider's default is 1,024).</summary>
        public static int BudgetFor(AgentTier tier, int contextTokens) => tier switch
        {
            AgentTier.Micro => 0,
            AgentTier.Compact => contextTokens >= 16_000 ? 512 : 0,
            _ => contextTokens >= 64_000 ? 2048 : contextTokens >= 16_000 ? 1024 : 512
        };

        /// <summary>The definitions in one file's text.</summary>
        public static IReadOnlyList<RepoMapSymbol> ExtractSymbols(string extension, string text)
        {
            if (!ByExtension.TryGetValue(extension, out Language? language))
                return [];
            var symbols = new List<RepoMapSymbol>();
            var seen = new HashSet<int>();
            string[] lines = text.Split('\n');
            var lineStarts = new int[lines.Length];
            for (int i = 1; i < lines.Length; i++)
                lineStarts[i] = lineStarts[i - 1] + lines[i - 1].Length + 1;

            foreach (Regex pattern in language.Definitions)
            {
                foreach (Match match in pattern.Matches(text))
                {
                    string name = match.Groups["name"].Value;
                    if (name.Length < 2 || CommonWords.Contains(name) || name is "if" or "for" or "while" or "switch" or "catch" or "using" or "return")
                        continue;
                    int line = Array.BinarySearch(lineStarts, match.Groups["name"].Index);
                    if (line < 0)
                        line = ~line - 1;
                    if (!seen.Add(line))
                        continue;
                    string signature = lines[line].Trim().TrimEnd('{', ' ', '\r');
                    if (signature.Length > MaxSignatureChars)
                        signature = signature[..(MaxSignatureChars - 1)].TrimEnd() + "…";
                    symbols.Add(new RepoMapSymbol(name, line + 1, signature));
                }
            }
            return symbols.OrderBy(s => s.Line).ToList();
        }

        private static Dictionary<string, int> CountReferences(string text)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Match match in Identifier.Matches(text))
            {
                string word = match.Value;
                if (CommonWords.Contains(word))
                    continue;
                counts[word] = counts.TryGetValue(word, out int n) ? n + 1 : 1;
            }
            return counts;
        }

        /// <summary>The source files under <paramref name="root"/> the map can read, skipping build output and dependencies.</summary>
        public static IReadOnlyList<string> SourceFiles(string root, CancellationToken token = default)
        {
            var files = new List<string>();
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0 && files.Count < MaxFiles)
            {
                token.ThrowIfCancellationRequested();
                string dir = stack.Pop();
                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        if (ByExtension.ContainsKey(Path.GetExtension(file)) && !file.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)
                            && !file.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(file).Contains(".g.", StringComparison.OrdinalIgnoreCase))
                        {
                            files.Add(file);
                            if (files.Count >= MaxFiles)
                                break;
                        }
                    }
                    foreach (string sub in Directory.EnumerateDirectories(dir).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        string name = Path.GetFileName(sub);
                        if (!SkippedFolders.Contains(name) && !name.StartsWith('.'))
                            stack.Push(sub);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            return files;
        }

        private static FileFacts? Read(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > MaxFileBytes)
                    return null;
                if (Cache.TryGetValue(path, out FileFacts? cached) && cached.WriteTimeUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
                    return cached;
                string text = File.ReadAllText(path);
                var facts = new FileFacts(info.LastWriteTimeUtc, info.Length, ExtractSymbols(info.Extension, text), CountReferences(text));
                Cache[path] = facts;
                return facts;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The map for <paramref name="root"/>, at most about <paramref name="tokenBudget"/> tokens,
        /// ranked towards names and files <paramref name="request"/> mentions. Empty when there is
        /// too little code to be worth mapping or the budget is zero.
        /// </summary>
        public static string Build(string root, string request, int tokenBudget, CancellationToken token = default)
        {
            if (tokenBudget <= 0 || string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return string.Empty;

            IReadOnlyList<string> paths = SourceFiles(root, token);
            var facts = new Dictionary<string, FileFacts>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (Read(path) is { Symbols.Count: > 0 } f)
                    facts[path] = f;
            }
            if (facts.Count < 3)
                return string.Empty;

            return Render(root, Rank(facts, request), facts, tokenBudget);
        }

        /// <summary>Personalised PageRank over "uses a name defined in" edges between files.</summary>
        private static Dictionary<string, double> Rank(Dictionary<string, FileFacts> facts, string request)
        {
            var definers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach ((string path, FileFacts f) in facts)
            {
                foreach (RepoMapSymbol symbol in f.Symbols)
                {
                    // Another file cannot use a private member, so a same-named word there is a coincidence.
                    if (IsPrivate(symbol))
                        continue;
                    if (!definers.TryGetValue(symbol.Name, out List<string>? list))
                        definers[symbol.Name] = list = new List<string>();
                    if (!list.Contains(path, StringComparer.OrdinalIgnoreCase))
                        list.Add(path);
                }
            }

            var mentioned = new HashSet<string>(Identifier.Matches(request ?? string.Empty).Select(m => m.Value), StringComparer.OrdinalIgnoreCase);
            string requestLower = (request ?? string.Empty).ToLowerInvariant();
            List<string> files = facts.Keys.ToList();
            var index = files.Select((f, i) => (f, i)).ToDictionary(x => x.f, x => x.i, StringComparer.OrdinalIgnoreCase);
            // Without type information "Append" in a StringBuilder call looks like a use of any
            // Append the project defines; names most files mention carry little signal (IDF).
            var fileCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (FileFacts f in facts.Values)
                foreach (string name in f.References.Keys)
                    if (definers.ContainsKey(name))
                        fileCounts[name] = fileCounts.TryGetValue(name, out int c) ? c + 1 : 1;
            var edges = new List<(int From, int To, double Weight)>();
            foreach ((string path, FileFacts f) in facts)
            {
                foreach ((string name, int count) in f.References)
                {
                    if (!definers.TryGetValue(name, out List<string>? defs))
                        continue;
                    double multiplier = Math.Max(0.02, Math.Log((facts.Count + 1.0) / (fileCounts[name] + 1.0)));
                    if (mentioned.Contains(name)) multiplier *= 10;
                    if (name.Length >= 8 && (name.Contains('_') || name.Skip(1).Any(char.IsUpper))) multiplier *= 10;
                    if (name.StartsWith('_')) multiplier *= 0.1;
                    if (defs.Count > 5) multiplier *= 0.1;
                    foreach (string def in defs)
                    {
                        if (string.Equals(def, path, StringComparison.OrdinalIgnoreCase))
                            continue;
                        edges.Add((index[path], index[def], multiplier * Math.Sqrt(count)));
                    }
                }
            }

            // Files the request names (by file name or stem) are where the walk starts.
            // So are files whose own names or definitions contain a word of the request
            // ("compaction" finds AgentCompaction.cs), weaker than an exact file name.
            var words = Regex.Matches(requestLower, @"[a-z][a-z0-9]{4,}").Select(m => m.Value)
                .Where(w => !CommonRequestWords.Contains(w)).Distinct().ToList();
            var personal = new double[files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                string name = Path.GetFileName(files[i]).ToLowerInvariant();
                string stem = Path.GetFileNameWithoutExtension(files[i]).ToLowerInvariant();
                if (requestLower.Contains(name, StringComparison.Ordinal) || (stem.Length >= 4 && requestLower.Contains(stem, StringComparison.Ordinal)))
                    personal[i] = 1;
                else if (words.Count > 0)
                {
                    string relative = files[i].ToLowerInvariant();
                    int hits = words.Count(w => relative.Contains(w, StringComparison.Ordinal)
                        || facts[files[i]].Symbols.Any(sym => sym.Name.Contains(w, StringComparison.OrdinalIgnoreCase)));
                    personal[i] = hits == 0 ? 0 : 0.3 * hits / words.Count;
                }
            }
            double sum = personal.Sum();
            for (int i = 0; i < files.Count; i++)
                personal[i] = sum > 0 ? personal[i] / sum : 1.0 / files.Count;

            var outWeight = new double[files.Count];
            foreach ((int from, _, double w) in edges)
                outWeight[from] += w;
            var rank = Enumerable.Repeat(1.0 / files.Count, files.Count).ToArray();
            const double damping = 0.85;
            for (int iteration = 0; iteration < 30; iteration++)
            {
                var next = new double[files.Count];
                double dangling = 0;
                for (int i = 0; i < files.Count; i++)
                    if (outWeight[i] == 0) dangling += rank[i];
                foreach ((int from, int to, double w) in edges)
                    next[to] += damping * rank[from] * w / outWeight[from];
                for (int i = 0; i < files.Count; i++)
                    next[i] += (1 - damping) * personal[i] + damping * dangling * personal[i];
                rank = next;
            }

            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Count; i++)
                result[files[i]] = rank[i] + (sum > 0 && personal[i] > 0 ? personal[i] : 0);
            return result;
        }

        private static string Render(string root, Dictionary<string, double> rank, Dictionary<string, FileFacts> facts, int tokenBudget)
        {
            // How often each name is used across the project picks which symbols of a file to show.
            var uses = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (FileFacts f in facts.Values)
                foreach ((string name, int count) in f.References)
                    uses[name] = uses.TryGetValue(name, out int n) ? n + count : count;

            int budgetChars = tokenBudget * 3;
            var text = new StringBuilder();
            foreach (string path in rank.OrderByDescending(r => r.Value).Select(r => r.Key))
            {
                FileFacts f = facts[path];
                string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                var block = new StringBuilder();
                block.Append(relative).Append(':').Append('\n');
                IEnumerable<RepoMapSymbol> shown = f.Symbols
                    .OrderBy(s => IsPrivate(s) ? 1 : 0)
                    .ThenByDescending(s => uses.TryGetValue(s.Name, out int n) ? n : 0)
                    .Take(12)
                    .OrderBy(s => s.Line);
                foreach (RepoMapSymbol symbol in shown)
                    block.Append("  ").Append(symbol.Line).Append(": ").Append(symbol.Signature).Append('\n');
                if (text.Length + block.Length > budgetChars)
                {
                    if (text.Length == 0)
                        continue;
                    break;
                }
                text.Append(block);
            }
            return text.ToString().TrimEnd();
        }

        private static bool IsPrivate(RepoMapSymbol symbol) =>
            symbol.Signature.StartsWith("private ", StringComparison.Ordinal) || symbol.Name.StartsWith('_');

        /// <summary>The prompt section: the map and how to use it.</summary>
        public static string PromptSection(string map) => string.IsNullOrWhiteSpace(map)
            ? string.Empty
            : "[REPO MAP]\nThe project's most-used files and what they define (line: declaration), so you know where to look. "
              + "It is a guide, not the code: read a file before you change it.\n" + map + "\n[/REPO MAP]";
    }
}
