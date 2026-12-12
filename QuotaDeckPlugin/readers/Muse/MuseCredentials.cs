namespace QuotaDeck.Readers.Muse;

using System.Text;
using System.Text.Json;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Readers.Services;
using QuotaDeck.Readers.Claude;
using QuotaDeck.Readers.Shared;

// Port of Codenotch Sources/Providers/MuseCredentials.swift (enum MuseCredentials: keychainService,
// keychainAccount, sessionsURL, authURL, anySourceExists, account(from:), parseAPIKey(from:),
// read(interactive:); and final class MuseKeychain: load(), forgetCached()), with the refusal
// rescue of Sources/Providers/KeychainPrompt.swift (`/usr/bin/security`) as the Claude reader ports
// it.

/// <summary>
/// Where Muse Code keeps its account and its logs. Both are read-only: QuotaDeck borrows what the
/// CLI wrote and never signs in, refreshes or writes.
/// </summary>
public static class MuseCredentials
{
    /// <summary>The login keychain item the CLI mints its API key into.</summary>
    public const string KeychainService = "ai.meta.dev.credentials";

    /// <summary>The account the CLI files that item under.</summary>
    public const string KeychainAccount = "meta";

    /// <summary>The real home directory, computed at runtime and never spelled out.</summary>
    public static string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary><c>~/.local/share/muse/sessions</c>: the CLI's per-session JSONL logs.</summary>
    public static string SessionsPath(string home) =>
        Path.Combine(home, ".local", "share", "muse", "sessions");

    /// <summary><c>~/.config/muse/auth.json</c>: the login record (names and secrets).</summary>
    public static string AuthPath(string home) =>
        Path.Combine(home, ".config", "muse", "auth.json");

    /// <summary>
    /// Whether this machine looks like it has Muse Code at all: the sessions directory or the
    /// login record, as a file or a directory — <c>FileManager.fileExists(atPath:)</c> answers for
    /// both. Never touches the keychain.
    /// </summary>
    public static bool AnySourceExists(string sessionsPath, string authPath) =>
        Exists(sessionsPath) || Exists(authPath);

