using System;
using System.IO;

class Program
{
    static void Main()
    {
        try
        {
            Console.WriteLine("Testing FileSystemWatcher on D:\\");
            var watcher = new FileSystemWatcher(@"D:\")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            watcher.EnableRaisingEvents = true;
            Console.WriteLine("Success setting up watcher on D:\\");
        }
        catch (Exception ex)
        {
            Console.WriteLine("Watcher failed: " + ex.ToString());
        }
    }
}
