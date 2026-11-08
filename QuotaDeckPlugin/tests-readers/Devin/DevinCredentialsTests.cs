namespace QuotaDeck.Readers.Tests.Devin;

using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Devin;

/// <summary>
/// The two credential sources of Codenotch <c>Sources/Providers/DevinCredentials.swift</c> — Devin
/// Desktop's <c>ItemTable</c> first, Devin CLI's <c>credentials.toml</c> second — on synthetic files
/// in a temp home. Nothing here opens the developer's own Devin state.
/// </summary>
public class DevinCredentialsTests
{
    [Fact]
    public void PathsAreDevinsOwn()
    {
        Assert.Equal(
            Path.Combine("/home", "Library", "Application Support", "Devin", "User", "globalStorage", "state.vscdb"),
            DevinCredentials.StorePath("/home"));
        Assert.Equal(
            Path.Combine("/home", ".local", "share", "devin", "credentials.toml"),
            DevinCredentials.CliCredentialsPath("/home"));
    }

    [Fact]
    public void TheDesktopStoreYieldsTheKeyAndTheAddress()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();

        var auth = DevinCredentials.LoadFromDatabase(home.StorePath);

        Assert.NotNull(auth);
        Assert.Equal("test-only-key", auth.ApiKey);
        Assert.Equal("user@example.com", auth.Email);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"email":"user@example.com"}""")]
    [InlineData("""{"apiKey":"   ","email":"user@example.com"}""")]
    [InlineData("""{"apiKey":42}""")]
    [InlineData("""{"apiKey":"k","email":7}""")]
    [InlineData("\"bare\"")]
    public void ADesktopStoreWithNoUsableSignInHasNothingToBorrow(string? authStatus)
    {
        using var home = new DevinTestHome();
        home.WriteDatabase(authStatus);

        Assert.Null(DevinCredentials.LoadFromDatabase(home.StorePath));
    }

    [Fact]
    public void ANullEmailIsAnAbsentAddressAndTheKeyIsKeptAsStored()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase("""{"apiKey":" spaced-key ","email":null}""");

        var auth = DevinCredentials.LoadFromDatabase(home.StorePath);

        Assert.NotNull(auth);
        Assert.Equal(" spaced-key ", auth.ApiKey);
        Assert.Null(auth.Email);
    }

    [Fact]
    public void AMissingOrForeignStoreHasNothingToBorrow()
    {
        using var home = new DevinTestHome();
        Assert.Null(DevinCredentials.LoadFromDatabase(home.StorePath));

        // A file that is not SQLite at all.
        Directory.CreateDirectory(Path.GetDirectoryName(home.StorePath)!);
        File.WriteAllText(home.StorePath, "not a database");
        Assert.Null(DevinCredentials.LoadFromDatabase(home.StorePath));
    }

    [Fact]
    public void ReadingTheStoreLeavesNoSidecarsBehind()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var directory = Path.GetDirectoryName(home.StorePath)!;
        var before = Directory.GetFiles(directory).Order().ToArray();

        DevinCredentials.LoadFromDatabase(home.StorePath);

        Assert.Equal(before, Directory.GetFiles(directory).Order().ToArray());
    }

    [Theory]
    [InlineData("windsurf_api_key = \"devin-session-token$test-key\"", "devin-session-token$test-key")]
    [InlineData("other = \"x\"\nwindsurf_api_key = \"second-line\"\n", "second-line")]
    [InlineData("windsurf_api_key = \"crlf-key\"\r\n", "crlf-key")]
    [InlineData("windsurf_api_key = \"  padded  \"", "padded")]
    [InlineData("windsurf_api_key = \"first\"\nwindsurf_api_key = \"second\"", "first")]
    public void TheCliFileYieldsTheQuotedKey(string content, string expected)
    {
        using var home = new DevinTestHome();
        home.WriteCli(content);

        var auth = DevinCredentials.LoadFromCli(home.CliPath);

        Assert.NotNull(auth);
        Assert.Equal(expected, auth.ApiKey);
        Assert.Null(auth.Email);
    }

    [Theory]
    [InlineData("")]
    [InlineData("windsurf_api_key = \"\"")]
    [InlineData("windsurf_api_key = \"   \"")]
    [InlineData("windsurf_api_key = unquoted")]
    [InlineData("  windsurf_api_key = \"indented\"")]
    [InlineData("api_key = \"other\"")]
    public void ACliFileWithNoUsableKeyHasNothingToBorrow(string content)
    {
        using var home = new DevinTestHome();
        home.WriteCli(content);

        Assert.Null(DevinCredentials.LoadFromCli(home.CliPath));
    }

    [Fact]
    public void AMissingOrNonUtf8CliFileHasNothingToBorrow()
    {
        using var home = new DevinTestHome();
        Assert.Null(DevinCredentials.LoadFromCli(home.CliPath));

        home.WriteCli(string.Empty);
        File.WriteAllBytes(home.CliPath, [.. "windsurf_api_key = \""u8, 0xFF, 0xFE, (byte)'"']);
        Assert.Null(DevinCredentials.LoadFromCli(home.CliPath));
    }

    /// <summary>
    /// Desktop first: with both signed in, the store's account wins, so a machine with both never
    /// flips between accounts.
    /// </summary>
    [Fact]
    public void TheDesktopStoreWinsOverTheCliFile()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        home.WriteCli("windsurf_api_key = \"cli-key\"");

        Assert.Equal("test-only-key", DevinCredentials.Load(home.StorePath, home.CliPath).ApiKey);
    }

    [Fact]
    public void TheCliFileIsReachedWhenTheStoreHasNoSignIn()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase(authStatus: null);
        home.WriteCli("windsurf_api_key = \"cli-key\"");

        Assert.Equal("cli-key", DevinCredentials.Load(home.StorePath, home.CliPath).ApiKey);
    }

    [Fact]
    public void NeitherSourceIsNeedsAuth()
    {
        using var home = new DevinTestHome();

        var thrown = Assert.Throws<ReaderException>(() => DevinCredentials.Load(home.StorePath, home.CliPath));
        Assert.Equal(ReaderErrorKind.NeedsAuth, thrown.Error.Kind);
    }

    [Fact]
    public void AnySourceExistsFollowsEitherFile()
    {
        using var home = new DevinTestHome();
        Assert.False(DevinCredentials.AnySourceExists(home.StorePath, home.CliPath));

        home.WriteCli("windsurf_api_key = \"\"");
        Assert.True(DevinCredentials.AnySourceExists(home.StorePath, home.CliPath));

        File.Delete(home.CliPath);
        home.WriteDatabase(authStatus: null);
        Assert.True(DevinCredentials.AnySourceExists(home.StorePath, home.CliPath));
    }
}
