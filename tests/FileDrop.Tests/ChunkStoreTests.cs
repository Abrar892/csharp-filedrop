using System.Security.Cryptography;

namespace FileDrop.Tests;

public sealed class ChunkStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly MetadataStore _meta;
    private readonly ChunkStore _store;

    public ChunkStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "filedrop-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _meta = new MetadataStore(_dir);
        _store = new ChunkStore(_dir, _meta);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static byte[] Bytes(int n, byte seed = 0)
    {
        var data = new byte[n];
        for (var i = 0; i < n; i++) data[i] = (byte)(seed + i);
        return data;
    }

    private static string Sha256(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public void SingleChunkUploadCompletesAndStoresFile()
    {
        var data = Bytes(100);
        var session = _store.Create("hello.bin", data.Length, Sha256(data));
        var done = _store.Append(session.Id, 0, data);

        Assert.True(done.Completed);
        Assert.Equal(data.Length, done.Offset);
        Assert.NotNull(done.FileId);
        var file = _meta.FindFile(done.FileId!);
        Assert.NotNull(file);
        Assert.Equal("hello.bin", file!.FileName);
        Assert.Equal(Sha256(data), file.Sha256);
        Assert.Equal(data, File.ReadAllBytes(_store.StoredPath(file)));
    }

    [Fact]
    public void MultiChunkUploadTracksOffset()
    {
        var data = Bytes(1000);
        var session = _store.Create("big.bin", data.Length, null);
        var afterFirst = _store.Append(session.Id, 0, data.AsSpan(0, 400));
        Assert.False(afterFirst.Completed);
        Assert.Equal(400, afterFirst.Offset);
        var afterSecond = _store.Append(session.Id, 400, data.AsSpan(400, 600));
        Assert.True(afterSecond.Completed);
        Assert.Equal(1000, afterSecond.Offset);
    }

    [Fact]
    public void WrongOffsetIsRejected()
    {
        var session = _store.Create("a.bin", 100, null);
        _store.Append(session.Id, 0, Bytes(50));
        var ex = Assert.Throws<InvalidOperationException>(() => _store.Append(session.Id, 0, Bytes(10)));
        Assert.Contains("expected 50", ex.Message);
    }

    [Fact]
    public void ChunkOverrunningDeclaredSizeIsRejected()
    {
        var session = _store.Create("a.bin", 50, null);
        Assert.Throws<InvalidOperationException>(() => _store.Append(session.Id, 0, Bytes(60)));
    }

    [Fact]
    public void Sha256MismatchDiscardsUpload()
    {
        var data = Bytes(100);
        var session = _store.Create("a.bin", data.Length, Sha256(Bytes(100, 7)));
        var ex = Assert.Throws<InvalidDataException>(() => _store.Append(session.Id, 0, data));
        Assert.Contains("SHA-256 mismatch", ex.Message);
        Assert.Null(_store.Get(session.Id));
        Assert.Empty(_meta.Files);
    }

    [Fact]
    public void AppendingToCompletedSessionIsRejected()
    {
        var data = Bytes(10);
        var session = _store.Create("a.bin", data.Length, null);
        _store.Append(session.Id, 0, data);
        Assert.Throws<InvalidOperationException>(() => _store.Append(session.Id, 10, Bytes(1)));
    }

    [Fact]
    public void UnknownSessionThrowsKeyNotFound()
    {
        Assert.Throws<KeyNotFoundException>(() => _store.Append("nope", 0, Bytes(1)));
        Assert.Null(_store.Get("nope"));
    }

    [Fact]
    public void AbortDeletesStagedBytes()
    {
        var session = _store.Create("a.bin", 100, null);
        _store.Append(session.Id, 0, Bytes(50));
        Assert.True(_store.Abort(session.Id));
        Assert.Null(_store.Get(session.Id));
        Assert.False(_store.Abort(session.Id));
    }

    [Fact]
    public void IdenticalContentStoredOnce()
    {
        var data = Bytes(64);
        var first = _store.Create("one.bin", data.Length, null);
        var done1 = _store.Append(first.Id, 0, data);
        var second = _store.Create("two.bin", data.Length, null);
        var done2 = _store.Append(second.Id, 0, data);
        // Two uploads, two file records (different names), but one blob on disk.
        Assert.NotEqual(done1.FileId, done2.FileId);
        Assert.Equal(_meta.FindFile(done1.FileId!)!.Sha256, _meta.FindFile(done2.FileId!)!.Sha256);
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "files")));
        Assert.Equal(2, _meta.Files.Count);
    }

    [Fact]
    public void SessionsSurviveRestart()
    {
        var session = _store.Create("a.bin", 100, null);
        _store.Append(session.Id, 0, Bytes(40));
        var reopened = new ChunkStore(_dir, new MetadataStore(_dir));
        var resumed = reopened.Get(session.Id);
        Assert.NotNull(resumed);
        Assert.Equal(40, resumed!.Offset);
        var done = reopened.Append(session.Id, 40, Bytes(60, 40));
        Assert.True(done.Completed);
    }

    [Fact]
    public void CreateValidatesInputs()
    {
        Assert.Throws<ArgumentException>(() => _store.Create("", 10, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.Create("a.bin", -1, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.Create("a.bin", ChunkStore.MaxFileSize + 1, null));
        Assert.Throws<ArgumentException>(() => _store.Create("a.bin", 10, "not-a-hash"));
    }

    [Fact]
    public void EmptyFileUploadCompletesImmediately()
    {
        var session = _store.Create("empty.txt", 0, Sha256(Array.Empty<byte>()));
        // Zero bytes: a zero-length final chunk completes the upload.
        var done = _store.Append(session.Id, 0, Array.Empty<byte>());
        Assert.True(done.Completed);
        Assert.NotNull(done.FileId);
    }
}
