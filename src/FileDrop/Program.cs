namespace FileDrop;

/// <summary>
/// filedrop — a resumable file-upload server with expiring share links.
/// One binary is both the server and the client:
///
///   filedrop serve [--port 8080] [--data ./data] [--token TOKEN]
///   filedrop upload &lt;file&gt; [--server URL] [--token TOKEN]
///   filedrop files [--server URL] [--token TOKEN]
///   filedrop share &lt;file-id&gt; [--expires SEC] [--max-downloads N] [--server URL] [--token TOKEN]
///   filedrop links [--server URL] [--token TOKEN]
///   filedrop revoke &lt;token&gt; [--server URL] [--token TOKEN]
///   filedrop download &lt;token&gt; &lt;out-path&gt; [--server URL]
///   filedrop delete &lt;file-id&gt; [--server URL] [--token TOKEN]
/// </summary>
internal static class Program
{
    private const string DefaultServer = "http://127.0.0.1:8080";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            return args[0] switch
            {
                "serve" => await ServeAsync(args[1..]),
                "upload" => await UploadAsync(args[1..]),
                "files" => await FilesAsync(args[1..]),
                "share" => await ShareAsync(args[1..]),
                "links" => await LinksAsync(args[1..]),
                "revoke" => await RevokeAsync(args[1..]),
                "download" => await DownloadAsync(args[1..]),
                "delete" => await DeleteAsync(args[1..]),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            filedrop — resumable file-upload server with share links

            Usage:
              filedrop serve [--port 8080] [--data ./data] [--token TOKEN]
              filedrop upload <file> [--server URL] [--token TOKEN]
              filedrop files [--server URL] [--token TOKEN]
              filedrop share <file-id> [--expires SEC] [--max-downloads N] [--server URL] [--token TOKEN]
              filedrop links [--server URL] [--token TOKEN]
              filedrop revoke <token> [--server URL] [--token TOKEN]
              filedrop download <token> <out-path> [--server URL]
              filedrop delete <file-id> [--server URL] [--token TOKEN]

            Defaults: server http://127.0.0.1:8080, data ./data.
            Uploads are chunked (64 KiB) and SHA-256 verified; a failed chunk is
            retried from the offset the server reports, so uploads resume.
            """);
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"error: unknown command '{cmd}' (try `filedrop --help`)");
        return 2;
    }

    // ---- option parsing ----

    private sealed class Options
    {
        public string Server { get; set; } = DefaultServer;
        public string? Token { get; set; }
        public int Port { get; set; } = 8080;
        public string DataDir { get; set; } = Path.Combine(Directory.GetCurrentDirectory(), "data");
        public int? ExpiresInSeconds { get; set; }
        public int? MaxDownloads { get; set; }
        public List<string> Positionals { get; } = new();
    }

    private static Options Parse(string[] args)
    {
        var opts = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--server" when i + 1 < args.Length:
                    opts.Server = args[++i];
                    break;
                case "--token" when i + 1 < args.Length:
                    opts.Token = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[++i], out var port):
                    opts.Port = port;
                    break;
                case "--data" when i + 1 < args.Length:
                    opts.DataDir = args[++i];
                    break;
                case "--expires" when i + 1 < args.Length && int.TryParse(args[++i], out var exp):
                    opts.ExpiresInSeconds = exp;
                    break;
                case "--max-downloads" when i + 1 < args.Length && int.TryParse(args[++i], out var max):
                    opts.MaxDownloads = max;
                    break;
                default:
                    opts.Positionals.Add(args[i]);
                    break;
            }
        }
        return opts;
    }

    private static FileDropClient Client(Options opts) => new(opts.Server, opts.Token);

    // ---- commands ----

    private static async Task<int> ServeAsync(string[] args)
    {
        var opts = Parse(args);
        var token = opts.Token ?? Environment.GetEnvironmentVariable("FILEDROP_TOKEN");
        var meta = new MetadataStore(opts.DataDir);
        var chunks = new ChunkStore(opts.DataDir, meta);
        var links = new LinkService(meta);
        var server = new HttpServer(chunks, links, meta, opts.Port, token);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await server.StartAsync(cts.Token);
        Console.WriteLine("FileDrop stopped.");
        return 0;
    }

    private static async Task<int> UploadAsync(string[] args)
    {
        var opts = Parse(args);
        if (opts.Positionals.Count != 1)
        {
            Console.Error.WriteLine("usage: filedrop upload <file> [--server URL] [--token TOKEN]");
            return 2;
        }

        var path = opts.Positionals[0];
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"error: no such file '{path}'");
            return 1;
        }

        using var client = Client(opts);
        var progress = new Progress<(long Sent, long Total)>(p =>
            Console.Write($"\r  {p.Sent}/{p.Total} bytes ({100 * p.Sent / Math.Max(1, p.Total)}%)"));
        var session = await client.UploadFileAsync(path, progress: progress);
        Console.WriteLine();
        Console.WriteLine($"uploaded: {session.FileId} ({session.Size} bytes, sha256 verified)");
        return 0;
    }

    private static async Task<int> FilesAsync(string[] args)
    {
        var opts = Parse(args);
        using var client = Client(opts);
        var files = await client.ListFilesAsync();
        if (files.Count == 0)
        {
            Console.WriteLine("no files stored yet — upload one with `filedrop upload <file>`");
            return 0;
        }
        Console.WriteLine($"{"ID",-18} {"SIZE",10}  {"UPLOADED",-20}  NAME");
        foreach (var f in files)
            Console.WriteLine($"{f.Id,-18} {f.Size,10}  {f.CreatedAt:yyyy-MM-dd HH:mm:ss}  {f.FileName}");
        return 0;
    }

    private static async Task<int> ShareAsync(string[] args)
    {
        var opts = Parse(args);
        if (opts.Positionals.Count != 1)
        {
            Console.Error.WriteLine("usage: filedrop share <file-id> [--expires SEC] [--max-downloads N]");
            return 2;
        }

        using var client = Client(opts);
        var link = await client.CreateLinkAsync(opts.Positionals[0], opts.ExpiresInSeconds, opts.MaxDownloads);
        var url = $"{opts.Server.TrimEnd('/')}/s/{link.Token}";
        Console.WriteLine($"share link: {url}");
        if (link.ExpiresAt is not null) Console.WriteLine($"  expires: {link.ExpiresAt:yyyy-MM-dd HH:mm:ss} UTC");
        if (link.MaxDownloads is not null) Console.WriteLine($"  max downloads: {link.MaxDownloads}");
        return 0;
    }

    private static async Task<int> LinksAsync(string[] args)
    {
        var opts = Parse(args);
        using var client = Client(opts);
        var links = await client.ListLinksAsync();
        if (links.Count == 0)
        {
            Console.WriteLine("no share links yet — create one with `filedrop share <file-id>`");
            return 0;
        }
        Console.WriteLine($"{"TOKEN",-24} {"FILE",-18} {"DL",4}  {"EXPIRES",-20}  STATUS");
        foreach (var l in links)
        {
            var status = l.Revoked ? "revoked"
                : l.ExpiresAt is not null && DateTimeOffset.UtcNow >= l.ExpiresAt ? "expired"
                : l.MaxDownloads is not null && l.Downloads >= l.MaxDownloads ? "exhausted"
                : "active";
            Console.WriteLine($"{l.Token,-24} {l.FileId,-18} {l.Downloads,4}  {(l.ExpiresAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "never"),-20}  {status}");
        }
        return 0;
    }

    private static async Task<int> RevokeAsync(string[] args)
    {
        var opts = Parse(args);
        if (opts.Positionals.Count != 1)
        {
            Console.Error.WriteLine("usage: filedrop revoke <token>");
            return 2;
        }

        using var client = Client(opts);
        await client.RevokeLinkAsync(opts.Positionals[0]);
        Console.WriteLine("link revoked");
        return 0;
    }

    private static async Task<int> DownloadAsync(string[] args)
    {
        var opts = Parse(args);
        if (opts.Positionals.Count != 2)
        {
            Console.Error.WriteLine("usage: filedrop download <token> <out-path>");
            return 2;
        }

        using var client = Client(opts);
        await client.DownloadAsync(opts.Positionals[0], opts.Positionals[1]);
        Console.WriteLine($"saved to {opts.Positionals[1]}");
        return 0;
    }

    private static async Task<int> DeleteAsync(string[] args)
    {
        var opts = Parse(args);
        if (opts.Positionals.Count != 1)
        {
            Console.Error.WriteLine("usage: filedrop delete <file-id>");
            return 2;
        }

        using var client = Client(opts);
        await client.DeleteFileAsync(opts.Positionals[0]);
        Console.WriteLine("file deleted");
        return 0;
    }
}
