namespace QuotaDeck.Readers.Devin;

using QuotaDeck.Core.Readers;

/// <summary>
/// Devin's entry in the provider list.
///
/// Port of the registration half of Codenotch <c>Sources/Providers/DevinLocalProvider.swift</c>
/// (<c>id</c>/<c>displayName</c>/<c>glyph</c> lines 10-12 and <c>isVisibleWhenAbsent</c> lines
/// 28-30). Presence is asked of Devin's own files — Devin Desktop's store or Devin CLI's
/// credentials file — and never opens either, so a machine that never had Devin says "not
/// installed" while one that has it and is signed out reads as <c>needsAuth</c>.
/// <c>signInRoute</c> (lines 32-35) has no counterpart in the module contract.
/// </summary>
public sealed class DevinModule : IProviderModule
{
    /// <summary>
    /// QuotaDeck's own accent for Devin (#7B61FF). Codenotch draws Devin as a template glyph with no
    /// colour of its own, so there is no Swift value to port.
    /// </summary>
    private static readonly ProviderPalette Violet = new(0x7B, 0x61, 0xFF);

    /// <summary>The current user's home, computed at runtime like Codex's.</summary>
    public static string DefaultHomeDirectory
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrEmpty(home)
                ? Environment.GetEnvironmentVariable("HOME") ?? string.Empty
                : home;
        }
    }

    public string ProviderId => DevinReader.ReaderId;

    public string DisplayName => DevinReader.ReaderDisplayName;

    public ProviderPalette Palette => Violet;

    /// <summary>
    /// Where Devin Desktop's and Devin CLI's state live; the real home by default. Injectable so
    /// tests can point it at a temp directory.
    /// </summary>
    public string HomeDirectory { get; init; } = DefaultHomeDirectory;

    public IUsageReader CreateReader(ReaderContext context) => new DevinReader(context, this.HomeDirectory);

    /// <summary>A cheap presence probe: either source file exists. Neither file is opened.</summary>
    public bool IsPresent(ReaderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // The context is deliberately unused: its DataDirectory is QuotaDeck's store, while presence
        // is a question about Devin's own files.
        return DevinCredentials.AnySourceExists(
            DevinCredentials.StorePath(this.HomeDirectory),
            DevinCredentials.CliCredentialsPath(this.HomeDirectory));
    }
}
