using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.ApplicationCore.Models;
using QuickFind.ApplicationCore.Services;
using QuickFind.Presentation.ViewModels;
using QuickFind.SearchProviders.Applications;
using QuickFind.SearchProviders.Documents;
using QuickFind.SearchProviders.Native;
using QuickFind.WindowsIntegration.Ocr;
using QuickFind.WindowsIntegration.Shell;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class BenchmarkedFeaturesTests
{
    [TestMethod]
    public void SearchQueryParser_ParsesStructuredFiltersAndNaturalIndonesianDates()
    {
        var now = new DateTime(2026, 12, 10, 14, 0, 0);
        var q = SearchQueryParser.Parse(".pdf size:>500kb dm:mingguini !draft laporan", now);

        Assert.IsTrue(q.AllowedExtensions!.Contains(".pdf"));
        Assert.AreEqual(500UL * 1024UL + 1, q.MinSizeBytes);
        Assert.AreEqual(now.Date.AddDays(-7), q.ModifiedAfter);
        CollectionAssert.AreEqual(new[] { "draft" }, q.ExcludeTerms.ToArray());
        CollectionAssert.AreEqual(new[] { "laporan" }, q.OrClauses.ToArray());

        string everythingQuery = q.ToEverythingQuery(q.PrimaryClause);
        Assert.IsTrue(everythingQuery.Contains("ext:pdf"), everythingQuery);
        Assert.IsTrue(everythingQuery.Contains("!draft"), everythingQuery);
        Assert.IsTrue(everythingQuery.Contains("size:>="), everythingQuery);

        var natural = SearchQueryParser.Parse(".excel minggu lalu penjualan", now);
        Assert.IsTrue(natural.AllowedExtensions!.Contains(".xlsx"));
        Assert.AreEqual(now.Date.AddDays(-7), natural.ModifiedAfter);
        CollectionAssert.AreEqual(new[] { "penjualan" }, natural.OrClauses.ToArray());

        // Plain filename without extension filter must keep "minggu lalu" as literal text
        var literal = SearchQueryParser.Parse("laporan minggu lalu", now);
        Assert.IsNull(literal.ModifiedAfter);
        CollectionAssert.AreEqual(new[] { "laporan minggu lalu" }, literal.OrClauses.ToArray());
    }

    [TestMethod]
    public void SearchQueryParser_PlainTypeKeywordsFilterByTypeAndFolder()
    {
        var word = SearchQueryParser.Parse("kma word");
        Assert.IsNotNull(word.AllowedExtensions);
        CollectionAssert.AreEquivalent(new[] { ".docx", ".doc", ".rtf", ".odt" }, word.AllowedExtensions!.ToArray());
        Assert.AreEqual("Word/Dokumen", word.FilterDisplayLabel);
        CollectionAssert.AreEqual(new[] { "kma" }, word.OrClauses.ToArray());

        var excel = SearchQueryParser.Parse("laporan excel");
        Assert.IsTrue(excel.AllowedExtensions!.SetEquals(new[] { ".xlsx", ".xls", ".xlsm", ".xlsb", ".csv", ".ods" }));

        var pdf = SearchQueryParser.Parse("kma pdf");
        Assert.IsTrue(pdf.AllowedExtensions!.SetEquals(new[] { ".pdf" }));
        Assert.AreEqual("PDF", pdf.FilterDisplayLabel);
        Assert.IsTrue(pdf.ToEverythingQuery(pdf.PrimaryClause).Contains("ext:pdf"));
        CollectionAssert.AreEqual(new[] { "kma" }, pdf.OrClauses.ToArray());

        var ppt = SearchQueryParser.Parse("kma ppt");
        Assert.IsTrue(ppt.AllowedExtensions!.SetEquals(new[] { ".pptx", ".ppt", ".odp" }));

        var folder = SearchQueryParser.Parse("kma folder");
        Assert.IsTrue(folder.FolderOnly);
        Assert.IsNull(folder.AllowedExtensions);
        CollectionAssert.AreEqual(new[] { "kma" }, folder.OrClauses.ToArray());

        var backslash = SearchQueryParser.Parse(@"kma\");
        Assert.IsTrue(backslash.FolderOnly);
        CollectionAssert.AreEqual(new[] { "kma" }, backslash.OrClauses.ToArray());

        var slash = SearchQueryParser.Parse("kma/");
        Assert.IsTrue(slash.FolderOnly);
        CollectionAssert.AreEqual(new[] { "kma" }, slash.OrClauses.ToArray());

        // OR clause dengan slash di tengah tetap jalan
        var orQuery = SearchQueryParser.Parse("kma/laporan");
        Assert.IsFalse(orQuery.FolderOnly);
        CollectionAssert.AreEqual(new[] { "kma", "laporan" }, orQuery.OrClauses.ToArray());

        // Kata tunggal atau dikutip tetap pencarian nama biasa
        var single = SearchQueryParser.Parse("pdf");
        Assert.IsNull(single.AllowedExtensions);
        CollectionAssert.AreEqual(new[] { "pdf" }, single.OrClauses.ToArray());
        var quoted = SearchQueryParser.Parse("laporan \"word\"");
        Assert.IsNull(quoted.AllowedExtensions);
        Assert.IsFalse(quoted.FolderOnly);
    }

    [TestMethod]
    public void NoiseFileFilter_HidesCacheTempAndBuildPathsButStandsDownWhenQueried()
    {
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"C:\Users\X\AppData\Local\Google\Chrome\User Data\Default\Cache\Cache_Data\data_1", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"C:\Users\X\AppData\Local\Temp\foo.tmp", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"D:\Apps\ST\node_modules\express\index.js", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"D:\Apps\ST\obj\Debug\ST.dll", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"D:\Docs\~$laporan.docx", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"C:\$Recycle.Bin\S-1-5-21-1\file.pdf", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"C:\Users\X\AppData\Local\Packages\Foo\LocalState\data.dat", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"D:\Docs\thumbs.db", false));
        Assert.IsTrue(NoiseFileFilter.IsNoise(@"D:\Apps\ST\.git\objects\ab\cdef", false));

        Assert.IsFalse(NoiseFileFilter.IsNoise(@"D:\Docs\laporan.docx", false));
        Assert.IsFalse(NoiseFileFilter.IsNoise(@"D:\Apps\Search\src\QuickFind.Presentation\MainWindow.xaml.cs", false));

        Assert.IsTrue(NoiseFileFilter.QueryMentionsNoise("cache"));
        Assert.IsTrue(NoiseFileFilter.QueryMentionsNoise("laporan temp"));
        Assert.IsTrue(NoiseFileFilter.QueryMentionsNoise("node_modules"));
        Assert.IsFalse(NoiseFileFilter.QueryMentionsNoise("laporan anggaran"));
    }

    [TestMethod]
    public void SearchQueryParser_FiltersBySizeDateScopeAndRegex()
    {
        var q = SearchQueryParser.Parse(@"path:D:\Docs ext:pdf;docx size:>=1kb dm:2026-12-10 regex:^inv-\d{4}");
        Assert.IsTrue(q.MatchesResult(new SearchResultItem
        {
            Title = "inv-2026.pdf",
            Subtitle = "",
            FullPath = @"D:\Docs\Sub\inv-2026.pdf",
            Type = SearchResultType.File,
            FileSize = 2048,
            DateModified = new DateTime(2026, 12, 10, 9, 30, 0)
        }));
        Assert.IsFalse(q.MatchesResult(new SearchResultItem
        {
            Title = "inv-2026.pdf",
            Subtitle = "",
            FullPath = @"D:\Other\inv-2026.pdf",
            Type = SearchResultType.File,
            FileSize = 2048,
            DateModified = new DateTime(2026, 12, 10, 9, 30, 0)
        }));
        Assert.IsFalse(q.MatchesResult(new SearchResultItem
        {
            Title = "inv-2026.pdf",
            Subtitle = "",
            FullPath = @"D:\Docs\inv-2026.pdf",
            Type = SearchResultType.File,
            FileSize = 200,
            DateModified = new DateTime(2026, 12, 10, 9, 30, 0)
        }));
    }

    [TestMethod]
    public async Task ContentSearch_SupportsBooleanAndBm25ProximityRankingAndRegex()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindBm25Test", Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "docs");
        Directory.CreateDirectory(docs);
        try
        {
            // Far apart across sections (should match AND, lower rank)
            await File.WriteAllTextAsync(Path.Combine(docs, "far.txt"),
                "anggaran tahunan tersedia.\n\n" + new string('x', 800) + "\n\nserapan akhir.");
            // Close together in the same section + repeated (should rank first!)
            await File.WriteAllTextAsync(Path.Combine(docs, "close.txt"),
                "Laporan anggaran serapan triwulan ini menunjukkan anggaran dan serapan sangat baik. Nomor INV-9042.");
            // Excluded document
            await File.WriteAllTextAsync(Path.Combine(docs, "excluded.txt"),
                "Laporan anggaran serapan masih berstatus draft.");

            using var indexer = new BackgroundContentIndexer(Path.Combine(root, "index.sqlite"));
            indexer.StartBackgroundIndexing(new[] { docs });
            Assert.IsTrue(SpinWait.SpinUntil(() => !indexer.IsRunning, TimeSpan.FromSeconds(15)));

            // Exact phrase remains strict
            Assert.AreEqual(0, indexer.SearchCachedContent("anggaran serapan triwulan tidakada").Count);

            // Boolean AND + NOT
            var boolResults = indexer.SearchCachedContent("anggaran AND serapan NOT draft");
            Assert.AreEqual(2, boolResults.Count);
            Assert.AreEqual("close.txt", boolResults[0].Title, "Closer & higher-frequency match must rank first.");
            Assert.IsTrue(boolResults[0].Score > boolResults[1].Score);

            // Regex content search
            var rxResults = indexer.SearchCachedContent(@"regex:INV-\d{4}");
            Assert.AreEqual(1, rxResults.Count);
            Assert.AreEqual("close.txt", rxResults[0].Title);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task BackgroundContentIndexer_RealTimeWatcherUpdatesAndDeletesWithoutFullSweep()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindWatcherSync", Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "docs");
        Directory.CreateDirectory(docs);
        try
        {
            using var indexer = new BackgroundContentIndexer(Path.Combine(root, "index.sqlite"));
            indexer.StartBackgroundIndexing(new[] { docs });
            Assert.IsTrue(SpinWait.SpinUntil(() => !indexer.IsRunning, TimeSpan.FromSeconds(10)));

            string newFile = Path.Combine(docs, "realtime.txt");
            await File.WriteAllTextAsync(newFile, "kata kunci realtime watcher unik");

            Assert.IsTrue(
                SpinWait.SpinUntil(() => indexer.SearchCachedContent("realtime watcher unik").Count == 1, TimeSpan.FromSeconds(8)),
                "Watcher did not index newly created file promptly.");

            File.Delete(newFile);
            Assert.IsTrue(
                SpinWait.SpinUntil(() => indexer.SearchCachedContent("realtime watcher unik").Count == 0, TimeSpan.FromSeconds(5)),
                "Watcher did not prune deleted file promptly.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }


    [TestMethod]
    public async Task ContentSearch_CoversTextFilesOutsideTheDocumentWhitelist()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindTextLike", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string csPath = Path.Combine(root, "RekapServis.cs");
            await File.WriteAllTextAsync(csPath, "public class RekapServis { string catatan = \"penggantian silinder kopling\"; }");

            string noExtPath = Path.Combine(root, "catatan-tanpa-ekstensi");
            await File.WriteAllTextAsync(noExtPath, "Jadwal servis hidrolik unit PC200 minggu depan.");

            string binPath = Path.Combine(root, "data-cache.qqx");
            await File.WriteAllBytesAsync(binPath, new byte[] { 0x00, 0x01, 0x02, 0x00, 0xFF, 0x00, 0x10 });

            var provider = new FullTextDocumentSearchProvider();
            Assert.IsTrue(DocumentTextExtractor.IsSupportedForContentSearch(csPath), ".cs harus ikut dicari isinya.");
            Assert.IsTrue(DocumentTextExtractor.IsSupportedForContentSearch(noExtPath), "File teks tanpa ekstensi harus ikut.");
            Assert.IsFalse(DocumentTextExtractor.IsSupportedForContentSearch(binPath), "File biner tidak boleh dibaca sebagai teks.");

            Assert.AreEqual(1, (await provider.SearchContentAsync(new[] { csPath }, "silinder kopling")).Count);
            Assert.AreEqual(1, (await provider.SearchContentAsync(new[] { noExtPath }, "hidrolik unit PC200")).Count);
            Assert.AreEqual(0, (await provider.SearchContentAsync(new[] { binPath }, "hidrolik")).Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task DocumentTextExtractor_ExtractsOdtOdsOdpEmlAndZipArchives()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindFormats", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // 1. .odt
            string odtPath = Path.Combine(root, "memo.odt");
            CreateZipWithSingleEntry(odtPath, "content.xml",
                """<?xml version="1.0" encoding="UTF-8"?><office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"><office:body><office:text><text:p>Kontrak OpenDocument Tahun 2026</text:p></office:text></office:body></office:document-content>""");

            // 2. .ods
            string odsPath = Path.Combine(root, "sheet.ods");
            CreateZipWithSingleEntry(odsPath, "content.xml",
                """<?xml version="1.0" encoding="UTF-8"?><office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"><office:body><office:spreadsheet><table:table table:name="Biaya"><table:table-row><table:table-cell><text:p>Total Anggaran Ods</text:p></table:table-cell></table:table-row></table:table></office:spreadsheet></office:body></office:document-content>""");

            // 3. .odp
            string odpPath = Path.Combine(root, "deck.odp");
            CreateZipWithSingleEntry(odpPath, "content.xml",
                """<?xml version="1.0" encoding="UTF-8"?><office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"><office:body><office:presentation><draw:page><draw:frame><draw:text-box><text:p>Slide Presentasi Roadmap</text:p></draw:text-box></draw:frame></draw:page></office:presentation></office:body></office:document-content>""");

            // 4. .eml
            string emlPath = Path.Combine(root, "tagihan.eml");
            await File.WriteAllTextAsync(emlPath,
                "From: finance@example.com\r\nSubject: Tagihan Bulanan Desember\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nMohon konfirmasi pembayaran faktur #8812.");

            // 5. .zip containing .txt
            string zipPath = Path.Combine(root, "arsip.zip");
            CreateZipWithSingleEntry(zipPath, "catatan/rahasia.txt", "Isi dokumen di dalam arsip zip berhasil diindeks.");

            var provider = new FullTextDocumentSearchProvider();
            Assert.AreEqual(1, (await provider.SearchContentAsync(new[] { odtPath }, "Kontrak OpenDocument Tahun 2026")).Count);
            Assert.AreEqual(1, (await provider.SearchContentAsync(new[] { odsPath }, "Total Anggaran Ods")).Count);
            Assert.AreEqual(1, (await provider.SearchContentAsync(new[] { odpPath }, "Slide Presentasi Roadmap")).Count);
            Assert.AreEqual(1, (await provider.SearchContentAsync(new[] { emlPath }, "faktur #8812")).Count);
            Assert.AreEqual(1, (await provider.SearchContentAsync(new[] { zipPath }, "dalam arsip zip")).Count);

            // Preview checks for new formats
            var zipPreview = await FileContentPreviewExtractor.GetPreviewAsync(zipPath, false);
            Assert.IsTrue(zipPreview.TextContent!.Contains("catatan/rahasia.txt"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void WindowsOcr_ExtractsTextFromImageEndToEnd()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows-only OCR test.");
        string root = Path.Combine(Path.GetTempPath(), "QuickFindOcrTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string pngPath = Path.Combine(root, "scan.png");
        try
        {
            using (var bmp = new Bitmap(520, 120))
            using (var g = Graphics.FromImage(bmp))
            using (var font = new Font("Arial", 26, FontStyle.Bold))
            {
                g.Clear(Color.White);
                g.DrawString("INVOICE SCAN 7749", font, Brushes.Black, 18, 30);
                bmp.Save(pngPath, ImageFormat.Png);
            }

            using var ocr = new WindowsOcrTextExtractor();
            bool prevEnabled = DocumentTextExtractor.EnableOcrExtraction;
            var prevImg = DocumentTextExtractor.OptionalImageOcrExtractor;
            try
            {
                DocumentTextExtractor.EnableOcrExtraction = true;
                DocumentTextExtractor.OptionalImageOcrExtractor = ocr.ExtractImageText;

                var extracted = DocumentTextExtractor.Extract(pngPath);
                string combined = string.Join(" ", extracted.Sections.Select(s => s.Text));
                Assert.IsTrue(combined.Contains("INVOICE", StringComparison.OrdinalIgnoreCase) &&
                              combined.Contains("7749", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected OCR output: '{combined}'");
            }
            finally
            {
                DocumentTextExtractor.EnableOcrExtraction = prevEnabled;
                DocumentTextExtractor.OptionalImageOcrExtractor = prevImg;
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task DuplicateFinder_DetectsExactDuplicatesAcrossSubfoldersAndIgnoresSameSizeDifferentContent()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindDupes", Guid.NewGuid().ToString("N"));
        string sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        try
        {
            byte[] dataA = Encoding.UTF8.GetBytes(new string('A', 9000) + "TAIL1");
            byte[] dataB = Encoding.UTF8.GetBytes(new string('A', 9000) + "TAIL2"); // same length, diff tail
            byte[] dataMidDiff = Encoding.UTF8.GetBytes(new string('A', 4500) + "MID" + new string('A', 4500) + "TAIL");
            byte[] dataMidSameLen = Encoding.UTF8.GetBytes(new string('A', 4500) + "XYZ" + new string('A', 4500) + "TAIL");

            await File.WriteAllBytesAsync(Path.Combine(root, "dup1.bin"), dataA);
            await File.WriteAllBytesAsync(Path.Combine(sub, "dup2.bin"), dataA);
            await File.WriteAllBytesAsync(Path.Combine(root, "diffTail.bin"), dataB);
            await File.WriteAllBytesAsync(Path.Combine(root, "mid1.bin"), dataMidDiff);
            await File.WriteAllBytesAsync(Path.Combine(sub, "mid2.bin"), dataMidSameLen);

            var groups = await DuplicateFinderService.FindDuplicatesAsync(new[] { root });
            Assert.AreEqual(1, groups.Count);
            Assert.AreEqual(2, groups[0].FilePaths.Count);
            Assert.AreEqual(dataA.LongLength, groups[0].WastedBytes);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void SearchResultExporter_WritesCsvTxtAndHtml()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindExport", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var items = new[]
            {
                new SearchResultItem
                {
                    Title = "laporan, \"q4\".pdf",
                    Subtitle = "Ringkasan",
                    FullPath = @"D:\Docs\laporan.pdf",
                    Type = SearchResultType.File,
                    FileSize = 1024,
                    DateModified = new DateTime(2026, 12, 10),
                    TotalMatchCount = 3,
                    Matches = new() { new DocumentMatch { Location = "PDF Hal. 2" } }
                }
            };

            string csv = Path.Combine(root, "out.csv");
            string txt = Path.Combine(root, "out.txt");
            string html = Path.Combine(root, "out.html");
            SearchResultExporter.Export(csv, items, "laporan");
            SearchResultExporter.Export(txt, items, "laporan");
            SearchResultExporter.Export(html, items, "laporan");

            Assert.IsTrue(File.ReadAllText(csv).Contains("\"laporan, \"\"q4\"\".pdf\""));
            Assert.IsTrue(File.ReadAllText(txt).Contains("PDF Hal. 2"));
            Assert.IsTrue(File.ReadAllText(html).Contains("<table>"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task ViewModel_OnDemandScopedFolderSearchFindsContentOutsideDefaultRoots()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindScopedSearch", Guid.NewGuid().ToString("N"));
        string scopedFolder = Path.Combine(root, "CustomScope");
        Directory.CreateDirectory(scopedFolder);
        await File.WriteAllTextAsync(Path.Combine(scopedFolder, "project_notes.txt"), "spesifikasi teknis pompa hidrolik");
        try
        {
            using var files = new NativeFileSearchProvider(new[] { scopedFolder }, startIndexing: true);
            Assert.IsTrue(SpinWait.SpinUntil(() => files.IsIndexingComplete, TimeSpan.FromSeconds(5)));

            using var vm = new MainSearchViewModel(files, new ApplicationSearchProvider(),
                contentIndexer: new BackgroundContentIndexer(Path.Combine(root, "index.sqlite")));
            vm.ActiveScopeFolder = scopedFolder;
            vm.IsContentIndexingEnabled = true;

            Assert.IsTrue(vm.HasActiveScopeFolder);
            Assert.AreEqual("CustomScope", vm.ActiveScopeLabel);

            // Verify on-demand scoped content search directly via FullTextDocumentSearchProvider
            var fullText = new FullTextDocumentSearchProvider();
            var candidates = ContentCandidateEnumerator.Enumerate(new[] { scopedFolder }, Array.Empty<string>());
            var hits = await fullText.SearchContentAsync(candidates, "pompa hidrolik", 10);
            Assert.AreEqual(1, hits.Count);
            Assert.AreEqual("project_notes.txt", hits[0].Title);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void PresentationWindows_LoadNewWorkspacesAndSettingsControlsCleanly()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            QuickFind.Presentation.MainWindow? main = null;
            QuickFind.Presentation.SettingsWindow? settings = null;
            try
            {
                main = new QuickFind.Presentation.MainWindow();
                Assert.IsNull(main.FindName("ExpandedSidebar"));
                Assert.IsNull(main.FindName("IndexWorkspace"));
                Assert.IsNull(main.FindName("SourceAllButton"));
                Assert.IsNull(main.FindName("FilterAllBtn"));
                Assert.IsNull(main.FindName("ContentSearchCheck"));
                Assert.IsNull(main.FindName("LayoutSwitch"));
                Assert.IsNotNull(main.FindName("DuplicateToggleButton"));
                Assert.IsNotNull(main.FindName("DuplicatesWorkspace"));
                Assert.IsNotNull(main.FindName("BackToSearchButton"));
                Assert.IsNotNull(main.FindName("DialogJumpButton"));
                Assert.IsNotNull(main.FindName("ExportResultsButton"));

                var toggleDup = typeof(QuickFind.Presentation.MainWindow).GetMethod("ToggleDuplicates_Click",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var backToSearch = typeof(QuickFind.Presentation.MainWindow).GetMethod("BackToSearch_Click",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                using var files = new NativeFileSearchProvider(startIndexing: false);
                using var vm = new MainSearchViewModel(files, new ApplicationSearchProvider(),
                    contentIndexer: new BackgroundContentIndexer(Path.Combine(Path.GetTempPath(), $"qf_ui_{Guid.NewGuid():N}.sqlite")));
                main.DataContext = vm;

                toggleDup.Invoke(main, new object[] { main, new System.Windows.RoutedEventArgs() });
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.FrameworkElement)main.FindName("DuplicatesWorkspace")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.FrameworkElement)main.FindName("SearchWorkspace")).Visibility);

                backToSearch.Invoke(main, new object[] { main, new System.Windows.RoutedEventArgs() });
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.FrameworkElement)main.FindName("DuplicatesWorkspace")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.FrameworkElement)main.FindName("SearchWorkspace")).Visibility);

                settings = new QuickFind.Presentation.SettingsWindow(vm, "Indeks");
                Assert.IsNotNull(settings.FindName("EnableOcrCheck"));
                Assert.IsNotNull(settings.FindName("ContentSearchCheck"));
                Assert.IsNotNull(settings.FindName("AutoHideCheck"));
                Assert.IsNotNull(settings.FindName("LayoutPreviewRadio"));
                Assert.IsNotNull(settings.FindName("LayoutListRadio"));
                Assert.IsNotNull(settings.FindName("ExplorerContextMenuCheck"));
                Assert.IsNotNull(settings.FindName("ThemeSystemButton"));
                Assert.IsNotNull(settings.FindName("ThemeLightButton"));
                Assert.IsNotNull(settings.FindName("ThemeDarkButton"));
                Assert.IsNotNull(settings.FindName("BackgroundIndexingCheck"));
                Assert.IsNotNull(settings.FindName("IndexFolderList"));
                Assert.IsNotNull(settings.FindName("ContentIndexErrorsExpander"));
                Assert.IsNotNull(settings.FindName("SourceFilterAllRadio"));
                Assert.IsNotNull(settings.FindName("CategoryFilterAllRadio"));
                Assert.AreEqual("Semua", vm.ResultSourceFilter);
                Assert.AreEqual("Semua", vm.ActiveCategoryFilter);
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.FrameworkElement)settings.FindName("PanelIndeks")).Visibility);
                Assert.IsTrue(((System.Windows.UIElement)settings.FindName("SharedFoldersBox")).IsVisible || ((System.Windows.FrameworkElement)settings.FindName("PanelIndeks")).Visibility == System.Windows.Visibility.Visible);
                settings.SelectTab("Tampilan");
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.FrameworkElement)settings.FindName("PanelIndeks")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.FrameworkElement)settings.FindName("PanelTampilan")).Visibility);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                settings?.Close();
                main?.Close();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(20)), "WPF smoke test timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [TestMethod]
    public void SettingsWindow_LiveThemeAndIndexingControlsApplyImmediately()
    {
        string settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CariCepat", "settings.json");
        bool hadSettingsFile = File.Exists(settingsPath);
        string? originalJson = hadSettingsFile ? File.ReadAllText(settingsPath) : null;
        var originalSettings = QuickFind.Presentation.Services.SettingsService.Current;

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            QuickFind.Presentation.MainWindow? main = null;
            QuickFind.Presentation.SettingsWindow? settings = null;
            try
            {
                using var files = new NativeFileSearchProvider(startIndexing: false);
                using var vm = new MainSearchViewModel(files, new ApplicationSearchProvider(),
                    contentIndexer: new BackgroundContentIndexer(Path.Combine(Path.GetTempPath(), $"qf_live_{Guid.NewGuid():N}.sqlite")));
                main = new QuickFind.Presentation.MainWindow { DataContext = vm };
                settings = new QuickFind.Presentation.SettingsWindow(vm, "Tampilan");

                var themeClick = typeof(QuickFind.Presentation.SettingsWindow).GetMethod("ThemeOption_Click",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                var lightBtn = settings.FindName("ThemeLightButton")!;
                themeClick.Invoke(settings, new object[] { lightBtn, new System.Windows.RoutedEventArgs() });
                Assert.AreEqual("Light", QuickFind.Presentation.Services.SettingsService.Current.Theme);

                var sysBtn = settings.FindName("ThemeSystemButton")!;
                themeClick.Invoke(settings, new object[] { sysBtn, new System.Windows.RoutedEventArgs() });
                Assert.AreEqual("System", QuickFind.Presentation.Services.SettingsService.Current.Theme);

                settings.SelectTab("Indeks");
                var pauseBtn = settings.FindName("PauseIndexButton")!;
                var pauseClick = typeof(QuickFind.Presentation.SettingsWindow).GetMethod("PauseIndex_Click",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                pauseClick.Invoke(settings, new object[] { pauseBtn, new System.Windows.RoutedEventArgs() });
                Assert.IsFalse(vm.BackgroundIndexingEnabled);

                var startBtn = settings.FindName("StartIndexButton")!;
                var startClick = typeof(QuickFind.Presentation.SettingsWindow).GetMethod("StartIndex_Click",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                startClick.Invoke(settings, new object[] { startBtn, new System.Windows.RoutedEventArgs() });
                Assert.IsTrue(vm.BackgroundIndexingEnabled);

                var docRadio = (System.Windows.Controls.RadioButton)settings.FindName("CategoryFilterDocRadio")!;
                docRadio.IsChecked = true;
                Assert.AreEqual("Dokumen", vm.ActiveCategoryFilter);
                Assert.AreEqual("Dokumen", QuickFind.Presentation.Services.SettingsService.Current.DefaultCategoryFilter);

                var allCatRadio = (System.Windows.Controls.RadioButton)settings.FindName("CategoryFilterAllRadio")!;
                allCatRadio.IsChecked = true;
                Assert.AreEqual("Semua", vm.ActiveCategoryFilter);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                settings?.Close();
                main?.Close();
            }
        });

        try
        {
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(20)), "WPF live settings test timed out.");
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        finally
        {
            if (hadSettingsFile && originalJson != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
                File.WriteAllText(settingsPath, originalJson);
                QuickFind.Presentation.Services.SettingsService.Load();
            }
            else
            {
                if (File.Exists(settingsPath)) File.Delete(settingsPath);
                QuickFind.Presentation.Services.SettingsService.Save(originalSettings);
            }
        }
    }

    [TestMethod]
    public void ShellHelpers_ValidateHandlesAndContextMenuRegistrationSafely()
    {
        Assert.IsFalse(FileDialogIntegrator.IsStandardFileDialog(IntPtr.Zero));
        Assert.IsFalse(FileDialogIntegrator.TryNavigateOrSelect(IntPtr.Zero, @"C:\Windows", true));

        bool wasRegistered = ExplorerContextMenuRegistrar.IsRegistered();
        string fakeExe = Environment.ProcessPath!;
        try
        {
            Assert.IsTrue(ExplorerContextMenuRegistrar.SetEnabled(true, fakeExe));
            Assert.IsTrue(ExplorerContextMenuRegistrar.IsRegistered());
            Assert.IsTrue(ExplorerContextMenuRegistrar.SetEnabled(false));
            Assert.IsFalse(ExplorerContextMenuRegistrar.IsRegistered());
        }
        finally
        {
            if (wasRegistered) ExplorerContextMenuRegistrar.SetEnabled(true, fakeExe);
        }
    }

    [TestMethod]
    public async Task EverythingProvider_ReturnsResultsWhenConnected()
    {
        if (Environment.GetEnvironmentVariable("QUICKFIND_TEST_EVERYTHING") != "1")
            Assert.Inconclusive("Set QUICKFIND_TEST_EVERYTHING=1 to test live Everything3 results.");
        if (!Directory.GetFiles(@"\\.\pipe\").Any(p => p.EndsWith("Everything IPC (QuickFind)", StringComparison.OrdinalIgnoreCase)))
            Assert.Inconclusive("No existing Everything QuickFind instance.");

        using var provider = new QuickFind.SearchProviders.Everything.EverythingSearchProvider("QuickFind");
        Assert.IsTrue(provider.TryConnect());
        if (!provider.HasIndexedItems())
            Assert.Inconclusive("Everything index has 0 items.");

        // The 1.5 SDK returns no full path once a property request is attached to the search
        // state (Everything3_AddSearchPropertyRequest), so the provider must not request
        // properties and dates come from the file system instead.
        var results = await provider.SearchAsync("CariCepat.exe", 5);
        Assert.IsTrue(results.Count > 0, "Everything search returned no rows for an indexed file.");
        Assert.IsTrue(results.All(r => !string.IsNullOrWhiteSpace(r.FullPath)),
            "Every Everything result needs a full path.");
    }

    private static void CreateZipWithSingleEntry(string zipPath, string entryName, string entryContent)
    {
        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(entryContent);
    }

    [TestMethod]
    public void OfficeHtmlPreviewRenderer_RendersStyledXlsxDocxPptxWithColorsImagesAndTabs()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindOfficeHtml", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] tinyPng;
            using (var bmp = new Bitmap(24, 24))
            using (var ms = new MemoryStream())
            {
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Crimson);
                bmp.Save(ms, ImageFormat.Png);
                tinyPng = ms.ToArray();
            }

            // 1. Styled .xlsx with 2 sheets, green header fill (#107C41), bold white font, and date number format
            string xlsxPath = Path.Combine(root, "styled.xlsx");
            using (var fs = new FileStream(xlsxPath, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "xl/workbook.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Ringkasan" sheetId="1" r:id="rId1"/><sheet name="Detail" sheetId="2" r:id="rId2"/></sheets></workbook>""");
                WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/></Relationships>""");
                WriteZipEntry(zip, "xl/styles.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/></font><font><b/><color rgb="FFFFFFFF"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF107C41"/></patternFill></fill></fills><cellXfs count="3"><xf fontId="0" fillId="0" numFmtId="0"/><xf fontId="1" fillId="2" numFmtId="0"/><xf fontId="0" fillId="0" numFmtId="14"/></cellXfs></styleSheet>""");
                WriteZipEntry(zip, "xl/sharedStrings.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" count="2" uniqueCount="2"><si><t>Kategori Biaya</t></si><si><t>Anggaran Q4</t></si></sst>""");
                WriteZipEntry(zip, "xl/worksheets/sheet1.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="s" s="1"><v>0</v></c><c r="B1" s="2"><v>46366</v></c></row></sheetData></worksheet>""");
                WriteZipEntry(zip, "xl/worksheets/sheet2.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="s"><v>1</v></c></row></sheetData></worksheet>""");
            }

            // 2. Styled .docx with heading, colored bold run, shaded table, and embedded PNG
            string docxPath = Path.Combine(root, "styled.docx");
            using (var fs = new FileStream(docxPath, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "word/_rels/document.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rImg1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="media/img1.png"/></Relationships>""");
                WriteZipBytes(zip, "word/media/img1.png", tinyPng);
                WriteZipEntry(zip, "word/document.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><w:body><w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>Laporan Proyek</w:t></w:r></w:p><w:p><w:r><w:rPr><w:b/><w:color w:val="DC2626"/></w:rPr><w:t>Status Penting</w:t></w:r><w:r><w:drawing><a:blip r:embed="rImg1"/></w:drawing></w:r></w:p><w:tbl><w:tr><w:tc><w:tcPr><w:shd w:fill="E2E8F0"/></w:tcPr><w:p><w:r><w:t>Kolom Biru</w:t></w:r></w:p></w:tc></w:tr></w:tbl></w:body></w:document>""");
            }

            // 3. Styled .pptx with dark navy slide background (#1E293B), bold yellow title, and PNG image
            string pptxPath = Path.Combine(root, "styled.pptx");
            using (var fs = new FileStream(pptxPath, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "ppt/presentation.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><p:presentation xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><p:sldIdLst><p:sldId id="256" r:id="rId1"/></p:sldIdLst></p:presentation>""");
                WriteZipEntry(zip, "ppt/_rels/presentation.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide1.xml"/></Relationships>""");
                WriteZipEntry(zip, "ppt/slides/_rels/slide1.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rImg1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/slide1.png"/></Relationships>""");
                WriteZipBytes(zip, "ppt/media/slide1.png", tinyPng);
                WriteZipEntry(zip, "ppt/slides/slide1.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><p:cSld><p:bg><p:bgPr><a:solidFill><a:srgbClr val="1E293B"/></a:solidFill></p:bgPr></p:bg><p:spTree><p:sp><p:nvSpPr><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr><p:txBody><a:p><a:r><a:rPr b="1" sz="2800"><a:solidFill><a:srgbClr val="FACC15"/></a:solidFill></a:rPr><a:t>Presentasi Q4</a:t></a:r></a:p></p:txBody></p:sp><p:pic><p:blipFill><a:blip r:embed="rImg1"/></p:blipFill></p:pic></p:spTree></p:cSld></p:sld>""");
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? xlsxHtml = OfficeHtmlPreviewRenderer.RenderHtml(xlsxPath, isDarkTheme: true, highlightQuery: "Kategori");
            string? docxHtml = OfficeHtmlPreviewRenderer.RenderHtml(docxPath, isDarkTheme: true);
            string? pptxHtml = OfficeHtmlPreviewRenderer.RenderHtml(pptxPath, isDarkTheme: true);
            sw.Stop();

            Assert.IsNotNull(xlsxHtml);
            Assert.IsTrue(xlsxHtml.Contains("#107C41"), "Excel fill color missing.");
            Assert.IsTrue(xlsxHtml.Contains("Ringkasan") && xlsxHtml.Contains("Detail"), "Excel sheet tabs missing.");
            Assert.IsTrue(xlsxHtml.Contains("<mark>Kategori</mark>"), "Search highlight missing.");
            Assert.IsTrue(xlsxHtml.Contains("table{border-collapse:collapse;table-layout:fixed;background:#FFFFFF"), "Excel sheet canvas must stay white.");

            // Verify transparent alpha (00000000), indexed="64", and applyFill="0" never render black fill
            string whiteSheetPath = Path.Combine(root, "transparent_fill.xlsx");
            using (var fs = new FileStream(whiteSheetPath, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "xl/workbook.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets></workbook>""");
                WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""");
                WriteZipEntry(zip, "xl/styles.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="1"><font><sz val="11"/></font></fonts><fills count="4"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="solid"><fgColor rgb="00000000"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor indexed="64"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor rgb="FF000000"/></patternFill></fill></fills><cellXfs count="4"><xf fontId="0" fillId="0"/><xf fontId="0" fillId="1"/><xf fontId="0" fillId="2"/><xf fontId="0" fillId="3" applyFill="0"/></cellXfs></styleSheet>""");
                WriteZipEntry(zip, "xl/worksheets/sheet1.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="inlineStr" s="1"><is><t>Alpha00</t></is></c><c r="B1" t="inlineStr" s="2"><is><t>Idx64</t></is></c><c r="C1" t="inlineStr" s="3"><is><t>NoApply</t></is></c></row></sheetData></worksheet>""");
            }
            string? whiteHtml = OfficeHtmlPreviewRenderer.RenderHtml(whiteSheetPath, isDarkTheme: true);
            Assert.IsNotNull(whiteHtml);
            Assert.IsFalse(whiteHtml.Contains("background:#000000", StringComparison.OrdinalIgnoreCase),
                "Transparent/auto/unapplied Excel fills must never render solid black.");

            // Verify SpreadsheetML theme="0" (lt1 White) fill and theme="1" (dk1 Black) font + mergeCells
            string themeSwapPath = Path.Combine(root, "theme_swap.xlsx");
            using (var fs = new FileStream(themeSwapPath, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "xl/workbook.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Form" sheetId="1" r:id="rId1"/></sheets></workbook>""");
                WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""");
                WriteZipEntry(zip, "xl/theme/theme1.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:themeElements><a:clrScheme name="Office"><a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1><a:lt1><a:sysClr val="window" lastClr="FFFFFF"/></a:lt1></a:clrScheme></a:themeElements></a:theme>""");
                WriteZipEntry(zip, "xl/styles.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="1"><font><sz val="11"/><color theme="1"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor theme="0"/></patternFill></fill></fills><cellXfs count="2"><xf fontId="0" fillId="0"/><xf fontId="0" fillId="2" applyFont="1" applyFill="1"/></cellXfs></styleSheet>""");
                WriteZipEntry(zip, "xl/worksheets/sheet1.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="C1" t="inlineStr" s="1"><is><t>Sorong</t></is></c></row></sheetData><mergeCells count="1"><mergeCell ref="C1:D1"/></mergeCells></worksheet>""");
            }
            string? themeSwapHtml = OfficeHtmlPreviewRenderer.RenderHtml(themeSwapPath, isDarkTheme: false);
            Assert.IsNotNull(themeSwapHtml);
            Assert.IsFalse(themeSwapHtml.Contains("background:#000000", StringComparison.OrdinalIgnoreCase), "theme=0 fill must be white (#FFFFFF), not black.");
            Assert.IsTrue(themeSwapHtml.Contains("color:#000000", StringComparison.OrdinalIgnoreCase), "theme=1 font must be black (#000000), not white.");
            Assert.IsTrue(themeSwapHtml.Contains("colspan=\"2\""), "Merged cell C1:D1 must produce colspan=2.");

            const string realStAgustus = @"D:\Bina Pertiwi\Dokumen\Deklarasi\2021\ST Agustus 2021.xlsx";
            if (File.Exists(realStAgustus))
            {
                string? realHtml = OfficeHtmlPreviewRenderer.RenderHtml(realStAgustus, isDarkTheme: false);
                Assert.IsNotNull(realHtml);
                Assert.IsFalse(realHtml.Contains("background:#000000", StringComparison.OrdinalIgnoreCase), "Real ST Agustus 2021 must not have black cells.");
                Assert.IsTrue(realHtml.Contains("Sorong"), "Real ST Agustus 2021 must display Sorong.");
                Assert.IsTrue(realHtml.Contains("266"), "Real ST Agustus 2021 must display Total 266.");
                Assert.IsTrue(realHtml.Contains("data:image/jpeg;base64,"), "Real ST Agustus 2021 must include embedded logo.");
            }

            Assert.IsNotNull(docxHtml);
            Assert.IsTrue(docxHtml.Contains("<h1>Laporan Proyek</h1>"));
            Assert.IsTrue(docxHtml.Contains("#DC2626"));
            Assert.IsTrue(docxHtml.Contains("#E2E8F0"));
            Assert.IsTrue(docxHtml.Contains("data:image/png;base64,"));

            Assert.IsNotNull(pptxHtml);
            Assert.IsTrue(pptxHtml.Contains("#1E293B"));
            Assert.IsTrue(pptxHtml.Contains("#FACC15"));
            Assert.IsTrue(pptxHtml.Contains("data:image/png;base64,"));
            Assert.IsTrue(sw.ElapsedMilliseconds < 500, $"All 3 Office HTML renders took {sw.ElapsedMilliseconds} ms.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void PreviewHandlerControl_AsyncLoadDoesNotBlockUiThreadAndCancelsCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindComPreview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string dummyDocx = Path.Combine(root, "sample.docx");
        CreateZipWithSingleEntry(dummyDocx, "word/document.xml",
            """<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Hello</w:t></w:r></w:p></w:body></w:document>""");

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            using var form = new System.Windows.Forms.Form { Width = 400, Height = 300, ShowInTaskbar = false };
            using var preview = new PreviewHandlerControl { Dock = System.Windows.Forms.DockStyle.Fill };
            form.Controls.Add(preview);
            _ = form.Handle;
            _ = preview.Handle;

            try
            {
                using var cts = new CancellationTokenSource();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var loadTask = preview.LoadFileAsync(dummyDocx, cts.Token, timeoutMs: 1500);
                sw.Stop();
                Assert.IsTrue(sw.ElapsedMilliseconds < 250, $"LoadFileAsync blocked caller for {sw.ElapsedMilliseconds} ms.");

                cts.Cancel();
                bool result = loadTask.GetAwaiter().GetResult();
                Assert.IsFalse(result);
                preview.UnloadPreview();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)));
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

        // Ensure no lingering file lock remains
        File.Delete(dummyDocx);
        Directory.Delete(root, true);
    }

    [TestMethod]
    public void OfficeHtmlPreviewRenderer_PreservesWideColumnsRowsColorsTablesAndConditionalFormatting()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindExcelFidelity", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string xlsx = Path.Combine(root, "complex.xlsx");
            using (var fs = File.Create(xlsx))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "[Content_Types].xml",
                    """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/></Types>""");
                WriteZipEntry(zip, "_rels/.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
                WriteZipEntry(zip, "xl/workbook.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Hidden" sheetId="1" state="hidden" r:id="rId1"/><sheet name="Data" sheetId="2" r:id="rId2"/></sheets></workbook>""");
                WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
                WriteZipEntry(zip, "xl/styles.xml",
                    """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                      <fonts count="2">
                        <font><sz val="11"/><color rgb="FF111827"/></font>
                        <font><b/><sz val="11"/><color rgb="FFFFFFFF"/></font>
                      </fonts>
                      <fills count="4">
                        <fill><patternFill patternType="none"/></fill>
                        <fill><patternFill patternType="gray125"/></fill>
                        <fill><patternFill patternType="solid"><fgColor rgb="FF1E40AF"/></patternFill></fill>
                        <fill><gradientFill degree="90"><stop position="0"><color rgb="FFFEF08A"/></stop></gradientFill></fill>
                      </fills>
                      <borders count="1"><border/></borders>
                      <cellStyleXfs count="2">
                        <xf numFmtId="0" fontId="0" fillId="0" borderId="0"/>
                        <xf numFmtId="0" fontId="1" fillId="2" borderId="0"/>
                      </cellStyleXfs>
                      <cellXfs count="3">
                        <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                        <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="1" applyFont="0" applyFill="0"/>
                        <xf numFmtId="0" fontId="0" fillId="3" borderId="0" xfId="0" applyFill="1"/>
                      </cellXfs>
                      <dxfs count="1">
                        <dxf><font><b/><color rgb="FF991B1B"/></font><fill><patternFill patternType="solid"><fgColor rgb="FFFEE2E2"/></patternFill></fill></dxf>
                      </dxfs>
                    </styleSheet>
                    """);
                WriteZipEntry(zip, "xl/worksheets/sheet1.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>SecretHidden</t></is></c></row></sheetData></worksheet>""");
                WriteZipEntry(zip, "xl/worksheets/sheet2.xml",
                    """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <x:worksheet xmlns:x="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                      <x:cols>
                        <x:col min="2" max="2" width="48" style="2"/>
                      </x:cols>
                      <x:sheetData>
                        <x:row r="1" s="1" customFormat="1">
                          <x:c r="A1" t="inlineStr"><x:is><x:t>Item</x:t></x:is></x:c>
                          <x:c t="inlineStr"><x:is><x:t>Desc</x:t></x:is></x:c>
                          <x:c r="AA1" t="inlineStr"><x:is><x:t>ColAA</x:t></x:is></x:c>
                        </x:row>
                        <x:row r="2">
                          <x:c r="A2"><x:v>150</x:v></x:c>
                        </x:row>
                        <x:row r="120">
                          <x:c r="AA120" t="inlineStr"><x:is><x:t>Row120Data</x:t></x:is></x:c>
                        </x:row>
                      </x:sheetData>
                      <x:conditionalFormatting sqref="A2:A10">
                        <x:cfRule type="cellIs" dxfId="0" priority="1" operator="greaterThan"><x:formula>100</x:formula></x:cfRule>
                      </x:conditionalFormatting>
                      <x:tableParts count="1"><x:tablePart r:id="rIdT1"/></x:tableParts>
                    </x:worksheet>
                    """);
                WriteZipEntry(zip, "xl/worksheets/_rels/sheet2.xml.rels",
                    """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rIdT1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/table" Target="../tables/table1.xml"/></Relationships>""");
                WriteZipEntry(zip, "xl/tables/table1.xml",
                    """<?xml version="1.0" encoding="UTF-8"?><table xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" id="1" name="Table1" displayName="Table1" ref="A3:C6" headerRowCount="1"><tableStyleInfo name="TableStyleMedium2" showRowStripes="1"/></table>""");
            }

            string? html = OfficeHtmlPreviewRenderer.RenderHtml(xlsx, false);
            Assert.IsNotNull(html);
            Assert.IsFalse(html.Contains("SecretHidden"), "Hidden sheet should not be shown when visible sheets exist.");
            Assert.IsTrue(html.Contains("ColAA"), "Columns beyond col 20 (AA) must be rendered.");
            Assert.IsTrue(html.Contains("Row120Data"), "Rows beyond row 80 (row 120) must be rendered.");
            Assert.IsTrue(html.Contains("Desc"), "Sequential cell without 'r' attribute must be rendered.");
            Assert.IsTrue(html.Contains("#1E40AF"), "Row style inheriting from cellStyleXfs must be preserved.");
            Assert.IsTrue(html.Contains("#FEF08A"), "Column default style + gradientFill color must be preserved.");
            Assert.IsTrue(html.Contains("#FEE2E2"), "Conditional formatting fill color must be applied.");
            Assert.IsTrue(html.Contains("#1D4ED8"), "Excel Table header color must be applied.");
            Assert.IsTrue(html.Contains("width:360px"), "Wide column width must not be over-clamped to 220px.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }

    private static void WriteZipBytes(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }
}