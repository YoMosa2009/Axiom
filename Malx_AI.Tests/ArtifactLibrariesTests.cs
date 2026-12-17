using Malx_AI;
using Xunit;

namespace Malx_AI.Tests
{
    /// <summary>three.js pages render in the offline Project Canvas from Axiom's bundled copy.</summary>
    public sealed class ArtifactLibrariesTests
    {
        [Theory]
        [InlineData("https://unpkg.com/three@0.160.0/build/three.module.js", "r160/build/three.module.js")]
        [InlineData("https://unpkg.com/three@0.170.0/build/three.module.min.js", "r160/build/three.module.js")]
        [InlineData("https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/controls/OrbitControls.js", "r160/examples/jsm/controls/OrbitControls.js")]
        [InlineData("https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/controls/OrbitControls.js/+esm", "r160/examples/jsm/controls/OrbitControls.js")]
        [InlineData("https://unpkg.com/three@0.160.0/addons/loaders/GLTFLoader.js", "r160/examples/jsm/loaders/GLTFLoader.js")]
        [InlineData("https://esm.sh/three@0.160.0", "r160/build/three.module.js")]
        [InlineData("https://esm.sh/three@0.160.0/examples/jsm/controls/OrbitControls", "r160/examples/jsm/controls/OrbitControls.js")]
        [InlineData("https://cdnjs.cloudflare.com/ajax/libs/three.js/r128/three.min.js", "r128/build/three.min.js")]
        [InlineData("https://cdn.jsdelivr.net/npm/three@0.128.0/examples/js/controls/OrbitControls.js", "r128/examples/js/controls/OrbitControls.js")]
        [InlineData("https://unpkg.com/three@0.155.0/build/three.min.js", "r160/build/three.min.js")]
        [InlineData("https://threejs.org/build/three.module.js", "r160/build/three.module.js")]
        [InlineData("https://unpkg.com/three@0.160.0/examples/fonts/helvetiker_regular.typeface.json", "r160/examples/fonts/helvetiker_regular.typeface.json")]
        public void CdnUrlsMapToTheBundledFiles(string url, string expected)
        {
            Assert.Equal(expected, ArtifactLibraries.ResolveVendorPath(url));
        }

        [Theory]
        [InlineData("https://unpkg.com/react@18/umd/react.production.min.js")]
        [InlineData("https://unpkg.com/three@0.160.0/../../secret.js")]
        [InlineData("https://cdn.jsdelivr.net/npm/three@0.160.0/package.json")]
        [InlineData("https://evil.example/three@0.160.0/build/three.module.js")]
        [InlineData("file:///C:/three.module.js")]
        public void EverythingElseStaysBlocked(string url)
        {
            Assert.Null(ArtifactLibraries.ResolveVendorPath(url));
        }

        [Fact]
        public void APageImportingAddonsWithoutAnImportMapGetsOneBeforeItsModules()
        {
            const string page = "<!DOCTYPE html><html><head><title>x</title></head><body><script type=\"module\">"
                + "import * as THREE from 'https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js';"
                + "import { OrbitControls } from 'https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/controls/OrbitControls.js';</script></body></html>";
            string prepared = ArtifactLibraries.PrepareHtml(page);
            int map = prepared.IndexOf("type=\"importmap\"", System.StringComparison.Ordinal);
            Assert.True(map > 0 && map < prepared.IndexOf("type=\"module\"", System.StringComparison.Ordinal));
            // The addon's bare "three" must resolve to the same URL the page uses: one copy of three.js.
            Assert.Contains("\"three\":\"https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js\"", prepared);
        }

        [Fact]
        public void PagesWithTheirOwnImportMapOrNoThreeAreLeftAlone()
        {
            const string own = "<html><head><script type=\"importmap\">{\"imports\":{\"three\":\"x\"}}</script></head><body><script type=\"module\">import * as T from 'three';</script></body></html>";
            const string plain = "<html><head></head><body><p>Hello</p></body></html>";
            Assert.Equal(own, ArtifactLibraries.PrepareHtml(own));
            Assert.Equal(plain, ArtifactLibraries.PrepareHtml(plain));
        }

        [Fact]
        public void APageFromDiskGetsABaseSoItsOwnFilesLoad()
        {
            string prepared = ArtifactLibraries.PrepareHtml("<html><head><script src=\"three.min.js\"></script></head></html>", "https://project.canvas.local/");
            Assert.StartsWith("<html><head><base href=\"https://project.canvas.local/\">", prepared);
        }
    }
}
