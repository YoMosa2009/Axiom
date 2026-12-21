using Xunit;

namespace Malx_AI.Tests;

public sealed class AxiomCapabilityRegistryTests : IDisposable
{
    private readonly string _testDirectory = Path.Combine(Path.GetTempPath(), "AxiomCapabilityTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Defaults_ExposeExactlyFiveBuiltInSkillsAndFiveNativePlugins()
    {
        AxiomCapabilityRegistry registry = CreateRegistry();

        Assert.Equal(5, registry.Skills.Count(skill => skill.IsBuiltIn));
        Assert.Equal(5, registry.Plugins.Count);
        Assert.Contains(registry.Skills, skill => skill.Id == "pdf-studio");
        Assert.Contains(registry.Skills, skill => skill.Id == "slide-deck-studio");
        Assert.Contains(registry.Plugins, plugin => plugin.Id == AxiomCapabilityRegistry.ConnectedAppsPluginId);
    }

    [Fact]
    public void AttachmentsAndCustomSkills_PersistGlobally()
    {
        string statePath = Path.Combine(_testDirectory, "capabilities.json");
        var first = new AxiomCapabilityRegistry(statePath);
        first.EnsureLoaded();
        first.SetSkillAttached("document-summarizer", true);
        first.SetPluginAttached(AxiomCapabilityRegistry.FileIntelligencePluginId, true);
        AxiomSkillDefinition custom = first.AddCustomSkill(
            "Incident brief",
            "Writes operational incident briefs.",
            "State impact, timeline, root cause, remediation, and owner.",
            "incident,postmortem");

        var second = new AxiomCapabilityRegistry(statePath);
        second.EnsureLoaded();

        Assert.True(second.Skills.Single(skill => skill.Id == "document-summarizer").IsAttached);
        Assert.True(second.Plugins.Single(plugin => plugin.Id == AxiomCapabilityRegistry.FileIntelligencePluginId).IsAttached);
        Assert.True(second.Skills.Single(skill => skill.Id == custom.Id).IsAttached);
    }

    [Fact]
    public void SystemInstruction_LoadsFullSkillOnlyWhenRelevant()
    {
        AxiomCapabilityRegistry registry = CreateRegistry();
        registry.SetSkillAttached("pdf-studio", true);

        string unrelated = registry.BuildSystemInstruction("Hello there", "Normal Chat / Local");
        string relevant = registry.BuildSystemInstruction("Create a PDF report from this attachment", "Normal Chat / Cloud");

        Assert.Contains("PDF Studio: Lays out print-ready", unrelated);
        Assert.DoesNotContain("<skill name=\"PDF Studio\">", unrelated);
        Assert.Contains("<skill name=\"PDF Studio\">", relevant);
        Assert.Contains("Never claim", relevant, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ACapableModelGetsGuidanceSkillsBySubjectNotByExactWords()
    {
        // Owner request, 2026-12-20: a UI design Skill should reach the model when it builds an
        // interface, even if the message never says "UI"; and it is knowledge, not an app action.
        AxiomCapabilityRegistry registry = CreateRegistry();
        AxiomSkillDefinition ui = registry.AddCustomSkill("Interface craft", "House style for any interface.",
            "Use an 8px spacing grid and one accent colour.", "ui,interface");
        AxiomSkillDefinition code = registry.AddCustomSkill("Code style", "How code is written here.",
            "Name things by what they mean; no abbreviations.", "refactor");
        registry.SetSkillAttached("pdf-studio", true);

        string capable = registry.BuildSystemInstruction("Make me a landing page for my bakery", "Normal Chat / Cloud",
            capableModel: true, skillToolAvailable: true);
        string small = registry.BuildSystemInstruction("Make me a landing page for my bakery", "Normal Chat / Local");

        Assert.Contains(AxiomCapabilityRegistry.GuidedSkillRules, capable);
        Assert.Contains("8px spacing grid", capable);
        Assert.Contains("no abbreviations", capable);
        Assert.Contains("kind=\"guidance\"", capable);
        // A deliverable Skill the request does not ask for is listed, not loaded.
        Assert.DoesNotContain("<skill name=\"PDF Studio\"", capable);
        Assert.Contains("PDF Studio (deliverable)", capable);
        // Smaller models keep the old keyword behaviour: no matching word, no procedure.
        Assert.DoesNotContain("8px spacing grid", small);
        Assert.DoesNotContain(AxiomCapabilityRegistry.GuidedSkillRules, small);
    }

    [Fact]
    public void SkillsThatDoNotFitAreListedForUseSkillWithTheLikelyOnesNamed()
    {
        AxiomCapabilityRegistry registry = CreateRegistry();
        for (int i = 0; i < 6; i++)
            registry.AddCustomSkill($"Big skill {i}", "Long guidance.", new string('x', 4_000) + $" end{i}", i == 5 ? "bakery" : "zzz");

        string capable = registry.BuildSystemInstruction("A page for my bakery", "Normal Chat / Cloud",
            capableModel: true, skillToolAvailable: true);
        string agent = registry.BuildSystemInstruction("A page for my bakery", "Workplace Agent",
            includeMatchedSkills: false, capableModel: true, skillToolAvailable: true);

        // The one whose words match is loaded first; the rest that do not fit are listed.
        Assert.Contains(" end5", capable);
        Assert.Contains("read one with use_skill", capable);
        Assert.True(capable.Length < 20_000);
        // The agent reads Skills on demand and is told which look relevant.
        Assert.DoesNotContain(" end5", agent);
        Assert.Contains("Likely relevant to this request: Big skill 5.", agent);
    }

    [Fact]
    public void WebResearchPlugin_ActivatesOnlyForRelevantRequests()
    {
        AxiomCapabilityRegistry registry = CreateRegistry();
        registry.SetPluginAttached(AxiomCapabilityRegistry.WebResearchPluginId, true);

        Assert.False(registry.ShouldUseWebResearch("Write a short poem"));
        Assert.True(registry.ShouldUseWebResearch("Verify the latest release documentation online"));
    }

    [Fact]
    public void WorkplaceCatalogLetsModelRequestAttachedProcedureWithoutLoadingItUpfront()
    {
        AxiomCapabilityRegistry registry = CreateRegistry();
        AxiomSkillDefinition skill = registry.AddCustomSkill("Team brief", "Prepare a brief.", "Use the current agenda.", "agenda");

        string catalog = registry.BuildSystemInstruction("Summarize the agenda", "Workplace", includeMatchedSkills: false);
        Assert.Contains(skill.Id, catalog);
        Assert.DoesNotContain(skill.Instructions, catalog);
        Assert.Contains(skill.Instructions, registry.ReadAttachedSkill(skill.Id));

        registry.SetSkillAttached(skill.Id, false);
        Assert.Empty(registry.ReadAttachedSkill(skill.Name));
    }

    private AxiomCapabilityRegistry CreateRegistry()
    {
        var registry = new AxiomCapabilityRegistry(Path.Combine(_testDirectory, "capabilities.json"));
        registry.EnsureLoaded();
        return registry;
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDirectory))
            Directory.Delete(_testDirectory, true);
    }
}
