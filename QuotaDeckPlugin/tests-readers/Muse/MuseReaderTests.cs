namespace QuotaDeck.Readers.Tests.Muse;

using System.Net;
using System.Text.Json;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Muse;
using QuotaDeck.Readers.Tests.Claude;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// The reader behaviour of Codenotch <c>Sources/Providers/MuseLocalProvider.swift</c>
/// (<c>fetchSnapshot()</c> and <c>fetchQuota(apiKey:)</c>): the request contract, the HTTP
/// mapping, the near-exhausted clamp, the flat 429 wait and the spent-week block. Ported from
/// <c>Tests/MuseUsageTests.swift</c> (<c>MuseQuotaFetchTests</c>, <c>MuseLocalProviderTests</c>),
/// with <see cref="MuseEndpoint"/> standing in for the URLProtocol stub.
/// </summary>
public sealed class MuseReaderTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly MuseTempHome _home = new();
    private readonly FakeKeychain _keychain = new();
    private readonly MuseEndpoint _endpoint = new();
    private readonly InMemoryReaderStateStore _store = new();
    private readonly FakeClock _clock = new(Now);

    public void Dispose() => this._home.Dispose();

    private MuseReader Reader(ReaderConfig? config = null) =>
        new(
            MuseFixtures.Context(this._endpoint, this._store, this._clock, config: config),
            this._home.Root,
            this._keychain);

    private void SignIn(string apiKey = "test-key") =>
        this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret(apiKey), Now, MuseFixtures.Account);

    [Fact]
    public async Task FetchesPercentWindows()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.OK, MuseFixtures.QuotaSse);

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.Equal("muse", snapshot.Id);
        Assert.Equal("Muse", snapshot.DisplayName);
        Assert.Equal(Fidelity.Official, snapshot.Fidelity);
        Assert.Equal(new[] { "window", "weekly" }, snapshot.Windows.Select(window => window.Id));
        Assert.Equal("window", snapshot.HeadlineId);
        Assert.Equal("weekly", snapshot.WeeklyId);
        Assert.Equal("34%", snapshot.HeadlineText());
        Assert.Equal(0.12, snapshot.WeeklyFraction);
        Assert.Null(snapshot.Block);
        Assert.Equal(Now, snapshot.FetchedAt);
        Assert.Single(this._endpoint.Requests);
    }

    /// <summary>
    /// The quota poll stays minimal: a one-word prompt, the smallest accepted output, streamed so
    /// the usage frame arrives — the assertions of Swift's <c>MuseEndpoint.startLoading()</c>.
    /// </summary>
    [Fact]
    public async Task TheRequestIsTheMinimalStreamingCall()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.OK, MuseFixtures.QuotaSse);

        await this.Reader().FetchAsync(Freshness.Standard);

        var request = Assert.Single(this._endpoint.Requests);
        Assert.Equal("https://api.meta.ai/v1/responses", request.Url);
        Assert.Equal("POST", request.Method);
        Assert.Equal("Bearer test-key", request.Header("Authorization"));
        Assert.Equal("application/json", request.Header("Content-Type"));
        Assert.Equal("text/event-stream", request.Header("Accept"));
        Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);

        using var body = JsonDocument.Parse(request.Body!);
        var root = body.RootElement;
        Assert.Equal("muse-spark-1.3", root.GetProperty("model").GetString());
        Assert.Equal(16, root.GetProperty("max_output_tokens").GetInt32());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal("minimal", root.GetProperty("reasoning").GetProperty("effort").GetString());
        var input = Assert.Single(root.GetProperty("input").EnumerateArray());
        Assert.Equal("message", input.GetProperty("type").GetString());
        Assert.Equal("user", input.GetProperty("role").GetString());
        Assert.Equal("ok", input.GetProperty("content").GetString());
    }

    [Fact]
    public async Task TheAccountLabelComesFromTheLoginRecord()
    {
        this.SignIn();
        this._home.Write(
            ".config/muse/auth.json",
            """{"schema_version":2,"providers":{"meta":{"mechanism":"oauth","user_full_name":"Ada","user_email":"ada@example.com"}}}""");
        this._endpoint.Respond(HttpStatusCode.OK, MuseFixtures.QuotaSse);

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal("ada@example.com", snapshot.AccountLabel);
    }

    [Fact]
    public async Task ExhaustedWeeklyBlocksTheFiveHourRing()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.OK, MuseFixtures.Sse(windowPercent: 20, weeklyPercent: 100));

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        // A spent week leaves the 5-hour allowance unusable: the ring must not read green, while
        // the headline keeps its own 5-hour figure.
        Assert.Equal("20%", snapshot.HeadlineText());
        var block = Assert.IsType<UsageBlock>(snapshot.Block);
        Assert.Equal("Weekly limit reached", block.Reason);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1790553600), block.ResetsAt);
    }

    /// <summary>
    /// About 1% left or less is, in practice, empty: the account already refuses calls there, so
    /// the window reads fully used rather than a stuck 99% (MuseLocalProvider.swift:56-67).
    /// </summary>
    [Fact]
    public async Task ANearlySpentWindowReadsAsSpent()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.OK, MuseFixtures.Sse(windowPercent: 99.2, weeklyPercent: 98.9));

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(1, Assert.Single(snapshot.Windows, window => window.Id == "window").UsedFraction);
        Assert.Equal(0.989, Assert.Single(snapshot.Windows, window => window.Id == "weekly").UsedFraction!.Value, precision: 6);
        Assert.Null(snapshot.Block);
    }

    [Fact]
    public async Task MissingCredentialNeedsAuthWithoutARequest()
    {
        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.NeedsAuth, snapshot.Status.Kind);
        Assert.Empty(this._endpoint.Requests);
    }

    /// <summary>
    /// The key rotated under us: the reading ages rather than vanishing, and the held copy is
    /// dropped so the next fetch reads the CLI's re-minted key.
    /// </summary>
    [Fact]
    public async Task UnauthorizedForgetsTheKeyAndReadsAsStale()
    {
        this.SignIn("old-key");
        this._endpoint.Respond(HttpStatusCode.OK, MuseFixtures.QuotaSse);
        this._endpoint.Respond(HttpStatusCode.Unauthorized, "{}");
        this._endpoint.Respond(HttpStatusCode.OK, MuseFixtures.QuotaSse);
        var reader = this.Reader();

        var first = await reader.FetchAsync(Freshness.Standard);
        Assert.Equal(ProviderStatusKind.Ok, first.Status.Kind);

        var rejected = await reader.FetchAsync(Freshness.FromSource);
        Assert.Equal(ProviderStatusKind.Ok, rejected.Status.Kind);
        Assert.Equal("34%", rejected.HeadlineText());
        Assert.Null(this._store.LoadBackoffUntil("muse"));

        this._clock.Advance(TimeSpan.FromMinutes(20));
        this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("new-key"), Now.AddMinutes(1), MuseFixtures.Account);
        var renewed = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Ok, renewed.Status.Kind);
        Assert.Equal(
            new[] { "Bearer old-key", "Bearer old-key", "Bearer new-key" },
            this._endpoint.Requests.Select(request => request.Header("Authorization")));
        Assert.Equal(2, this._keychain.ReadCount);
    }

    [Fact]
    public async Task UnauthorizedWithNothingRememberedIsStale()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.Unauthorized, "{}");

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Stale, snapshot.Status.Kind);
        Assert.Empty(snapshot.Windows);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "HTTP 403")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task OtherFailuresAreBadResponses(HttpStatusCode status, string message)
    {
        this.SignIn();
        this._endpoint.Respond(status, "{}");

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Error, snapshot.Status.Kind);
        Assert.Equal(message, snapshot.Status.Message);
    }

    [Theory]
    [InlineData("event: response.created\ndata: {}\n\nevent: response.completed\ndata: [DONE]\n\n")]
    [InlineData("event: response.subscription_usage\ndata: {\"subscription\":{}}\n\n")]
    [InlineData("")]
    public async Task AStreamWithoutAUsableFrameIsAnApiError(string body)
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.OK, body);

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Error, snapshot.Status.Kind);
        Assert.Equal("unrecognized subscription payload", snapshot.Status.Message);
    }

    [Fact]
    public async Task A429WithoutAHintWaitsTheSixtySecondFloor()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.TooManyRequests);

        var snapshot = await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.Stale, snapshot.Status.Kind);
        Assert.Equal(Now.AddSeconds(60), this._store.LoadBackoffUntil("muse"));
    }

    [Theory]
    [InlineData("120", 120)]
    [InlineData("5", 60)]
    [InlineData("0", 60)]
    [InlineData("-30", 60)]
    [InlineData("NaN", 60)]
    [InlineData("Infinity", 60)]
    [InlineData("soon", 60)]

    // Swift reads the hint with Double.init only: an HTTP date is not a number there.
    [InlineData("Wed, 21 Oct 2026 07:28:00 GMT", 60)]
    public async Task A429HonoursANumericHintAsAFloorRaiserOnly(string retryAfter, double seconds)
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.TooManyRequests, string.Empty, ("Retry-After", retryAfter));

        await this.Reader().FetchAsync(Freshness.Standard);

        Assert.Equal(Now.AddSeconds(seconds), this._store.LoadBackoffUntil("muse"));
    }

    /// <summary>
    /// Muse is pinned flat whatever config.json says: a second 429 in a row waits the same
    /// <c>max(60 s, hint)</c> again — no ladder rung.
    /// </summary>
    [Fact]
    public async Task ConsecutiveRateLimitsWaitFlatEvenWhenConfiguredForTheLadder()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.TooManyRequests);
        this._endpoint.Respond(HttpStatusCode.TooManyRequests);
        var reader = this.Reader(new ReaderConfig { RateLimitBackoff = RateLimitBackoff.Ladder });

        await reader.FetchAsync(Freshness.Standard);
        Assert.Equal(Now.AddSeconds(60), this._store.LoadBackoffUntil("muse"));

        this._clock.Advance(61);
        await reader.FetchAsync(Freshness.Standard);
        Assert.Equal(this._clock.Now.AddSeconds(60), this._store.LoadBackoffUntil("muse"));
    }

    /// <summary>The hold-off covers the whole read: no request is spent while it stands.</summary>
    [Fact]
    public async Task AStandingHoldOffSpendsNoRequest()
    {
        this.SignIn();
        this._endpoint.Respond(HttpStatusCode.TooManyRequests);
        var reader = this.Reader();
        await reader.FetchAsync(Freshness.Standard);

        this._clock.Advance(30);
        var held = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Stale, held.Status.Kind);
        Assert.Single(this._endpoint.Requests);
    }

    [Theory]
    [InlineData(null, 60)]
    [InlineData("90", 90)]
    [InlineData("1e300", 86_400)]
    public void RateLimitWaitSecondsIsFlatWithAFloor(string? header, double expected)
    {
        Assert.Equal(expected, MuseReader.RateLimitWaitSeconds(header));
    }
}
