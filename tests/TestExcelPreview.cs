using System;
using System.IO;
using QuickFind.WindowsIntegration.Shell;

class Program
{
    static async System.Threading.Tasks.Task Main(string[] args)
    {
        string path = @"D:\Bina Pertiwi\Dokumen\Deklarasi\2026\ST Agustus 2026.xlsx";
        Console.WriteLine("Testing file: " + path);
        if (!File.Exists(path))
        {
            Console.WriteLine("File not found!");
            return;
        }

        var res = await FileContentPreviewExtractor.GetPreviewAsync(path, false);
        Console.WriteLine("ContentType: " + res.ContentType);
        Console.WriteLine("Summary: " + res.SummaryText);
        Console.WriteLine("Rows count: " + res.TableRows?.Count);
        if (res.TableRows != null)
        {
            for (int i = 0; i < Math.Min(10, res.TableRows.Count); i++)
            {
                Console.WriteLine($"Row {i}: " + string.Join(" | ", res.TableRows[i]));
            }
        }
    }
}
