namespace QuotaDeck.Readers.Tests.Cursor;

using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Cursor;
using QuotaDeck.Readers.Tests.Claude;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// A throwaway home directory laid out the way Cursor lays out a real one — the editor store under
/// <c>Library/Application Support/Cursor/User/globalStorage</c> (spaces included, as on a Mac) and
/// the CLI config under <c>.cursor</c>. Every store and config here is synthetic; nothing is ever
/// copied from a real machine. Removed on dispose.
/// </summary>
internal sealed class CursorTestHome : IDisposable
{
    public CursorTestHome()
    {
        this.Root = Path.Combine(Path.GetTempPath(), "quotadeck-cursor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this.Root);
    }

    public string Root { get; }

    public string StorePath => CursorCredentials.StorePath(this.Root);

    public string AgentConfigPath => CursorCredentials.AgentConfigPath(this.Root);

    /// <summary>
    /// The editor's <c>ItemTable</c>, shaped as VS Code creates it (<c>value BLOB</c>), holding the
    /// given rows. A null value leaves the key out entirely.
    /// </summary>
    public string WriteEditorStore(
        string? token,
        string? authId = null,
        string? email = null,
        string? plan = null)
    {
        var rows = new List<(string Key, string Value)>();
        if (token is not null)
        {
            rows.Add((CursorCredentials.AccessTokenKey, token));
        }

        if (authId is not null)
        {
            rows.Add((CursorCredentials.AuthIdKey, authId));
        }

        if (email is not null)
        {
            rows.Add((CursorCredentials.EmailKey, email));
        }

        if (plan is not null)
        {
            rows.Add((CursorCredentials.PlanKey, plan));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(this.StorePath)!);

        // Pooling off so the fixture's file state is on disk when the reader claims it.
        using var database = new SqliteConnection($"Data Source={this.StorePath};Pooling=False");
        database.Open();
        Execute(database, "CREATE TABLE IF NOT EXISTS ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB)");
        foreach (var (key, value) in rows)
        {
            Insert(database, key, value);
        }

        return this.StorePath;
    }

    /// <summary>What <c>cursor-agent login</c> writes: non-secret identity only.</summary>
    public string WriteAgentConfig(string? authId, object? userId, string? email)
    {
        var authInfo = new Dictionary<string, object?>();
        if (email is not null)
        {
            authInfo["email"] = email;
        }

        if (userId is not null)
        {
            authInfo["userId"] = userId;
        }

        if (authId is not null)
        {
            authInfo["authId"] = authId;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(this.AgentConfigPath)!);
        File.WriteAllText(this.AgentConfigPath, JsonSerializer.Serialize(new { authInfo, version = 1 }));
        return this.AgentConfigPath;
    }

    public static void Execute(SqliteConnection database, string sql)
    {
        using var command = database.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static void Insert(SqliteConnection database, string key, string value)
    {
        using var insert = database.CreateCommand();
        insert.CommandText = "INSERT INTO ItemTable (key, value) VALUES ($key, $value)";
        insert.Parameters.AddWithValue("$key", key);
        insert.Parameters.AddWithValue("$value", value);
        insert.ExecuteNonQuery();
    }

    public string[] FilesUnder(string directory) =>
        Directory.Exists(directory)
            ? Directory.GetFiles(directory)
                .Select(file => Path.GetFileName(file))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray()
            : [];

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.Root, recursive: true);
        }
        catch
        {
            // Best effort: a leaked temp directory must not fail a test.
        }
    }
}

/// <summary>Fixtures and builders shared by the Cursor tests.</summary>
internal static class CursorFixtures
{
    /// <summary>
    /// Verbatim from Codenotch's <c>CursorUsageTests.recorded</c> — a live free account, already
    /// synthetic in what it identifies (nothing).
    /// </summary>
    public const string Recorded =
        """
        {"billingCycleStart":"2026-08-24T03:32:15.933Z",
         "billingCycleEnd":"2026-09-24T03:32:15.933Z",
         "membershipType":"free","limitType":"user","isUnlimited":false,
         "autoModelSelectedDisplayMessage":"You've used 10% of your included total usage",
         "namedModelSelectedDisplayMessage":"You've used 19% of your included API usage",
         "individualUsage":{
           "plan":{"enabled":true,"used":0,"limit":0,"remaining":0,
                   "breakdown":{"included":0,"bonus":19,"total":19},
                   "autoPercentUsed":0,"apiPercentUsed":19,"totalPercentUsed":9.5},
           "onDemand":{"enabled":false,"used":0,"limit":null,"remaining":null}},
         "teamUsage":{}}
        """;

