using System;
using System.IO;
using QuickFind.SearchProviders.Native;

class Program
{
    static async System.Threading.Tasks.Task Main(string[] args)
    {
        var provider = new NativeFileSearchProvider();
        // tunggu indexing selesai sedikit
        await System.Threading.Tasks.Task.Delay(1000);

        var queries = new[] { "afs", "firesupression", "opt" };
        var results = await provider.SearchMultiAsync(queries, null, 30);
        Console.WriteLine($"Found {results.Count} results:");
        foreach (var r in results)
        {
            Console.WriteLine($"[Score: {r.Score}] {r.Title} ({r.FullPath})");
        }
    }
}
