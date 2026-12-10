using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

class Program
{
    static void Main()
    {
        Console.WriteLine("Testing fast native scan of D:\\");
        var sw = Stopwatch.StartNew();
        int fileCount = 0;
        int folderCount = 0;

        var stack = new Stack<string>();
        stack.Push(@"D:\");

        var matches = new List<string>();

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            try
            {
                var enumOptions = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                };

                foreach (var dir in Directory.EnumerateDirectories(current, "*", enumOptions))
                {
                    folderCount++;
                    // Exclude recycle bin
                    string name = Path.GetFileName(dir);
                    if (name.StartsWith("$") || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                        continue;

                    stack.Push(dir);
                }

                foreach (var file in Directory.EnumerateFiles(current, "*", enumOptions))
                {
                    fileCount++;
                    string name = Path.GetFileName(file);
                    if (name.Contains("ST Agustus 2026", StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(file);
                    }
                }
            }
            catch { }
        }

        sw.Stop();
        Console.WriteLine($"Scanned D:\\ in {sw.ElapsedMilliseconds} ms. Folders: {folderCount}, Files: {fileCount}");
        Console.WriteLine($"Matches found: {matches.Count}");
        foreach (var m in matches)
        {
            Console.WriteLine("-> " + m);
        }
    }
}
