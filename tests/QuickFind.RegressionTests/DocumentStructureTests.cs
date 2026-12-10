using System.IO.Compression;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.ApplicationCore.Models;
using QuickFind.ApplicationCore.Services;
using QuickFind.SearchProviders.Documents;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class DocumentStructureTests
{
    [TestMethod]
    public void Navigator_KeepsCommonMatchCountsWithoutOneObjectPerOccurrence()
    {
        var content = new DocumentContent { Sections = new() { new() { Text = new string('a', 100000), Location = "log" } } };
        long before = GC.GetAllocatedBytesForCurrentThread();
        var navigator = new DocumentMatchNavigator(content, "a");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(100000, navigator.Count);
        Assert.IsTrue(allocated < 2_000_000, $"Sparse navigator allocated {allocated:N0} bytes.");
        Assert.AreEqual(99999, navigator[99999].Start);
        Assert.AreEqual(256, navigator.Details().Count);
        Assert.AreEqual(20, navigator.InWindow(0, 90000, 90020).Count());
        var unicode = new DocumentContent { Sections = new() { new() { Text = new string('x', 5000) + " o\ufb03ce\u00a0\r\n sleeve e\u0301" } } };
        foreach (string needle in new[] { "office sleeve", "é", "f" })
        {
            var expected = DocumentMatcher.FindMatches(unicode, needle);
            var actual = new DocumentMatchNavigator(unicode, needle);
            Assert.AreEqual(expected.Count, actual.Count);
            CollectionAssert.AreEqual(expected.Select(m => $"{m.Start}:{m.Length}").ToArray(), actual.Select(m => $"{m.Start}:{m.Length}").ToArray());
        }
    }

    [TestMethod]
    public void Matcher_MapsWhitespaceAndLigaturesBackToSource()
    {
        string source = "prefix o\ufb03ce\u00a0\r\n  sleeve suffix";
        var content = new DocumentContent { Sections = new() { new() { Text = source, Location = "test" } } };
        var matches = DocumentMatcher.FindMatches(content, "office sleeve");
        Assert.AreEqual(1, matches.Count);
        Assert.AreEqual("o\ufb03ce\u00a0\r\n  sleeve", source.Substring(matches[0].Start, matches[0].Length));
        Assert.AreEqual(0, DocumentMatcher.FindMatches(content, "prefix sleeve").Count);
    }

    [TestMethod]
    public void Matcher_NeverBuildsPhrasesAcrossSections()
    {
        var content = new DocumentContent { Sections = new() { new() { Text = "crankshaft" }, new() { Text = "sleeve" } } };
        Assert.AreEqual(0, DocumentMatcher.FindMatches(content, "crankshaft sleeve").Count);
    }

    [TestMethod]
    public void L4400_PreservesAllMatchesAndPdfCoordinates()
    {
        if (!File.Exists(DocumentAccuracyTests.L4400)) Assert.Inconclusive("L4400 manual unavailable.");
        var content = DocumentTextExtractor.Extract(DocumentAccuracyTests.L4400, includeCoordinates: true);
        var matches = DocumentMatcher.FindMatches(content, "crankshaft sleeve");
        Assert.AreEqual(10, matches.Count);
        CollectionAssert.AreEqual(new[] { 50, 50, 79, 131, 131, 131, 131, 132, 132, 132 }, matches.Select(m => m.PageNumber!.Value).ToArray());
        foreach (var match in matches)
        {
            Assert.IsTrue(match.Glyphs.Count > 0, match.Location);
            string actual = content.Sections[match.SectionIndex].Text.Substring(match.Start, match.Length);
            Assert.AreEqual("crankshaft sleeve", DocumentMatcher.Normalize(actual).ToLowerInvariant());
        }
        Assert.IsTrue(content.Sections.Sum(s => s.Text.Length) > 100000);
    }

    [TestMethod]
    public void Word_RejoinsFormattingRunsAndIncludesHeaders()
    {
        WithPackage("docx", new() {
            ["word/document.xml"] = "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>crank</w:t></w:r><w:r><w:t>shaft sleeve</w:t></w:r></w:p></w:body></w:document>",
            ["word/header1.xml"] = "<w:hdr xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:p><w:r><w:t>header marker</w:t></w:r></w:p></w:hdr>"
        }, content => {
            Assert.AreEqual(1, DocumentMatcher.FindMatches(content, "crankshaft sleeve").Count);
            StringAssert.Contains(DocumentMatcher.FindMatches(content, "header marker")[0].Location, "header1");
        });
    }

    [TestMethod]
    public void Workbook_ResolvesSharedStringsRichTextAndCellReferences()
    {
        WithPackage("xlsx", new() {
            ["xl/workbook.xml"] = "<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='Parts' sheetId='1' r:id='r1'/></sheets></workbook>",
            ["xl/_rels/workbook.xml.rels"] = "<Relationships><Relationship Id='r1' Target='worksheets/sheet7.xml'/></Relationships>",
            ["xl/sharedStrings.xml"] = "<sst xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><si><r><t>crank</t></r><r><t>shaft sleeve</t></r></si><si><t>unused string</t></si></sst>",
            ["xl/worksheets/sheet7.xml"] = "<worksheet xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheetData><row r='41'><c r='C41' t='s'><v>0</v></c><c r='D41' t='inlineStr'><is><t>other cell</t></is></c></row></sheetData></worksheet>"
        }, content => {
            var matches = DocumentMatcher.FindMatches(content, "crankshaft sleeve");
            Assert.AreEqual(1, matches.Count);
            Assert.AreEqual("Sheet Parts!C41", matches[0].Location);
            Assert.AreEqual(0, DocumentMatcher.FindMatches(content, "unused string").Count);
            Assert.AreEqual(0, DocumentMatcher.FindMatches(content, "sleeve other").Count);
            Assert.AreEqual(0, DocumentMatcher.FindMatches(content, "0").Count);
        });
    }

    [TestMethod]
    public void Presentation_UsesPresentationOrderInsteadOfFilenameSort()
    {
        WithPackage("pptx", new() {
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><p:sldIdLst><p:sldId id='256' r:id='rA'/><p:sldId id='257' r:id='rB'/></p:sldIdLst></p:presentation>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships><Relationship Id='rA' Target='slides/slide10.xml'/><Relationship Id='rB' Target='slides/slide2.xml'/></Relationships>",
            ["ppt/slides/slide10.xml"] = "<slide xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main'><a:p><a:r><a:t>first</a:t></a:r></a:p></slide>",
            ["ppt/slides/slide2.xml"] = "<slide xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main'><a:p><a:r><a:t>crank</a:t></a:r><a:r><a:t>shaft</a:t></a:r><a:br/><a:r><a:t>sleeve</a:t></a:r></a:p></slide>"
        }, content => {
            var matches = DocumentMatcher.FindMatches(content, "crankshaft sleeve");
            Assert.AreEqual(1, matches.Count);
            Assert.AreEqual("Slide 2", matches[0].Location);
        });
    }

    [TestMethod]
    public void Candidates_IncludeFilesBeyond1500AndDeduplicateOverlappingRoots()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindCandidates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (int i = 0; i < 1502; i++) File.WriteAllText(Path.Combine(root, $"{i:D4}.txt"), "text");
            var paths = ContentCandidateEnumerator.Enumerate(new[] { root, root }, new[] { Path.Combine(root, "0000.txt") }).ToArray();
            Assert.AreEqual(1502, paths.Length);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task Index_PersistsLocationsAndUpdatesChangedFilesWithoutDeletingLegacyCache()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindPersistence", Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "docs");
        Directory.CreateDirectory(docs);
        string document = Path.Combine(docs, "sample.txt"), index = Path.Combine(root, "index.json");
        try
        {
            await File.WriteAllTextAsync(document, "original marker");
            using (var worker = new BackgroundContentIndexer(index))
            {
                worker.StartBackgroundIndexing(new[] { docs });
                Assert.IsTrue(SpinWait.SpinUntil(() => !worker.IsRunning, TimeSpan.FromSeconds(5)));
                Assert.AreEqual(1, worker.SearchCachedContent("original marker")[0].MatchCount);
            }
            using (var worker = new BackgroundContentIndexer(index))
            {
                Assert.AreEqual(1, worker.SearchCachedContent("original marker").Count);
                await File.WriteAllTextAsync(document, "updated marker with a different length");
                Assert.AreEqual(0, worker.SearchCachedContent("original marker").Count);
                worker.StartBackgroundIndexing(new[] { docs });
                Assert.IsTrue(SpinWait.SpinUntil(() => !worker.IsRunning, TimeSpan.FromSeconds(5)));
                Assert.AreEqual(1, worker.SearchCachedContent("updated marker").Count);
                Assert.AreEqual(0, worker.SearchCachedContent("original marker").Count);
            }
            using var verified = new BackgroundContentIndexer(index);
            Assert.IsTrue(verified.HasCurrentEntry(document));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task L4400_CacheAndLiveSearchReturnIdenticalLocationsAfterReload()
    {
        if (!File.Exists(DocumentAccuracyTests.L4400)) Assert.Inconclusive("L4400 manual unavailable.");
        string root = Path.Combine(Path.GetTempPath(), "QuickFindRealPdfCache", Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "docs");
        Directory.CreateDirectory(docs);
        string pdf = Path.Combine(docs, "WSM L4400.pdf"), cache = Path.Combine(root, "test-index.json");
        try
        {
            File.Copy(DocumentAccuracyTests.L4400, pdf);
            using (var index = new BackgroundContentIndexer(cache))
            {
                index.StartBackgroundIndexing(new[] { docs });
                Assert.IsTrue(SpinWait.SpinUntil(() => !index.IsRunning, TimeSpan.FromSeconds(30)));
                Assert.AreEqual(0, index.Errors.Count, string.Join("; ", index.Errors.Values));
            }
            using var reloaded = new BackgroundContentIndexer(cache);
            var provider = new FullTextDocumentSearchProvider();
            foreach (string query in new[] { "crankshaft sleeve", "Code No : 07916-32091",
                "Use to fix the crankshaft sleeve of the diesel engine", "Use exclusively for removing or installing the crankshaft nut" })
            {
                var live = await provider.SearchContentAsync(new[] { pdf }, query);
                var indexed = reloaded.SearchCachedContent(query);
                Assert.AreEqual(1, indexed.Count, query);
                CollectionAssert.AreEqual(live[0].Matches.Select(m => $"{m.PageNumber}:{m.Start}:{m.Length}").ToArray(),
                    indexed[0].Matches.Select(m => $"{m.PageNumber}:{m.Start}:{m.Length}").ToArray(), query);
            }
            Assert.AreEqual(10, reloaded.SearchCachedContent("crankshaft sleeve")[0].MatchCount);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void WithPackage(string extension, Dictionary<string, string> entries, Action<DocumentContent> assert)
    {
        string path = Path.Combine(Path.GetTempPath(), $"QuickFind-{Guid.NewGuid():N}.{extension}");
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                foreach (var pair in entries)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(pair.Key).Open());
                    writer.Write(pair.Value);
                }
            assert(DocumentTextExtractor.Extract(path));
        }
        finally { File.Delete(path); }
    }
}
