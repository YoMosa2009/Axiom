using Xunit;

namespace Malx_AI.Tests;

public sealed class OpenRouterModelHealthTests
{
    // Trimmed from OpenRouter's /models/nvidia/nemotron-3.5-super-vl:free/endpoints on 2026-12-20,
    // when every Nvidia free model refused images while text still worked.
    private const string NvidiaFailing = """
        {"data":{"id":"nvidia/nemotron-3.5-super-vl:free","architecture":{"input_modalities":["text","image","video"]},
         "endpoints":[{"provider_name":"Nvidia","status":-5,"uptime_last_30m":20,"uptime_last_5m":0,"uptime_last_1d":93.6}]}}
        """;

    [Fact]
    public void AModelWhoseProviderStoppedAnsweringIsDownAndSaysWhy()
    {
        OpenRouterModelHealth health = OpenRouterModelHealth.Parse(NvidiaFailing);

        Assert.True(health.Known);
        Assert.True(health.IsDown);
        Assert.True(health.TakesImages);
        Assert.Equal("Nvidia answered 20% of requests in the last 30 minutes (0% in the last 5)", health.Describe());
    }

    [Fact]
    public void HealthyFlakyAndUnknownAreToldApart()
    {
        OpenRouterModelHealth healthy = OpenRouterModelHealth.Parse(
            """{"data":{"endpoints":[{"provider_name":"Google AI Studio","uptime_last_30m":100,"uptime_last_5m":100}]}}""");
        Assert.False(healthy.IsDown);
        Assert.False(healthy.IsDegraded);
        Assert.False(healthy.TakesImages);

        // The best of several providers stands for the model.
        OpenRouterModelHealth oneOfTwo = OpenRouterModelHealth.Parse(
            """{"data":{"endpoints":[{"provider_name":"A","uptime_last_30m":0,"uptime_last_5m":0},{"provider_name":"B","uptime_last_30m":70,"uptime_last_5m":60}]}}""");
        Assert.False(oneOfTwo.IsDown);
        Assert.True(oneOfTwo.IsDegraded);

        // Nothing serves it at all.
        Assert.True(OpenRouterModelHealth.Parse("""{"data":{"endpoints":[]}}""").IsDown);

        // No answer or a broken one is "unknown", never "down".
        Assert.False(OpenRouterModelHealth.Parse("not json").Known);
        Assert.False(OpenRouterModelHealth.Parse(null).IsDown);
        Assert.Equal(string.Empty, OpenRouterModelHealth.Unknown.Describe());
    }
}
