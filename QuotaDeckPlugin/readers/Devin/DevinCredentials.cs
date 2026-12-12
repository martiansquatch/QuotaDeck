namespace QuotaDeck.Readers.Devin;

using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Shared;

/// <summary>One borrowed Devin session: the key GetUserStatus is asked with, and the address when the store names one.</summary>
public sealed record DevinCredential(string ApiKey, string? Email);

/// <summary>
/// The session Devin keeps for itself — Devin Desktop's SQLite store first, then the CLI's
/// <c>credentials.toml</c> if that store is missing or has no sign-in.
///
/// Port of Codenotch <c>Sources/Providers/DevinCredentials.swift</c>: the two paths (lines 16-27),
/// <c>anySourceExists</c> (lines 42-47), the combined loader (lines 57-65), the Desktop store read
/// (<c>load(fromDatabase:)</c>, lines 67-84) and the CLI file read (<c>load(fromCLI:)</c>, lines
/// 86-97). <c>account(from:fallbackCLI:)</c> reaches the reader as the snapshot's account label;
/// <c>signInRoute</c> has no counterpart in the QuotaDeck module contract.
///
/// Read-only, the same bargain as Codex and OpenCode: the owning tool mints and refreshes the
/// session, this reader borrows the current value and re-reads it on every fetch so a sign-in or
/// rotation takes effect without a restart. Both files hold the same kind of session token, and
/// both answer the same GetUserStatus call.
/// </summary>
public static class DevinCredentials
{
    /// <summary>The <c>ItemTable</c> key Devin Desktop (formerly Windsurf) keeps its auth under.</summary>
    public const string AuthStatusKey = "windsurfAuthStatus";

    /// <summary>
    /// Where the "SQLite native library is missing" fallback gets said out loud — once per process.
    /// The same seam as <c>OpenCodeCredentials.Warning</c>: core has no logging interface a readers
    /// class can reach.
    /// </summary>
    public static Action<string>? Warning { get; set; } =
        message => Console.Error.WriteLine($"devin: {message}");

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static int _nativeLibraryWarningSent;

    /// <summary>
    /// Devin Desktop's global-storage database under <paramref name="home"/>
    /// (<c>~/Library/Application Support/Devin/User/globalStorage/state.vscdb</c>).
    /// </summary>
    public static string StorePath(string home) =>
        Path.Combine(home, "Library", "Application Support", "Devin", "User", "globalStorage", "state.vscdb");

    /// <summary>The file Devin CLI writes on <c>devin auth login</c> (<c>~/.local/share/devin/credentials.toml</c>).</summary>
    public static string CliCredentialsPath(string home) =>
        Path.Combine(home, ".local", "share", "devin", "credentials.toml");

    /// <summary>True when either source exists — the Desktop database or the CLI file.</summary>
    public static bool AnySourceExists(string storePath, string cliPath) =>
        File.Exists(storePath) || File.Exists(cliPath);

    /// <summary>
    /// Desktop store first. The CLI file is only reached when the database has nothing to borrow —
    /// otherwise a machine with both would flip between accounts depending on which file was read.
    /// Throws <see cref="ReaderError.NeedsAuth"/> when neither source has a sign-in.
    /// </summary>
    public static DevinCredential Load(string storePath, string cliPath) =>
        LoadFromDatabase(storePath) ?? LoadFromCli(cliPath) ?? throw new ReaderException(ReaderError.NeedsAuth);

    /// <summary>
    /// The Desktop store only: <c>ItemTable.value</c> for <c>windsurfAuthStatus</c>, decoded as
    /// <c>{"apiKey": String, "email": String?}</c>. Null for a missing or unreadable store, a missing
    /// row, a value that does not decode, or an apiKey that is blank once trimmed — every case the
    /// Swift loader turns into <c>needsAuth</c>. The key itself is kept exactly as stored.
    /// </summary>
    public static DevinCredential? LoadFromDatabase(string storePath)
    {
        SqliteConnection? database;
        try
        {
            database = SqliteReadOnly.Open(storePath);
        }
        catch (Exception exception) when (MissingNativeLibrary(exception))
        {
            // Not a credential answer: the host could not load SQLite. Fall through to the CLI
            // file, as the Swift loader's `try?` does for any database failure, and say so once.
            if (Interlocked.Exchange(ref _nativeLibraryWarningSent, 1) == 0)
            {
                Warning?.Invoke("SQLite native library unavailable; reading the Devin CLI credentials only");
            }

            return null;
        }

        if (database is null)
        {
            return null;
        }

        string? json;
        using (database)
        {
            json = SqliteReadOnly
                .Column(database, "SELECT value FROM ItemTable WHERE key = ?1", AuthStatusKey)
                .FirstOrDefault();
        }

        return json is null ? null : DecodeAuthStatus(json);
    }

    /// <summary>
    /// The CLI's <c>credentials.toml</c>. The file is simple enough that a TOML parser is not
    /// warranted — only <c>windsurf_api_key</c> is needed: the first line that starts with it, and
    /// the text between its first pair of quotes, trimmed. Null when the file is missing or not
    /// UTF-8, no line matches, the value is unquoted or empty.
    /// </summary>
    public static DevinCredential? LoadFromCli(string cliPath)
    {
        string content;
        try
        {
            // String(contentsOf:encoding: .utf8) refuses malformed UTF-8 rather than repairing it.
            content = File.ReadAllText(cliPath, StrictUtf8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }

        // Swift's split(separator:) drops empty pieces, on both splits.
        var line = content
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(candidate => candidate.StartsWith("windsurf_api_key", StringComparison.Ordinal));
        var value = line?
            .Split('"', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .FirstOrDefault();
        var apiKey = value?.Trim();

        return string.IsNullOrEmpty(apiKey) ? null : new DevinCredential(apiKey, Email: null);
    }

    /// <summary>
    /// The <c>Row: Decodable</c> of the Swift loader: an object with a string <c>apiKey</c> and an
    /// optional string <c>email</c>. A non-string <c>email</c> fails the whole decode, as it does for
    /// <c>JSONDecoder</c>; an explicit null is an absent address.
    /// </summary>
    private static DevinCredential? DecodeAuthStatus(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("apiKey", out var apiKey)
                || apiKey.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string? email = null;
            if (root.TryGetProperty("email", out var emailValue))
            {
                switch (emailValue.ValueKind)
                {
                    case JsonValueKind.String:
                        email = emailValue.GetString();
                        break;
                    case JsonValueKind.Null:
                        break;
                    default:
                        return null;
                }
            }

            var key = apiKey.GetString() ?? string.Empty;
            return string.IsNullOrWhiteSpace(key) ? null : new DevinCredential(key, email);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A missing native SQLite library surfaces as <see cref="DllNotFoundException"/>, often wrapped
    /// by the provider's one-time static initialiser; the whole chain is walked.
    /// </summary>
    private static bool MissingNativeLibrary(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DllNotFoundException)
            {
                return true;
            }
        }

        return false;
    }
}
