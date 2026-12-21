using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AxiomSubscriptionGateway;
using Xunit;

namespace Malx_AI.Tests;

public sealed partial class AxiomAccountGatewayTests
{
    private static readonly string DeviceA = new('a', 64);
    private static readonly string DeviceB = new('b', 64);
    private static readonly string DeviceC = new('c', 64);

    private AxiomAccount NewAccount(AxiomAccountStore store, string email)
    {
        string code = store.IssueCode(email)!;
        var session = store.CompleteSignIn(email, code)!;
        return store.Authenticate(session.Token)!;
    }

    private AllowanceLedger LedgerFor(TimeProvider clock, string accountId)
        => new AllowanceLedger(_database, 0, "account-gateway", clock,
            AccountGateway.SessionAllowanceMicros, AccountGateway.WeeklyAllowanceMicros).ForAccount(accountId);

    [Fact]
    public void FreeTrialIsGrantedOncePerAccountEmailAndComputer()
    {
        var clock = new FixedClock { Now = new DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero) };
        var store = new AxiomAccountStore(_database, clock);
        var trials = new FreeTrialStore(_database, new FreeTrialOptions(1_000_000), clock);
        var jane = NewAccount(store, "jane.doe@gmail.com");
        var alias = NewAccount(store, "janedoe+more@gmail.com");
        var other = NewAccount(store, "other@example.com");

        var janeLedger = LedgerFor(clock, jane.Id);
        Assert.True(trials.GetState(jane, janeLedger).Eligible);
        var granted = trials.Claim(jane, DeviceA, janeLedger);
        Assert.Equal(TrialClaimStatus.Granted, granted.Status);
        Assert.Equal(clock.Now.AddDays(30), granted.EndsAt);
        Assert.Equal(1_000_000, janeLedger.GetBalance().AvailableMicros);
        Assert.True(AllowanceLedger.IsTrialPeriodId(janeLedger.GetActivePeriodId()));
        Assert.False(janeLedger.HasPaidPeriod());

        Assert.Equal(TrialClaimStatus.AlreadyClaimed, trials.Claim(jane, DeviceB, janeLedger).Status);
        Assert.Equal(TrialClaimStatus.EmailAlreadyClaimed, trials.Claim(alias, DeviceB, LedgerFor(clock, alias.Id)).Status);
        Assert.Equal(TrialClaimStatus.DeviceAlreadyClaimed, trials.Claim(other, DeviceA, LedgerFor(clock, other.Id)).Status);
        Assert.Equal(TrialClaimStatus.InvalidDevice, trials.Claim(other, "not-a-device-key", LedgerFor(clock, other.Id)).Status);
        Assert.Equal(TrialClaimStatus.Granted, trials.Claim(other, DeviceB, LedgerFor(clock, other.Id)).Status);
        Assert.Equal((2, 2_000_000L), trials.Totals());

        var state = trials.GetState(jane, janeLedger);
        Assert.True(state.Claimed);
        Assert.True(state.Active);
        Assert.False(state.Eligible);