    /// <summary>
    /// The account label from <c>auth.json</c>: the <c>meta</c> provider's address, else its full
    /// name, else the first provider's. Only those two fields are read — the file also holds
    /// secrets, which are never touched. Null when the file is missing or not the expected shape.
    /// </summary>
    public static string? Account(string authPath)
    {
        try
        {
            if (!File.Exists(authPath))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllBytes(authPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("providers", out var providers)
                || providers.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            // Swift decodes `[String: ProviderEntry]` whole: one malformed entry fails the file.
            (string? Email, string? Name)? meta = null;
            (string? Email, string? Name)? first = null;
            foreach (var provider in providers.EnumerateObject())
            {
                if (provider.Value.ValueKind != JsonValueKind.Object
                    || !OptionalString(provider.Value, "user_full_name", out var name)
                    || !OptionalString(provider.Value, "user_email", out var email))
                {
                    return null;
                }

                first ??= (email, name);
                if (provider.Name == "meta")
                {
                    meta = (email, name);
                }
            }

            var entry = meta ?? first;
            return entry is { } chosen ? chosen.Email ?? chosen.Name : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The minted API key out of the keychain item's JSON (<c>api_key</c>), or null when it is
    /// missing, empty or not a string. Pure, so tests pin it without a keychain; only this and the
    /// read see the secret, and neither logs it.
    /// </summary>
    public static string? ParseApiKey(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !OptionalString(root, "api_key", out var key)
                || string.IsNullOrEmpty(key))
            {
                return null;
            }

            return key;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A Swift <c>String?</c> field: absent or null is nil, a string is itself, anything else fails
    /// the decode.
    /// </summary>
    internal static bool OptionalString(JsonElement owner, string name, out string? value)
    {
        value = null;
        if (!owner.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString();
        return true;
    }

    private static bool Exists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// The CLI's minted API key, read as rarely as the keychain allows.
///
/// One cache for the one item: macOS prompts once per item, and the CLI re-mints into this same
/// item, whose modification date says when the held copy went stale. Only
/// <see cref="ReaderErrorKind.AccessDenied"/> is permanent — a real refusal; everything else is
/// retried after the cache's own window even while the item has not moved. The key never expires
/// on a clock (<c>isExpired: { _ in false }</c>); the server rejecting it is what drops it.
///
/// Codenotch's "Allow access…" machinery (<c>PromptPermission</c>, <c>KeychainRefusal</c>) is not
/// ported, for the same reason the Claude reader leaves it out: it exists for a button, and the
/// keypad has none. Every read here is a background read with interaction off.
/// </summary>
public sealed class MuseKeychain
{
    private readonly IKeychain _keychain;
    private readonly IProcessRunner _process;
    private readonly CredentialCache<string> _cache;

    public MuseKeychain(IKeychain keychain, IProcessRunner process, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(keychain);
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(time);

        this._keychain = keychain;
        this._process = process;
        this._cache = new CredentialCache<string>(
            isExpired: _ => false,
            isPermanentFailure: exception =>
                exception is ReaderException { Error.Kind: ReaderErrorKind.AccessDenied },
            time: time);
    }

    /// <summary>What is held, for a caller that must not cause a keychain read.</summary>
    public string? Held => this._cache.Held;

    /// <summary>The key, from the cache while the item has not moved, else from the keychain.</summary>
    public Task<string> LoadAsync(CancellationToken cancellationToken = default) =>
        this._cache.ValueAsync(
            itemModifiedAt: () => KeychainQuery.ModifiedAt(
                this._keychain, [MuseCredentials.KeychainService], MuseCredentials.KeychainAccount),
            reload: () => this.ReadFreshAsync(cancellationToken));

    /// <summary>
    /// Forget the held copy. Called when the server rejects it: the CLI re-mints on next use, and
    /// the copy in hand is wrong until it does.
    /// </summary>
    public void ForgetCached() => this._cache.Forget();

    /// <summary>
    /// The newest item under the CLI's service and account, read by persistent reference with
    /// interaction off. Every failure becomes the status the face should show: no item is
    /// <see cref="ReaderError.NeedsAuth"/>; a refusal the rescue cannot get past is
    /// <see cref="ReaderError.AccessDenied"/>; a Mac in dark wake is
    /// <see cref="ReaderError.CredentialExpired"/> ("not right now"); a present-but-unreadable
    /// secret is <see cref="ReaderError.NeedsAuth"/> — re-running <c>muse login</c> heals it.
    /// </summary>
    private async Task<string> ReadFreshAsync(CancellationToken cancellationToken)
    {
        if (KeychainQuery.Newest(this._keychain, [MuseCredentials.KeychainService], MuseCredentials.KeychainAccount)
            is not { } winner)
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        var read = this._keychain.ReadItem(winner.PersistentRef);
        byte[]? data = read.Status == KeychainStatus.Success ? read.Data : null;
        if (data is null && KeychainStatus.WasRefused(read.Status))
        {
            data = await this.RescueAsync(winner, cancellationToken).ConfigureAwait(false);
        }

        if (data is not null)
        {
            return MuseCredentials.ParseApiKey(Encoding.UTF8.GetString(data))
                ?? throw new ReaderException(ReaderError.NeedsAuth);
        }

        if (KeychainStatus.WasTransient(read.Status))
        {
            throw new ReaderException(ReaderError.CredentialExpired);
        }

        throw new ReaderException(
            KeychainStatus.WasRefused(read.Status) ? ReaderError.AccessDenied : ReaderError.NeedsAuth);
    }

    /// <summary>
    /// Read the item by name through <c>/usr/bin/security</c>, which the CLI's item admits. The
    /// secret comes straight back into this process; nothing is written and it is never logged.
    /// </summary>
    private async Task<byte[]?> RescueAsync(KeychainItem winner, CancellationToken cancellationToken)
    {
        var result = await this._process.RunAsync(
            new ProcessRequest
            {
                FileName = "/usr/bin/security",
                Arguments = ["find-generic-password", "-a", MuseCredentials.KeychainAccount, "-s", winner.Service, "-w"],
                CaptureStandardError = false,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.TimedOut || result.ExitCode != 0)
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(result.StandardOutput);
        var end = bytes.Length;
        while (end > 0 && (bytes[end - 1] == (byte)'\n' || bytes[end - 1] == (byte)'\r'))
        {
            end--;
        }

        return end == 0 ? null : bytes[..end];
    }
}