    /// <summary>Verbatim from Codenotch's <c>CursorZeroUsageTests.freePlan</c>.</summary>
    public const string FreePlan =
        """
        {"billingCycleEnd":"2026-09-20T01:35:15.142Z","membershipType":"free","isUnlimited":false,
         "autoModelSelectedDisplayMessage":"You've used 0% of your included total usage",
         "individualUsage":{"plan":{"enabled":true,"used":0,"limit":0,"remaining":0,
           "breakdown":{"included":0,"bonus":0,"total":0},
           "autoPercentUsed":0,"apiPercentUsed":0,"totalPercentUsed":0},
          "onDemand":{"enabled":false,"used":0,"limit":null,"remaining":null}}}
        """;

    /// <summary>Verbatim from Codenotch's <c>CursorEnterpriseUsageTests.recorded</c>.</summary>
    public const string Enterprise =
        """
        {"billingCycleStart":"2026-09-01T00:00:00.000Z",
         "billingCycleEnd":"2026-10-01T00:00:00.000Z",
         "membershipType":"enterprise","limitType":"team","isUnlimited":false,
         "autoModelSelectedDisplayMessage":"You've used 0% of your included total usage",
         "namedModelSelectedDisplayMessage":"You've used 0% of your included API usage",
         "individualUsage":{
           "overall":{"enabled":true,"used":6907,"limit":45000,"remaining":38093}},
         "teamUsage":{
           "onDemand":{"enabled":true,"used":0,"limit":1000000,"remaining":1000000}}}
        """;

    /// <summary>Inside the recorded billing cycle.</summary>
    public static readonly DateTimeOffset Now = new(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Unsigned, for tests only. The server never sees these; they exist so expiry and <c>sub</c>
    /// can be pinned without a live keychain item (Codenotch's <c>CursorCredentialsTests.jwt</c>).
    /// </summary>
    public static string Jwt(string sub, double exp)
    {
        static string Encode(object value) =>
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value))
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');

        return Encode(new { alg = "none", typ = "JWT" }) + "." + Encode(new { sub, exp }) + ".sig";
    }

    /// <summary>A JWT whose subject is <paramref name="sub"/> and that expires an hour after <see cref="Now"/>.</summary>
    public static string LiveJwt(string sub = "auth0|user_JWT") => Jwt(sub, Now.AddHours(1).ToUnixTimeSeconds());

    /// <summary>A keychain item filed the way <c>cursor-agent login</c> files it.</summary>
    public static FakeKeychain.FakeItem AddAgentToken(this FakeKeychain keychain, string token, DateTimeOffset? modified = null) =>
        keychain.Add(
            CursorAgentKeychain.Service,
            Encoding.UTF8.GetBytes(token),
            modified ?? Now.AddDays(-1),
            CursorAgentKeychain.Account);

    public static ReaderContext Context(FakeTransport transport, InMemoryReaderStateStore store, TimeProvider clock) => new()
    {
        Config = new ReaderConfig(),
        StateStore = store,
        TimeProvider = clock,
        DataDirectory = Path.Combine(Path.GetTempPath(), "quotadeck-cursor-reader-data"),
        Http = transport,
        Process = new FakeProcessRunner(),
    };

    /// <summary>The reader under test, over a temp home and a scripted keychain, with the shared fakes.</summary>
    public static (CursorReader Reader, FakeTransport Transport, InMemoryReaderStateStore Store, FakeClock Clock) Reader(
        CursorTestHome home,
        FakeKeychain keychain)
    {
        var transport = new FakeTransport();
        var store = new InMemoryReaderStateStore();
        var clock = new FakeClock(Now);
        var reader = new CursorReader(Context(transport, store, clock), home.Root, keychain);
        return (reader, transport, store, clock);
    }
}
