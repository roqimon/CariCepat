using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.ApplicationCore.Models;
using QuickFind.ApplicationCore.Services;
using QuickFind.Presentation.ViewModels;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class ProgressiveSearchPipelineTests
{
    [TestMethod]
    public async Task ExecuteAsync_PublishesNameResultsBeforeContentSearchCompletes()
    {
        var nameResults = new[]
        {
            new SearchResultItem
            {
                Title = "report.txt",
                Subtitle = "C:\\Documents",
                FullPath = "C:\\Documents\\report.txt",
                Type = SearchResultType.File,
                Score = 100
            }
        };
        var contentCompletion = new TaskCompletionSource<IReadOnlyList<SearchResultItem>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var eventOrder = new List<string>();
        IReadOnlyList<SearchResultItem>? firstPublished = null;
        IReadOnlyList<SearchResultItem>? mergedNames = null;
        IReadOnlyList<SearchResultItem>? mergedContent = null;

        Task execution = ProgressiveSearchPipeline.ExecuteAsync(
            Task.FromResult<IReadOnlyList<SearchResultItem>>(nameResults),
            _ =>
            {
                eventOrder.Add("content-started");
                return contentCompletion.Task;
            },
            results =>
            {
                eventOrder.Add("names-published");
                firstPublished = results;
            },
            (names, content) =>
            {
                eventOrder.Add("combined-published");
                mergedNames = names;
                mergedContent = content;
            },
            CancellationToken.None);

        Assert.IsNotNull(firstPublished, "Name results should publish without awaiting content indexing/search.");
        Assert.AreEqual("report.txt", firstPublished[0].Title);
        CollectionAssert.AreEqual(new[] { "names-published", "content-started" }, eventOrder);
        Assert.IsFalse(execution.IsCompleted, "The content search should still be allowed to finish independently.");

        var contentResults = new[]
        {
            new SearchResultItem
            {
                Title = "notes.docx",
                Subtitle = "Matched inside document",
                FullPath = "C:\\Documents\\notes.docx",
                Type = SearchResultType.File,
                Score = 950
            }
        };
        contentCompletion.SetResult(contentResults);
        await execution;

        Assert.AreSame(nameResults, mergedNames);
        Assert.AreSame(contentResults, mergedContent);
        CollectionAssert.AreEqual(new[] { "names-published", "content-started", "combined-published" }, eventOrder);
    }

    [TestMethod]
    public async Task ExecuteAsync_DoesNotStartContentSearchAfterNamePublicationCancelsQuery()
    {
        using var cancellation = new CancellationTokenSource();
        bool contentStarted = false;

        await ProgressiveSearchPipeline.ExecuteAsync(
            Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>()),
            _ =>
            {
                contentStarted = true;
                return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
            },
            _ => cancellation.Cancel(),
            (_, _) => Assert.Fail("No content results should be published for a cancelled query."),
            cancellation.Token);

        Assert.IsFalse(contentStarted);
    }

    [TestMethod]
    public async Task ExecuteAsync_DoesNotRepublishNameResultsWhenContentSearchHasNoMatches()
    {
        int namePublications = 0;
        int combinedPublications = 0;

        await ProgressiveSearchPipeline.ExecuteAsync(
            Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>()),
            _ => Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>()),
            _ => namePublications++,
            (_, _) => combinedPublications++,
            CancellationToken.None);

        Assert.AreEqual(1, namePublications);
        Assert.AreEqual(0, combinedPublications);
    }
}
