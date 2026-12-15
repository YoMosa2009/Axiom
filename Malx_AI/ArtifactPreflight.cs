using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Malx_AI
{
    /// <summary>
    /// Checks a page or picture the model made before the user sees it, and words one repair
    /// request when it is broken. Two kinds of evidence: static checks on the source (cut off,
    /// unclosed script, SVG that is not valid XML, "rest of code here" placeholders) and what
    /// the page itself reports once loaded (script errors, content wider than the canvas, an
    /// empty page). The paper behind this (arXiv 2612.13801, section 3.5) checks deliverables
    /// against evidence instead of asking the model whether it did well. Pure.
    /// </summary>
    public static class ArtifactPreflight
    {
        public const int MaxProblemsListed = 6;

        private static readonly Regex PlaceholderRegex = new(
            @"(?ix)
              (?:/[/*]|<!--|\#)\s*(?:\.\.\.|…)?\s*(?:rest|remainder|remaining)\s+of\s+(?:the\s+)?(?:code|file|content|page|styles?|script)
            | (?:/[/*]|<!--)\s*(?:add|insert|put)\s+(?:your|more|the\s+rest|remaining)\b
            | \blorem\s+ipsum\b
            | \byour\s+(?:content|text|data)\s+(?:goes\s+)?here\b
            | (?:/[/*]|<!--)\s*\.\.\.\s*(?:-->|\*/)?\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

        /// <summary>Problems a reader of the source can see without running it.</summary>
        public static List<string> Check(string? source, bool isSvg)
        {
            var problems = new List<string>();
            string text = source ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                problems.Add("The artifact is empty.");
                return problems;
            }

            if (isSvg)
            {
                try
                {
                    XDocument document = XDocument.Parse(text.Trim(), LoadOptions.None);
                    XElement? root = document.Root;
                    if (root != null && root.Attribute("viewBox") == null)
                        problems.Add("The <svg> has no viewBox, so it will not scale to fit the canvas. Add viewBox=\"0 0 W H\" matching the drawing.");
                }
                catch (XmlException ex)
                {
                    problems.Add($"The SVG is not well-formed XML ({ex.Message}). Close every tag, quote every attribute and escape & as &amp;.");
                }
            }
            else
            {
                if (Regex.IsMatch(text, @"<html\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(text, @"</html\s*>", RegexOptions.IgnoreCase))
                    problems.Add("The HTML document is cut off: it has <html> but no closing </html>.");
                int scriptsOpened = Regex.Matches(text, @"<script\b", RegexOptions.IgnoreCase).Count;
                int scriptsClosed = Regex.Matches(text, @"</script\s*>", RegexOptions.IgnoreCase).Count;
                if (scriptsOpened > scriptsClosed)
                    problems.Add("A <script> element is never closed, so the script after it does not run.");
                int stylesOpened = Regex.Matches(text, @"<style\b", RegexOptions.IgnoreCase).Count;
                int stylesClosed = Regex.Matches(text, @"</style\s*>", RegexOptions.IgnoreCase).Count;
                if (stylesOpened > stylesClosed)
                    problems.Add("A <style> element is never closed, so the page shows CSS as text.");
                if (Regex.IsMatch(text, @"<body\b[^>]*>\s*</body>", RegexOptions.IgnoreCase))
                    problems.Add("The <body> is empty.");
            }

            Match placeholder = PlaceholderRegex.Match(text);
            if (placeholder.Success)
                problems.Add($"It contains placeholder text instead of finished content: \"{Clip(placeholder.Value.Trim(), 80)}\". Write that part in full.");

            return problems;
        }

        /// <summary>
        /// Installed at the very start of the page, so it hears errors from every later script.
        /// Kept as small as possible: it must never be the thing that breaks a page.
        /// </summary>
        public const string ProbeScript =
            "<script>(function(){var e=window.__axiomErrors=[];"
            + "window.addEventListener('error',function(v){if(e.length<8)e.push(((v&&v.message)||'Script error')+(v&&v.lineno?' (line '+v.lineno+')':''));});"
            + "window.addEventListener('unhandledrejection',function(v){if(e.length<8)e.push('Unhandled promise rejection: '+String(v&&v.reason).slice(0,200));});"
            + "})();</script>";

        /// <summary>Reads what the page reported once it has loaded and settled.</summary>
        public const string ProbeReadScript =
            "(function(){var d=document.documentElement,b=document.body;"
            + "var visible=b?((b.innerText||'').trim().length>0||!!b.querySelector('canvas,svg,img,video,iframe,input,button')):false;"
            + "return JSON.stringify({errors:window.__axiomErrors||[],overflowX:d?d.scrollWidth>window.innerWidth+8:false,"
            + "width:d?d.scrollWidth:0,viewport:window.innerWidth,empty:!visible});})()";

        /// <summary>Puts <see cref="ProbeScript"/> first in the page, before any of its own scripts.</summary>
        public static string InjectProbe(string html)
        {
            if (string.IsNullOrEmpty(html) || html.Contains("__axiomErrors", StringComparison.Ordinal))
                return html ?? string.Empty;

            Match head = Regex.Match(html, @"<head\b[^>]*>", RegexOptions.IgnoreCase);
            if (head.Success)
                return html.Insert(head.Index + head.Length, ProbeScript);

            Match htmlTag = Regex.Match(html, @"<html\b[^>]*>", RegexOptions.IgnoreCase);
            if (htmlTag.Success)
                return html.Insert(htmlTag.Index + htmlTag.Length, "<head>" + ProbeScript + "</head>");

            Match doctype = Regex.Match(html, @"<!DOCTYPE[^>]*>", RegexOptions.IgnoreCase);
            return doctype.Success
                ? html.Insert(doctype.Index + doctype.Length, ProbeScript)
                : ProbeScript + html;
        }

        /// <summary>Turns the probe's JSON into problems, or none when the page looks healthy.</summary>
        public static List<string> ParseProbe(string? probeJson)
        {
            var problems = new List<string>();
            string json = (probeJson ?? string.Empty).Trim();
            // ExecuteScriptAsync returns the string JSON-encoded a second time.
            try
            {
                if (json.StartsWith('"'))
                    json = JsonSerializer.Deserialize<string>(json) ?? string.Empty;
                if (json.Length == 0 || json == "null")
                    return problems;

                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array)
                {
                    foreach (string message in errors.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Distinct(StringComparer.Ordinal)
                        .Take(MaxProblemsListed))
                    {
                        problems.Add("Script error when the page ran: " + Clip(message!, 240));
                    }
                }

                if (root.TryGetProperty("overflowX", out JsonElement overflow) && overflow.ValueKind == JsonValueKind.True)
                {
                    int width = root.TryGetProperty("width", out JsonElement w) && w.TryGetInt32(out int wv) ? wv : 0;
                    int viewport = root.TryGetProperty("viewport", out JsonElement v) && v.TryGetInt32(out int vv) ? vv : 0;
                    problems.Add($"The page is wider than the canvas ({width}px of content in a {viewport}px view), so it scrolls sideways. Make the layout fit any width (max-width:100%, flexible grids, wrap long text).");
                }

                if (root.TryGetProperty("empty", out JsonElement empty) && empty.ValueKind == JsonValueKind.True)
                    problems.Add("The page rendered nothing visible.");
            }
            catch (JsonException)
            {
            }
            return problems;
        }

        public const string RepairSystemPrompt =
            "You fix a page or SVG another assistant made, using the problems a checker found in it. "
            + "Return the complete corrected artifact in one fenced code block and nothing else: no explanation, "
            + "no partial snippets, no placeholders. Keep everything that already worked, including the content, "
            + "design and features; change only what is needed to fix the listed problems.";

        public static string BuildRepairPrompt(string userRequest, string source, IReadOnlyList<string> problems, bool isSvg)
        {
            var builder = new StringBuilder();
            builder.Append("The user asked for: ").AppendLine(Clip(userRequest, 1500));
            builder.AppendLine();
            builder.AppendLine("A check of the result found these problems:");
            foreach (string problem in problems.Take(MaxProblemsListed))
                builder.Append("- ").AppendLine(problem);
            builder.AppendLine();
            builder.AppendLine(isSvg ? "The SVG:" : "The page:");
            builder.AppendLine(isSvg ? "```svg" : "```html");
            builder.AppendLine(source);
            builder.AppendLine("```");
            builder.AppendLine();
            builder.Append("Return the complete fixed ").Append(isSvg ? "SVG" : "HTML document").Append(" in one code block.");
            return builder.ToString();
        }

        /// <summary>
        /// Whether a repaired version should replace the original: it must exist, not be a
        /// fragment (under half the length), and have fewer source problems than
        /// <paramref name="before"/>. A fix that is no better is dropped, so it never makes it worse.
        /// </summary>
        public static bool IsImprovement(IReadOnlyList<string> before, string originalSource, string? repairedSource, bool isSvg, out List<string> after)
        {
            after = Check(repairedSource, isSvg);
            if (string.IsNullOrWhiteSpace(repairedSource) || repairedSource.Length < (originalSource ?? string.Empty).Length * 0.5)
                return false;
            return after.Count < before.Count;
        }

        private static string Clip(string text, int max) =>
            text.Length <= max ? text : text[..(max - 1)] + "…";
    }
}
