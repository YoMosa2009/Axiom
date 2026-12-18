using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// three.js for Project Canvas, which is offline. A page that loads three.js from a CDN
    /// (the form every model writes) is answered from the copy bundled under
    /// Assets\vendor\three, so 3D artifacts render in Chat and Workplace without the network.
    /// Bundled: r160 (ES modules, addons, the last UMD build, fonts) and r128 (the UMD build
    /// with examples/js, which older pages and cdnjs links use). Everything else on those hosts
    /// stays blocked by the offline policy. Pure: no WebView2, no disk.
    /// </summary>
    public static class ArtifactLibraries
    {
        /// <summary>The import map URL Axiom tells models to use; any version resolves to the bundled r160.</summary>
        public const string ThreeModuleUrl = "https://unpkg.com/three@0.160.0/build/three.module.js";
        public const string ThreeAddonsUrl = "https://unpkg.com/three@0.160.0/examples/jsm/";

        /// <summary>Hosts whose three.js URLs are answered locally.</summary>
        public static readonly IReadOnlyList<string> VendorHosts = new[]
        {
            "unpkg.com", "cdn.jsdelivr.net", "cdnjs.cloudflare.com", "esm.sh", "ga.jspm.io",
            "cdn.skypack.dev", "threejs.org"
        };

        /// <summary>The canvas instructions models get for 3D work.</summary>
        public const string PromptNote =
            "3D: three.js is built into Project Canvas and works offline. Load it with an import map: "
            + "<script type=\"importmap\">{\"imports\":{\"three\":\"" + ThreeModuleUrl + "\",\"three/addons/\":\"" + ThreeAddonsUrl + "\"}}</script> "
            + "then <script type=\"module\">import * as THREE from 'three'; import { OrbitControls } from 'three/addons/controls/OrbitControls.js';</script>. "
            + "Only three.js and its addons are available; other libraries and remote models or textures are not.";

        private static readonly Regex VersionedPackage = new(
            @"^/(?:v\d+/)?(?:npm[:/])?three(?:@(?<ver>[^/?#]+))?(?<rest>/[^?#]*)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CdnjsPath = new(
            @"^/ajax/libs/three\.js/(?<ver>[^/]+)/(?<file>[^?#]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// The bundled file a three.js URL stands for, relative to the vendor folder
        /// ("r160/build/three.module.js"), or null when the URL is not one Axiom carries.
        /// </summary>
        public static string? ResolveVendorPath(string? uriText)
        {
            if (!Uri.TryCreate(uriText, UriKind.Absolute, out Uri? uri)
                || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                || !VendorHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            {
                return null;
            }

            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            string version;
            string rest;
            if (uri.Host.Equals("cdnjs.cloudflare.com", StringComparison.OrdinalIgnoreCase))
            {
                Match cdnjs = CdnjsPath.Match(path);
                if (!cdnjs.Success)
                    return null;
                version = cdnjs.Groups["ver"].Value;
                rest = "/build/" + cdnjs.Groups["file"].Value;
            }
            else if (uri.Host.Equals("threejs.org", StringComparison.OrdinalIgnoreCase))
            {
                version = string.Empty;
                rest = path;
            }
            else
            {
                Match package = VersionedPackage.Match(path);
                if (!package.Success)
                    return null;
                version = package.Groups["ver"].Value;
                rest = package.Groups["rest"].Value;
            }

            // jsDelivr's ESM wrapper and esm.sh build targets: same file underneath.
            rest = Regex.Replace(rest, @"/\+esm$", string.Empty, RegexOptions.IgnoreCase);
            rest = Regex.Replace(rest, @"^/es20\d\d/", "/", RegexOptions.IgnoreCase).TrimEnd('/');
            if (rest.Length == 0 || rest.Equals("/build/three.module.js", StringComparison.OrdinalIgnoreCase)
                || rest.Equals("/build/three.module.min.js", StringComparison.OrdinalIgnoreCase)
                || rest.Equals("/three.module.js", StringComparison.OrdinalIgnoreCase)
                || rest.Equals("/three.module.min.js", StringComparison.OrdinalIgnoreCase)
                || rest.Equals("/es2022/three.mjs", StringComparison.OrdinalIgnoreCase))
            {
                return "r160/build/three.module.js";
            }

            if (rest.Equals("/build/three.min.js", StringComparison.OrdinalIgnoreCase)
                || rest.Equals("/build/three.js", StringComparison.OrdinalIgnoreCase)
                || rest.Equals("/build/three.cjs", StringComparison.OrdinalIgnoreCase))
            {
                // The global THREE build: r128 for the older pages that pair it with
                // examples/js, r160 (its last release) for newer version numbers.
                return Revision(version) is int r && r < 148 ? "r128/build/three.min.js" : "r160/build/three.min.js";
            }

            string? relative = null;
            if (rest.StartsWith("/examples/jsm/", StringComparison.OrdinalIgnoreCase))
                relative = "r160/examples/jsm/" + rest["/examples/jsm/".Length..];
            else if (rest.StartsWith("/addons/", StringComparison.OrdinalIgnoreCase))
                relative = "r160/examples/jsm/" + rest["/addons/".Length..];
            else if (rest.StartsWith("/examples/js/", StringComparison.OrdinalIgnoreCase))
                relative = "r128/examples/js/" + rest["/examples/js/".Length..];
            else if (rest.StartsWith("/examples/fonts/", StringComparison.OrdinalIgnoreCase))
                relative = "r160/examples/fonts/" + rest["/examples/fonts/".Length..];

            if (relative == null || relative.Contains("..", StringComparison.Ordinal) || relative.Contains('\\'))
                return null;
            // esm.sh and jsDelivr also accept addon paths without the extension.
            if (!relative.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                && !relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                relative += ".js";
            }
            return relative;
        }

        /// <summary>The MIME type for a bundled file.</summary>
        public static string ContentTypeFor(string relativePath) =>
            relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? "application/json; charset=utf-8"
                : "text/javascript; charset=utf-8";

        private static int? Revision(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return null;
            Match r = Regex.Match(version, @"^r(\d+)$", RegexOptions.IgnoreCase);
            if (r.Success)
                return int.Parse(r.Groups[1].Value);
            Match semver = Regex.Match(version, @"^\^?~?0\.(\d+)");
            return semver.Success ? int.Parse(semver.Groups[1].Value) : null;
        }

        private static readonly Regex ImportMapTag = new(
            @"<script\b[^>]*type\s*=\s*[""']?importmap", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BareThreeImport = new(
            @"(?:from\s*|import\s*\(?\s*)[""']three(?:/addons/[^""']*)?[""']", RegexOptions.Compiled);

        private static readonly Regex ThreeModuleReference = new(
            @"https?://[^\s""'<>]+?/three(?:@[^/\s""'<>]+)?/build/three\.module(?:\.min)?\.js", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex HeadOpen = new(@"<head\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Readies an HTML page for the canvas: an import map when modules use three.js without
        /// one (the r160 addons import the bare name "three", and two copies of three.js on one
        /// page break instanceof checks), and a base URL so a page opened from disk finds the
        /// files beside it.
        /// </summary>
        public static string PrepareHtml(string html, string? baseHref = null)
        {
            if (string.IsNullOrEmpty(html))
                return html;

            var inject = new List<string>();
            if (!string.IsNullOrWhiteSpace(baseHref) && !Regex.IsMatch(html, @"<base\b", RegexOptions.IgnoreCase))
                inject.Add($"<base href=\"{baseHref}\">");

            bool usesModules = html.Contains("type=\"module\"", StringComparison.OrdinalIgnoreCase)
                || html.Contains("type='module'", StringComparison.OrdinalIgnoreCase)
                || html.Contains("type=module", StringComparison.OrdinalIgnoreCase);
            if (usesModules && !ImportMapTag.IsMatch(html))
            {
                Match reference = ThreeModuleReference.Match(html);
                bool needsMap = BareThreeImport.IsMatch(html) || reference.Success
                    || html.Contains("/examples/jsm/", StringComparison.OrdinalIgnoreCase);
                if (needsMap)
                {
                    string three = reference.Success ? reference.Value : ThreeModuleUrl;
                    inject.Add("<script type=\"importmap\">{\"imports\":{\"three\":\"" + three
                        + "\",\"three/addons/\":\"" + ThreeAddonsUrl + "\"}}</script>");
                }
            }

            if (inject.Count == 0)
                return html;
            string block = string.Join(string.Empty, inject);
            Match head = HeadOpen.Match(html);
            if (head.Success)
                return html.Insert(head.Index + head.Length, block);
            Match doctype = Regex.Match(html, @"<!DOCTYPE[^>]*>", RegexOptions.IgnoreCase);
            return doctype.Success ? html.Insert(doctype.Index + doctype.Length, block) : block + html;
        }
    }
}
