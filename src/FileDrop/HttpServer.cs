using System.Net;
using System.Text;
using System.Text.Json;

namespace FileDrop;

/// <summary>
/// The HTTP front end: an <see cref="HttpListener"/> server that exposes the
/// upload-session protocol, file/link management, and public share downloads.
/// All <c>/api/*</c> routes take an optional bearer token (the share token is
/// the only credential for <c>/s/{token}</c> downloads, by design).
/// </summary>
public sealed class HttpServer
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private const int MaxChunkBytes = 8 * 1024 * 1024;

    private readonly ChunkStore _chunks;
    private readonly LinkService _links;
    private readonly MetadataStore _meta;
    private readonly int _port;
    private readonly string? _bearerToken;

    public HttpServer(ChunkStore chunks, LinkService links, MetadataStore meta, int port, string? bearerToken)
    {
        _chunks = chunks;
        _links = links;
        _meta = meta;
        _port = port;
        _bearerToken = bearerToken;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        listener.Start();
        Console.WriteLine($"FileDrop listening on http://127.0.0.1:{_port}/ (data: {_meta.DataDir})");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(ct);
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var requestId = Guid.NewGuid().ToString("N")[..12];
        try
        {
            var method = ctx.Request.HttpMethod;
            var path = ctx.Request.Url!.AbsolutePath.TrimEnd('/');

            if (path == "/health" && method == "GET")
            {
                await WriteJsonAsync(ctx, 200, new { status = "ok" });
                return;
            }

            if (path.StartsWith("/s/", StringComparison.Ordinal) && method == "GET")
            {
                await DownloadShareAsync(ctx, path["/s/".Length..]);
                return;
            }

            if (!path.StartsWith("/api/", StringComparison.Ordinal))
            {
                await WriteJsonAsync(ctx, 404, new { error = "not found" });
                return;
            }

            if (_bearerToken is not null && !Authorized(ctx))
            {
                await WriteJsonAsync(ctx, 401, new { error = "bearer token required" });
                return;
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var handled = (segments, method) switch
            {
                (["api", "uploads"], "POST") => await CreateUploadAsync(ctx),
                (["api", "uploads", var id], "GET") => await GetUploadAsync(ctx, id),
                (["api", "uploads", var id], "HEAD") => await HeadUploadAsync(ctx, id),
                (["api", "uploads", var id], "PATCH") => await PatchUploadAsync(ctx, id),
                (["api", "uploads", var id], "DELETE") => await AbortUploadAsync(ctx, id),
                (["api", "files"], "GET") => await WriteJsonAsync(ctx, 200, _meta.Files),
                (["api", "files", var id], "GET") => await GetFileAsync(ctx, id),
                (["api", "files", var id], "DELETE") => await DeleteFileAsync(ctx, id),
                (["api", "links"], "POST") => await CreateLinkAsync(ctx),
                (["api", "links"], "GET") => await WriteJsonAsync(ctx, 200, _links.List()),
                (["api", "links", var token], "DELETE") => await RevokeLinkAsync(ctx, token),
                _ => await WriteJsonAsync(ctx, 404, new { error = "not found" }),
            };
            _ = handled;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{requestId}] {ex.GetType().Name}: {ex.Message}");
            try { await WriteJsonAsync(ctx, 500, new { error = "internal error" }); } catch { /* socket gone */ }
        }
        finally
        {
            ctx.Response.Close();
        }
    }

    // ---- uploads ----

    private sealed record CreateUploadRequest(string? FileName, long Size, string? Sha256);

    private async Task<bool> CreateUploadAsync(HttpListenerContext ctx)
    {
        var req = await ReadJsonAsync<CreateUploadRequest>(ctx);
        if (req is null || string.IsNullOrWhiteSpace(req.FileName))
            return await WriteJsonAsync(ctx, 400, new { error = "fileName is required" });
        try
        {
            var session = _chunks.Create(req.FileName, req.Size, req.Sha256);
            return await WriteJsonAsync(ctx, 201, session);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return await WriteJsonAsync(ctx, 400, new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return await WriteJsonAsync(ctx, 400, new { error = ex.Message });
        }
    }

    private async Task<bool> GetUploadAsync(HttpListenerContext ctx, string id)
    {
        var session = _chunks.Get(id);
        return session is null
            ? await WriteJsonAsync(ctx, 404, new { error = $"no upload session '{id}'" })
            : await WriteJsonAsync(ctx, 200, session);
    }

    private async Task<bool> HeadUploadAsync(HttpListenerContext ctx, string id)
    {
        var session = _chunks.Get(id);
        if (session is null)
            return await WriteJsonAsync(ctx, 404, new { error = $"no upload session '{id}'" });
        ctx.Response.Headers["Upload-Offset"] = session.Offset.ToString();
        ctx.Response.Headers["Upload-Length"] = session.Size.ToString();
        ctx.Response.StatusCode = 200;
        return true;
    }

    private async Task<bool> PatchUploadAsync(HttpListenerContext ctx, string id)
    {
        if (!long.TryParse(ctx.Request.Headers["Upload-Offset"], out var offset))
            return await WriteJsonAsync(ctx, 400, new { error = "Upload-Offset header is required" });
        if (ctx.Request.ContentLength64 < 0 || ctx.Request.ContentLength64 > MaxChunkBytes)
            return await WriteJsonAsync(ctx, 413, new { error = $"chunk must be at most {MaxChunkBytes} bytes" });

        var chunk = await ReadBodyAsync(ctx.Request);
        try
        {
            var session = _chunks.Append(id, offset, chunk);
            return await WriteJsonAsync(ctx, 200, new
            {
                session.Id,
                session.Offset,
                session.Completed,
                session.FileId,
            });
        }
        catch (KeyNotFoundException ex)
        {
            return await WriteJsonAsync(ctx, 404, new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return await WriteJsonAsync(ctx, 409, new { error = ex.Message });
        }
        catch (InvalidDataException ex)
        {
            return await WriteJsonAsync(ctx, 422, new { error = ex.Message });
        }
    }

    private async Task<bool> AbortUploadAsync(HttpListenerContext ctx, string id)
    {
        if (!_chunks.Abort(id))
            return await WriteJsonAsync(ctx, 404, new { error = $"no upload session '{id}'" });
        ctx.Response.StatusCode = 204;
        return true;
    }

    // ---- files ----

    private async Task<bool> GetFileAsync(HttpListenerContext ctx, string id)
    {
        var file = _meta.FindFile(id);
        return file is null
            ? await WriteJsonAsync(ctx, 404, new { error = $"no file '{id}'" })
            : await WriteJsonAsync(ctx, 200, file);
    }

    private async Task<bool> DeleteFileAsync(HttpListenerContext ctx, string id)
    {
        var file = _meta.FindFile(id);
        if (file is null)
            return await WriteJsonAsync(ctx, 404, new { error = $"no file '{id}'" });
        _meta.RemoveFile(id);
        _chunks.DeleteStoredFile(file.Sha256);
        ctx.Response.StatusCode = 204;
        return true;
    }

    // ---- links ----

    private sealed record CreateLinkRequest(string? FileId, int? ExpiresInSeconds, int? MaxDownloads);

    private async Task<bool> CreateLinkAsync(HttpListenerContext ctx)
    {
        var req = await ReadJsonAsync<CreateLinkRequest>(ctx);
        if (req is null || string.IsNullOrWhiteSpace(req.FileId))
            return await WriteJsonAsync(ctx, 400, new { error = "fileId is required" });
        try
        {
            var link = _links.Create(req.FileId, req.ExpiresInSeconds, req.MaxDownloads);
            return await WriteJsonAsync(ctx, 201, link);
        }
        catch (KeyNotFoundException ex)
        {
            return await WriteJsonAsync(ctx, 404, new { error = ex.Message });
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return await WriteJsonAsync(ctx, 400, new { error = ex.Message });
        }
    }

    private async Task<bool> RevokeLinkAsync(HttpListenerContext ctx, string token)
    {
        if (!_links.Revoke(token))
            return await WriteJsonAsync(ctx, 404, new { error = $"no link '{token}'" });
        ctx.Response.StatusCode = 204;
        return true;
    }

    // ---- public share downloads ----

    private async Task DownloadShareAsync(HttpListenerContext ctx, string token)
    {
        var (file, failure) = _links.Resolve(token);
        if (file is null)
        {
            var status = failure switch
            {
                LinkFailure.NotFound => 404,
                LinkFailure.Revoked => 410,
                LinkFailure.Expired => 410,
                LinkFailure.Exhausted => 410,
                LinkFailure.FileMissing => 404,
                _ => 404,
            };
            var message = failure switch
            {
                LinkFailure.Revoked => "link revoked",
                LinkFailure.Expired => "link expired",
                LinkFailure.Exhausted => "download limit reached",
                LinkFailure.FileMissing => "file no longer stored",
                _ => "link not found",
            };
            await WriteJsonAsync(ctx, status, new { error = message });
            return;
        }

        var path = _chunks.StoredPath(file);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.ContentLength64 = file.Size;
        ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{file.FileName}\"";
        await using var stream = File.OpenRead(path);
        await stream.CopyToAsync(ctx.Response.OutputStream);
        _links.RecordDownload(token);
    }

    // ---- helpers ----

    private bool Authorized(HttpListenerContext ctx)
    {
        var header = ctx.Request.Headers["Authorization"];
        return header is not null &&
               header.StartsWith("Bearer ", StringComparison.Ordinal) &&
               string.Equals(header["Bearer ".Length..].Trim(), _bearerToken, StringComparison.Ordinal);
    }

    private static async Task<byte[]> ReadBodyAsync(HttpListenerRequest request)
    {
        using var ms = new MemoryStream();
        await request.InputStream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerContext ctx) where T : class
    {
        try
        {
            var body = await ReadBodyAsync(ctx.Request);
            return body.Length == 0 ? null : JsonSerializer.Deserialize<T>(body, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<bool> WriteJsonAsync(HttpListenerContext ctx, int status, object value)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Json));
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        return true;
    }
}
