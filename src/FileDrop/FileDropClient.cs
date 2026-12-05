using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace FileDrop;

/// <summary>
/// Thin HTTP client for a FileDrop server. The CLI is built on it, and so are
/// the integration tests — one code path for both.
/// </summary>
public sealed class FileDropClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly HttpClient _http;

    public FileDropClient(string baseUrl, string? bearerToken = null)
    {
        // Connect with a raw socket, not the platform HTTP stack: the default
        // handler routes through the environment proxy, which cannot reach a
        // loopback server, while a direct socket connects fine.
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var address = addresses.FirstOrDefault(IPAddress.IsLoopback) ?? addresses[0];
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(address, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        };
        _http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/") };
        if (bearerToken is not null)
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
    }

    public void Dispose() => _http.Dispose();

    public async Task<bool> HealthyAsync()
    {
        try
        {
            using var res = await _http.GetAsync("health");
            return res.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public async Task<UploadSession> CreateUploadAsync(string fileName, long size, string? sha256)
    {
        using var res = await _http.PostAsJsonAsync("api/uploads", new { fileName, size, sha256 }, Json);
        await EnsureSuccessAsync(res);
        return (await res.Content.ReadFromJsonAsync<UploadSession>(Json))!;
    }

    public async Task<UploadSession> GetUploadAsync(string id)
    {
        using var res = await _http.GetAsync($"api/uploads/{id}");
        await EnsureSuccessAsync(res);
        return (await res.Content.ReadFromJsonAsync<UploadSession>(Json))!;
    }

    public async Task<long> GetOffsetAsync(string id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, $"api/uploads/{id}");
        using var res = await _http.SendAsync(request);
        await EnsureSuccessAsync(res);
        return long.Parse(res.Headers.GetValues("Upload-Offset").Single());
    }

    /// <summary>Uploads one chunk; returns the session as the server sees it afterwards.</summary>
    public async Task<UploadSession> AppendChunkAsync(string id, long offset, byte[] chunk)
    {
        using var content = new ByteArrayContent(chunk);
        using var request = new HttpRequestMessage(new HttpMethod("PATCH"), $"api/uploads/{id}") { Content = content };
        request.Headers.TryAddWithoutValidation("Upload-Offset", offset.ToString());
        using var res = await _http.SendAsync(request);
        await EnsureSuccessAsync(res);
        return (await res.Content.ReadFromJsonAsync<UploadSession>(Json))!;
    }

    public async Task AbortUploadAsync(string id)
    {
        using var res = await _http.DeleteAsync($"api/uploads/{id}");
        await EnsureSuccessAsync(res);
    }

    public async Task<List<StoredFile>> ListFilesAsync()
    {
        using var res = await _http.GetAsync("api/files");
        await EnsureSuccessAsync(res);
        return (await res.Content.ReadFromJsonAsync<List<StoredFile>>(Json))!;
    }

    public async Task DeleteFileAsync(string id)
    {
        using var res = await _http.DeleteAsync($"api/files/{id}");
        await EnsureSuccessAsync(res);
    }

    public async Task<ShareLink> CreateLinkAsync(string fileId, int? expiresInSeconds, int? maxDownloads)
    {
        using var res = await _http.PostAsJsonAsync("api/links", new { fileId, expiresInSeconds, maxDownloads }, Json);
        await EnsureSuccessAsync(res);
        return (await res.Content.ReadFromJsonAsync<ShareLink>(Json))!;
    }

    public async Task<List<ShareLink>> ListLinksAsync()
    {
        using var res = await _http.GetAsync("api/links");
        await EnsureSuccessAsync(res);
        return (await res.Content.ReadFromJsonAsync<List<ShareLink>>(Json))!;
    }

    public async Task RevokeLinkAsync(string token)
    {
        using var res = await _http.DeleteAsync($"api/links/{token}");
        await EnsureSuccessAsync(res);
    }

    /// <summary>Downloads a shared file to <paramref name="outPath"/>; throws on a dead link.</summary>
    public async Task DownloadAsync(string token, string outPath)
    {
        using var res = await _http.GetAsync($"s/{token}", HttpCompletionOption.ResponseHeadersRead);
        await EnsureSuccessAsync(res);
        await using var input = await res.Content.ReadAsStreamAsync();
        await using var output = File.Create(outPath);
        await input.CopyToAsync(output);
    }

    /// <summary>
    /// Uploads a whole file in chunks, hashing it first so the server can verify
    /// integrity on the final chunk. A chunk rejected with an offset conflict is
    /// retried from the offset the server reports, so a dropped connection
    /// resumes instead of restarting the upload.
    /// </summary>
    public async Task<UploadSession> UploadFileAsync(string path, int chunkSize = 64 * 1024, IProgress<(long Sent, long Total)>? progress = null)
    {
        var info = new FileInfo(path);
        string sha256;
        await using (var stream = File.OpenRead(path))
        {
            sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        var session = await CreateUploadAsync(info.Name, info.Length, sha256);
        await using var file = File.OpenRead(path);
        while (session.Offset < session.Size)
        {
            file.Position = session.Offset;
            var buffer = new byte[Math.Min(chunkSize, session.Size - session.Offset)];
            var read = await file.ReadAsync(buffer);
            try
            {
                session = await AppendChunkAsync(session.Id, session.Offset, buffer[..read]);
            }
            catch (HttpRequestException ex) when (ex.Message.Contains("409"))
            {
                // Server and client disagreed on the offset; trust the server and retry.
                var offset = await GetOffsetAsync(session.Id);
                session = session with { Offset = offset };
                continue;
            }
            progress?.Report((session.Offset, session.Size));
        }
        return session;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage res)
    {
        if (res.IsSuccessStatusCode) return;
        var body = await res.Content.ReadAsStringAsync();
        var detail = ExtractError(body) ?? res.ReasonPhrase;
        throw new HttpRequestException($"Server returned {(int)res.StatusCode}: {detail}");
    }

    private static string? ExtractError(string body)
    {
        try
        {
            var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(body) ? null : body.Trim();
        }
    }
}
