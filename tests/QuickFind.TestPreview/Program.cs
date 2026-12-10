using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using QuickFind.SearchProviders.Native;

class Program
{
    static async Task Main()
    {
        var provider = new NativeFileSearchProvider();
        await Task.Delay(5000);

        var exts = new HashSet<string> { ".pdf" };
        var results = await provider.SearchAsync("", exts, 50);
        Console.WriteLine($"Search '' with .pdf extension filter returns: {results.Count} items");
        for (int i = 0; i < Math.Min(results.Count, 5); i++)
        {
            Console.WriteLine($"  [{i + 1}] " + results[i].FullPath);
        }
    }
}
