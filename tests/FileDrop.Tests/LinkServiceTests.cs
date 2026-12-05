namespace FileDrop.Tests;

public sealed class LinkServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly MetadataStore _meta;
    private readonly LinkService _links;

    public LinkServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "filedrop-links-" + Guid.NewGuid().ToString("N")[..8]);
        _meta = new MetadataStore(_dir);
        _links = new LinkService(_meta);
        _meta.AddFile(new StoredFile("file1234567890ab", "report.pdf", 42, new string('a', 64), DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void CreateAndResolveRoundTrips()
    {
        var link = _links.Create("file1234567890ab", null, null);
        Assert.NotEmpty(link.Token);
        var (file, failure) = _links.Resolve(link.Token);
        Assert.Null(failure);
        Assert.NotNull(file);
        Assert.Equal("report.pdf", file!.FileName);
    }

    [Fact]
    public void TokenIsUrlSafe()
    {
        var link = _links.Create("file1234567890ab", null, null);
        Assert.DoesNotContain("+", link.Token);
        Assert.DoesNotContain("/", link.Token);
        Assert.DoesNotContain("=", link.Token);
    }

    [Fact]
    public void UnknownTokenIsNotFound()
    {
        var (_, failure) = _links.Resolve("no-such-token");
        Assert.Equal(LinkFailure.NotFound, failure);
    }

    [Fact]
    public void CreateForUnknownFileThrows()
    {
        Assert.Throws<KeyNotFoundException>(() => _links.Create("missing", null, null));
    }

    [Fact]
    public void CreateValidatesLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _links.Create("file1234567890ab", 0, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => _links.Create("file1234567890ab", -5, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => _links.Create("file1234567890ab", null, 0));
    }

    [Fact]
    public void RevokedLinkCannotBeResolved()
    {
        var link = _links.Create("file1234567890ab", null, null);
        Assert.True(_links.Revoke(link.Token));
        var (_, failure) = _links.Resolve(link.Token);
        Assert.Equal(LinkFailure.Revoked, failure);
        Assert.False(_links.Revoke("no-such-token"));
    }

    [Fact]
    public void ExpiredLinkCannotBeResolved()
    {
        // A link created with a 1-second expiry, then time-travelled by editing
        // the stored record — exercises the expiry check without a real wait.
        var link = _links.Create("file1234567890ab", 3600, null);
        _meta.UpdateLink(link with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) });
        var (_, failure) = _links.Resolve(link.Token);
        Assert.Equal(LinkFailure.Expired, failure);
    }

    [Fact]
    public void DownloadCapIsEnforced()
    {
        var link = _links.Create("file1234567890ab", null, 2);
        Assert.True(_links.RecordDownload(link.Token));
        Assert.True(_links.RecordDownload(link.Token));
        var (_, failure) = _links.Resolve(link.Token);
        Assert.Equal(LinkFailure.Exhausted, failure);
    }

    [Fact]
    public void DownloadCountPersistsAcrossInstances()
    {
        var link = _links.Create("file1234567890ab", null, 5);
        _links.RecordDownload(link.Token);
        _links.RecordDownload(link.Token);
        var reopened = new LinkService(new MetadataStore(_dir));
        var stored = reopened.List().Single(l => l.Token == link.Token);
        Assert.Equal(2, stored.Downloads);
    }

    [Fact]
    public void ResolveFailsWhenFileWasDeleted()
    {
        var link = _links.Create("file1234567890ab", null, null);
        _meta.RemoveFile("file1234567890ab");
        var (_, failure) = _links.Resolve(link.Token);
        Assert.Equal(LinkFailure.FileMissing, failure);
    }

    [Fact]
    public void ListReturnsAllLinks()
    {
        _links.Create("file1234567890ab", null, null);
        _links.Create("file1234567890ab", 60, 1);
        Assert.Equal(2, _links.List().Count);
    }
}
