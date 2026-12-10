using System;
using System.Collections.Generic;
using System.IO;

class Program
{
    static void Main()
    {
        long initialMemory = GC.GetTotalMemory(true);
        Console.WriteLine($"Initial memory: {initialMemory / (1024 * 1024)} MB");

        var entries = new List<(string Name, string FullPath, bool IsDir)>(250000);
        var roots = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            @"D:\"
        };

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            var stack = new Stack<string>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(current, "*", enumOptions))
                    {
                        string dirName = Path.GetFileName(dir);
                        if (dirName.StartsWith("$") || dirName.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                            continue;
                        entries.Add((dirName, dir, true));
                        stack.Push(dir);
                    }
                    foreach (var file in Directory.EnumerateFiles(current, "*", enumOptions))
                    {
                        entries.Add((Path.GetFileName(file), file, false));
                    }
                }
                catch { }
            }
        }

        long finalMemory = GC.GetTotalMemory(true);
        Console.WriteLine($"Indexed: {entries.Count} items");
        Console.WriteLine($"Final memory: {finalMemory / (1024 * 1024)} MB");
        Console.WriteLine($"Memory delta for {entries.Count} items: {(finalMemory - initialMemory) / (1024 * 1024)} MB");
    }
}
