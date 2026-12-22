using System.Text.Json.Nodes;
using PodcastMetadataGenerator.Core.Batch;
using PodcastMetadataGenerator.Core.Models;
using PodcastMetadataGenerator.Core.Services;

namespace PodcastMetadataGenerator.Tests;

public sealed class BatchServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"batch-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task PreviewIsDeterministicAndReadOnlyAndSameNamesAreIsolated()
    {
        var first = Input("one/episode.srt");
        var second = Input("two/episode.srt");
        var request = Request(first, second);
        var service = new BatchService();
        var preview = await service.PreviewAsync(request);
        var again = await service.PreviewAsync(request);
        Assert.Equal(preview.Items, again.Items);
        Assert.NotEqual(preview.Items[0].OutputDirectory, preview.Items[1].OutputDirectory);
        Assert.False(Directory.Exists(request.OutputDirectory));
    }

    [Fact]
    public async Task RetryResumesAfterExportFailureWithoutRepeatingSuccessfulAi()
    {
        var input = Input("episode.srt");
        var stages = new FakeStages { FailExport = true };
        var generator = new FakeGenerator();
        var service = new BatchService(stages, generator, (_, _) => Task.FromResult(true));
        var request = Request(input) with { GenerateMetadata = true };
        var first = await service.RunAsync(request);
        Assert.Equal(BatchItemStatus.Failed, first.Items[0].Status);
        stages.FailExport = false;
        var second = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Equal(BatchItemStatus.Succeeded, second.Items[0].Status);
        Assert.Equal(1, stages.Transcriptions);
        Assert.Equal(1, stages.Generations);
        Assert.Equal(2, stages.Exports);
        Assert.Equal(BatchItemStatus.Succeeded, (await service.RunAsync(request)).Items[0].Status);
        Assert.Equal(1, stages.Generations);
    }

    [Fact]
    public async Task FailureIsIsolatedAndChangedInputCanRetry()
    {
        var bad = Input("bad.srt", "bad");
        var good = Input("good.srt", "good");
        var stages = new FakeStages { FailText = "bad" };
        var service = new BatchService(stages);
        var request = Request(bad, good);
        var first = await service.RunAsync(request);
        Assert.Equal([BatchItemStatus.Failed, BatchItemStatus.Succeeded], first.Items.Select(i => i.Status));
        await File.WriteAllTextAsync(bad, "fixed");
        var retry = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Equal([BatchItemStatus.Succeeded, BatchItemStatus.Skipped], retry.Items.Select(i => i.Status));

        await File.WriteAllTextAsync(bad, "another edit");
        var again = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Equal(BatchItemStatus.Skipped, again.Items[0].Status);
        Assert.False(Directory.Exists(again.Items[0].OutputDirectory));
        Assert.Equal(3, stages.Transcriptions);
    }

    [Fact]
    public async Task UnreadableInputIsRecordedAndCanBeRetriedAfterUnlock()
    {
        var input = Input("locked.srt");
        var stages = new FakeStages();
        var service = new BatchService(stages);
        var request = Request(input);
        await using (var locked = File.Open(input, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var preview = await service.PreviewAsync(request);
            var failed = await service.RunAsync(request, preview);
            Assert.Equal(BatchItemStatus.Failed, failed.Items[0].Status);
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(preview.Items[0].ManifestPath))!;
            Assert.Equal("unreadable", manifest["InputFingerprint"]!.GetValue<string>());
            Assert.Equal("failed", manifest["Status"]!.GetValue<string>());
            Assert.Equal(0, stages.Transcriptions);
        }

        var retry = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Equal(BatchItemStatus.Succeeded, retry.Items[0].Status);
        Assert.Equal(1, stages.Transcriptions);
    }

    [Theory]
    [InlineData("transcript.srt")]
    [InlineData("captioned.mp4")]
    [InlineData("metadata.json")]
    [InlineData("export/result.txt")]
    public async Task RetryFailedChecksAllCompletedOutputsWithoutRepeatingWork(string relativePath)
    {
        var stages = new FakeStages();
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(true));
        var request = Request(Input("episode.mp4")) with { BurnCaptions = true, GenerateMetadata = true };
        var first = await service.RunAsync(request);
        Assert.Equal(BatchItemStatus.Succeeded, first.Items[0].Status);
        var output = Path.Combine(first.Items[0].OutputDirectory, relativePath);
        await File.WriteAllTextAsync(output, "user edits");

        var retry = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Equal(BatchItemStatus.Failed, retry.Items[0].Status);
        Assert.Equal("user edits", await File.ReadAllTextAsync(output));
        Assert.Equal(1, stages.Transcriptions);
        Assert.Equal(1, stages.Generations);
        Assert.Equal(1, stages.Exports);
    }

    [Fact]
    public async Task ChangedOutputFailsWithoutOverwriting()
    {
        var stages = new FakeStages();
        var service = new BatchService(stages);
        var request = Request(Input("episode.srt"));
        var initial = await service.RunAsync(request);
        var transcript = Path.Combine(initial.Items[0].OutputDirectory, "transcript.srt");
        await File.WriteAllTextAsync(transcript, "user edits");
        var retry = await service.RunAsync(request);
        Assert.Equal(BatchItemStatus.Failed, retry.Items[0].Status);
        Assert.Equal("user edits", await File.ReadAllTextAsync(transcript));
        Assert.Equal(1, stages.Transcriptions);
    }

    [SymbolicLinkFact]
    public async Task LinkedOutputAncestorIsRejectedBeforeWriting()
    {
        var input = Input("episode.srt");
        var target = Directory.CreateDirectory(Path.Combine(_root, "private", "var"));
        var link = Directory.CreateSymbolicLink(Path.Combine(_root, "var"), target.FullName);
        var request = Request(input) with { OutputDirectory = Path.Combine(link.FullName, "output") };
        var stages = new FakeStages();

        var result = await new BatchService(stages).RunAsync(request);

        var item = Assert.Single(result.Items);
        Assert.Equal(BatchItemStatus.Failed, item.Status);
        Assert.Contains(link.FullName, item.Error);
        Assert.Empty(target.EnumerateFileSystemInfos());
        Assert.Equal(0, stages.Transcriptions);
    }

    [Fact]
    public async Task ExistingCaptionedVideoIsNeverOverwritten()
    {
        var stages = new FakeStages();
        var service = new BatchService(stages);
        var request = Request(Input("episode.mp4")) with { BurnCaptions = true };
        var item = (await service.PreviewAsync(request)).Items[0];
        Directory.CreateDirectory(item.OutputDirectory);
        var output = Path.Combine(item.OutputDirectory, "captioned.mp4");
        await File.WriteAllTextAsync(output, "existing");
        var result = await service.RunAsync(request);
        Assert.Equal(BatchItemStatus.Failed, result.Items[0].Status);
        Assert.Equal("existing", await File.ReadAllTextAsync(output));
    }

    [Fact]
    public async Task TranscriptChangedDuringApprovalIsNotSentToAi()
    {
        var request = Request(Input("episode.mp4")) with { GenerateMetadata = true };
        var preview = await new BatchService().PreviewAsync(request);
        var transcript = Path.Combine(preview.Items[0].OutputDirectory, "transcript.srt");
        var stages = new FakeStages();
        var service = new BatchService(stages, new FakeGenerator(), async (_, ct) =>
        {
            await File.WriteAllTextAsync(transcript, "unapproved replacement", ct);
            return true;
        });

        var run = await service.RunAsync(request, preview);
        Assert.Equal(BatchItemStatus.Failed, run.Items[0].Status);
        Assert.Equal(0, stages.Generations);
        Assert.Equal(0, stages.Exports);
        Assert.Equal("unapproved replacement", await File.ReadAllTextAsync(transcript));
    }

    [Fact]
    public async Task MetadataSetupFailureIsRetryableAndCompletedWorkNeedsNoGenerator()
    {
        var request = Request(Input("episode.mp4")) with { GenerateMetadata = true };
        var stages = new FakeStages { OnGenerate = () => throw new InvalidOperationException("Offline") };
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(true));
        Assert.Equal(BatchItemStatus.Failed, (await service.RunAsync(request)).Items[0].Status);
        stages.OnGenerate = null;
        var retry = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Equal(BatchItemStatus.Succeeded, retry.Items[0].Status);
        var offline = await new BatchService(stages).RunAsync(request);
        Assert.Equal(BatchItemStatus.Succeeded, offline.Items[0].Status);
        Assert.Equal(1, stages.Transcriptions);
        Assert.Equal(2, stages.Generations);
    }

    [Fact]
    public async Task AmbiguousMetadataRequiresExplicitRetryEvenAfterAnUnapprovedAttempt()
    {
        var request = Request(Input("episode.mp4")) with { GenerateMetadata = true };
        var stages = new FakeStages { OnGenerate = () => throw new TaskCanceledException() };
        var approved = true;
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(approved));
        var interrupted = await service.RunAsync(request);
        Assert.Equal(BatchItemStatus.Failed, interrupted.Items[0].Status);
        stages.OnGenerate = null;
        approved = false;
        var retry = request with { RetryPendingMetadata = true };
        Assert.Equal(BatchItemStatus.Failed, (await service.RunAsync(retry)).Items[0].Status);
        approved = true;
        var automatic = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Equal(BatchItemStatus.Failed, automatic.Items[0].Status);
        Assert.Equal(1, stages.Generations);
        Assert.Equal(BatchItemStatus.Succeeded, (await service.RunAsync(retry)).Items[0].Status);
        Assert.Equal(2, stages.Generations);
    }

    [Fact]
    public async Task PermissionCancellationRequiresExplicitRetry()
    {
        var input = Input("episode.srt");
        var stages = new FakeStages();
        var cts = new CancellationTokenSource();
        stages.OnGenerate = () => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(true),
            pendingPermissionId: () => "pending");
        var request = Request(input) with { GenerateMetadata = true };
        Assert.True((await service.RunAsync(request, cts.Token)).Cancelled);
        stages.OnGenerate = null;
        var blocked = await service.RunAsync(request);
        Assert.Equal(BatchItemStatus.Failed, blocked.Items[0].Status);
        var allowed = await service.RunAsync(request with { RetryPendingMetadata = true });
        Assert.Equal(BatchItemStatus.Succeeded, allowed.Items[0].Status);
        Assert.Equal(2, stages.Generations);
    }

    [Fact]
    public async Task PreparedStageRecoversAfterOutputMoveWithoutRepeatingAi()
    {
        var stages = new FakeStages { FailExport = true };
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(true));
        var request = Request(Input("episode.srt")) with { GenerateMetadata = true };
        var first = await service.RunAsync(request);
        var manifestPath = Path.Combine(first.Items[0].OutputDirectory, "batch-manifest.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        manifest["Stages"]!["metadata"]!["Status"] = "prepared";
        manifest["Stages"]!["metadata"]!["StagedName"] = ".batch-00000000000000000000000000000001.partial";
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        stages.FailExport = false;
        var result = await service.RunAsync(request);
        Assert.True(result.Items[0].Status == BatchItemStatus.Succeeded, result.Items[0].Error);
        Assert.Equal(1, stages.Generations);
    }

    [Fact]
    public async Task PreparedStageRecoversBeforeOutputMoveWithoutRepeatingAi()
    {
        var stages = new FakeStages { FailExport = true };
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(true));
        var request = Request(Input("episode.mp4")) with { GenerateMetadata = true };
        var first = await service.RunAsync(request);
        var directory = first.Items[0].OutputDirectory;
        var manifestPath = Path.Combine(directory, "batch-manifest.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        manifest["Stages"]!["metadata"]!["Status"] = "prepared";
        manifest["Stages"]!["metadata"]!["StagedName"] = ".batch-00000000000000000000000000000001.partial";
        File.Move(Path.Combine(directory, "metadata.json"), Path.Combine(directory, ".batch-00000000000000000000000000000001.partial"));
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        stages.FailExport = false;
        var result = await service.RunAsync(request);
        Assert.True(result.Items[0].Status == BatchItemStatus.Succeeded, result.Items[0].Error);
        Assert.Equal(1, stages.Generations);
    }

    [Fact]
    public async Task DefaultStagesRequireApprovalAndExportThroughExistingService()
    {
        var input = Input("episode.srt", "1\n00:00:00,000 --> 00:00:01,000\nHello\n");
        var request = Request(input) with { GenerateMetadata = true };
        var denied = await new BatchService().RunAsync(request);
        Assert.Equal(BatchItemStatus.Failed, denied.Items[0].Status);
        var generator = new FakeGenerator();
        var service = new BatchService(metadataGenerator: generator, approveMetadata: (_, _) => Task.FromResult(true));
        var result = await service.RunAsync(request);
        Assert.Equal(BatchItemStatus.Succeeded, result.Items[0].Status);
        Assert.Equal(1, generator.Calls);
        Assert.True(File.Exists(Path.Combine(result.Items[0].OutputDirectory, "export", "transcript_titles.txt")));
    }

    [Fact]
    public async Task InterruptedMixedBatchResumesWithoutRepeatingAiAndSettingsAreIsolated()
    {
        var first = Input("one/episode.mp4", "good one");
        var bad = Input("broken.mp4", "bad");
        var last = Input("two/episode.mp4", "good two");
        using var cts = new CancellationTokenSource();
        var stages = new FakeStages { FailText = "bad" };
        stages.OnTranscribe = path => { if (path == last) cts.Cancel(); };
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(true));
        var request = Request(first, bad, last) with { GenerateMetadata = true, BurnCaptions = true };
        var preview = await service.PreviewAsync(request);
        Assert.NotEqual(preview.Items[0].OutputDirectory, preview.Items[2].OutputDirectory);
        var interrupted = await service.RunAsync(request, cts.Token);
        Assert.True(interrupted.Cancelled);
        Assert.Equal([BatchItemStatus.Succeeded, BatchItemStatus.Failed, BatchItemStatus.Cancelled],
            interrupted.Items.Select(i => i.Status));
        Assert.Equal(1, stages.Generations);
        stages.OnTranscribe = null;
        var resumed = await service.RunAsync(request);
        Assert.Equal([BatchItemStatus.Succeeded, BatchItemStatus.Failed, BatchItemStatus.Succeeded],
            resumed.Items.Select(i => i.Status));
        Assert.Equal(2, stages.Generations);
        var changed = request with { Settings = new AppSettings { CaptionSize = CaptionSize.Large } };
        var changedPreview = await service.PreviewAsync(changed);
        Assert.NotEqual(preview.Items[0].OutputDirectory, changedPreview.Items[0].OutputDirectory);
        Assert.Equal(BatchItemStatus.Succeeded, (await service.RunAsync(changed with { Inputs = [first] })).Items[0].Status);
        Assert.Equal(3, stages.Generations);
    }

    [Fact]
    public async Task CompletedAiIsSavedEvenWhenCancellationArrivesWithResult()
    {
        using var cts = new CancellationTokenSource();
        var stages = new FakeStages { OnGenerate = () => cts.Cancel() };
        var service = new BatchService(stages, new FakeGenerator(), (_, _) => Task.FromResult(true));
        var request = Request(Input("episode.mp4")) with { GenerateMetadata = true };
        Assert.True((await service.RunAsync(request, cts.Token)).Cancelled);
        stages.OnGenerate = null;
        Assert.Equal(BatchItemStatus.Succeeded, (await service.RunAsync(request)).Items[0].Status);
        Assert.Equal(1, stages.Generations);
    }

    [Fact]
    public async Task NonSrtAndUntimedInputsAreRejectedByDefaultStages()
    {
        var service = new BatchService();
        var plain = Input("plain.txt", "hello");
        var untimed = Input("untimed.srt", "hello");
        var result = await service.RunAsync(Request(plain, untimed));
        Assert.All(result.Items, item => Assert.Equal(BatchItemStatus.Failed, item.Status));
    }

    [Fact]
    public async Task WhisperModelContentChangesPreview()
    {
        var model = Input("model.bin", "first");
        var request = Request(Input("episode.mp4")) with { Settings = new AppSettings { WhisperModelPath = model } };
        var service = new BatchService();
        var first = await service.PreviewAsync(request);
        await File.WriteAllTextAsync(model, "second");
        var second = await service.PreviewAsync(request);
        Assert.NotEqual(first.Items[0].OutputDirectory, second.Items[0].OutputDirectory);
    }

    [Fact]
    public async Task ApprovedPreviewRejectsChangesBeforeWriting()
    {
        var input = Input("episode.mp4", "original");
        var service = new BatchService(new FakeStages());
        var request = Request(input);
        var preview = await service.PreviewAsync(request);
        await File.WriteAllTextAsync(input, "changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunAsync(request, preview));
        Assert.False(Directory.Exists(request.OutputDirectory));
    }

    [Fact]
    public async Task ChangedInputDuringStageFailsWithoutPublishing()
    {
        var input = Input("episode.mp4", "original");
        var stages = new FakeStages { OnTranscribe = path => File.WriteAllText(path, "changed") };
        var service = new BatchService(stages);
        var request = Request(input);
        var preview = await service.PreviewAsync(request);
        var result = await service.RunAsync(request, preview);
        Assert.Equal(BatchItemStatus.Failed, result.Items[0].Status);
        Assert.False(File.Exists(Path.Combine(preview.Items[0].OutputDirectory, "transcript.srt")));
    }

    [Fact]
    public async Task RetryFailedDistinguishesCompletedAndUnstartedItems()
    {
        var completed = Input("completed.srt");
        var unstarted = Input("unstarted.srt");
        var service = new BatchService(new FakeStages());
        var request = Request(completed, unstarted);
        Assert.Equal(BatchItemStatus.Succeeded, (await service.RunAsync(request with { Inputs = [completed] })).Items[0].Status);
        var retry = await service.RunAsync(request with { RetryFailedOnly = true });
        Assert.Null(retry.Items[0].Error);
        Assert.Equal(BatchItemStatus.Skipped, retry.Items[1].Status);
        Assert.NotNull(retry.Items[1].Error);
    }

    private string Input(string relative, string content = "hello")
    {
        var path = Path.GetFullPath(relative, _root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
    private BatchRequest Request(params string[] inputs) => new(inputs, Path.Combine(_root, "output"), new AppSettings());
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class FakeStages : IBatchStages
    {
        public int Transcriptions, Generations, Exports;
        public bool FailExport;
        public string? FailText;
        public Action? OnGenerate;
        public Action<string>? OnTranscribe;
        public async Task<string> TranscribeAsync(string path, AppSettings settings, CancellationToken ct)
        {
            Transcriptions++;
            var text = await File.ReadAllTextAsync(path, ct);
            if (text == FailText) throw new InvalidOperationException("Bad input");
            OnTranscribe?.Invoke(path);
            return text;
        }
        public Task BurnCaptionsAsync(string input, string captions, string output, AppSettings settings, CancellationToken ct) =>
            File.WriteAllTextAsync(output, "video", ct);
        public Task<IReadOnlyList<string>> GenerateTitlesAsync(Transcript transcript, AppSettings settings, IMetadataGenerator generator, CancellationToken ct)
        {
            Generations++;
            OnGenerate?.Invoke();
            return Task.FromResult<IReadOnlyList<string>>(["Title"]);
        }
        public async Task ExportAsync(string output, Transcript transcript, GenerationResult result, AppSettings settings, CancellationToken ct)
        {
            Exports++;
            if (FailExport) throw new InvalidOperationException("Export failed");
            await File.WriteAllTextAsync(Path.Combine(output, "result.txt"), "export", ct);
        }
    }
    private sealed class FakeGenerator : IMetadataGenerator
    {
        public int Calls;
        public Task<List<string>> GenerateTitlesAsync(Transcript transcript, TitleStyle? style = null, Action<string>? onChunk = null, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new List<string> { "Title" }); }
        public Task<string> GenerateDescriptionAsync(Transcript transcript, DescriptionLength length, string? selectedTitle = null, Action<string>? onChunk = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<List<Chapter>> GenerateChaptersAsync(Transcript transcript, Action<string>? onChunk = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
