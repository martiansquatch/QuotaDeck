namespace QuotaDeck.Readers.Tests.Devin;

using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Readers.Services;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Devin;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// A throwaway home directory holding Devin Desktop's store and Devin CLI's credentials file at
/// their real relative paths, so no test can reach the developer's own session. Mirrors
/// <c>makeDatabase()</c> and the temp CLI file of Codenotch <c>Tests/DevinUsageTests.swift</c>
/// (lines 202-217, 233-255).
/// </summary>
internal sealed class DevinTestHome : IDisposable
{
    /// <summary>The auth row of the Swift fixture: a synthetic key and address.</summary>
    public const string AuthStatus = """{"apiKey":"test-only-key","email":"user@example.com"}""";

    /// <summary>
    /// The cached plan-info row the Swift fixture plants beside the auth row: a stale local quota
    /// that must never be read as the reading.
    /// </summary>
    public const string CachedPlanInfo =
        """{"dailyRemainingPercent":100,"dailyResetAtUnix":100,"weeklyRemainingPercent":50,"weeklyResetAtUnix":100}""";

    public DevinTestHome()
    {
        this.Root = Directory.CreateTempSubdirectory("quotadeck-devin-").FullName;
    }

    public string Root { get; }

    public string StorePath => DevinCredentials.StorePath(this.Root);

    public string CliPath => DevinCredentials.CliCredentialsPath(this.Root);

    /// <summary>
    /// Devin Desktop's <c>ItemTable</c>, built through Microsoft.Data.Sqlite in a throwaway file —
    /// never a copy of a real store. A null auth value leaves the auth row out.
    /// </summary>
    public string WriteDatabase(string? authStatus = AuthStatus, bool withCachedPlanInfo = true)
    {
        var path = this.StorePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Pooling off so the fixture's file state is on disk when the reader opens it.
        using var database = new SqliteConnection($"Data Source={path};Pooling=False");
        database.Open();
        Exec(database, "CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value TEXT)");
        if (authStatus is not null)
        {
            Insert(database, DevinCredentials.AuthStatusKey, authStatus);
        }

        if (withCachedPlanInfo)
        {
            Insert(database, "windsurf.reactSettings.cachedPlanInfoData:test", CachedPlanInfo);
        }

        return path;
    }

    /// <summary>Writes Devin CLI's <c>credentials.toml</c> with the given content.</summary>
    public string WriteCli(string content)
    {
        var path = this.CliPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.Root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail a test run.
        }
    }

    private static void Exec(SqliteConnection database, string sql)
    {
        using var command = database.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Insert(SqliteConnection database, string key, string value)
    {
        using var command = database.CreateCommand();
        command.CommandText = "INSERT INTO ItemTable VALUES ($key, $value)";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }
}

/// <summary>
/// The C# counterpart of the Swift <c>DevinEndpoint</c> URLProtocol stub
/// (<c>Tests/DevinUsageTests.swift:258-287</c>): answers are queued in order, an empty queue answers
/// 500, and every request is recorded with its method, URL, headers, body and budget — captured at
/// send time, because the reader disposes the message afterwards.
/// </summary>
internal sealed class DevinEndpoint : IHttpTransport
{
    private readonly Queue<(HttpStatusCode Status, string Body, (string Name, string Value)[] Headers)> _answers = new();

    public List<Recorded> Requests { get; } = [];

    public int RequestCount => this.Requests.Count;

    public void Respond(HttpStatusCode status, string body = "", params (string Name, string Value)[] headers) =>
        this._answers.Enqueue((status, body, headers));

    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var body = request.Content is { } content
            ? await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;
        this.Requests.Add(new Recorded(
            request.Method.Method,
            request.RequestUri?.ToString() ?? string.Empty,
            FakeTransport.RecordedRequest.From(request, timeout),
            body,
            timeout));

        var (status, answer, headers) = this._answers.Count > 0
            ? this._answers.Dequeue()
            : (HttpStatusCode.InternalServerError, string.Empty, []);
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(answer, Encoding.UTF8, "application/json"),
        };
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    public sealed record Recorded(
        string Method,
        string Url,
        FakeTransport.RecordedRequest Headers,
        string? Body,
        TimeSpan Timeout);
}

internal static class DevinTestReader
{
    public static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_789_000_000);

    /// <summary>GetUserStatus quota shape, with synthetic values and no account data (the Swift <c>recorded</c> fixture).</summary>
    public const string Recorded = """
    {"userStatus":{"planStatus":{
     "dailyQuotaRemainingPercent":99,"weeklyQuotaRemainingPercent":50,
     "dailyQuotaResetAtUnix":"1789113600","weeklyQuotaResetAtUnix":"1789286400",
     "overageBalanceMicros":"14277951"}}}
    """;

    public static ReaderContext Context(
        IHttpTransport http,
        IReaderStateStore? store = null,
        TimeProvider? clock = null) => new()
        {
            Config = new ReaderConfig(),
            StateStore = store ?? new InMemoryReaderStateStore(),
            TimeProvider = clock ?? new FakeClock(Now),
            DataDirectory = Path.Combine(Path.GetTempPath(), "quotadeck-devin-reader-data"),
            Http = http,
            Process = new FakeProcessRunner(),
        };

    public static DevinReader Create(
        string home,
        IHttpTransport http,
        IReaderStateStore? store = null,
        TimeProvider? clock = null) =>
        new(Context(http, store, clock), home);
}
