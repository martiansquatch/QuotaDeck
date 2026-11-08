namespace QuotaDeck.Readers.Cursor;

using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Shared;

/// <summary>
/// Cursor's entry in the provider list: id <c>cursor</c>, display name "Cursor".
///
/// Port of the registration half of Codenotch <c>Sources/Providers/CursorLocalProvider.swift</c>
/// (<c>id</c>, <c>displayName</c>, <c>glyph</c>). Codenotch draws Cursor in the neutral text colour
/// (<c>ProviderGlyph.brandColor</c>'s default, white on a dark surface); the palette here is the
/// near-white the plugin's own Cursor action symbol already uses.
///
/// Presence is asked of Cursor's own traces and never touches a credential prompt: the editor's
/// state store, the <c>cursor-agent</c> config, an installed <c>Cursor.app</c>, <c>cursor-agent</c>
/// on PATH, or a <c>cursor-access-token</c> keychain item — enumerated by attributes only, the same
/// no-prompt probe the Claude module uses.
/// </summary>
public sealed class CursorModule : IProviderModule
{
    /// <summary>Near-white (#E3E3E3), the colour of the plugin's Cursor action symbol.</summary>
    private static readonly ProviderPalette NearWhite = new(0xE3, 0xE3, 0xE3);

    public string ProviderId => CursorReader.ReaderId;

    public string DisplayName => CursorReader.ReaderDisplayName;

    public ProviderPalette Palette => NearWhite;

    /// <summary>
    /// Where the editor store and <c>.cursor</c> live; the real home is computed at runtime.
    /// Injectable so tests can point it at a temp directory.
    /// </summary>
    public string HomeDirectory { get; init; } = CursorCredentials.HomeDirectory;

    /// <summary>The login keychain by default; a test passes a scripted one.</summary>
    public IKeychain? Keychain { get; init; }

    /// <summary>
    /// Where an installed <c>Cursor.app</c> is looked for, a test seam. Null means
    /// <c>/Applications</c> and the home's own <c>Applications</c>.
    /// </summary>
    public IReadOnlyList<string>? Applications { get; init; }

    /// <summary>The PATH searched for <c>cursor-agent</c>, a test seam. Null means the process's own.</summary>
    public string? PathEnvironment { get; init; }

    public IUsageReader CreateReader(ReaderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new CursorReader(context, this.HomeDirectory, this.Keychain);
    }

    public bool IsPresent(ReaderContext context) =>
        IsPresent(
            this.HomeDirectory,
            this.Keychain ?? new MacKeychain(),
            this.Applications ?? ["/Applications", Path.Combine(this.HomeDirectory, "Applications")],
            this.PathEnvironment ?? Environment.GetEnvironmentVariable("PATH"));

    /// <summary>Pure apart from the file system, so the rule is testable with temp directories.</summary>
    public static bool IsPresent(string home, IKeychain keychain, IReadOnlyList<string> applications, string? path)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(keychain);
        ArgumentNullException.ThrowIfNull(applications);

        try
        {
            if (File.Exists(CursorCredentials.StorePath(home))
                || File.Exists(CursorCredentials.AgentConfigPath(home)))
            {
                return true;
            }

            if (applications.Any(directory => Directory.Exists(Path.Combine(directory, "Cursor.app"))))
            {
                return true;
            }

            if (path is not null
                && path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Any(directory => File.Exists(Path.Combine(directory, "cursor-agent"))))
            {
                return true;
            }

            // Attributes only: enumeration never reads the secret and never prompts.
            return KeychainQuery.Newest(keychain, [CursorAgentKeychain.Service], CursorAgentKeychain.Account) is not null;
        }
        catch
        {
            // A probe that cannot look has not found anything.
            return false;
        }
    }
}
