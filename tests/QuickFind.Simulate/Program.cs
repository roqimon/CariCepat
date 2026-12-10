using System;
using System.Diagnostics;
using System.Threading.Tasks;
using QuickFind.SearchProviders.Native;

class Program
{
    static async Task Main()
    {
        using var provider = new NativeFileSearchProvider();
        await Task.Delay(2500);

        var res = await provider.SearchAsync("st agustus", 50);
        Console.WriteLine($"Search 'st agustus' returned {res.Count} items:");
        foreach (var r in res)
        {
            Console.WriteLine($"[{r.Score}] {r.Title} ({r.FullPath})");
        }
    }
}
