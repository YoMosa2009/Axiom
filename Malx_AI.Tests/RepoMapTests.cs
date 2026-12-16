using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Malx_AI.Agent;
using Xunit;
using Xunit.Abstractions;

namespace Malx_AI.Tests
{
    public sealed class RepoMapTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "axiom-repomap-" + Guid.NewGuid().ToString("N"));

        public RepoMapTests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch { }
        }

        private void Write(string name, string text)
        {
            string path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        [Fact]
        public void CSharpDefinitionsAreFound()
        {
            var symbols = RepoMap.ExtractSymbols(".cs", "namespace X\n{\n    public sealed class InvoiceService\n    {\n        public decimal TotalFor(int id)\n        {\n            if (id > 0) return 1;\n        }\n    }\n    internal record OrderLine(int Qty);\n}\n");
            Assert.Contains(symbols, s => s.Name == "InvoiceService" && s.Line == 3);
            Assert.Contains(symbols, s => s.Name == "TotalFor" && s.Signature.StartsWith("public decimal TotalFor", StringComparison.Ordinal));
            Assert.Contains(symbols, s => s.Name == "OrderLine");
            Assert.DoesNotContain(symbols, s => s.Name == "if");
        }

        [Fact]
        public void ScriptPythonGoAndRustDefinitionsAreFound()
        {
            Assert.Contains(RepoMap.ExtractSymbols(".ts", "export function renderChart(data) {}\nexport const API_URL = '';\nconst onClick = (e) => {}\nexport interface ChartProps {}"),
                s => s.Name == "renderChart");
            Assert.Equal(2, RepoMap.ExtractSymbols(".py", "class Parser:\n    def parse_line(self, line):\n        pass\n").Count);
            Assert.Contains(RepoMap.ExtractSymbols(".go", "func (s *Server) HandleLogin(w http.ResponseWriter) {}\ntype Server struct {}"), s => s.Name == "HandleLogin");
            Assert.Contains(RepoMap.ExtractSymbols(".rs", "pub fn load_config() -> Config {}\npub struct Config {}"), s => s.Name == "Config");
        }

        [Fact]
        public void TheMostUsedFileComesFirstAndBuildOutputIsSkipped()
        {
            Write("src/Core/PriceCalculator.cs", "public class PriceCalculator\n{\n    public decimal CalculateTotal(int x) { return x; }\n}\n");
            for (int i = 0; i < 4; i++)
                Write($"src/Feature{i}.cs", $"public class Feature{i}\n{{\n    public void Run{i}() {{ var c = new PriceCalculator(); c.CalculateTotal(1); c.CalculateTotal(2); }}\n}}\n");
            Write("bin/Debug/Generated.cs", "public class ShouldNotAppear { public void X() {} }");

            string map = RepoMap.Build(_root, "add a discount", 1024);
            _output.WriteLine(map);
            Assert.StartsWith("src/Core/PriceCalculator.cs:", map);
            Assert.Contains("CalculateTotal", map);
            Assert.DoesNotContain("ShouldNotAppear", map);
        }

        [Fact]
        public void AFileTheRequestNamesIsRankedHigh()
        {
            for (int i = 0; i < 5; i++)
                Write($"lib/module{i}.py", $"def helper_{i}():\n    pass\n");
            Write("lib/checkout.py", "class Checkout:\n    def apply_coupon(self):\n        pass\n");
            string map = RepoMap.Build(_root, "fix apply_coupon in checkout.py", 1024);
            Assert.StartsWith("lib/checkout.py:", map);
        }

        [Fact]
        public void TheMapStaysInsideItsBudget()
        {
            for (int i = 0; i < 80; i++)
                Write($"src/File{i}.cs", $"public class Thing{i}\n{{\n    public void DoSomethingImportant{i}() {{ }}\n    public void DoAnotherThing{i}() {{ }}\n}}\n");
            string map = RepoMap.Build(_root, "", 256);
            Assert.InRange(map.Length, 1, 256 * 3);
            Assert.Equal(string.Empty, RepoMap.Build(_root, "", 0));
        }

        [Fact]
        public void BudgetsFollowTheModelSize()
        {
            Assert.Equal(0, RepoMap.BudgetFor(AgentTier.Micro, 128_000));
            Assert.Equal(0, RepoMap.BudgetFor(AgentTier.Compact, 8_192));
            Assert.Equal(512, RepoMap.BudgetFor(AgentTier.Compact, 32_000));
            Assert.Equal(2048, RepoMap.BudgetFor(AgentTier.Full, 200_000));
        }

        [Fact]
        public void AxiomsOwnSourceMapsQuickly()
        {
            string? repo = AppContext.BaseDirectory;
            while (repo != null && !Directory.Exists(Path.Combine(repo, "Malx_AI")))
                repo = Path.GetDirectoryName(repo);
            if (repo == null)
                return;
            var clock = Stopwatch.StartNew();
            string map = RepoMap.Build(Path.Combine(repo, "Malx_AI"), "fix the compaction divider in the workplace chat", 2048);
            clock.Stop();
            _output.WriteLine($"{clock.ElapsedMilliseconds} ms, {map.Length} chars\n{map}");
            Assert.NotEmpty(map);
            Assert.True(clock.ElapsedMilliseconds < 15000);
        }
    }
}
