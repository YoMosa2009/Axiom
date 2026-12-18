using System;
using System.Text;

namespace Malx_AI.Agent
{
    /// <summary>
    /// Reads what a write_file or append_file call managed to send before it was cut off (the
    /// output limit, or Axiom's per-call size cap), so the complete lines can be kept instead of
    /// throwing minutes of generation away. An 8-minute write of a whole app on a self-hosted
    /// model was discarded this way, and the model then started the same file again (owner run,
    /// 2026-12-17). Only whole lines are kept; nothing is rewritten or guessed.
    /// </summary>
    internal static class PartialFileWrite
    {
        /// <summary>Fewer complete lines than this are not worth keeping: the model resends them.</summary>
        public const int MinimumLines = 20;

        /// <summary>
        /// Gets the path and the complete lines of the content from cut-off JSON arguments.
        /// False when the path is missing or incomplete, or fewer than <see cref="MinimumLines"/>
        /// complete lines arrived.
        /// </summary>
        public static bool TryExtract(string? argumentsJson, out string path, out string content, out int lines, out string lastLine)
        {
            path = string.Empty;
            content = string.Empty;
            lines = 0;
            lastLine = string.Empty;
            string json = argumentsJson ?? string.Empty;

            if (!TryReadStringValue(json, "path", requireComplete: true, out string? foundPath) || string.IsNullOrWhiteSpace(foundPath))
                return false;
            if (!TryReadStringValue(json, "content", requireComplete: false, out string? partial) || partial == null)
                return false;

            int cut = partial.LastIndexOf('\n');
            if (cut < 0)
                return false;
            string kept = partial[..(cut + 1)];
            int count = 0;
            foreach (char c in kept)
            {
                if (c == '\n')
                    count++;
            }
            if (count < MinimumLines)
                return false;

            path = foundPath.Trim();
            content = kept;
            lines = count;
            string[] all = kept.TrimEnd('\r', '\n').Split('\n');
            lastLine = all.Length == 0 ? string.Empty : all[^1].TrimEnd('\r');
            return true;
        }

        /// <summary>
        /// Finds "key": "..." at the top level of (possibly cut-off) JSON and decodes the string.
        /// With requireComplete false, a string that runs to the end of the input is returned as far
        /// as it got (minus a half-written escape).
        /// </summary>
        private static bool TryReadStringValue(string json, string key, bool requireComplete, out string? value)
        {
            value = null;
            string needle = "\"" + key + "\"";
            int search = 0;
            while (true)
            {
                int at = json.IndexOf(needle, search, StringComparison.Ordinal);
                if (at < 0)
                    return false;
                int i = at + needle.Length;
                while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
                if (i >= json.Length || json[i] != ':')
                {
                    search = at + 1;
                    continue;
                }
                i++;
                while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
                if (i >= json.Length || json[i] != '"')
                    return false;
                i++;

                var sb = new StringBuilder();
                while (i < json.Length)
                {
                    char c = json[i];
                    if (c == '"')
                    {
                        value = sb.ToString();
                        return true;
                    }
                    if (c != '\\')
                    {
                        sb.Append(c);
                        i++;
                        continue;
                    }
                    if (i + 1 >= json.Length)
                        break;
                    char e = json[i + 1];
                    switch (e)
                    {
                        case 'n': sb.Append('\n'); i += 2; break;
                        case 'r': sb.Append('\r'); i += 2; break;
                        case 't': sb.Append('\t'); i += 2; break;
                        case 'b': sb.Append('\b'); i += 2; break;
                        case 'f': sb.Append('\f'); i += 2; break;
                        case '"': sb.Append('"'); i += 2; break;
                        case '\\': sb.Append('\\'); i += 2; break;
                        case '/': sb.Append('/'); i += 2; break;
                        case 'u':
                            if (i + 6 > json.Length)
                            {
                                i = json.Length;
                                break;
                            }
                            if (!int.TryParse(json.AsSpan(i + 2, 4), System.Globalization.NumberStyles.HexNumber, null, out int code))
                                return false;
                            sb.Append((char)code);
                            i += 6;
                            break;
                        default:
                            return false;
                    }
                }

                if (requireComplete)
                    return false;
                value = sb.ToString();
                return true;
            }
        }
    }
}
