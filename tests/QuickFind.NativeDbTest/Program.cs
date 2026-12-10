using System;
using System.Diagnostics;
using System.IO;

class Program
{
    static void Main()
    {
        string dbPath = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Everything\Everything.db");
        Console.WriteLine($"DB Path: {dbPath}, Exists: {File.Exists(dbPath)}");

        var sw = Stopwatch.StartNew();
        byte[] bytes = File.ReadAllBytes(dbPath);
        sw.Stop();
        Console.WriteLine($"Read {bytes.Length} bytes in {sw.ElapsedMilliseconds} ms");

        // Print first 32 bytes header
        for (int i = 0; i < Math.Min(64, bytes.Length); i++)
        {
            Console.Write($"{bytes[i]:X2} ");
            if ((i + 1) % 16 == 0) Console.WriteLine();
        }
    }
}
