using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.ApplicationCore.Models;
using QuickFind.Presentation;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class FinderControlTests
{
    public TestContext TestContext { get; set; } = null!;
    [TestMethod]
    public async Task RealPbAndWsm_SwitchWithoutLayingOutCompleteManuals()
    {
        string wsm = DocumentAccuracyTests.L4400;
        string pb = Path.Combine(Path.GetDirectoryName(wsm)!, "PB L4400.pdf");
        if (!File.Exists(wsm) || !File.Exists(pb)) Assert.Inconclusive("Real PB and WSM manuals unavailable.");
        var prepared = await Task.Run(() => new[] { pb, wsm }.Select(path => {
            var content = QuickFind.SearchProviders.Documents.DocumentTextExtractor.Extract(path);
            return (Path: path, Content: content, Matches: new QuickFind.ApplicationCore.Services.DocumentMatchNavigator(content, "l4400"));
        }).ToArray());
        Exception? failure = null;
        var timings = new List<string>();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = new MainWindow();
                var render = typeof(MainWindow).GetMethod("RenderDocumentWithMatches", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var root = (FrameworkElement)window.Content;
                foreach (var item in prepared.Concat(prepared))
                {
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    render.Invoke(window, new object[] { item.Content, "l4400", item.Matches });
                    ((FrameworkElement)window.FindName("TextPreviewScrollViewer")).Visibility = Visibility.Visible;
                    root.Measure(new Size(1280, 760)); root.Arrange(new Rect(0, 0, 1280, 760)); root.UpdateLayout();
                    elapsed.Stop();
                    var block = (TextBlock)window.FindName("PreviewTextBlock");
                    int visible = new System.Windows.Documents.TextRange(block.ContentStart, block.ContentEnd).Text.Length;
                    Assert.IsTrue(visible <= 16000, item.Path);
                    Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"{item.Path}: UI render took {elapsed.Elapsed}.");
                    timings.Add($"{Path.GetFileName(item.Path)}: {elapsed.ElapsedMilliseconds}ms UI render; {visible} visible characters; {item.Matches.Count} exact matches.");
                }
            }
            catch (Exception ex) { failure = ex; }
            finally { window?.Close(); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(20)));
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        foreach (var timing in timings) TestContext.WriteLine(timing);
    }

    [TestMethod]
    public void FinderControls_CountExactPhrasesAndNavigateAcrossPages()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = new MainWindow(); // Deliberately never shown: no global hotkeys or user settings saved.
                var mode = typeof(MainWindow).GetMethod("UpdateWindowWidth", BindingFlags.Instance | BindingFlags.NonPublic)!;
                mode.Invoke(window, new object[] { false });
                Assert.IsTrue(window.Width >= 640 && window.Width <= SystemParameters.WorkArea.Width && window.MinWidth <= window.Width,
                    "Compact mode must be wide enough for a full-length, uncluttered search bar.");
                mode.Invoke(window, new object[] { true });
                Assert.IsTrue(window.ShowInTaskbar, "Expanded mode must be a normal discoverable document window.");
                Assert.IsFalse(window.Topmost, "Expanded reading should not cover other apps permanently.");
                var content = new DocumentContent { Sections = new() {
                    new() { Location = "PDF Hal. 50", PageNumber = 50, Text = "crankshaft sleeve and crankshaft\r\n sleeve" },
                    new() { Location = "PDF Hal. 79", PageNumber = 79, Text = "crankshaft sleeve" }
                }};
                typeof(MainWindow).GetMethod("RenderDocument", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, new object[] { content, "crankshaft sleeve" });
                var counter = (TextBlock)window.FindName("FinderMatchCountText");
                Assert.AreEqual("1 / 3 • PDF Hal. 50", counter.Text);
                var next = typeof(MainWindow).GetMethod("FinderNext_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;
                next.Invoke(window, new object[] { window, new RoutedEventArgs() });
                next.Invoke(window, new object[] { window, new RoutedEventArgs() });
                Assert.AreEqual("3 / 3 • PDF Hal. 79", counter.Text);
                next.Invoke(window, new object[] { window, new RoutedEventArgs() });
                Assert.AreEqual("1 / 3 • PDF Hal. 50", counter.Text);
                typeof(MainWindow).GetMethod("FinderPrev_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, new object[] { window, new RoutedEventArgs() });
                Assert.AreEqual("3 / 3 • PDF Hal. 79", counter.Text);
                typeof(MainWindow).GetMethod("RenderDocument", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, new object[] { content, "sleeve crankshaft" });
                Assert.AreEqual("0 / 0", counter.Text, "Individual words must never inflate phrase count.");
                ((Button)window.FindName("TogglePdfModeButton")).Visibility = Visibility.Visible;
                typeof(MainWindow).GetMethod("RenderDocument", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, new object[] { content, "" });
                Assert.AreEqual(Visibility.Visible, ((FrameworkElement)window.FindName("FinderBar")).Visibility,
                    "An empty phrase must not hide the original document switch.");
                Assert.IsFalse(((Button)window.FindName("FinderNextButton")).IsEnabled);
                var large = new DocumentContent { Sections = Enumerable.Range(1, 300)
                    .Select(i => new DocumentSection { PageNumber = i, Location = $"PDF Hal. {i}", Text = "L4400 " + new string('x', 2000) }).ToList() };
                typeof(MainWindow).GetMethod("RenderDocument", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, new object[] { large, "L4400" });
                var previewBlock = (TextBlock)window.FindName("PreviewTextBlock");
                Assert.IsTrue(new System.Windows.Documents.TextRange(previewBlock.ContentStart, previewBlock.ContentEnd).Text.Length <= 16000,
                    "The UI must render the current page, not all 300 pages at once.");
                Assert.AreEqual("1 / 300 • PDF Hal. 1", counter.Text);
            }
            catch (Exception ex) { failure = ex; }
            finally { window?.Close(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(20)), "WPF Finder test timed out.");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
