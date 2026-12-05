using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace FileDrop.Tests;

/// <summary>End-to-end tests against a real running server on a loopback port.</summary>
public sealed class HttpServerTests : IDisposable
{
    private readonly string _dir;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private readonly FileDropClient _client;
    private readonly Task _serverTask;

    public HttpServerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "filedrop-http-" + Guid.NewGuid().ToString("N")[..8]);
        _port = FreePort();
        var meta = new MetadataStore(_dir);
        var server = new HttpServer(new ChunkStore(_dir, meta), new LinkService(meta), meta, _port, bearerToken: null);
        _serverTask = server.StartAsync(_cts.Token);
        _client = new FileDropClient($"http://127.0.0.1:{_port}");

        // Wait for the listener to come up.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (_client.HealthyAsync().GetAwaiter().GetResult()) return;
            Thread.Sleep(50);
        }
        throw new TimeoutException("Server did not start in time.");
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _serverTask.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _client.Dispose();
        _cts.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static byte[] Bytes(int n)
    {
        var data = new byte[n];
        for (var i = 0; i < n; i++) data[i] = (byte)(i * 7 % 251);
        return data;
    }

    [Fact]
    public async Task HealthEndpointResponds()
    {
        Assert.True(await _client.HealthyAsync());
    }

    [Fact]
    public async Task FullUploadAndDownloadRoundTrip()
    {
        var data = Bytes(5000);
        var session = await _client.UploadFileAsync(WriteTempFile(data), chunkSize: 1024);
        Assert.True(session.Completed);
        Assert.NotNull(session.FileId);

        var files = await _client.ListFilesAsync();
        Assert.Single(files);
        Assert.Equal(data.Length, files[0].Size);

        var link = await _client.CreateLinkAsync(session.FileId!, expiresInSeconds: 3600, maxDownloads: 1);
        var outPath = Path.Combine(_dir, "downloaded.bin");
        await _client.DownloadAsync(link.Token, outPath);
        Assert.Equal(data, await File.ReadAllBytesAsync(outPath));

        // Second download exceeds the cap.
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.DownloadAsync(link.Token, outPath + ".2"));
    }

    [Fact]
    public async Task OffsetMismatchReturns409()
    {
        var data = Bytes(200);
        var session = await _client.CreateUploadAsync("x.bin", data.Length, null);
        await _client.AppendChunkAsync(session.Id, 0, data[..100]);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            _client.AppendChunkAsync(session.Id, 0, data[..50]));
        Assert.Contains("409", ex.Message);

        // The server still reports the true offset, so the client can resume.
        Assert.Equal(100, await _client.GetOffsetAsync(session.Id));
        var done = await _client.AppendChunkAsync(session.Id, 100, data[100..]);
        Assert.True(done.Completed);
    }

    [Fact]
    public async Task Sha256MismatchReturns422AndDiscards()
    {
        var data = Bytes(100);
        var wrongHash = Convert.ToHexString(SHA256.HashData(Bytes(50))).ToLowerInvariant();
        var session = await _client.CreateUploadAsync("x.bin", data.Length, wrongHash);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            _client.AppendChunkAsync(session.Id, 0, data));
        Assert.Contains("422", ex.Message);
        Assert.Empty(await _client.ListFilesAsync());
    }

    [Fact]
    public async Task UnknownUploadReturns404()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetUploadAsync("nope"));
        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task RevokedLinkReturns410()
    {
        var data = Bytes(10);
        var session = await _client.UploadFileAsync(WriteTempFile(data));
        var link = await _client.CreateLinkAsync(session.FileId!, null, null);
        await _client.RevokeLinkAsync(link.Token);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            _client.DownloadAsync(link.Token, Path.Combine(_dir, "gone.bin")));
        Assert.Contains("410", ex.Message);
    }

    [Fact]
    public async Task DeleteFileRemovesItFromListing()
    {
        var data = Bytes(10);
        var session = await _client.UploadFileAsync(WriteTempFile(data));
        await _client.DeleteFileAsync(session.FileId!);
        Assert.Empty(await _client.ListFilesAsync());
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.DeleteFileAsync(session.FileId!));
        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task AbortUploadRemovesSession()
    {
        var session = await _client.CreateUploadAsync("x.bin", 100, null);
        await _client.AbortUploadAsync(session.Id);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetUploadAsync(session.Id));
        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task BearerTokenIsEnforcedWhenConfigured()
    {
        var dir2 = Path.Combine(Path.GetTempPath(), "filedrop-auth-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var port2 = FreePort();
            var meta2 = new MetadataStore(dir2);
            var server2 = new HttpServer(new ChunkStore(dir2, meta2), new LinkService(meta2), meta2, port2, "secret-token");
            using var cts2 = new CancellationTokenSource();
            var task2 = server2.StartAsync(cts2.Token);
            using var noAuth = new FileDropClient($"http://127.0.0.1:{port2}");
            using var authed = new FileDropClient($"http://127.0.0.1:{port2}", "secret-token");

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !await noAuth.HealthyAsync()) await Task.Delay(50);

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => noAuth.ListFilesAsync());
            Assert.Contains("401", ex.Message);
            Assert.Empty(await authed.ListFilesAsync());

            cts2.Cancel();
            try { await task2.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        }
        finally
        {
            if (Directory.Exists(dir2)) Directory.Delete(dir2, recursive: true);
        }
    }

    private string WriteTempFile(byte[] data)
    {
        var path = Path.Combine(_dir, "upload-" + Guid.NewGuid().ToString("N")[..8] + ".bin");
        File.WriteAllBytes(path, data);
        return path;
    }
}
