namespace FileDrop.Tests;

public sealed class MetadataStoreTests : IDisposable
{
    private readonly string _dir;

    public MetadataStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "filedrop-meta-" + Guid.NewGuid().ToString("N")[..8]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void FilesAndLinksSurviveRestart()
    {
        var store = new MetadataStore(_dir);
        store.AddFile(new StoredFile("abc", "a.txt", 10, new string('b', 64), DateTimeOffset.UtcNow));
        store.AddLink(new ShareLink("tok1", "abc", null, 3, 0, DateTimeOffset.UtcNow, false));

        var reopened = new MetadataStore(_dir);
        Assert.Single(reopened.Files);
        Assert.Equal("a.txt", reopened.Files[0].FileName);
        Assert.Single(reopened.Links);
        Assert.Equal(3, reopened.Links[0].MaxDownloads);
    }

    [Fact]
    public void AddingSameFileTwiceIsIdempotent()
    {
        var store = new MetadataStore(_dir);
        var file = new StoredFile("abc", "a.txt", 10, new string('b', 64), DateTimeOffset.UtcNow);
        store.AddFile(file);
        store.AddFile(file);
        Assert.Single(store.Files);
    }

    [Fact]
    public void RemoveFileReturnsFalseWhenMissing()
    {
        var store = new MetadataStore(_dir);
        Assert.False(store.RemoveFile("nope"));
        store.AddFile(new StoredFile("abc", "a.txt", 10, new string('b', 64), DateTimeOffset.UtcNow));
        Assert.True(store.RemoveFile("abc"));
        Assert.Empty(store.Files);
    }

    [Fact]
    public void UpdateLinkPersistsDownloadCount()
    {
        var store = new MetadataStore(_dir);
        var link = new ShareLink("tok1", "abc", null, null, 0, DateTimeOffset.UtcNow, false);
        store.AddLink(link);
        store.UpdateLink(link with { Downloads = 4 });
        Assert.Equal(4, new MetadataStore(_dir).Links[0].Downloads);
    }

    [Fact]
    public void FindReturnsNullWhenMissing()
    {
        var store = new MetadataStore(_dir);
        Assert.Null(store.FindFile("nope"));
        Assert.Null(store.FindLink("nope"));
    }
}
