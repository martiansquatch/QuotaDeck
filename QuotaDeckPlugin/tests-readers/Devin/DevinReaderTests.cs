namespace QuotaDeck.Readers.Tests.Devin;

using System.Net;
using System.Text.Json;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Devin;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// The reader behaviour of Codenotch <c>Sources/Providers/DevinLocalProvider.swift</c>
/// (<c>fetchSnapshot()</c>, lines 41-76) with the provider cases of
/// <c>Tests/DevinUsageTests.swift</c> (lines 139-217) on <see cref="DevinEndpoint"/>, the
/// counterpart of the Swift <c>DevinEndpoint</c> URLProtocol stub. Every test runs in a temp home,
/// so neither the developer's Desktop store nor their CLI file is ever read.
/// </summary>
public class DevinReaderTests
{
    private static readonly DateTimeOffset Now = DevinTestReader.Now;

    [Fact]
    public async Task TheRequestIsCodenotchsGetUserStatusCall()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);

        await DevinTestReader.Create(home.Root, endpoint).FetchAsync(Freshness.Standard);

        var request = Assert.Single(endpoint.Requests);
        Assert.Equal(DevinReader.UserStatusUrl, request.Url);
        Assert.Equal(
            "https://server.self-serve.windsurf.com/exa.seat_management_pb.SeatManagementService/GetUserStatus",
            request.Url);
        Assert.Equal("POST", request.Method);
        Assert.Equal("1", request.Headers.Header("Connect-Protocol-Version"));
        Assert.StartsWith("application/json", request.Headers.Header("Content-Type"));
        Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);

        using var body = JsonDocument.Parse(request.Body!);
        var metadata = body.RootElement.GetProperty("metadata");
        Assert.Equal("test-only-key", metadata.GetProperty("apiKey").GetString());
        Assert.Equal("windsurf", metadata.GetProperty("ideName").GetString());
        Assert.Equal("1.108.2", metadata.GetProperty("ideVersion").GetString());
        Assert.Equal("windsurf", metadata.GetProperty("extensionName").GetString());
        Assert.Equal("1.108.2", metadata.GetProperty("extensionVersion").GetString());
        Assert.Equal("en", metadata.GetProperty("locale").GetString());
        Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal(6, metadata.EnumerateObject().Count());
    }

    [Fact]
    public async Task A200ReadingIsOfficialWithDailyLeadingAndWeeklySecond()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);
        var clock = new FakeClock(Now);

        var snapshot = await DevinTestReader.Create(home.Root, endpoint, clock: clock).FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.Equal(Fidelity.Official, snapshot.Fidelity);
        Assert.Equal("devin", snapshot.Id);
        Assert.Equal("Devin", snapshot.DisplayName);
        Assert.Equal(new[] { "daily", "weekly", "overage" }, snapshot.Windows.Select(window => window.Id));
        Assert.Equal("daily", snapshot.HeadlineId);
        Assert.Equal("weekly", snapshot.WeeklyId);
        Assert.Equal(0.01, snapshot.UsedFraction!.Value, precision: 5);
        Assert.Equal(0.50, snapshot.WeeklyFraction);
        Assert.Equal("user@example.com", snapshot.AccountLabel);
        Assert.Null(snapshot.Plan);
        Assert.Equal(clock.Now, snapshot.FetchedAt);
    }

    [Fact]
    public async Task AHiddenDailyQuotaHandsTheHeadlineToTheFirstWindow()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(
            HttpStatusCode.OK,
            """{"userStatus":{"planStatus":{"hideDailyQuota":true,"weeklyQuotaRemainingPercent":30}}}""");

        var snapshot = await DevinTestReader.Create(home.Root, endpoint).FetchAsync(Freshness.Standard);

        Assert.Equal("weekly", snapshot.HeadlineId);
        Assert.Equal(0.70, snapshot.UsedFraction!.Value, precision: 5);

        // The weekly figure does not repeat the headline's own window.
        Assert.Null(snapshot.WeeklyWindow);
    }

    [Fact]
    public async Task RefreshFetchesChangedUsageInsteadOfLocalCache()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded.Replace(":99", ":98"));
        var reader = DevinTestReader.Create(home.Root, endpoint);

        var first = await reader.FetchAsync(Freshness.Standard);
        var second = await reader.FetchAsync(Freshness.Standard);

        Assert.Equal(0.01, first.UsedFraction!.Value, precision: 5);
        Assert.Equal(0.02, second.UsedFraction!.Value, precision: 5);
        Assert.Equal(ProviderStatusKind.Ok, second.Status.Kind);
        Assert.Equal(2, endpoint.RequestCount);
    }

    /// <summary>
    /// The Swift provider throws <c>badResponse(503)</c> so the store's stale-reading handling
    /// decides; here that handling is <see cref="UsageReaderBase"/>'s. The failure never reads the
    /// Desktop store's cached plan info as a fresh Ok: a reader with no memory shows the error, and
    /// one with a kept reading shows that network reading, marked stale once it is old.
    /// </summary>
    [Fact]
    public async Task NetworkFailureDoesNotReturnStaleSQLiteQuotaAsOk()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();

        var cold = new DevinEndpoint();
        cold.Respond(HttpStatusCode.ServiceUnavailable);
        var failed = await DevinTestReader.Create(home.Root, cold).FetchAsync(Freshness.Standard);
        Assert.Equal(ProviderStatusKind.Error, failed.Status.Kind);
        Assert.Equal("HTTP 503", failed.Status.Message);
        Assert.Empty(failed.Windows);

        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);
        endpoint.Respond(HttpStatusCode.ServiceUnavailable);
        var clock = new FakeClock(Now);
        var reader = DevinTestReader.Create(home.Root, endpoint, clock: clock);

        var first = await reader.FetchAsync(Freshness.Standard);
        clock.Advance(TimeSpan.FromMinutes(16));
        var kept = await reader.FetchAsync(Freshness.Standard);

        Assert.Equal(2, endpoint.RequestCount);
        Assert.Equal(ProviderStatusKind.Stale, kept.Status.Kind);
        Assert.Equal(first.FetchedAt, kept.Status.StaleSince);
        Assert.Equal(0.01, kept.UsedFraction!.Value, precision: 5);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ProviderStatusKind.NeedsAuth)]
    [InlineData(HttpStatusCode.Forbidden, ProviderStatusKind.AccessDenied)]
    public async Task AuthenticationErrorsReadAsTheirStatuses(HttpStatusCode code, ProviderStatusKind expected)
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(code);

        var snapshot = await DevinTestReader.Create(home.Root, endpoint).FetchAsync(Freshness.Standard);

        Assert.Equal(expected, snapshot.Status.Kind);
        Assert.Equal(1, endpoint.RequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    [InlineData(HttpStatusCode.Found, "HTTP 302")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "HTTP 307")]
    public async Task OtherStatusesAndRedirectsReadAsBadResponses(HttpStatusCode code, string message)
    {
        // DevinRedirectPolicy refuses every redirect, so the 3xx itself is the answer.
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(code, "{}", ("Location", "https://example.test/elsewhere"));

        var snapshot = await DevinTestReader.Create(home.Root, endpoint).FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Error, snapshot.Status.Kind);
        Assert.Equal(message, snapshot.Status.Message);
        Assert.Equal(1, endpoint.RequestCount);
    }

    [Fact]
    public async Task AnUnreadableOrEmptyBodyIsABadResponseNotNothingMetered()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.OK, "not json");
        endpoint.Respond(HttpStatusCode.OK, """{"userStatus":{"planStatus":{}}}""");
        var reader = DevinTestReader.Create(home.Root, endpoint);

        var unreadable = await reader.FetchAsync(Freshness.Standard);
        var empty = await reader.FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Error, unreadable.Status.Kind);
        Assert.Equal("HTTP 0", unreadable.Status.Message);
        Assert.Equal(ProviderStatusKind.Error, empty.Status.Kind);
        Assert.Equal("HTTP 0", empty.Status.Message);
    }

    /// <summary>
    /// <c>testAuthenticationErrorsAndRateLimit</c>'s 429 half: the second fetch inside the wait is
    /// answered without a request.
    /// </summary>
    [Fact]
    public async Task ARateLimitHoldsTheNextFetchWithoutARequest()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.TooManyRequests);
        var store = new InMemoryReaderStateStore();
        var clock = new FakeClock(Now);
        var reader = DevinTestReader.Create(home.Root, endpoint, store, clock);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var snapshot = await reader.FetchAsync(Freshness.Standard);
            Assert.Equal(ProviderStatusKind.Stale, snapshot.Status.Kind);
        }

        Assert.Equal(1, endpoint.RequestCount);
        Assert.Equal(Now.AddSeconds(60), store.LoadBackoffUntil("devin"));
    }

    /// <summary>
    /// Devin waits flat (DevinLocalProvider.swift:62-66): a second 429 in a row is another minute,
    /// never the ladder's two.
    /// </summary>
    [Fact]
    public async Task ConsecutiveRateLimitsStayFlat()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.TooManyRequests);
        endpoint.Respond(HttpStatusCode.TooManyRequests);
        var store = new InMemoryReaderStateStore();
        var clock = new FakeClock(Now);
        var reader = DevinTestReader.Create(home.Root, endpoint, store, clock);

        await reader.FetchAsync(Freshness.Standard);
        Assert.Equal(Now.AddSeconds(60), store.LoadBackoffUntil("devin"));

        clock.Advance(61);
        await reader.FetchAsync(Freshness.Standard);
        Assert.Equal(Now.AddSeconds(61 + 60), store.LoadBackoffUntil("devin"));
        Assert.Equal(2, endpoint.RequestCount);
    }

    [Theory]
    [InlineData("10", 60)]
    [InlineData("300", 300)]
    [InlineData("120.5", 120.5)]
    [InlineData("Infinity", 60)]
    [InlineData("soon", 60)]
    [InlineData("Wed, 21 Oct 2026 07:28:00 GMT", 60)]
    public async Task TheRetryHintIsAFloorRaiserInSecondsOnly(string retryAfter, double expectedSeconds)
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.TooManyRequests, string.Empty, ("Retry-After", retryAfter));
        var store = new InMemoryReaderStateStore();
        var reader = DevinTestReader.Create(home.Root, endpoint, store, new FakeClock(Now));

        await reader.FetchAsync(Freshness.Standard);

        Assert.Equal(Now.AddSeconds(expectedSeconds), store.LoadBackoffUntil("devin"));
    }

    [Fact]
    public void TheDelayRuleMatchesTheSwiftBranch()
    {
        Assert.Equal(60, DevinReader.RateLimitDelaySeconds(null));
        Assert.Equal(60, DevinReader.RateLimitDelaySeconds("0"));
        Assert.Equal(60, DevinReader.RateLimitDelaySeconds("-30"));
        Assert.Equal(60, DevinReader.RateLimitDelaySeconds("NaN"));
        Assert.Equal(90, DevinReader.RateLimitDelaySeconds("90"));
        Assert.Equal(Backoff.MaxHintSeconds, DevinReader.RateLimitDelaySeconds("1e300"));
    }

    [Fact]
    public async Task ASuccessAfterTheWaitClearsTheDeadline()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.TooManyRequests);
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);
        var store = new InMemoryReaderStateStore();
        var clock = new FakeClock(Now);
        var reader = DevinTestReader.Create(home.Root, endpoint, store, clock);

        await reader.FetchAsync(Freshness.Standard);
        clock.Advance(61);
        var released = await reader.FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Ok, released.Status.Kind);
        Assert.Null(store.LoadBackoffUntil("devin"));
    }

    [Fact]
    public async Task MissingAuthenticationDoesNotMakeANetworkRequest()
    {
        using var home = new DevinTestHome();
        var endpoint = new DevinEndpoint();

        var snapshot = await DevinTestReader.Create(home.Root, endpoint).FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.NeedsAuth, snapshot.Status.Kind);
        Assert.Equal(0, endpoint.RequestCount);
    }

    /// <summary>
    /// When the Desktop database is absent, the CLI credentials file is the fallback. A valid key
    /// there must produce a snapshot, not needsAuth.
    /// </summary>
    [Fact]
    public async Task CliCredentialsAreUsedWhenTheDesktopDatabaseIsAbsent()
    {
        using var home = new DevinTestHome();
        home.WriteCli("windsurf_api_key = \"devin-session-token$test-key\"");
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);

        var snapshot = await DevinTestReader.Create(home.Root, endpoint).FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.Equal(1, endpoint.RequestCount);
        Assert.Null(snapshot.AccountLabel);
        using var body = JsonDocument.Parse(endpoint.Requests[0].Body!);
        Assert.Equal(
            "devin-session-token$test-key",
            body.RootElement.GetProperty("metadata").GetProperty("apiKey").GetString());
    }

    [Fact]
    public async Task TheSessionIsRereadOnEveryFetch()
    {
        using var home = new DevinTestHome();
        home.WriteCli("windsurf_api_key = \"first-key\"");
        var endpoint = new DevinEndpoint();
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);
        endpoint.Respond(HttpStatusCode.OK, DevinTestReader.Recorded);
        var reader = DevinTestReader.Create(home.Root, endpoint);

        await reader.FetchAsync(Freshness.Standard);
        home.WriteCli("windsurf_api_key = \"rotated-key\"");
        await reader.FetchAsync(Freshness.Standard);

        var keys = endpoint.Requests
            .Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("metadata").GetProperty("apiKey").GetString())
            .ToList();
        Assert.Equal(new[] { "first-key", "rotated-key" }, keys);
    }

    [Fact]
    public void TheRequestBodyEscapesTheKeyAsJson()
    {
        using var body = JsonDocument.Parse(DevinReader.RequestBody("quote\"and\\slash"));

        Assert.Equal("quote\"and\\slash", body.RootElement.GetProperty("metadata").GetProperty("apiKey").GetString());
    }
}
