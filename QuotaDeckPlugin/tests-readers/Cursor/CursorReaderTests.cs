namespace QuotaDeck.Readers.Tests.Cursor;

using System.Net;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Readers.Cursor;
using QuotaDeck.Readers.Shared;
using QuotaDeck.Readers.Tests.Claude;

/// <summary>
/// The reader over its scripted endpoint, a temp home and a scripted keychain: which session each
/// machine lends, what the request carries, what every status means, and what the snapshot declares.
///
/// Port of the behaviour of Codenotch <c>Sources/Providers/CursorLocalProvider.swift</c>
/// (<c>fetchSnapshot()</c>), which Codenotch's own tests do not exercise end to end.
/// </summary>
public class CursorReaderTests
{
    [Fact]
    public async Task TheEditorSessionReadsTheUsageSummary()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "auth0|user_EDITOR", email: "editor@example.com", plan: "pro");
        var keychain = new FakeKeychain();
        var (reader, transport, _, _) = CursorFixtures.Reader(home, keychain);
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        var request = Assert.Single(transport.Recorded);
        Assert.Equal("GET", request.Method);
        Assert.Equal("https://cursor.com/api/usage-summary", request.Url);
        Assert.Equal("WorkosCursorSessionToken=auth0|user_EDITOR::editor-tok", request.Header("Cookie"));
        Assert.Equal("application/json", request.Header("Accept"));
        Assert.Null(request.Header("Authorization"));
        Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);

        Assert.Equal("cursor", snapshot.Id);
        Assert.Equal("Cursor", snapshot.DisplayName);
        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.Equal(Fidelity.Official, snapshot.Fidelity);
        Assert.Equal(["auto", "api"], snapshot.Windows.Select(window => window.Id));
        Assert.Equal("auto", snapshot.HeadlineId);
        Assert.Null(snapshot.WeeklyId);
        Assert.Equal(0.0, snapshot.UsedFraction);

        // The response's membership outranks the editor's cached plan.
        Assert.Equal("free", snapshot.Plan);
        Assert.Equal("editor@example.com", snapshot.AccountLabel);

        // A signed-in editor never sends the reader to the keychain.
        Assert.Equal(0, keychain.ReadCount);
        Assert.Empty(keychain.Enumerations);
    }

    [Fact]
    public async Task WithoutAMembershipTheEditorsCachedPlanIsShown()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a", email: "editor@example.com", plan: " pro_plus ");
        var (reader, transport, _, _) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(HttpStatusCode.OK, """{"individualUsage":{"plan":{"autoPercentUsed":42}}}""");

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal("pro_plus", snapshot.Plan);
        Assert.Equal(0.42, snapshot.UsedFraction!.Value, 10);
    }

    [Fact]
    public async Task AnEnterpriseAccountLeadsWithTheIncludedCeiling()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a");
        var (reader, transport, _, _) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Enterprise);

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal("included", snapshot.HeadlineId);
        Assert.Equal(6907.0 / 45000.0, snapshot.UsedFraction!.Value, 10);
        Assert.Equal("enterprise", snapshot.Plan);
        Assert.Null(snapshot.AccountLabel);
    }

    [Fact]
    public async Task WithoutAnEditorTheCliSessionIsBorrowed()
    {
        using var home = new CursorTestHome();
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: "cli@example.com");
        var token = CursorFixtures.LiveJwt();
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(token);
        var (reader, transport, _, _) = CursorFixtures.Reader(home, keychain);
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.Equal($"WorkosCursorSessionToken=auth0|user_CLI::{token}", Assert.Single(transport.Recorded).Header("Cookie"));
        Assert.Equal("cli@example.com", snapshot.AccountLabel);
        Assert.Equal(1, keychain.ReadCount);
    }

    [Fact]
    public async Task TheAgentTokenIsHeldAcrossFetches()
    {
        using var home = new CursorTestHome();
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: null);
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(CursorFixtures.LiveJwt());
        var (reader, transport, _, _) = CursorFixtures.Reader(home, keychain);
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);

        await reader.FetchAsync(Freshness.FromSource);
        await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(2, transport.Recorded.Count);
        Assert.Equal(1, keychain.ReadCount);
    }

    [Fact]
    public async Task NoSessionAnywhereIsSignedOutWithoutARequest()
    {
        using var home = new CursorTestHome();
        var (reader, transport, _, _) = CursorFixtures.Reader(home, new FakeKeychain());

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.NeedsAuth, snapshot.Status.Kind);
        Assert.False(snapshot.HasReading);
        Assert.Empty(transport.Recorded);
    }

    /// <summary>An aged-out CLI token keeps the last reading, aged, rather than looking like a sign-out.</summary>
    [Fact]
    public async Task AnExpiredAgentTokenAgesTheReadingWithoutARequest()
    {
        using var home = new CursorTestHome();
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: null);
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(CursorFixtures.LiveJwt());
        var (reader, transport, _, clock) = CursorFixtures.Reader(home, keychain);
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);

        var first = await reader.FetchAsync(Freshness.FromSource);
        Assert.Equal(ProviderStatusKind.Ok, first.Status.Kind);

        // An hour and more later the token's own exp has passed and the CLI has not renewed it.
        clock.Advance(TimeSpan.FromHours(2));
        var second = await reader.FetchAsync(Freshness.FromSource);

        Assert.Single(transport.Recorded);
        Assert.Equal(ProviderStatusKind.Stale, second.Status.Kind);
        Assert.Equal(["auto", "api"], second.Windows.Select(window => window.Id));
        Assert.Equal(1, keychain.ReadCount);
    }

    [Fact]
    public async Task ARefusedKeychainIsAccessDeniedNotSignedOut()
    {
        using var home = new CursorTestHome();
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(CursorFixtures.LiveJwt()).ReadStatus = KeychainStatus.InteractionNotAllowed;
        var (reader, transport, _, _) = CursorFixtures.Reader(home, keychain);

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.AccessDenied, snapshot.Status.Kind);
        Assert.Empty(transport.Recorded);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ARejectedSessionIsSignedOutAndDropsTheHeldAgentToken(HttpStatusCode rejection)
    {
        using var home = new CursorTestHome();
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: null);
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(CursorFixtures.LiveJwt());
        var (reader, transport, _, _) = CursorFixtures.Reader(home, keychain);
        transport.Respond(rejection, "{}");
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);

        var rejected = await reader.FetchAsync(Freshness.FromSource);
        Assert.Equal(ProviderStatusKind.NeedsAuth, rejected.Status.Kind);
        Assert.Equal(1, keychain.ReadCount);

        // Signing into a different CLI account replaces the item without moving anything the cache
        // could notice; the rejection is what sends the next read back to the keychain.
        var next = await reader.FetchAsync(Freshness.FromSource);
        Assert.Equal(ProviderStatusKind.Ok, next.Status.Kind);
        Assert.Equal(2, keychain.ReadCount);
    }

    [Fact]
    public async Task ARejectedEditorSessionClearsTheLastReading()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a");
        var (reader, transport, store, _) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);
        transport.Respond(HttpStatusCode.Unauthorized, "{}");

        await reader.FetchAsync(Freshness.FromSource);
        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.NeedsAuth, snapshot.Status.Kind);
        Assert.False(snapshot.HasReading);
        Assert.Null(store.Load(CursorReader.ReaderId));
    }

    /// <summary>
    /// Codenotch's Cursor has no 429 branch: a 429 is an ordinary non-2xx, so it reads as HTTP 429
    /// and records no hold-off deadline.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 429)]
    [InlineData(HttpStatusCode.InternalServerError, 500)]
    [InlineData(HttpStatusCode.Found, 302)]
    [InlineData(HttpStatusCode.NotFound, 404)]
    public async Task AnyOtherNon2xxIsABadResponse(HttpStatusCode status, int code)
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a");
        var (reader, transport, store, _) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(status, "{}", "application/json", ("Retry-After", "120"));

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Error, snapshot.Status.Kind);
        Assert.Equal($"HTTP {code}", snapshot.Status.Message);
        Assert.Null(store.LoadBackoffUntil(CursorReader.ReaderId));
    }

    [Fact]
    public async Task AFailureAfterAReadingKeepsIt()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a");
        var (reader, transport, _, clock) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);
        transport.Respond(HttpStatusCode.InternalServerError, string.Empty);

        await reader.FetchAsync(Freshness.FromSource);
        clock.Advance(TimeSpan.FromMinutes(20));
        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Stale, snapshot.Status.Kind);
        Assert.Equal(["auto", "api"], snapshot.Windows.Select(window => window.Id));
    }

    [Fact]
    public async Task AnUnreadableBodyIsHttp0()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a");
        var (reader, transport, _, _) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(HttpStatusCode.OK, "<html>sign in</html>", "text/html");

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Error, snapshot.Status.Kind);
        Assert.Equal("HTTP 0", snapshot.Status.Message);
    }

    [Fact]
    public async Task APlanWithNothingToMeterIsUnsupportedNotZero()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a");
        var (reader, transport, _, _) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(HttpStatusCode.OK, """{"membershipType":"free","individualUsage":{"plan":{}}}""");

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Unsupported, snapshot.Status.Kind);
        Assert.Equal("The free plan has nothing for Cursor to meter yet", snapshot.Status.Message);
        Assert.False(snapshot.HasReading);
    }

    /// <summary>The editor is re-read on every fetch: a rotated token is used at once.</summary>
    [Fact]
    public async Task TheEditorStoreIsReReadEveryFetch()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "first-tok", authId: "a");
        var (reader, transport, _, _) = CursorFixtures.Reader(home, new FakeKeychain());
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);
        transport.Respond(HttpStatusCode.OK, CursorFixtures.Recorded);

        await reader.FetchAsync(Freshness.FromSource);
        home.WriteEditorStore(token: "second-tok", authId: "a");
        await reader.FetchAsync(Freshness.FromSource);

        Assert.Equal(
            ["WorkosCursorSessionToken=a::first-tok", "WorkosCursorSessionToken=a::second-tok"],
            transport.Recorded.Select(request => request.Header("Cookie")));
    }
}
