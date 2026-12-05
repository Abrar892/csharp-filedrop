namespace FileDrop;

// Placeholder entry point; the full CLI (serve / upload / share / download)
// lands in the next patch. Kept so the project builds at every commit.
internal static class Program
{
    private static int Main(string[] args)
    {
        Console.WriteLine("filedrop — resumable file-upload server with share links");
        Console.WriteLine("Run `filedrop serve` to start the server (see README).");
        return 0;
    }
}
