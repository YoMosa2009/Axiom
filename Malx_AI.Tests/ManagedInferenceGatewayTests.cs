using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AxiomSubscriptionGateway;
using Malx_AI.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Malx_AI.Tests;

public sealed class ManagedInferenceGatewayTests : IDisposable
{
    private const string LocalToken = "local-managed-gateway-fixture";
    private readonly string _database = Path.Combine(Path.GetTempPath(), $"axiom-managed-{Guid.NewGuid():N}.sqlite");

    [Fact]
    public async Task PaidSandboxInvoiceUnlocksRealTransportAndAccountsStreamOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var stripe = new StripeTestWebhook("cus_fixture", "price_fixture", null, "bpc_fixture");
        using var stripeHttp = new HttpClient(new StripeInvoicesFixture());
        var upstream = new InferenceFixture(HttpStatusCode.OK, """
            data: {"id":"gen-stream-fixture","choices":[{"delta":{"content":"Hello"},"index":0}]}

            data: {"id":"gen-stream-fixture","choices":[],"usage":{"cost":0.00008046,"prompt_tokens":275,"completion_tokens":43}}

            data: [DONE]

            """, "text/event-stream");
        using var openRouter = new HttpClient(upstream);
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0,
            stripeWebhook: stripe, stripeCheckout: new StripeTestCheckout("sk_test_fixture", stripeHttp),
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);
        using var client = AuthenticatedClient(gateway.Urls.Single());
        var desktop = new OpenRouterChatService();
        desktop.SetCustomEndpoint(new Uri(client.BaseAddress!, "v1").AbsoluteUri, LocalToken, LocalGateway.Model);
        await desktop.RefreshCustomEndpointMetadataAsync(timeout.Token, force: true);
        Assert.True(desktop.SupportsImageInput(LocalGateway.Model));
        Assert.Equal(OpenRouterInference.ContextTokens, desktop.CustomEndpointResolvedContextWindowTokens);
        var unpaidSubscription = await desktop.ReadAxiomSubscriptionAsync();
        Assert.NotNull(unpaidSubscription);
        Assert.Equal(9, unpaidSubscription.MonthlyUsd);
        Assert.Equal(0, unpaidSubscription.Balance.AllowanceMicros);
        var request = new
        {
            model = LocalGateway.Model,
            provider = new { only = new[] { "caller-provider" } },
            plugins = new[] { new { id = "billable-plugin" } },
            stop = new[] { "END" },
            max_tokens = 99_999,
            stream = true,
            messages = new[] { new { role = "user", content = "Hello" } }
        };

        using var unpaid = await client.PostAsJsonAsync("v1/chat/completions", request, timeout.Token);
        Assert.Equal(HttpStatusCode.PaymentRequired, unpaid.StatusCode);
        Assert.Equal(0, upstream.Calls);

        using var firstSync = await client.PostAsync("stripe/test/sync", null, timeout.Token);
        using var applied = JsonDocument.Parse(await firstSync.Content.ReadAsStringAsync(timeout.Token));
        Assert.Equal(1, applied.RootElement.GetProperty("applied").GetInt32());

        using var streamed = await client.PostAsJsonAsync("v1/chat/completions", request, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, streamed.StatusCode);
        Assert.Equal("text/event-stream", streamed.Content.Headers.ContentType?.MediaType);
        Assert.Contains("data: [DONE]", await streamed.Content.ReadAsStringAsync(timeout.Token));
        Assert.Equal(1, upstream.Calls);

        using var payload = JsonDocument.Parse(upstream.Payload!);
        Assert.Equal(LocalGateway.Model, payload.RootElement.GetProperty("model").GetString());
        var routing = payload.RootElement.GetProperty("provider");
        Assert.Equal("price", routing.GetProperty("sort").GetString());
        Assert.True(routing.GetProperty("allow_fallbacks").GetBoolean());
        Assert.True(routing.GetProperty("require_parameters").GetBoolean());
        Assert.False(routing.TryGetProperty("only", out _));
        Assert.Equal(OpenRouterInference.MaxOutputTokens, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(payload.RootElement.TryGetProperty("plugins", out _));
        Assert.False(payload.RootElement.TryGetProperty("stop", out _));

        using var secondSync = await client.PostAsync("stripe/test/sync", null, timeout.Token);
        using var replay = JsonDocument.Parse(await secondSync.Content.ReadAsStringAsync(timeout.Token));
        Assert.Equal(0, replay.RootElement.GetProperty("applied").GetInt32());
        Assert.Equal(new AllowanceBalance(5_000_000, 81, 0),
            await client.GetFromJsonAsync<AllowanceBalance>("v1/balance", timeout.Token));
        var paidSubscription = await desktop.ReadAxiomSubscriptionAsync();
        Assert.NotNull(paidSubscription);
        Assert.NotNull(paidSubscription.RenewsAt);
        Assert.Equal(4_999_919, paidSubscription.Balance.AvailableMicros);
        var portal = await desktop.CreateAxiomSubscriptionLinkAsync(portal: true);
        Assert.Equal("https://billing.stripe.com/p/session/test_fixture", portal?.AbsoluteUri);
    }

    [Fact]
    public async Task DetailedSubscriptionLinkSurfacesStructuredGatewayErrorWithoutBreakingSimpleOverload()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0);
        gateway.MapPost("/v1/subscription/checkout", () =>
            Microsoft.AspNetCore.Http.Results.Json(
                new { error = new { message = "Founding batch full.", code = "founding_seats_full" } },
                statusCode: StatusCodes.Status503ServiceUnavailable));
        await gateway.StartAsync(timeout.Token);

        var desktop = new OpenRouterChatService();
        desktop.SetCustomEndpoint(new Uri(new Uri(gateway.Urls.Single()), "v1").AbsoluteUri, LocalToken, LocalGateway.Model);

        var simple = await desktop.CreateAxiomSubscriptionLinkAsync(portal: false);
        Assert.Null(simple);

        var detailed = await desktop.CreateAxiomSubscriptionLinkDetailedAsync(portal: false);
        Assert.Null(detailed.Url);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, detailed.StatusCode);
        Assert.Equal("founding_seats_full", detailed.ErrorCode);
        Assert.Equal("Founding batch full.", detailed.ErrorMessage);
    }

    [Theory]
    [InlineData(429, 502, false)]
    [InlineData(503, 409, true)]
    [InlineData(200, 409, true)]
    public async Task RejectionReleasesHoldAndAmbiguousOutcomePreservesIt(int upstreamStatus, int gatewayStatus, bool preserveHold)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var upstream = new InferenceFixture((HttpStatusCode)upstreamStatus, """{"id":"gen-fixture"}""", "application/json");
        using var openRouter = new HttpClient(upstream);
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0,
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);
        using var client = AuthenticatedClient(gateway.Urls.Single());
        var request = new { model = LocalGateway.Model, messages = new[] { new { role = "user", content = "Hello" } } };
        using var requestDoc = JsonDocument.Parse(JsonSerializer.Serialize(request));
        long dynamicHold = OpenRouterInference.EstimateReservationMicros(requestDoc.RootElement, OpenRouterInference.DefaultMaxOutputTokens);
        Assert.InRange(dynamicHold, OpenRouterInference.MinReservationMicros, 9_999);

        using var rejected = await client.PostAsJsonAsync("v1/chat/completions", request, timeout.Token);

        Assert.Equal((HttpStatusCode)gatewayStatus, rejected.StatusCode);
        Assert.Equal(new AllowanceBalance(5_000_000, 0, preserveHold ? dynamicHold : 0),
            await client.GetFromJsonAsync<AllowanceBalance>("v1/balance", timeout.Token));
    }

    [Fact]
    public async Task UpstreamCapabilityRejectionReleasesHoldAndFailsFastWithProviderMessage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var upstream = new InferenceFixture(
            HttpStatusCode.BadRequest,
            """{"error":{"message":"Provider returned error","code":400,"metadata":{"raw":"{\"error\":{\"message\":\"multimodal preprocessing error: unsupported format\"}}"}}}""",
            "application/json");
        using var openRouter = new HttpClient(upstream);
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0,
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);
        using var client = AuthenticatedClient(gateway.Urls.Single());
        var desktop = new OpenRouterChatService();
        desktop.SetCustomEndpoint(new Uri(client.BaseAddress!, "v1").AbsoluteUri, LocalToken, LocalGateway.Model);

        var chatError = await Assert.ThrowsAsync<OpenRouterCustomEndpointFatalException>(() =>
            desktop.SendConversationStreamAsync(
                [new OpenRouterMessage("user", "Inspect image")],
                systemPrompt: "Reply concisely.",
                modelId: OpenRouterChatService.CustomEndpointModelId,
                cancellationToken: timeout.Token));
        Assert.Contains("multimodal preprocessing error: unsupported format", chatError.Message);
        Assert.Equal(1, upstream.Calls);

        var agentModel = new CloudAgentModel(desktop, LocalGateway.Model, "You are a helpful agent.")
        {
            Delay = (_, _) => Task.CompletedTask
        };
        var agentError = await Assert.ThrowsAsync<AgentFatalException>(() =>
            agentModel.NextAsync("Inspect workspace", Array.Empty<AgentExchange>(), timeout.Token));
        Assert.Contains("multimodal preprocessing error: unsupported format", agentError.Message);
        Assert.Equal(2, upstream.Calls);

        Assert.Equal(new AllowanceBalance(5_000_000, 0, 0),
            await client.GetFromJsonAsync<AllowanceBalance>("v1/balance", timeout.Token));
    }

    [Fact]
    public async Task RevokedManagedSessionSurfacesSignInRequiredWithoutRetryingAgent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0);
        await gateway.StartAsync(timeout.Token);
        var desktop = new OpenRouterChatService();
        desktop.SetCustomEndpoint(new Uri(new Uri(gateway.Urls.Single()), "v1").AbsoluteUri, "wrong-or-revoked-token", LocalGateway.Model);

        var chatError = await Assert.ThrowsAsync<OpenRouterCustomEndpointFatalException>(() =>
            desktop.SendConversationStreamAsync(
                [new OpenRouterMessage("user", "Hello")],
                systemPrompt: "Reply concisely.",
                modelId: OpenRouterChatService.CustomEndpointModelId,
                cancellationToken: timeout.Token));
        Assert.Contains("no longer active", chatError.Message);

        var agentModel = new CloudAgentModel(desktop, LocalGateway.Model, "You are a helpful agent.")
        {
            Delay = (_, _) => Task.CompletedTask
        };
        var agentError = await Assert.ThrowsAsync<AgentFatalException>(() =>
            agentModel.NextAsync("Hello", Array.Empty<AgentExchange>(), timeout.Token));
        Assert.Contains("no longer active", agentError.Message);
    }

    public void Dispose() => File.Delete(_database);

    [Fact]
    public async Task SettlementWorkerCompletesNormallyOnHostShutdown()
    {
        var ledger = new AllowanceLedger(_database, 5_000_000);
        var clock = new TimerObservedClock();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new OpenRouterSettlementWorker(new OpenRouterInference("openrouter-fixture"), ledger,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenRouterSettlementWorker>.Instance, clock);
        await worker.StartAsync(timeout.Token);
        await clock.Started.Task.WaitAsync(timeout.Token);
        await worker.StopAsync(timeout.Token);
        await worker.ExecuteTask!;
    }

    private sealed class TimerObservedClock : TimeProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Started.TrySetResult();
            return timer;
        }
    }

    [Fact]
    public void PaidRenewalResetsItsOwnAllowanceAndLateSettlementStaysInTheOriginalPeriod()
    {
        const long monthAllowance = 5_000_000;
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(start);
        long monthOne = start.ToUnixTimeSeconds();
        long monthTwo = start.AddMonths(1).ToUnixTimeSeconds();
        long monthThree = start.AddMonths(2).ToUnixTimeSeconds();
        var first = new AllowanceLedger(_database, monthAllowance, "cus_first", clock);
        var other = new AllowanceLedger(_database, monthAllowance, "cus_other", clock);
        Assert.False(first.TryReserve("unpaid", 1));
        Assert.True(first.TryGrantPeriod("in_first", monthOne, monthTwo, monthAllowance));
        Assert.True(first.TryReserve("started-last-month", 10_000));
        Assert.True(other.TryGrantPeriod("in_other", monthOne, monthThree, monthAllowance));
        Assert.False(other.TrySettle("started-last-month", 500));

        clock.Now = start.AddMonths(1);
        Assert.Equal(0, first.GetBalance().AvailableMicros);
        Assert.False(first.TryReserve("unpaid-renewal", 1));
        Assert.True(first.TryGrantPeriod("in_renewal", monthTwo, monthThree, monthAllowance));
        Assert.False(first.TryGrantPeriod("in_renewal", monthTwo, monthThree, monthAllowance));
        Assert.True(first.TrySettle("started-last-month", 500));
        Assert.Equal(new AllowanceBalance(monthAllowance, 0, 0), first.GetBalance());
        Assert.Equal(new AllowanceBalance(monthAllowance, 0, 0), other.GetBalance());
        Assert.Equal(start.AddMonths(2), first.GetPeriod().RenewsAt);
    }

    [Fact]
    public async Task SandboxProvisioningCreatesOnlyTheTestPlanCustomerAndPortal()
    {
        using var stripeHttp = new HttpClient(new StripeProvisioningFixture());
        var stripe = new StripeTestCheckout("sk_test_fixture", stripeHttp);

        var config = await stripe.ProvisionAsync("fixture-run", CancellationToken.None);

        Assert.Equal("price_fixture", config.PriceId);
        Assert.Equal("cus_fixture", config.CustomerId);
        Assert.Equal("bpc_fixture", config.PortalConfigurationId);
        Assert.Null(config.SigningSecret);
        Assert.Throws<ArgumentException>(() => new StripeTestCheckout("sk_live_fixture", stripeHttp));
    }

    [Fact]
    public async Task ManagedEndpointStaysIndependentFromHybridCustomEndpointAndReadsSubscriptionUsage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var desktop = new OpenRouterChatService();
        desktop.SetCustomEndpoint("http://127.0.0.1:8080/v1", "custom-token", OpenRouterChatService.CustomEndpointModelId);
        desktop.SetManagedEndpoint("https://staging.example.com/v1", "managed-token");

        Assert.True(desktop.HasValidManagedEndpoint);
        Assert.True(desktop.HasValidCloudCredential);
        Assert.True(desktop.HasCredentialForModel(OpenRouterChatService.AxiomManagedModelId));
        Assert.True(desktop.IsManagedEndpointModel(OpenRouterChatService.AxiomManagedModelId));
        Assert.False(desktop.IsCustomEndpointModel(OpenRouterChatService.AxiomManagedModelId));
        Assert.True(desktop.IsCustomEndpointModel(OpenRouterChatService.CustomEndpointModelId));
        Assert.Equal("DeepSeek 4.1F-1017", OpenRouterChatService.AxiomManagedModelLabel);
        Assert.True(desktop.SupportsImageInput(OpenRouterChatService.AxiomManagedModelId));

        var stripe = new StripeTestWebhook("cus_fixture", "price_fixture", null, "bpc_fixture");
        using var stripeHttp = new HttpClient(new StripeInvoicesFixture());
        var upstream = new InferenceFixture(HttpStatusCode.OK, """
            {"id":"gen-pace","choices":[{"message":{"content":"Hi"}}],"usage":{"cost":0.0005,"prompt_tokens":10,"completion_tokens":5}}
            """, "application/json");
        using var openRouter = new HttpClient(upstream);
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0,
            stripeWebhook: stripe, stripeCheckout: new StripeTestCheckout("sk_test_fixture", stripeHttp),
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);

        using var client = AuthenticatedClient(gateway.Urls.Single());
        using (var sync = await client.PostAsync("stripe/test/sync", null, timeout.Token))
            sync.EnsureSuccessStatusCode();

        desktop.SetManagedEndpoint(new Uri(client.BaseAddress!, "v1").AbsoluteUri, LocalToken);
        var subscription = await desktop.ReadAxiomSubscriptionAsync();
        Assert.NotNull(subscription);
        Assert.Equal(OpenRouterChatService.AxiomManagedModelLabel, subscription!.ModelLabel);
        Assert.NotNull(subscription.Usage);
    }

    [Fact]
    public async Task DynamicReservationUnlocksTailBalanceAndSizesImagesSafely()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var upstream = new InferenceFixture(HttpStatusCode.OK, """
            {"id":"gen-small-bal","choices":[{"message":{"content":"Done"}}],"usage":{"cost":0.00012,"prompt_tokens":40,"completion_tokens":12}}
            """, "application/json");
        using var openRouter = new HttpClient(upstream);
        // Only $0.02 (20,000 micro-USD) remaining: previously blocked by the fixed $0.1902 hold, now succeeds.
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0, allowanceMicros: 20_000,
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);
        using var client = AuthenticatedClient(gateway.Urls.Single());

        using var shortRes = await client.PostAsJsonAsync("v1/chat/completions", new
        {
            model = LocalGateway.Model,
            max_tokens = 2_048,
            messages = new[] { new { role = "user", content = "Hello" } }
        }, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, shortRes.StatusCode);

        string bigImage = "data:image/png;base64," + new string('A', 200_000);
        using var imageDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = "Describe" },
                        new { type = "image_url", image_url = new { url = bigImage } }
                    }
                }
            }
        }));
        long imageHold = OpenRouterInference.EstimateReservationMicros(imageDoc.RootElement, 4_096);
        using var textDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            messages = new[] { new { role = "user", content = "Describe" } }
        }));
        long textHold = OpenRouterInference.EstimateReservationMicros(textDoc.RootElement, 4_096);
        Assert.True(imageHold > textHold);
        // Must count the bounded per-image estimate rather than 200KB * 1.25 raw base64 chars (~45,000 micro-USD alone).
        Assert.True(imageHold < 12_000, $"Expected image hold < 12000 micro-USD, got {imageHold}");

        using var heavyDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            messages = new[] { new { role = "user", content = new string('x', 80_000) } }
        }));
        long heavyHold = OpenRouterInference.EstimateReservationMicros(heavyDoc.RootElement, OpenRouterInference.MaxOutputTokens);
        Assert.True(heavyHold > textHold * 3);
        Assert.InRange(heavyHold, OpenRouterInference.MinReservationMicros, OpenRouterInference.MaxReservationMicros);
    }

    [Fact]
    public async Task ManagedDesktopRequestsHonorReasoningOptInAndKeepToolsSchemaWhenDisablingToolCalls()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var upstream = new InferenceFixture(HttpStatusCode.OK, """
            data: {"id":"gen-cache-test","choices":[{"delta":{"content":"Synthesized"},"index":0}]}

            data: {"id":"gen-cache-test","choices":[],"usage":{"cost":0.00005,"prompt_tokens":100,"completion_tokens":8}}

            data: [DONE]

            """, "text/event-stream");
        using var openRouter = new HttpClient(upstream);
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0,
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);

        var desktop = new OpenRouterChatService();
        desktop.SetManagedEndpoint(new Uri(new Uri(gateway.Urls.Single()), "v1").AbsoluteUri, LocalToken);

        var cloudAgent = new CloudAgentModel(desktop, OpenRouterChatService.AxiomManagedModelId, "Static agent system.");
        Assert.Null(cloudAgent.Unavailable);

        var tools = AgentToolSchemas.All();
        var conversation = new List<OpenRouterMessage>
        {
            new("user", "Run tool"),
            new("assistant", string.Empty, ToolCalls: [new OpenRouterToolCall("call_1", "list_directory", "{}")]),
            new("tool", "[]", ToolCallId: "call_1")
        };

        await desktop.SendConversationStreamAsync(
            conversation,
            systemPrompt: "Static prompt.",
            thinkingEnabled: true,
            modelId: OpenRouterChatService.AxiomManagedModelId,
            tools: tools,
            stopSequences: ["HALT"],
            allowModelFallback: false,
            disableToolCalls: false,
            cancellationToken: timeout.Token);

        using var firstSent = JsonDocument.Parse(upstream.Payload!);
        Assert.Equal("auto", firstSent.RootElement.GetProperty("tool_choice").GetString());
        string firstToolsJson = firstSent.RootElement.GetProperty("tools").GetRawText();

        await desktop.SendConversationStreamAsync(
            conversation,
            systemPrompt: "Static prompt.",
            thinkingEnabled: true,
            modelId: OpenRouterChatService.AxiomManagedModelId,
            tools: tools,
            stopSequences: ["HALT"],
            allowModelFallback: false,
            disableToolCalls: true,
            cancellationToken: timeout.Token);

        using var sent = JsonDocument.Parse(upstream.Payload!);
        Assert.True(sent.RootElement.GetProperty("reasoning").GetProperty("enabled").GetBoolean());
        Assert.False(sent.RootElement.TryGetProperty("stop", out _));
        Assert.Equal("none", sent.RootElement.GetProperty("tool_choice").GetString());
        Assert.Equal(tools.Count, sent.RootElement.GetProperty("tools").GetArrayLength());
        Assert.Equal(firstToolsJson, sent.RootElement.GetProperty("tools").GetRawText());
        Assert.Equal("call_1",
            sent.RootElement.GetProperty("messages")[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void AgentPromptBuilderKeepsStaticPrefixIdenticalAcrossScopesAndTrackers()
    {
        string first = AgentPromptBuilder.Build(
            AgentTier.Full,
            AgentScope.Folder(@"C:\RepoOne"),
            AgentApprovalMode.Auto,
            nativeToolCalling: true,
            trackerFilePath: @"C:\RepoOne\.tracker.md",
            browserSummary: "Edge",
            visionCapable: true);

        string second = AgentPromptBuilder.Build(
            AgentTier.Full,
            AgentScope.Folder(@"D:\CompletelyDifferentProject\Sub"),
            AgentApprovalMode.Manual,
            nativeToolCalling: true,
            trackerFilePath: @"D:\CompletelyDifferentProject\Sub\AXIOM_TASK_TRACKER.md",
            browserSummary: "Chrome",
            visionCapable: true);

        int sessionIndexFirst = first.IndexOf("[SESSION CONTEXT]", StringComparison.Ordinal);
        int sessionIndexSecond = second.IndexOf("[SESSION CONTEXT]", StringComparison.Ordinal);
        Assert.True(sessionIndexFirst > 1500, $"Expected invariant prefix > 1500 chars, got {sessionIndexFirst}");
        Assert.Equal(sessionIndexFirst, sessionIndexSecond);
        Assert.Equal(first[..sessionIndexFirst], second[..sessionIndexSecond]);
        Assert.Contains(@"C:\RepoOne", first[sessionIndexFirst..]);
        Assert.Contains(@"D:\CompletelyDifferentProject\Sub", second[sessionIndexSecond..]);
    }

    private static HttpClient AuthenticatedClient(string address)
    {
        var http = new HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LocalToken);
        return http;
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string ReasoningOnlyStream(int chunks, int chunkChars)
    {
        var sb = new System.Text.StringBuilder();
        string piece = "Let me plan the simulator layout and the drag tables carefully. ";
        for (int i = 0; i < chunks; i++)
        {
            string text = string.Concat(Enumerable.Repeat(piece, chunkChars / piece.Length + 1))[..chunkChars];
            sb.Append("data: ").Append(JsonSerializer.Serialize(new { id = "gen-think", choices = new[] { new { delta = new { reasoning = text }, index = 0 } } })).Append("\n\n");
        }
        sb.Append("data: {\"id\":\"gen-think\",\"choices\":[],\"usage\":{\"cost\":0.00005,\"prompt_tokens\":100,\"completion_tokens\":900}}\n\n");
        sb.Append("data: [DONE]\n\n");
        return sb.ToString();
    }

    private async Task<(AgentModelReply Reply, int Calls)> RunAgentTurnAgainst(string stream, AgentTurnLimits limits)
    {
        var (reply, calls, _) = await RunAgentTurnsAgainst(stream, limits, turns: 1);
        return (reply, calls);
    }

    /// <summary>Runs several turns on one agent against the same canned stream; returns the last reply and each request's payload.</summary>
    private async Task<(AgentModelReply Reply, int Calls, List<string> Payloads)> RunAgentTurnsAgainst(string stream, AgentTurnLimits limits, int turns)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var upstream = new InferenceFixture(HttpStatusCode.OK, stream, "text/event-stream");
        using var openRouter = new HttpClient(upstream);
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0,
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);
        var desktop = new OpenRouterChatService();
        desktop.SetManagedEndpoint(new Uri(new Uri(gateway.Urls.Single()), "v1").AbsoluteUri, LocalToken);
        var agent = new CloudAgentModel(desktop, OpenRouterChatService.AxiomManagedModelId, "Agent.", thinkingEnabled: true)
        {
            Delay = (_, _) => Task.CompletedTask,
            Limits = limits,
        };
        var payloads = new List<string>();
        AgentModelReply reply = null!;
        for (int i = 0; i < turns; i++)
        {
            reply = await agent.NextAsync("Build a wind tunnel simulator", Array.Empty<AgentExchange>(), timeout.Token);
            payloads.Add(upstream.Payload ?? string.Empty);
        }
        return (reply, upstream.Calls, payloads);
    }

    [Fact]
    public async Task AReplyThatIsOnlyLongThinkingIsHandedBackAsAPlanInsteadOfRetriedFromScratch()
    {
        // Owner run, 2026-12-17: the output limit ran out mid-thought, the turn came back empty and
        // was retried from scratch, repeating 7.5 minutes of planning.
        var (reply, calls) = await RunAgentTurnAgainst(ReasoningOnlyStream(6, 600),
            new AgentTurnLimits(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));

        Assert.Equal(1, calls);
        Assert.Null(reply.Call);
        Assert.Contains("did not call a tool", reply.ProtocolError);
        Assert.Contains("Where your thinking ended", reply.ProtocolError);
    }

    [Fact]
    public async Task ATurnThatThinksPastItsBudgetIsStoppedAndToldToAct()
    {
        var (reply, _) = await RunAgentTurnAgainst(ReasoningOnlyStream(40, 500),
            new AgentTurnLimits(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)) { ThinkingChars = 3_000 });

        Assert.Null(reply.Call);
        Assert.Contains("did not call a tool", reply.ProtocolError);
        Assert.True(reply.ProtocolError!.Length < CloudAgentModel.OverthinkPlanChars + 1_000);
    }

    [Fact]
    public async Task AfterAStepThatOnlyPlannedTheNextRequestGoesWithThinkingOff()
    {
        // Owner run, 2026-12-17: told "do not plan again" with thinking still on, the model planned
        // the same app from scratch twice more. The follow-up turn must leave it nothing to do but act.
        var (_, _, payloads) = await RunAgentTurnsAgainst(ReasoningOnlyStream(6, 600),
            new AgentTurnLimits(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)), turns: 2);

        using var first = JsonDocument.Parse(payloads[0]);
        using var second = JsonDocument.Parse(payloads[1]);
        Assert.True(first.RootElement.GetProperty("reasoning").TryGetProperty("enabled", out var on) ? on.GetBoolean() : true);
        Assert.False(second.RootElement.TryGetProperty("reasoning", out var off) && off.TryGetProperty("enabled", out var flag) && flag.GetBoolean());
        Assert.NotEqual(first.RootElement.GetProperty("reasoning").GetRawText(),
            second.RootElement.TryGetProperty("reasoning", out var r2) ? r2.GetRawText() : "none");
    }

    [Fact]
    public void WithToolsAttachedEveryProviderGetsMinutesBeforeTheFirstRealDelta()
    {
        // Owner run, 2026-12-17: OpenRouter steps writing a file were cut off at 45 s of keep-alives
        // and resent six times in a row; the custom endpoint already had the longer allowance.
        Assert.Equal(OpenRouterChatService.FirstContentTimeout(customTransport: true, hasTools: true),
            OpenRouterChatService.FirstContentTimeout(customTransport: false, hasTools: true));
        Assert.True(OpenRouterChatService.FirstContentTimeout(customTransport: false, hasTools: true) >= TimeSpan.FromMinutes(4));
        Assert.True(OpenRouterChatService.FirstContentTimeout(customTransport: false, hasTools: false) <= TimeSpan.FromMinutes(1));
    }

    private static string WriteFileStream(string path, int lines)
    {
        string content = string.Concat(Enumerable.Range(1, lines).Select(i => $"const line{i} = {i}; // a line of the simulator\n"));
        string args = JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = path, ["content"] = content });
        var sb = new System.Text.StringBuilder();
        // The first piece is large enough to hold 20+ whole lines, so a write stopped at once still has some to keep.
        for (int i = 0, size = 4_000; i < args.Length; i += size, size = 400)
        {
            string piece = args.Substring(i, Math.Min(size, args.Length - i));
            object call = i == 0
                ? new { index = 0, id = "call_w", type = "function", function = new { name = "write_file", arguments = piece } }
                : new { index = 0, function = new { arguments = piece } };
            sb.Append("data: ").Append(JsonSerializer.Serialize(new { id = "gen-w", choices = new[] { new { delta = new { tool_calls = new[] { call } }, index = 0 } } })).Append("\n\n");
        }
        sb.Append("data: {\"id\":\"gen-w\",\"choices\":[],\"usage\":{\"cost\":0.00005,\"prompt_tokens\":100,\"completion_tokens\":900}}\n\n");
        sb.Append("data: [DONE]\n\n");
        return sb.ToString();
    }

    /// <summary>Drops the last argument chunk, as a server does when max_tokens runs out mid-call.</summary>
    private static string WithoutLastArgumentChunk(string stream)
    {
        int last = stream.LastIndexOf("data: {\"id\":\"gen-w\",\"choices\":[{", StringComparison.Ordinal);
        int next = stream.IndexOf("\n\n", last, StringComparison.Ordinal) + 2;
        return stream[..last] + stream[next..];
    }

    [Fact]
    public async Task AFastModelWritingALargeFileIsNeverCut()
    {
        // Owner, 2026-12-17: a large, fast self-hosted model must not be held to a slow model's limits.
        string path = Path.Combine(Path.GetTempPath(), $"axiom-full-{Guid.NewGuid():N}", "simulator.js");
        var (reply, _) = await RunAgentTurnAgainst(WriteFileStream(path, 2_000),
            AgentTurnLimits.For(EffortLevel.Medium, selfHosted: true));

        Assert.Equal("write_file", reply.Call!.Tool);
        Assert.Equal(2_000, reply.Call.Arguments["content"].Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Null(reply.ObservationNote);
    }

    [Fact]
    public async Task AWriteCutOffByTheOutputLimitKeepsItsCompleteLines()
    {
        string path = Path.Combine(Path.GetTempPath(), $"axiom-limit-{Guid.NewGuid():N}", "simulator.js");
        var (reply, _) = await RunAgentTurnAgainst(WithoutLastArgumentChunk(WriteFileStream(path, 300)),
            new AgentTurnLimits(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
        Assert.Equal(path, reply.Call!.Arguments["path"]);
        Assert.All(reply.Call.Arguments["content"].TrimEnd('\n').Split('\n'), line => Assert.EndsWith("// a line of the simulator", line));

        Assert.Equal("write_file", reply.Call!.Tool);
        Assert.StartsWith("Partial:", reply.ObservationNote);
    }

    [Fact]
    public async Task ACutOffWriteIsNotSalvagedOverAnExistingFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"axiom-partial-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "app.js");
        File.WriteAllText(path, "the user's working file");
        try
        {
            var (reply, _) = await RunAgentTurnAgainst(WithoutLastArgumentChunk(WriteFileStream(path, 300)),
                new AgentTurnLimits(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));

            Assert.Null(reply.Call);
            Assert.Contains("cut off", reply.ProtocolError);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AfterOneOverthinkTheRestOfTheRunHasATightThinkingBudgetEvenWithThinkingAlreadyOff()
    {
        // Owner runs, 2026-12-17: at Medium thinking is already off on every request and the model
        // reasoned at length anyway, so "switch thinking off" alone changed nothing.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var upstream = new InferenceFixture(HttpStatusCode.OK, ReasoningOnlyStream(6, 600), "text/event-stream");
        using var openRouter = new HttpClient(upstream);
        await using var gateway = LocalGateway.Create(LocalToken, _database, port: 0,
            inference: new OpenRouterInference("openrouter-fixture", openRouter));
        await gateway.StartAsync(timeout.Token);
        var desktop = new OpenRouterChatService();
        desktop.SetManagedEndpoint(new Uri(new Uri(gateway.Urls.Single()), "v1").AbsoluteUri, LocalToken);
        var agent = new CloudAgentModel(desktop, OpenRouterChatService.AxiomManagedModelId, "Agent.", thinkingEnabled: false)
        {
            Delay = (_, _) => Task.CompletedTask,
            Limits = AgentTurnLimits.For(EffortLevel.Medium, selfHosted: true),
        };
        Assert.Equal(AgentTurnLimits.For(EffortLevel.Medium, true).ThinkingChars, agent.ThinkingBudgetChars());

        AgentModelReply reply = await agent.NextAsync("Build a wind tunnel simulator", Array.Empty<AgentExchange>(), timeout.Token);

        Assert.Contains("did not call a tool", reply.ProtocolError);
        Assert.Equal(CloudAgentModel.TightThinkingChars, agent.ThinkingBudgetChars());
    }

    [Fact]
    public void TheHandedBackThinkingIsWhereItEndedNotWhereItBegan()
    {
        // Owner run, 2026-12-17: handed the opening of its own plan ("which approach?"), the model
        // weighed the same options again on every step and never wrote a file.
        string thought = "Options: potential flow, or a grid solver? " + new string('.', 6_000) + " Decided: single index.html, potential flow, write it now.";
        string guidance = CloudAgentModel.OverthinkGuidance(thought);

        Assert.Contains("Decided: single index.html, potential flow, write it now.", guidance);
        Assert.DoesNotContain("Options: potential flow, or a grid solver?", guidance);
        Assert.True(guidance.Length < CloudAgentModel.OverthinkPlanChars + 1_000);
    }

    [Fact]
    public async Task ASelfHostedTurnIsNeverCutOffForThinkingAndAsksForLowThinkingEveryWayItCan()
    {
        // Owner run, 2026-12-17, 4:43 PM: cutting off a self-hosted turn left the server generating the
        // abandoned request, the next one queued behind it, and every later step slowed to a crawl.
        // A stand-in llama.cpp server: a template with a thinking switch, and a model that thinks anyway.
        var bodies = new List<string>();
        string stream = ReasoningOnlyStream(40, 500);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapGet("/props", () => Results.Content(
            "{\"default_generation_settings\":{\"n_ctx\":131072},\"chat_template\":\"{% if enable_thinking %}<think>{% endif %}\"}",
            "application/json"));
        app.MapGet("/v1/models", () => Results.Content("{\"data\":[{\"id\":\"inkling-test\"}]}", "application/json"));
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            string body = await reader.ReadToEndAsync();
            lock (bodies) bodies.Add(body);
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(stream);
        });
        await app.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var desktop = new OpenRouterChatService();
        desktop.SetCustomEndpoint(new Uri(new Uri(app.Urls.Single()), "v1").AbsoluteUri, "local-key", "inkling-test");
        await desktop.RefreshCustomEndpointMetadataAsync(timeout.Token, force: true);
        var agent = new CloudAgentModel(desktop, "inkling-test", "Agent.", thinkingEnabled: false)
        {
            Delay = (_, _) => Task.CompletedTask,
            Limits = new AgentTurnLimits(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)) { ThinkingChars = 3_000 },
        };
        Assert.True(desktop.IsCustomEndpointModel("inkling-test"));

        AgentModelReply reply = await agent.NextAsync("Build a wind tunnel simulator", Array.Empty<AgentExchange>(), timeout.Token);

        // The whole 20,000-character think was read (the server ended it, not Axiom), once, and
        // its ending came back to the model.
        Assert.Single(bodies);
        Assert.Contains("Where your thinking ended", reply.ProtocolError);
        Assert.Contains("Let me plan the simulator", reply.ProtocolError);
        using var sent = JsonDocument.Parse(bodies[0]);
        var kwargs = sent.RootElement.GetProperty("chat_template_kwargs");
        Assert.False(kwargs.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal("low", kwargs.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task ScreenshotsDoNotRewriteTheEarlierConversationUntilTheyPileUp()
    {
        // Owner run, 2026-12-20: each new screenshot dropped the oldest picture, which rewrote the
        // middle of the conversation; the self-hosted server then re-read everything after it and
        // those steps took about 7.5 minutes. Up to MaxKeptImages pictures, a request is the last
        // one plus the new step, so a server's cache of what it already read stays valid.
        var bodies = new List<string>();
        int call = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            string body = await reader.ReadToEndAsync();
            int n;
            lock (bodies) { bodies.Add(body); n = ++call; }
            context.Response.ContentType = "text/event-stream";
            object toolCall = new { index = 0, id = "call_" + n, type = "function", function = new { name = "take_screenshot", arguments = "{\"window\":\"page\"}" } };
            await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new { id = "g" + n, choices = new[] { new { delta = new { tool_calls = new[] { toolCall } }, index = 0 } } }) + "\n\n"
                + "data: {\"id\":\"g\",\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5},\"timings\":{\"prompt_n\":7,\"prompt_ms\":1500.5,\"cache_n\":3,\"predicted_n\":5,\"predicted_ms\":80}}\n\n"
                + "data: [DONE]\n\n");
        });
        await app.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var desktop = new OpenRouterChatService();
        desktop.SetCustomEndpoint(new Uri(new Uri(app.Urls.Single()), "v1").AbsoluteUri, "local-key", "vision-test", contextWindowTokens: 262_144, supportsImageInput: true);
        var agent = new CloudAgentModel(desktop, "vision-test", "Agent.", thinkingEnabled: false) { Delay = (_, _) => Task.CompletedTask };

        var history = new List<AgentExchange>();
        for (int step = 0; step < 7; step++)
        {
            AgentModelReply reply = await agent.NextAsync("Build a page and check it", history, timeout.Token);
            Assert.NotNull(reply.Call);
            history.Add(new AgentExchange(reply.Call!, "captured", step < 5 ? $"data:image/png;base64,QUJD{step}" : null));
        }

        static List<string> Messages(string body)
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
        }
        static int Images(string body) => System.Text.RegularExpressions.Regex.Matches(body, "QUJD").Count;
        bool StartsWithPrevious(int request)
        {
            List<string> before = Messages(bodies[request - 1]), after = Messages(bodies[request]);
            return after.Count > before.Count && before.SequenceEqual(after.Take(before.Count));
        }

        Assert.Equal(7, bodies.Count);
        // Pictures 1 to 4 arrive in requests 1 to 4: nothing earlier changes.
        for (int request = 1; request <= 4; request++)
            Assert.True(StartsWithPrevious(request), $"request {request} rewrote the earlier conversation");
        Assert.Equal(4, Images(bodies[4]));
        // The fifth leaves the newest earlier picture and itself; the dropped ones leave their notes.
        Assert.False(StartsWithPrevious(5));
        Assert.Equal(2, Images(bodies[5]));
        Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(bodies[5], "Visual observation attached").Count);
        // And the conversation is stable again from there.
        Assert.True(StartsWithPrevious(6));
        Assert.Equal(new ServerTimings(7, 1500.5, 3, 5, 80), desktop.LastTokenUsage?.Timings);
    }

    [Fact]
    public void ThinkingBudgetsGrowWithEffortAndUltraIsUnlimited()
    {
        Assert.True(AgentTurnLimits.For(EffortLevel.Light, true).ThinkingChars < AgentTurnLimits.For(EffortLevel.Medium, true).ThinkingChars);
        Assert.True(AgentTurnLimits.For(EffortLevel.Medium, true).ThinkingChars < AgentTurnLimits.For(EffortLevel.High, true).ThinkingChars);
        Assert.Equal(0, AgentTurnLimits.For(EffortLevel.Ultra, true).ThinkingChars);
    }

    private sealed class InferenceFixture(HttpStatusCode status, string body, string mediaType) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Payload { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://openrouter.ai/api/v1/chat/completions", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer openrouter-fixture", request.Headers.Authorization?.ToString());
            Calls++;
            Payload = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType)
            };
        }
    }

    private sealed class StripeInvoicesFixture : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("api.stripe.com", request.RequestUri?.Host);
            Assert.Equal("Bearer sk_test_fixture", request.Headers.Authorization?.ToString());
            if (request.RequestUri?.AbsolutePath == "/v1/billing_portal/sessions")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                string form = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Contains("customer=cus_fixture", form);
                Assert.Contains("configuration=bpc_fixture", form);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { livemode = false, url = "https://billing.stripe.com/p/session/test_fixture" })
                };
            }
            Assert.Equal("https://api.stripe.com/v1/invoices?customer=cus_fixture&status=paid&limit=20",
                request.RequestUri?.AbsoluteUri);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var json = JsonSerializer.Serialize(new
            {
                data = new[] { new
                {
                    id = "in_fixture", livemode = false, status = "paid", customer = "cus_fixture",
                    billing_reason = "subscription_create",
                    parent = new { subscription_details = new { subscription = "sub_fixture" } },
                    lines = new { data = new[] { new
                    {
                        period = new { start = now - 60, end = now + 2_592_000 },
                        parent = new { subscription_item_details = new { proration = false } },
                        pricing = new { price_details = new { price = "price_fixture" } }
                    } } }
                } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class StripeProvisioningFixture : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("api.stripe.com", request.RequestUri?.Host);
            Assert.Equal("Bearer sk_test_fixture", request.Headers.Authorization?.ToString());
            Assert.Contains("fixture-run", request.Headers.GetValues("Idempotency-Key").Single());
            string form = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Contains("metadata[axiom_sandbox_run]=fixture-run", form);
            string id;
            switch (request.RequestUri?.AbsolutePath)
            {
                case "/v1/prices":
                    Assert.Contains("unit_amount=900", form);
                    Assert.Contains("currency=usd", form);
                    Assert.Contains("recurring[interval]=month", form);
                    id = "price_fixture";
                    break;
                case "/v1/customers":
                    id = "cus_fixture";
                    break;
                case "/v1/billing_portal/configurations":
                    Assert.Contains("features[subscription_cancel][mode]=at_period_end", form);
                    id = "bpc_fixture";
                    break;
                default:
                    throw new InvalidOperationException("Unexpected Stripe provisioning request.");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id, livemode = false })
            };
        }
    }
}