        clock.Now = clock.Now.AddDays(31);
        Assert.False(trials.GetState(jane, janeLedger).Active);
        Assert.Equal(0, janeLedger.GetBalance().AllowanceMicros);
    }

    [Fact]
    public void FreeTrialRespectsDailyAndTotalCapsAndStaysOffByDefault()
    {
        var clock = new FixedClock { Now = new DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero) };
        var store = new AxiomAccountStore(_database, clock);
        var off = new FreeTrialStore(_database, FreeTrialOptions.Disabled, clock);
        var first = NewAccount(store, "one@example.com");
        Assert.Equal(TrialClaimStatus.Disabled, off.Claim(first, DeviceA, LedgerFor(clock, first.Id)).Status);
        Assert.False(off.GetState(first, LedgerFor(clock, first.Id)).Offered);

        var capped = new FreeTrialStore(_database, new FreeTrialOptions(1_000_000, MaxGrantsPerDay: 1, TotalBudgetMicros: 2_000_000), clock);
        var second = NewAccount(store, "two@example.com");
        var third = NewAccount(store, "three@example.com");
        Assert.Equal(TrialClaimStatus.Granted, capped.Claim(first, DeviceA, LedgerFor(clock, first.Id)).Status);
        Assert.Equal(TrialClaimStatus.DailyLimitReached, capped.Claim(second, DeviceB, LedgerFor(clock, second.Id)).Status);

        clock.Now = clock.Now.AddDays(1).AddMinutes(1);
        Assert.Equal(TrialClaimStatus.Granted, capped.Claim(second, DeviceB, LedgerFor(clock, second.Id)).Status);
        clock.Now = clock.Now.AddDays(1).AddMinutes(1);
        Assert.Equal(TrialClaimStatus.BudgetExhausted, capped.Claim(third, DeviceC, LedgerFor(clock, third.Id)).Status);
    }

    [Fact]
    public void PayingEndsTheFreeTrialAndPaidAccountsCannotClaimOne()
    {
        var clock = new FixedClock { Now = new DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero) };
        var store = new AxiomAccountStore(_database, clock);
        var trials = new FreeTrialStore(_database, new FreeTrialOptions(1_000_000), clock);
        var trialUser = NewAccount(store, "trial@example.com");
        var ledger = LedgerFor(clock, trialUser.Id);
        Assert.Equal(TrialClaimStatus.Granted, trials.Claim(trialUser, DeviceA, ledger).Status);
        Assert.Equal(ReserveStatus.Reserved, ledger.TryReserveDetailed("trial-request", 200_000).Status);
        Assert.Equal(0, ledger.CountActivePaidAccounts());

        // The invoice period started a minute before the trial claim (webhook arrived late).
        long paidStart = clock.Now.AddMinutes(-1).ToUnixTimeSeconds();
        Assert.True(ledger.TryGrantPeriod("in_paid", paidStart, clock.Now.AddDays(30).ToUnixTimeSeconds(), 5_250_000));
        Assert.Equal("in_paid", ledger.GetActivePeriodId());
        Assert.Equal(5_250_000, ledger.GetBalance().AvailableMicros);
        Assert.True(ledger.TrySettle("trial-request", 150_000));
        Assert.Equal(1, ledger.CountActivePaidAccounts());
        Assert.False(ledger.TryGrantPeriod("in_paid", paidStart, clock.Now.AddDays(30).ToUnixTimeSeconds(), 5_250_000));

        var subscriber = NewAccount(store, "subscriber@example.com");
        var subscriberLedger = LedgerFor(clock, subscriber.Id);
        Assert.True(subscriberLedger.TryGrantPeriod("in_sub", clock.Now.ToUnixTimeSeconds(), clock.Now.AddDays(30).ToUnixTimeSeconds(), 5_250_000));
        Assert.False(trials.GetState(subscriber, subscriberLedger).Eligible);
        Assert.Equal(TrialClaimStatus.NotNeeded, trials.Claim(subscriber, DeviceB, subscriberLedger).Status);
    }

    [Theory]
    [InlineData("Jane.Doe+axiom@GMAIL.com", "janedoe@gmail.com")]
    [InlineData("jane.doe@googlemail.com", "janedoe@gmail.com")]
    [InlineData("first.last+tag@example.com", "first.last@example.com")]
    [InlineData("not-an-email", null)]
    public void TrialEmailKeyFoldsCommonAliases(string email, string? expected)
        => Assert.Equal(expected, FreeTrialStore.CanonicalEmail(email));

    [Fact]
    public void TrialOptionsAreOffUnlessConfiguredAndCapTheCredit()
    {
        Assert.False(FreeTrialOptions.Parse(null, null, null, null).Enabled);
        Assert.False(FreeTrialOptions.Parse("0", null, null, null).Enabled);
        var options = FreeTrialOptions.Parse("1000000", "14", "40", "50000000");
        Assert.Equal(new FreeTrialOptions(1_000_000, 14, 40, 50_000_000), options);
        Assert.Throws<InvalidOperationException>(() => FreeTrialOptions.Parse("9000000", null, null, null));
    }

    [Fact]
    public void TrialDeviceKeyIsAStableOneWayHash()
    {
        string? key = AxiomTrialDevice.ComputeKey("4C4C4544-0042-3510-8051-B4C04F4E3732");
        Assert.NotNull(key);
        Assert.True(FreeTrialStore.IsValidDeviceKey(key));
        Assert.Equal(key, AxiomTrialDevice.ComputeKey(" 4c4c4544-0042-3510-8051-b4c04f4e3732 "));
        Assert.DoesNotContain("4c4c4544", key, StringComparison.OrdinalIgnoreCase);
        Assert.Null(AxiomTrialDevice.ComputeKey("  "));
    }

    [Fact]
    public async Task DesktopStartsTheFreeTrialAndChatsThroughTheGateway()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // hang guard; full runs under load are slow
        var mail = new MailFixture();
        var stripeFixture = new StripeFixture();
        var providerFixture = new ProviderFixture();
        var clock = new FixedClock { Now = new DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero) };
        using var stripeHttp = new HttpClient(stripeFixture);
        using var providerHttp = new HttpClient(providerFixture);
        await using var gateway = AccountGateway.Create(
            new AccountGatewayOptions(_database, "price_fixture", Signer, null, FreeTrial: new FreeTrialOptions(1_000_000)),
            mail, new StripeTestCheckout("sk_test_fixture", stripeHttp),
            new OpenRouterInference("openrouter-fixture", providerHttp), port: 0, clock: clock);
        await gateway.StartAsync(timeout.Token);

        string v1Url = new Uri(new Uri(gateway.Urls.Single()), "v1").AbsoluteUri;
        var accountClient = new AxiomAccountClient(AxiomAccountClient.ParseEndpoint(v1Url)!);
        Assert.Equal(HttpStatusCode.Accepted, await accountClient.RequestCodeAsync("trial@example.com", timeout.Token));
        var session = (await accountClient.SignInAsync("trial@example.com", mail.Codes["trial@example.com"], timeout.Token))!;

        var desktop = new OpenRouterChatService();
        desktop.SetManagedEndpoint(v1Url, session.Token);
        var before = await desktop.ReadAxiomSubscriptionAsync();
        Assert.NotNull(before?.Trial);
        Assert.True(before!.Trial!.Eligible);
        Assert.Equal(1_000_000, before.Trial.AllowanceMicros);
        Assert.Equal(0, before.Balance.AllowanceMicros);

        using var http = new HttpClient { BaseAddress = new Uri(gateway.Urls.Single()) };
        async Task<HttpStatusCode> ChatAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            request.Content = JsonContent.Create(new { model = LocalGateway.Model, messages = new[] { new { role = "user", content = "Hi" } } });
            using var response = await http.SendAsync(request, timeout.Token);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.PaymentRequired, await ChatAsync());
        string deviceKey = AxiomTrialDevice.ComputeKey("fixture-machine")!;
        var started = await desktop.StartAxiomTrialAsync(deviceKey);
        Assert.True(started.Granted);
        var again = await desktop.StartAxiomTrialAsync(deviceKey);
        Assert.False(again.Granted);
        Assert.Equal("trial_already_used", again.ErrorCode);

        Assert.Equal(HttpStatusCode.OK, await ChatAsync());
        var during = await desktop.ReadAxiomSubscriptionAsync();
        Assert.Equal("trial", during!.BillingStatus);
        Assert.True(during.Trial!.Active);
        Assert.Equal(1_000_000, during.Balance.AllowanceMicros);
        Assert.True(during.Balance.AvailableMicros < 1_000_000);

        // Subscribing stays possible during the trial.
        var checkout = await desktop.CreateAxiomSubscriptionLinkDetailedAsync(portal: false);
        Assert.True(checkout.Url is not null, $"{checkout.StatusCode} {checkout.ErrorCode} {checkout.ErrorMessage}");
    }
}
