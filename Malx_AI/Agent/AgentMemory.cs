using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Malx_AI.Agent
{
    /// <summary>
    /// The Workplace agent's own notes about a project, kept between sessions (Claude Code's
    /// MEMORY.md design): a short index of one-line pointers that goes into every run's prompt,
    /// and one file per topic that the agent reads only when it needs it. The token cost stays
    /// flat however many sessions there have been.
    /// </summary>
    /// <remarks>
    /// Stored in Axiom's profile, not in the user's project, so nothing appears in their repo.
    /// Secrets are refused (credentials never go to disk). Writes are atomic. Pure apart from
    /// the file system.
    /// </remarks>
    public sealed class AgentMemoryStore
    {
        public const string ToolName = AgentToolNames.Memory;
        public const string IndexFile = "MEMORY.md";
        public const int MaxEntries = 40;
        public const int MaxIndexLineChars = 150;
        public const int MaxTopicChars = 4000;
        public const int MaxIndexPromptChars = 2600;

        public string Folder { get; }

        public AgentMemoryStore(string folder)
        {
            Folder = folder ?? throw new ArgumentNullException(nameof(folder));
        }

        /// <summary>The store for a project folder under <paramref name="profileRoot"/>: readable name plus a hash of the full path.</summary>
        public static AgentMemoryStore ForProject(string profileRoot, string projectFolder)
        {
            string full = Path.GetFullPath(projectFolder).TrimEnd('\\', '/');
            string leaf = Regex.Replace(Path.GetFileName(full), @"[^A-Za-z0-9._-]+", "-").Trim('-');
            if (leaf.Length == 0) leaf = "project";
            if (leaf.Length > 40) leaf = leaf[..40];
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..10].ToLowerInvariant();
            return new AgentMemoryStore(Path.Combine(profileRoot, "agent-memory", $"{leaf}-{hash}"));
        }

        public sealed record Entry(string Slug, string Name, string Description);

        /// <summary>"Build steps" becomes "build-steps".</summary>
        public static string Slug(string? name)
        {
            string slug = Regex.Replace((name ?? string.Empty).Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
            if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
            return slug;
        }

        private static readonly Regex[] SecretPatterns =
        [
            new(@"\bsk-[A-Za-z0-9_-]{20,}", RegexOptions.Compiled),
            new(@"\b(?:ghp|gho|ghu|ghs|github_pat)_[A-Za-z0-9_]{20,}", RegexOptions.Compiled),
            new(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled),
            new(@"\bxox[abposr]-[A-Za-z0-9-]{10,}", RegexOptions.Compiled),
            new(@"\bAIza[0-9A-Za-z_-]{30,}", RegexOptions.Compiled),
            new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled),
            new(@"(?i)\b(?:password|passwd|api[_-]?key|secret|token|client[_-]?secret)\s*[:=]\s*[""']?[^\s""']{8,}", RegexOptions.Compiled),
            new(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}", RegexOptions.Compiled)
        ];

        /// <summary>True when the text looks like it holds a key, token or password.</summary>
        public static bool LooksSecret(string? text) => !string.IsNullOrEmpty(text) && SecretPatterns.Any(p => p.IsMatch(text));

        public IReadOnlyList<Entry> Entries()
        {
            string index = Path.Combine(Folder, IndexFile);
            if (!File.Exists(index))
                return [];
            var entries = new List<Entry>();
            foreach (string line in SafeReadAllLines(index))
            {
                Match m = Regex.Match(line, @"^-\s*\[(?<name>[^\]]+)\]\((?<slug>[a-z0-9-]+)\.md\)\s*(?:[—-]\s*(?<desc>.*))?$");
                if (m.Success)
                    entries.Add(new Entry(m.Groups["slug"].Value, m.Groups["name"].Value.Trim(), m.Groups["desc"].Value.Trim()));
            }
            return entries;
        }

        /// <summary>Saves or replaces a topic. Returns what the agent reads back.</summary>
        public string Save(string? name, string? description, string? content)
        {
            string slug = Slug(name);
            if (slug.Length == 0)
                throw new ArgumentException("Give the note a short name, such as \"build steps\".");
            string body = (content ?? string.Empty).Trim();
            if (body.Length == 0)
                throw new ArgumentException("The note is empty. Put the fact itself in content.");
            string desc = Regex.Replace((description ?? string.Empty).Trim(), @"\s+", " ");
            if (desc.Length == 0)
                desc = Regex.Replace(body.Split('\n')[0], @"\s+", " ").Trim();
            if (LooksSecret(body) || LooksSecret(desc) || LooksSecret(name))
                throw new InvalidOperationException("Not saved: the note looks like it contains a key, token or password. Project memory never stores credentials; leave the secret out and save the rest.");
            if (body.Length > MaxTopicChars)
                body = body[..MaxTopicChars].TrimEnd() + "\n…";

            string displayName = Regex.Replace(name!.Trim(), @"[\[\]\r\n]+", " ").Trim();
            if (displayName.Length > 60) displayName = displayName[..60].TrimEnd();
            List<Entry> entries = Entries().Where(e => e.Slug != slug).ToList();
            bool replaced = entries.Count != Entries().Count;
            if (!replaced && entries.Count >= MaxEntries)
                throw new InvalidOperationException($"Project memory is full ({MaxEntries} notes). Update or forget an existing note instead of adding one.");

            int room = MaxIndexLineChars - displayName.Length - slug.Length - 10;
            if (desc.Length > room) desc = desc[..Math.Max(10, room - 1)].TrimEnd() + "…";
            entries.Add(new Entry(slug, displayName, desc));

            Directory.CreateDirectory(Folder);
            var topic = new StringBuilder();
            topic.Append("---\nname: ").Append(displayName).Append("\ndescription: ").Append(desc)
                 .Append("\nupdated: ").Append(DateTime.Now.ToString("yyyy-MM-dd")).Append("\n---\n\n").Append(body).Append('\n');
            WriteAtomic(Path.Combine(Folder, slug + ".md"), topic.ToString());
            WriteIndex(entries);
            return $"{(replaced ? "Updated" : "Saved")} project memory \"{displayName}\" ({slug}.md). It will be listed in future sessions for this project.";
        }

        public string? Read(string? name)
        {
            string slug = Slug(name);
            Entry? entry = Entries().FirstOrDefault(e => e.Slug == slug)
                ?? Entries().FirstOrDefault(e => e.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                return null;
            string path = Path.Combine(Folder, entry.Slug + ".md");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        public bool Forget(string? name)
        {
            string slug = Slug(name);
            List<Entry> all = Entries().ToList();
            Entry? entry = all.FirstOrDefault(e => e.Slug == slug);
            if (entry == null)
                return false;
            all.Remove(entry);
            WriteIndex(all);
            try { File.Delete(Path.Combine(Folder, entry.Slug + ".md")); }
            catch { }
            return true;
        }

        /// <summary>The index for the prompt, newest last, cut to <see cref="MaxIndexPromptChars"/>.</summary>
        public string IndexForPrompt()
        {
            IReadOnlyList<Entry> entries = Entries();
            if (entries.Count == 0)
                return string.Empty;
            var text = new StringBuilder();
            foreach (Entry e in entries.Reverse())
            {
                string line = $"- {e.Name} ({e.Slug}): {e.Description}";
                if (text.Length + line.Length + 1 > MaxIndexPromptChars)
                    break;
                text.Insert(0, line + "\n");
            }
            return text.ToString().TrimEnd();
        }

        /// <summary>What the agent is told about the tool, with the current index when there is one.</summary>
        public static string PromptSection(string index) =>
            "[PROJECT MEMORY]\n"
            + "Notes you kept about this project in earlier sessions. Only the index is shown; read a note with "
            + $"{ToolName} action=read name=<name> when it is relevant to the task. Check a note against the files before relying on it.\n"
            + (string.IsNullOrWhiteSpace(index) ? "(no notes yet)\n" : index + "\n")
            + $"Save a note ({ToolName} action=save, name, description, content) only for something a future session would need "
            + "and could not get from the code or git: a decision or preference the user stated for this project, how to build, run or test it "
            + "when that is not obvious, or a gotcha you hit. One topic per note; update a note instead of adding a near-duplicate; "
            + "forget one that turned out wrong. Never save keys, tokens, passwords or personal details.\n"
            + "[/PROJECT MEMORY]";

        private void WriteIndex(IReadOnlyList<Entry> entries)
        {
            Directory.CreateDirectory(Folder);
            var text = new StringBuilder("# Project memory\n\n");
            foreach (Entry e in entries)
                text.Append("- [").Append(e.Name).Append("](").Append(e.Slug).Append(".md) — ").Append(e.Description).Append('\n');
            WriteAtomic(Path.Combine(Folder, IndexFile), text.ToString());
        }

        private static void WriteAtomic(string path, string text)
        {
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(text);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }

        private static string[] SafeReadAllLines(string path)
        {
            try { return File.ReadAllLines(path); }
            catch { return []; }
        }
    }
}
