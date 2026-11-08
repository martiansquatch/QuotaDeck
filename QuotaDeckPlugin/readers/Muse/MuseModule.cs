namespace QuotaDeck.Readers.Muse;

using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Shared;

/// <summary>
/// Muse's entry in the provider list: id <c>muse</c>, display name "Muse", Meta's blue as its
/// accent.
///
/// Port of the identity surface of Codenotch <c>Sources/Providers/MuseLocalProvider.swift</c>
/// (<c>id</c>, <c>displayName</c>, <c>glyph</c>, <c>isVisibleWhenAbsent</c>, lines 15-40) with the
/// colour of <c>ProviderGlyph.meta</c> (<c>Sources/Providers/ProviderGlyph.swift:122</c>). The
/// reader host finds this class by scanning the readers assembly; nothing else registers it.
/// </summary>
public sealed class MuseModule : IProviderModule
{
    /// <summary>Meta's own blue (#0866FF).</summary>
    public static readonly ProviderPalette MetaBlue = new(0x08, 0x66, 0xFF);

    public string ProviderId => MuseReader.MuseId;

    public string DisplayName => "Muse";

    public ProviderPalette Palette => MetaBlue;

    /// <summary>
    /// Where <c>.local/share/muse</c> and <c>.config/muse</c> live; the real home is computed at
    /// runtime. Injectable so tests can point it at a temp directory.
    /// </summary>
    public string HomeDirectory { get; init; } = MuseCredentials.HomeDirectory;

    /// <summary>Defaults to the login keychain; a test passes a scripted one.</summary>
    public IKeychain? Keychain { get; init; }

    public IUsageReader CreateReader(ReaderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new MuseReader(context, this.HomeDirectory, this.Keychain);
    }

    /// <summary>
    /// A cheap presence probe: the CLI's sessions directory or its login record
    /// (<c>MuseCredentials.anySourceExists</c>). Never touches the keychain, so it cannot prompt.
    /// </summary>
    public bool IsPresent(ReaderContext context) =>
        MuseCredentials.AnySourceExists(
            MuseCredentials.SessionsPath(this.HomeDirectory),
            MuseCredentials.AuthPath(this.HomeDirectory));
}
