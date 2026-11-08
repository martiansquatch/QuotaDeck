namespace QuotaDeck.Readers.Tests.Muse;

using System.Globalization;
using System.Net;
using System.Text;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Readers.Services;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Muse;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// The fixtures of Codenotch <c>Tests/MuseUsageTests.swift</c>, shared by the Muse suites.
/// </summary>
internal static class MuseFixtures
{
    public const string Service = MuseCredentials.KeychainService;

    public const string Account = MuseCredentials.KeychainAccount;

    /// <summary>The frame of <c>MuseQuotaParsingTests.frame</c>.</summary>
    public const string Frame =
        """data: {"subscription":{"tier":"t1","weekly":{"resets_at":1790553600,"used_percent":12},"window":{"resets_at":1790370963,"used_percent":34,"window_duration_mins":300}},"type":"response.subscription_usage"}""";

    /// <summary>The stream of <c>MuseQuotaFetchTests.quotaSSE</c>.</summary>
    public const string QuotaSse =
        "event: response.created\n"
        + "data: {\"x\":1}\n"
        + "\n"
        + "event: response.subscription_usage\n"
        + Frame + "\n"
        + "\n";

    /// <summary>A stream whose frame carries these two percentages, the rest as in <see cref="Frame"/>.</summary>
    public static string Sse(double windowPercent, double weeklyPercent) =>
        "event: response.subscription_usage\n"
        + "data: {\"subscription\":{\"tier\":\"t1\",\"weekly\":{\"resets_at\":1790553600,\"used_percent\":"
        + weeklyPercent.ToString(CultureInfo.InvariantCulture)
        + "},\"window\":{\"resets_at\":1790370963,\"used_percent\":"
        + windowPercent.ToString(CultureInfo.InvariantCulture)
        + ",\"window_duration_mins\":300}},\"type\":\"response.subscription_usage\"}\n"
        + "\n";

    /// <summary>
    /// One <c>model_completed</c> line in Muse's session logs, as <c>museRecord(at:...)</c> writes
    /// it. <c>recorded_at</c> is microseconds since the epoch; the tests pin that unit.
    /// </summary>
    public static string Record(
        DateTimeOffset at,
        long input = 100,
        long output = 10,
        long reasoning = 2,
        long cached = 0,
        long? durationMs = 1000,
        string? model = "muse-spark-1.3-contributor")
    {
        var micro = (at - DateTimeOffset.UnixEpoch).Ticks / 10;
        var duration = durationMs is { } ms ? $",\"duration_ms\":{ms}" : string.Empty;
        var modelField = model is null ? string.Empty : $",\"model\":\"{model}\"";
        return "{\"recorded_at\":" + micro + ",\"payload_type\":\"runtime.session\",\"payload\":{\"kind\":\"run\","
            + "\"event\":{\"kind\":\"model_completed\",\"usage\":{\"input_tokens\":" + input
            + ",\"output_tokens\":" + output + ",\"cached_tokens\":" + cached
            + ",\"reasoning_tokens\":" + reasoning + "}" + duration + modelField + "}}}";
    }

    /// <summary>The keychain item's JSON, as the CLI files it.</summary>
    public static byte[] Secret(string apiKey) =>
        Encoding.UTF8.GetBytes(
            $"{{\"access_token\":\"oauth-secret\",\"api_key\":\"{apiKey}\",\"secret_schema_version\":1}}");

    public static ReaderContext Context(
        IHttpTransport? http = null,
        IReaderStateStore? store = null,
        TimeProvider? clock = null,
        IProcessRunner? process = null,
        ReaderConfig? config = null) => new()
        {
            Config = config ?? new ReaderConfig(),
            StateStore = store ?? new InMemoryReaderStateStore(),
            TimeProvider = clock ?? new FakeClock(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)),
            DataDirectory = Path.Combine(Path.GetTempPath(), "quotadeck-muse-tests"),
            Http = http ?? new FakeTransport(),
            Process = process ?? new FakeProcessRunner(),
        };
}

/// <summary>A temp directory standing in for a home, deleted with the test.</summary>
internal sealed class MuseTempHome : IDisposable
{
    public MuseTempHome() =>
        this.Root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "quotadeck-muse-" + Guid.NewGuid().ToString("N"))).FullName;

    public string Root { get; }

    public string Sessions => MuseCredentials.SessionsPath(this.Root);

    public string Auth => MuseCredentials.AuthPath(this.Root);

    public string Write(string relative, string text, DateTimeOffset? mtime = null)
    {
        var path = Path.Combine(this.Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (mtime is { } stamp)
        {
            File.SetLastWriteTimeUtc(path, stamp.UtcDateTime);
        }

        return path;
    }

    public static void Append(string path, string text) => File.AppendAllText(path, text);

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.Root, recursive: true);
        }
        catch
        {
            // A temp directory left behind is not a test failure.
        }
    }
}

/// <summary>
/// The C# counterpart of Codenotch's <c>MuseEndpoint</c> URLProtocol stub: answers are served in
/// order (an empty queue answers 500), and each request is captured at send time — method, URL,
/// headers, body and budget — because the reader disposes the message once it has its answer.
/// </summary>
internal sealed class MuseEndpoint : IHttpTransport
{
    private readonly Queue<(HttpStatusCode Status, string Body, (string Name, string Value)[] Headers)> _answers = new();

    public List<Captured> Requests { get; } = [];

    public void Respond(HttpStatusCode status, string body = "", params (string Name, string Value)[] headers) =>
        this._answers.Enqueue((status, body, headers));

    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request.Headers)
        {
            headers[name] = string.Join(", ", values);
        }

        string? body = null;
        if (request.Content is { } content)
        {
            foreach (var (name, values) in content.Headers)
            {
                headers[name] = string.Join(", ", values);
            }

            body = await content.ReadAsStringAsync(cancellationToken);
        }

        this.Requests.Add(new Captured(request.Method.Method, request.RequestUri?.ToString() ?? string.Empty, headers, body, timeout));

        var (status, text, extra) = this._answers.Count > 0
            ? this._answers.Dequeue()
            : (HttpStatusCode.InternalServerError, string.Empty, []);
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(text, Encoding.UTF8, "text/event-stream"),
        };
        foreach (var (name, value) in extra)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    public sealed record Captured(
        string Method,
        string Url,
        IReadOnlyDictionary<string, string> Headers,
        string? Body,
        TimeSpan Timeout)
    {
        public string? Header(string name) => this.Headers.TryGetValue(name, out var value) ? value : null;
    }
}
