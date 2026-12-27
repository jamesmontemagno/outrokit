using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Copilot;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PodcastMetadataGenerator.Console.Agent;
using PodcastMetadataGenerator.Console.Cli;
using PodcastMetadataGenerator.Core.Models;
using PodcastMetadataGenerator.Core.Services;

namespace PodcastMetadataGenerator.Tests;

public sealed class CliApplicationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"outrokit-cli-tests-{Guid.NewGuid():N}");

    public CliApplicationTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), "{}");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Preserves_interactive_startup_and_file_arguments()
    {
        var input = Write("input.txt", "A transcript");
        Assert.False(CliApplication.ShouldRun([]));
        Assert.False(CliApplication.ShouldRun([input]));
        Assert.True(CliApplication.ShouldRun(["metadata", input]));
        Assert.True(CliApplication.ShouldRun(["--help"]));
        Assert.True(CliApplication.ShouldRun(["missing-transcript.txt"]));
    }

    [Theory]
    [InlineData("metadata", "--unknown")]
    [InlineData("captions", "fix")]
    [InlineData("audio", "replace")]
    [InlineData("transcribe", "--whisper-model")]
    [InlineData("metadata", "--title-count", "0")]
    [InlineData("metadata", "--style", "99")]
    [InlineData("metadata", "--artifacts", "garbage")]
    [InlineData("models", "list", "--timeout-seconds", "0")]
    [InlineData("models", "list", "--timeout-seconds", "86401")]
    public async Task Argument_errors_are_JSON_and_never_prompt(params string[] args)
    {
        var result = await Run(args);
        Assert.Equal(2, result.ExitCode);
        Assert.False(result.Json.GetProperty("success").GetBoolean());
        Assert.Equal("invalid_arguments", result.Json.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("invalid_arguments", result.Error);
    }

    [Fact]
    public async Task Lists_models_without_Copilot_or_ffmpeg()
    {
        var result = await Run(["models", "list", "--ffmpeg", "does-not-exist"]);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        Assert.Contains(result.Json.GetProperty("result").EnumerateArray(),
            model => model.GetProperty("id").GetString() == "Base");
    }

    [Fact]
    public async Task Batch_preview_and_unapproved_run_do_not_mutate_outputs_or_create_AI()
    {
        var input = Write("batch-input.srt", "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
        var outputDirectory = Path.Combine(_directory, "batch-output");
        var manifest = WriteBatchManifest("batch.json", [input], outputDirectory);
        var factoryCalled = false;
        var app = new CliApplication((_, _) =>
        {
            factoryCalled = true;
            throw new InvalidOperationException("Preview must not initialize an AI client.");
        });

        var preview = await Run(["batch", "preview", manifest, "--generate-metadata"], app);
        Assert.Equal(0, preview.ExitCode);
        Assert.False(preview.Json.GetProperty("result").GetProperty("executed").GetBoolean());
        var previewPlan = preview.Json.GetProperty("result").GetProperty("preview");
        Assert.Single(previewPlan.GetProperty("items").EnumerateArray());
        Assert.Equal(64, previewPlan.GetProperty("approvalToken").GetString()!.Length);
        Assert.True(previewPlan.GetProperty("ai").GetProperty("sendsTranscriptToAi").GetBoolean());
        Assert.Contains(previewPlan.GetProperty("plannedStages").EnumerateArray(),
            stage => stage.GetString()!.Contains("AI title generation", StringComparison.Ordinal));
        var settings = previewPlan.GetProperty("settings");
        Assert.False(settings.GetProperty("burnCaptions").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(settings.GetProperty("whisperModel").GetString()));
        Assert.Equal(".srt", settings.GetProperty("transcriptFormat").GetString());
        Assert.NotEqual(JsonValueKind.Null, settings.GetProperty("captionStyle").ValueKind);
        Assert.Equal("None; preview only reads inputs and existing manifests.",
            previewPlan.GetProperty("ai").GetProperty("previewNetworkActivity").GetString());
        Assert.False(Directory.Exists(outputDirectory));
        Assert.False(factoryCalled);

        var notApproved = await Run(["batch", "run", manifest, "--generate-metadata"], app);
        Assert.Equal(0, notApproved.ExitCode);
        Assert.False(notApproved.Json.GetProperty("result").GetProperty("executed").GetBoolean());
        Assert.False(Directory.Exists(outputDirectory));
        Assert.False(factoryCalled);
    }

    [Fact]
    public async Task Batch_preview_discovers_supported_files_recursively_from_input_directory()
    {
        var inputDirectory = Path.Combine(_directory, "batch-inputs");
        var nestedDirectory = Path.Combine(inputDirectory, "nested");
        Directory.CreateDirectory(nestedDirectory);
        var firstInput = Write(Path.Combine("batch-inputs", "episode.mp4"), "Fake malformed media.");
        var secondInput = Write(Path.Combine("batch-inputs", "nested", "episode.srt"),
            "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
        Write(Path.Combine("batch-inputs", "notes.json"), "{}");
        var outputDirectory = Path.Combine(inputDirectory, "batch-output");
        var manifest = Write("folder-batch.json", JsonSerializer.Serialize(new
        {
            inputDirectory,
            outputDirectory
        }));

        var result = await Run(["batch", "preview", manifest]);

        Assert.Equal(0, result.ExitCode);
        var preview = result.Json.GetProperty("result").GetProperty("preview");
        var inputs = preview.GetProperty("items")
            .EnumerateArray().Select(item => item.GetProperty("inputPath").GetString()).ToArray();
        Assert.Equal(new[] { firstInput, secondInput }.Order(StringComparer.Ordinal), inputs);
        Assert.False(Directory.Exists(outputDirectory));

        Write(Path.Combine("batch-inputs", "nested", "new-episode.srt"),
            "1\n00:00:00,000 --> 00:00:02,000\nNew episode\n");
        var changed = await Run(["batch", "run", manifest, "--execute",
            "--approval-token", preview.GetProperty("approvalToken").GetString()!]);
        Assert.Equal(2, changed.ExitCode);
        Assert.Equal("preview_changed", changed.Json.GetProperty("error").GetProperty("code").GetString());
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    public async Task Batch_preview_keeps_case_distinct_paths_on_linux()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var upper = Write("A.srt", "1\n00:00:00,000 --> 00:00:02,000\nUppercase path.\n");
        var lower = Write("a.srt", "1\n00:00:00,000 --> 00:00:02,000\nLowercase path.\n");
        var manifest = WriteBatchManifest("case-batch.json", [upper, lower], Path.Combine(_directory, "case-output"));

        var result = await Run(["batch", "preview", manifest]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, result.Json.GetProperty("result").GetProperty("preview").GetProperty("items").GetArrayLength());
    }

    [SymbolicLinkFact]
    public async Task Batch_discovery_excludes_physical_outputs_under_a_linked_input_root()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "episodes"));
        var link = Directory.CreateSymbolicLink(Path.Combine(_directory, "alias"), folder.FullName);
        Write(Path.Combine("episodes", "original.srt"), "input");
        Write(Path.Combine("episodes", "nested", "output", "transcript.srt"), "previous output");
        var manifest = Write("folder-batch.json", JsonSerializer.Serialize(new
        {
            inputDirectory = link.FullName,
            outputDirectory = Path.Combine(folder.FullName, "nested", "output")
        }));

        var result = await Run(["batch", "preview", manifest]);
        Assert.Equal(0, result.ExitCode);
        var item = Assert.Single(result.Json.GetProperty("result").GetProperty("preview").GetProperty("items").EnumerateArray());
        Assert.Equal(Path.Combine(link.FullName, "original.srt"), item.GetProperty("inputPath").GetString());

        Write("folder-batch.json", JsonSerializer.Serialize(new { inputDirectory = link.FullName, outputDirectory = folder.FullName }));
        Assert.Equal(2, (await Run(["batch", "preview", manifest])).ExitCode);
    }

    [Fact]
    public async Task Batch_run_requires_execute_and_resumes_or_retries_with_status()
    {
        var input = Write("batch-input.srt", "1\n00:00:00,000 --> 00:00:02,000\nHello batch captions\n");
        var outputDirectory = Path.Combine(_directory, "batch-output");
        var manifest = WriteBatchManifest("batch.json", [input], outputDirectory);

        var firstPreview = await Run(["batch", "preview", manifest]);
        var firstApproval = firstPreview.Json.GetProperty("result").GetProperty("preview")
            .GetProperty("approvalToken").GetString()!;
        var firstRun = await Run(["batch", "run", manifest, "--execute", "--approval-token", firstApproval]);
        Assert.Equal(0, firstRun.ExitCode);
        var firstItem = Assert.Single(firstRun.Json.GetProperty("result").GetProperty("run")
            .GetProperty("items").EnumerateArray());
        Assert.Equal("Succeeded", firstItem.GetProperty("status").GetString());
        Assert.True(File.Exists(Path.Combine(firstItem.GetProperty("outputDirectory").GetString()!,
            "batch-manifest.json")));

        var retryPreview = await Run(["batch", "preview", manifest, "--retry-failed-only"]);
        var retryApproval = retryPreview.Json.GetProperty("result").GetProperty("preview")
            .GetProperty("approvalToken").GetString()!;
        var retry = await Run(["batch", "run", manifest, "--execute", "--retry-failed-only",
            "--approval-token", retryApproval]);
        Assert.Equal(0, retry.ExitCode);
        var retriedItem = Assert.Single(retry.Json.GetProperty("result").GetProperty("run")
            .GetProperty("items").EnumerateArray());
        Assert.Equal("Skipped", retriedItem.GetProperty("status").GetString());

        var export = Path.Combine(firstItem.GetProperty("outputDirectory").GetString()!, "export");
        Directory.Delete(export, recursive: true);
        var missing = await Run(["batch", "run", manifest, "--execute", "--retry-failed-only",
            "--approval-token", retryApproval]);
        Assert.Equal(1, missing.ExitCode);
        Assert.Equal("batch_incomplete", missing.Json.GetProperty("error").GetProperty("code").GetString());
        Assert.False(Directory.Exists(export));

        var overwrite = await Run(["batch", "run", manifest, "--execute", "--overwrite"]);
        Assert.Equal(2, overwrite.ExitCode);
        Assert.Equal("invalid_arguments", overwrite.Json.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Batch_returns_nonzero_when_any_item_remains_failed()
    {
        var input = Write("batch-input.srt", "1\n00:00:00,000 --> 00:00:02,000\nHello batch captions\n");
        var missing = Path.Combine(_directory, "missing.srt");
        var manifest = WriteBatchManifest("batch.json", [missing, input], Path.Combine(_directory, "batch-output"));

        var preview = await Run(["batch", "preview", manifest]);
        var approvalToken = preview.Json.GetProperty("result").GetProperty("preview")
            .GetProperty("approvalToken").GetString()!;
        var result = await Run(["batch", "run", manifest, "--execute", "--approval-token", approvalToken]);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("batch_incomplete", result.Json.GetProperty("error").GetProperty("code").GetString());
        var items = result.Json.GetProperty("result").GetProperty("run").GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal("Failed", items[0].GetProperty("status").GetString());
        Assert.Equal("Succeeded", items[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Batch_retry_failed_only_reports_skipped_items_with_errors_as_incomplete()
    {
        var input = Write("never-failed.srt", "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
        var manifest = WriteBatchManifest("retry-only.json", [input], Path.Combine(_directory, "retry-only-output"));
        var preview = await Run(["batch", "preview", manifest, "--retry-failed-only"]);
        var approvalToken = preview.Json.GetProperty("result").GetProperty("preview")
            .GetProperty("approvalToken").GetString()!;

        var result = await Run(["batch", "run", manifest, "--execute", "--retry-failed-only",
            "--approval-token", approvalToken]);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("batch_incomplete", result.Json.GetProperty("error").GetProperty("code").GetString());
        var item = Assert.Single(result.Json.GetProperty("result").GetProperty("run")
            .GetProperty("items").EnumerateArray());
        Assert.Equal("Skipped", item.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, item.GetProperty("error").ValueKind);
    }

    [Fact]
    public async Task Batch_model_fallback_keeps_approved_settings_and_excludes_previous_episode_context()
    {
        Write("settings.json", """{"Model":"requested","EpisodeContext":"previous guest"}""");
        var first = Write("first.srt", "1\n00:00:00,000 --> 00:00:02,000\nFirst\n");
        var second = Write("second.srt", "1\n00:00:00,000 --> 00:00:02,000\nSecond\n");
        var manifest = WriteBatchManifest("batch.json", [first, second], Path.Combine(_directory, "output"));
        var calls = 0;
        var app = new CliApplication((settings, _) => new FakeGenerator
        {
            Model = "fallback",
            Permission = () =>
            {
                Assert.Null(settings.EpisodeContext);
                settings.Model = "fallback";
                calls++;
                return Task.FromResult(true);
            }
        });

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var preview = await Run(["batch", "preview", manifest, "--generate-metadata"]);
            var token = preview.Json.GetProperty("result").GetProperty("preview").GetProperty("approvalToken").GetString()!;
            var run = await Run(["batch", "run", manifest, "--generate-metadata", "--execute",
                "--approval-token", token, "--approve-metadata", first, second], app);
            Assert.True(run.ExitCode == 0, run.Json.ToString());
            foreach (var item in run.Json.GetProperty("result").GetProperty("run").GetProperty("items").EnumerateArray())
            {
                var export = Path.Combine(item.GetProperty("outputDirectory").GetString()!, "export", "transcript_manifest.json");
                var json = await File.ReadAllTextAsync(export);
                Assert.DoesNotContain("previous guest", json);
                using var document = JsonDocument.Parse(json);
                Assert.Equal("fallback", document.RootElement.GetProperty("model").GetString());
            }
            Assert.Equal(2, calls);
        }
    }

    [Theory]
    [InlineData("--approve-permission", true)]
    [InlineData("--deny-permission", false)]
    public async Task Pending_batch_permission_halts_queue_and_returns_permission_id(string option, bool expectedDecision)
    {
        var first = Write("first.srt", "1\n00:00:00,000 --> 00:00:02,000\nFirst episode\n");
        var second = Write("second.srt", "1\n00:00:00,000 --> 00:00:02,000\nSecond episode\n");
        var manifest = WriteBatchManifest("batch.json", [first, second], Path.Combine(_directory, "batch-output"));
        var permissionRequest = new PermissionRequestRead
        {
            Path = "/requested/file",
            Intention = "Read input"
        };
        bool? permissionDecision = null;
        var calls = 0;
        var app = new CliApplication((_, permissions) => new FakeGenerator
        {
            Permission = async () =>
            {
                calls++;
                var decision = await permissions(permissionRequest,
                    new PermissionInvocation { SessionId = "batch-session" });
                permissionDecision = decision;
                return decision;
            }
        });
        using var expectedCancellation = new CancellationTokenSource();
        var expectedGate = new CliPermissionGate([], expectedCancellation);
        await Assert.ThrowsAsync<CliPermissionRequiredException>(() => expectedGate.DecideAsync(
            permissionRequest, new PermissionInvocation { SessionId = "expected-session" }));

        var firstPreview = await Run(["batch", "preview", manifest, "--generate-metadata"]);
        var firstToken = firstPreview.Json.GetProperty("result").GetProperty("preview")
            .GetProperty("approvalToken").GetString()!;
        var result = await Run(["batch", "run", manifest, "--execute", "--generate-metadata",
            "--approval-token", firstToken,
            "--approve-metadata", first, "--approve-metadata", second], app);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("permission_required", result.Json.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(expectedGate.Pending!.Request.Id,
            result.Json.GetProperty("error").GetProperty("details").GetProperty("id").GetString());
        var permissionId = result.Json.GetProperty("error").GetProperty("details").GetProperty("id").GetString()!;
        Assert.Equal(64, permissionId.Length);
        Assert.Single(result.Json.GetProperty("result").GetProperty("run").GetProperty("items").EnumerateArray());

        var retryPreview = await Run(["batch", "preview", manifest, "--generate-metadata", "--retry-pending-metadata"]);
        var preview = retryPreview.Json.GetProperty("result").GetProperty("preview");
        Assert.Equal(permissionId, preview.GetProperty("items")[0].GetProperty("pendingPermissionId").GetString());
        var retryToken = preview.GetProperty("approvalToken").GetString()!;
        var mismatched = await Run(["batch", "run", manifest, "--execute", "--generate-metadata",
            "--approve-metadata", first, second, option, "unrelated-permission",
            "--retry-pending-metadata", "--approval-token", retryToken], app);
        Assert.Equal(2, mismatched.ExitCode);
        Assert.Equal(1, calls);

        var retried = await Run(["batch", "run", manifest, "--execute", "--generate-metadata",
            "--approve-metadata", first, "--approve-metadata", second, option, permissionId,
            "--retry-pending-metadata", "--approval-token", retryToken], app);
        Assert.Equal(3, retried.ExitCode);
        Assert.Equal("permission_required", retried.Json.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(permissionId, retried.Json.GetProperty("error").GetProperty("details").GetProperty("id").GetString());
        Assert.Equal(expectedDecision, permissionDecision);
        var partial = retried.Json.GetProperty("result").GetProperty("run").GetProperty("items");
        Assert.Equal(2, partial.GetArrayLength());
        Assert.Equal("Succeeded", partial[0].GetProperty("status").GetString());
        Assert.True(File.Exists(Path.Combine(partial[0].GetProperty("outputDirectory").GetString()!, "metadata.json")));
        Assert.Equal(second, partial[1].GetProperty("inputPath").GetString());

        var finalPreview = await Run(["batch", "preview", manifest, "--generate-metadata", "--retry-pending-metadata"]);
        var finalToken = finalPreview.Json.GetProperty("result").GetProperty("preview")
            .GetProperty("approvalToken").GetString()!;
        var finalRetry = await Run(["batch", "run", manifest, "--execute", "--generate-metadata",
            "--approve-metadata", first, "--approve-metadata", second, "--approve-permission", permissionId,
            "--retry-pending-metadata", "--approval-token", finalToken], app);
        Assert.True(finalRetry.ExitCode == 0, finalRetry.Json.ToString());
        var finalItems = finalRetry.Json.GetProperty("result").GetProperty("run")
            .GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, finalItems.Length);
        Assert.All(finalItems, item => Assert.Equal("Succeeded", item.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Batch_retries_can_restate_prior_decisions_for_multiple_permissions_on_one_episode()
    {
        var input = Write("two-requests.srt", "1\n00:00:00,000 --> 00:00:02,000\nEpisode\n");
        var manifest = WriteBatchManifest("batch.json", [input], Path.Combine(_directory, "output"));
        var decisions = new List<bool>();
        var app = new CliApplication((_, permissions) => new FakeGenerator
        {
            Permission = async () =>
            {
                var invocation = new PermissionInvocation { SessionId = "batch" };
                foreach (var path in new[] { "/first", "/second" })
                    decisions.Add(await permissions(new PermissionRequestRead { Path = path, Intention = "Read" }, invocation));
                return true;
            }
        });

        async Task<(int ExitCode, JsonElement Json, string Error)> Attempt(params string[] options)
        {
            var flags = options.Length == 0 ? Array.Empty<string>() : new[] { "--retry-pending-metadata" };
            var preview = await Run(["batch", "preview", manifest, "--generate-metadata", .. flags]);
            var token = preview.Json.GetProperty("result").GetProperty("preview").GetProperty("approvalToken").GetString()!;
            return await Run(["batch", "run", manifest, "--generate-metadata", "--approve-metadata", input,
                "--execute", "--approval-token", token, .. flags, .. options], app);
        }

        var first = await Attempt();
        Assert.Equal(3, first.ExitCode);
        var a = first.Json.GetProperty("error").GetProperty("details").GetProperty("id").GetString()!;
        var second = await Attempt("--approve-permission", a);
        Assert.Equal(3, second.ExitCode);
        var b = second.Json.GetProperty("error").GetProperty("details").GetProperty("id").GetString()!;
        Assert.NotEqual(a, b);
        var result = await Attempt("--approve-permission", a, "--deny-permission", b);
        Assert.True(result.ExitCode == 0, result.Json.ToString());
        Assert.Equal([true, true, false], decisions);
    }

    [Fact]
    public async Task Interrupted_batch_ai_requires_a_reviewed_retry_but_no_unrelated_permission()
    {
        var input = Write("interrupted.srt", "1\n00:00:00,000 --> 00:00:02,000\nEpisode\n");
        var manifest = WriteBatchManifest("batch.json", [input], Path.Combine(_directory, "output"));
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var app = new CliApplication((_, _) => new FakeGenerator
        {
            Permission = () =>
            {
                if (++calls == 1)
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
                if (calls == 2)
                    throw new TaskCanceledException();
                return Task.FromResult(true);
            }
        });

        string[] run = ["batch", "run", manifest, "--execute", "--generate-metadata", "--approve-metadata", input];
        string[] preview = ["batch", "preview", manifest, "--generate-metadata"];
        var first = await Run(preview);
        var token = first.Json.GetProperty("result").GetProperty("preview").GetProperty("approvalToken").GetString()!;
        var interrupted = await Run([.. run, "--approval-token", token], app, cts.Token);
        Assert.Equal(130, interrupted.ExitCode);

        var resume = await Run(preview);
        var resumeToken = resume.Json.GetProperty("result").GetProperty("preview").GetProperty("approvalToken").GetString()!;
        var blocked = await Run([.. run, "--approval-token", resumeToken], app);
        Assert.Equal(1, blocked.ExitCode);
        var retry = await Run([.. preview, "--retry-pending-metadata"]);
        var plan = retry.Json.GetProperty("result").GetProperty("preview");
        Assert.Equal("running", plan.GetProperty("items")[0].GetProperty("metadataStatus").GetString());
        var retryToken = plan.GetProperty("approvalToken").GetString()!;
        var stale = await Run([.. run, "--retry-pending-metadata", "--approval-token", resumeToken], app);
        Assert.Equal(2, stale.ExitCode);
        Assert.Equal(1, calls);

        var interruptedAgain = await Run([.. run, "--retry-pending-metadata", "--approval-token", retryToken], app);
        Assert.Equal(1, interruptedAgain.ExitCode);
        var replay = await Run([.. run, "--retry-pending-metadata", "--approval-token", retryToken], app);
        Assert.Equal(2, replay.ExitCode);
        Assert.Equal(2, calls);
        var renewed = await Run([.. preview, "--retry-pending-metadata"]);
        var newToken = renewed.Json.GetProperty("result").GetProperty("preview").GetProperty("approvalToken").GetString()!;
        var result = await Run([.. run, "--retry-pending-metadata", "--approval-token", newToken], app);
        Assert.True(result.ExitCode == 0, result.Json.ToString());
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Invalid_item_manifest_does_not_abort_preview_or_other_episodes()
    {
        var first = Write("first.srt", "1\n00:00:00,000 --> 00:00:02,000\nFirst\n");
        var second = Write("second.srt", "1\n00:00:00,000 --> 00:00:02,000\nSecond\n");
        var manifest = WriteBatchManifest("batch.json", [first, second], Path.Combine(_directory, "output"));
        var preview = await Run(["batch", "preview", manifest]);
        var path = preview.Json.GetProperty("result").GetProperty("preview").GetProperty("items")[0]
            .GetProperty("manifestPath").GetString()!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "[]");

        var review = await Run(["batch", "preview", manifest]);
        var plan = review.Json.GetProperty("result").GetProperty("preview");
        Assert.Equal("invalid_manifest", plan.GetProperty("items")[0].GetProperty("existingStatus").GetString());
        var result = await Run(["batch", "run", manifest, "--execute",
            "--approval-token", plan.GetProperty("approvalToken").GetString()!]);
        Assert.Equal(1, result.ExitCode);
        var items = result.Json.GetProperty("result").GetProperty("run").GetProperty("items");
        Assert.Equal("Failed", items[0].GetProperty("status").GetString());
        Assert.Equal("Succeeded", items[1].GetProperty("status").GetString());
        Assert.Equal("[]", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Converts_timed_transcript_to_SRT_without_AI()
    {
        var input = Write("transcript.txt", "00:00:00 - 00:00:02 Hello captions");
        var output = Path.Combine(_directory, "converted.srt");
        var result = await Run(["srt", "convert", input, "--output", output]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.Json.GetProperty("result").GetProperty("output").GetString());
        Assert.Contains("00:00:00,000 --> 00:00:02,000", File.ReadAllText(output));
        Assert.Empty(Directory.GetFiles(_directory, "*.partial.srt"));
    }

    [Fact]
    public async Task Converting_crosstalk_keeps_timing_and_reports_only_the_reorder()
    {
        var input = Write("crosstalk.txt",
            "00:10.00\nJames\nFirst turn.\n\n00:12.00\nFrank\nSecond turn.\n\n" +
            "00:11.50\nJames\nLike this\n\n00:13.00\nFrank\nLast turn.\n");
        var output = Path.Combine(_directory, "crosstalk.srt");

        var result = await Run(["srt", "convert", input, "--output", output]);

        Assert.Equal(0, result.ExitCode);
        var warnings = result.Json.GetProperty("result").GetProperty("warnings");
        Assert.Equal("Warning: Segments were not in chronological order and have been sorted.",
            Assert.Single(warnings.EnumerateArray()).GetString());
        var srt = File.ReadAllText(output);
        Assert.Contains("00:00:11,500 --> 00:00:12,000" + Environment.NewLine + "James: Like this", srt);
        Assert.Contains("00:00:13,000 --> 00:00:18,000" + Environment.NewLine + "Frank: Last turn.", srt);
    }

    [Fact]
    public async Task Untimed_input_is_rejected_before_AI_or_SRT_writes()
    {
        var input = Write("transcript.txt", "Some untimed episode content.");
        var output = Path.Combine(_directory, "output.srt");
        var conversion = await Run(["srt", "convert", input, "--output", output]);
        Assert.Equal(2, conversion.ExitCode);
        Assert.False(File.Exists(output));
        var factoryCalled = false;
        var app = new CliApplication((_, _) =>
        {
            factoryCalled = true;
            throw new InvalidOperationException("Must not create an AI client.");
        });
        var chapters = await Run(["metadata", input, "--artifacts", "Chapters"], app);
        Assert.Equal(2, chapters.ExitCode);
        Assert.False(factoryCalled);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Existing_output_requires_explicit_overwrite(bool overwrite, int exitCode)
    {
        var input = Write("input.srt", "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
        var output = Write("output.srt", "Existing export");
        string[] args = ["srt", "convert", input, "--output", output];
        var result = await Run(overwrite ? [.. args, "--overwrite"] : args);
        Assert.Equal(exitCode, result.ExitCode);
        if (!overwrite)
            Assert.Equal("Existing export", File.ReadAllText(output));
        else
            Assert.Contains("Hello", File.ReadAllText(output));
    }

    [Fact]
    public async Task Overwrite_never_allows_destroying_an_input()
    {
        const string content = "1\n00:00:00,000 --> 00:00:02,000\nHello\n";
        var input = Write("source.srt", content);
        var result = await Run(["srt", "convert", input, "--output", input, "--overwrite"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(content, File.ReadAllText(input));
    }

    [SymbolicLinkFact]
    public async Task Output_links_cannot_overwrite_a_source()
    {
        var input = Write("source.srt", "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
        var link = Path.Combine(_directory, "link.srt");
        File.CreateSymbolicLink(link, input);
        var result = await Run(["srt", "convert", input, "--output", link, "--overwrite"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Hello", File.ReadAllText(input));
    }

    [Fact]
    public async Task Reports_caption_findings_with_a_nonzero_exit_code()
    {
        var input = Write("fast.srt", "1\n00:00:01,000 --> 00:00:01,300\nHello captions\n");
        var result = await Run(["captions", "check", input]);
        Assert.Equal(4, result.ExitCode);
        Assert.Equal("quality_issues", result.Json.GetProperty("error").GetProperty("code").GetString());
        Assert.True(result.Json.GetProperty("result").GetProperty("report").GetProperty("hasIssues").GetBoolean());
    }

    [Fact]
    public async Task Fixes_SRT_into_a_separate_file()
    {
        const string content = "1\n00:00:00,000 --> 00:00:02,000\nHello   captions\n";
        var input = Write("original.srt", content);
        var output = Path.Combine(_directory, "fixed.srt");
        var result = await Run(["captions", "fix", input, "--output", output]);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Hello captions", File.ReadAllText(output));
        Assert.Equal(content, File.ReadAllText(input));
    }

    [Fact]
    public async Task Saved_fixes_with_remaining_findings_are_not_reported_as_clean()
    {
        var input = Write("unfixable.srt",
            "1\n00:00:01,000 --> 00:00:01,300\nHello\n\n2\n00:00:01,500 --> 00:00:03,000\nLater\n");
        var output = Path.Combine(_directory, "fixed.srt");
        var result = await Run(["captions", "fix", input, "--output", output]);
        Assert.Equal(4, result.ExitCode);
        Assert.True(File.Exists(output));
        Assert.Equal(output, result.Json.GetProperty("result").GetProperty("output").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a subtitle file")]
    public async Task Empty_or_malformed_captions_are_errors(string content)
    {
        var input = Write("invalid.srt", content);
        var result = await Run(["captions", "check", input]);
        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public async Task Invalid_settings_do_not_silently_fall_back()
    {
        Write("settings.json", "not JSON");
        var result = await Run(["models", "list"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("invalid_settings", result.Json.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Missing_Whisper_models_fail_without_implicit_downloads()
    {
        var input = Write("input.wav", "placeholder");
        var result = await Run(["transcribe", input, "--output", Path.Combine(_directory, "out.srt"),
            "--whisper-model-path", Path.Combine(_directory, "missing.bin")]);
        Assert.Equal(2, result.ExitCode);
        Assert.False(File.Exists(Path.Combine(_directory, "out.srt")));
    }

    [Fact]
    public async Task Metadata_selects_only_requested_outputs_and_does_not_save_settings()
    {
        var input = Write("episode.txt", "An episode about recording setup.");
        var destination = Path.Combine(_directory, "metadata.json");
        var generator = new FakeGenerator();
        AppSettings? observed = null;
        var app = new CliApplication((settings, _) => { observed = settings; return generator; });
        var originalSettings = File.ReadAllText(Path.Combine(_directory, "settings.json"));
        var result = await Run(["metadata", input, "--artifacts", "Descriptions", "--lengths", "Short",
            "--title", "Recording setup", "--context", "A guest engineer", "--output", destination], app);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, generator.TitleCalls);
        Assert.Equal(0, generator.ChapterCalls);
        Assert.Equal(new[] { DescriptionLength.Short }, generator.DescriptionCalls);
        Assert.Equal("Recording setup", generator.SelectedTitle);
        Assert.Equal("A guest engineer", observed!.EpisodeContext);
        Assert.True(generator.Disposed);
        Assert.Equal(originalSettings, File.ReadAllText(Path.Combine(_directory, "settings.json")));
        using var saved = JsonDocument.Parse(File.ReadAllText(destination));
        Assert.Equal("Short description", saved.RootElement.GetProperty("metadata").GetProperty("descriptions").GetProperty("Short").GetString());
        Assert.Single(result.Json.GetProperty("result").GetProperty("savedFiles").EnumerateArray());
    }

    [Fact]
    public async Task Failed_AI_generation_does_not_replace_an_existing_export()
    {
        var input = Write("episode.txt", "An episode about recording setup.");
        var destination = Write("metadata.json", "Existing export");
        var generator = new FakeGenerator { Fail = true };
        var result = await Run(["metadata", input, "--output", destination, "--overwrite"],
            new CliApplication((_, _) => generator));
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("Existing export", File.ReadAllText(destination));
        Assert.True(generator.Disposed);
    }

    [Fact]
    public async Task Validates_AI_title_word_limits_before_saving()
    {
        var input = Write("episode.txt", "Some episode.");
        var generator = new FakeGenerator();
        var result = await Run(["metadata", input, "--artifacts", "Titles", "--title-max-words", "1"],
            new CliApplication((_, _) => generator));
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task Checks_timed_chapters_without_generating_other_metadata()
    {
        var input = Write("episode.srt",
            "1\n00:00:00,000 --> 00:02:15,000\nOpening\n\n" +
            "2\n00:02:15,999 --> 00:10:40,000\nRecording\n\n" +
            "3\n01:10:40,500 --> 01:18:00,000\nEditing\n");
        var generator = new FakeGenerator { ChapterResponse = "0:00 Opening\r\n  00:02:15 Recording\r\n1:10:40 Editing" };
        var result = await Run(["metadata", input, "--artifacts", "Chapters"],
            new CliApplication((_, _) => generator));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, generator.TitleCalls);
        Assert.Empty(generator.DescriptionCalls);
        Assert.Equal(1, generator.ChapterCalls);
        Assert.Equal("[00:00] Opening\n[02:15] Recording\n[01:10:40] Editing", generator.ChapterPromptTranscript);
        var metadata = result.Json.GetProperty("result").GetProperty("metadata");
        Assert.False(metadata.TryGetProperty("chapterReview", out _));
        Assert.Equal(new[] { "00:00", "02:15", "01:10:40" }, metadata.GetProperty("chapters").EnumerateArray()
            .Select(chapter => chapter.GetProperty("timestamp").GetString()));
    }

    [Fact]
    public async Task Keeps_titles_descriptions_and_rejected_markers_in_a_review_only_export()
    {
        var input = Write("episode.srt",
            "1\n00:00:00,000 --> 00:01:05,123\nOpening\n\n" +
            "2\n00:02:15,999 --> 00:10:40,000\nRecording\n\n" +
            "3\n00:10:40,000 --> 00:18:00,000\nEditing\n");
        var destination = Path.Combine(_directory, "review.json");
        var generator = new FakeGenerator
        {
            ChapterResponse = "00:00 Opening\n01:05 Cue end only\n02:16 Rounded up\n10:40 Editing"
        };
        var result = await Run(["metadata", input, "--artifacts", "Titles", "Descriptions", "Chapters",
                "--lengths", "Short", "--output", destination], new CliApplication((_, _) => generator));

        Assert.Equal(4, result.ExitCode);
        Assert.False(result.Json.GetProperty("success").GetBoolean());
        var error = result.Json.GetProperty("error");
        Assert.Equal("chapter_validation_failed", error.GetProperty("code").GetString());
        Assert.Contains("not ready to publish", result.Error);
        var response = result.Json.GetProperty("result");
        Assert.Equal(destination, Assert.Single(response.GetProperty("savedFiles").EnumerateArray()).GetString());
        var metadata = response.GetProperty("metadata");
        Assert.Equal(5, metadata.GetProperty("titles").GetArrayLength());
        Assert.Equal("Short description", metadata.GetProperty("descriptions").GetProperty("Short").GetString());
        Assert.Empty(metadata.GetProperty("chapters").EnumerateArray());
        var review = metadata.GetProperty("chapterReview");
        Assert.Equal(4, review.GetProperty("draftChapters").GetArrayLength());
        var findings = review.GetProperty("findings");
        Assert.Equal<(string?, int, string?)>([("unsupported_timestamp", 2, "01:05"), ("unsupported_timestamp", 3, "02:16")],
            findings.EnumerateArray().Select(finding => (finding.GetProperty("code").GetString(),
                finding.GetProperty("chapterNumber").GetInt32(), finding.GetProperty("timestamp").GetString())));
        Assert.Equal(findings.GetRawText(), error.GetProperty("details").GetRawText());
        using var saved = JsonDocument.Parse(File.ReadAllText(destination));
        Assert.Equal(metadata.GetRawText(), saved.RootElement.GetProperty("metadata").GetRawText());
    }

    [Fact]
    public async Task Retains_malformed_draft_markers_and_does_not_invent_an_opening()
    {
        var input = Write("episode.srt",
            "1\n00:00:12,000 --> 00:00:18,000\nOpening\n\n" +
            "2\n00:00:30,000 --> 00:00:55,000\nRecording\n\n" +
            "3\n00:01:00,000 --> 00:01:30,000\nEditing\n");
        var generator = new FakeGenerator { ChapterResponse = "00:12 Opening\n00:22.500 Fractional\n00:30\n01:00 Editing" };
        var result = await Run(["metadata", input, "--artifacts", "Chapters"],
            new CliApplication((_, _) => generator));

        Assert.Equal(4, result.ExitCode);
        var metadata = result.Json.GetProperty("result").GetProperty("metadata");
        Assert.Empty(metadata.GetProperty("chapters").EnumerateArray());
        var review = metadata.GetProperty("chapterReview");
        Assert.Equal(new[] { "00:12", "00:22.500", "00:30", "01:00" }, review.GetProperty("draftChapters").EnumerateArray()
            .Select(chapter => chapter.GetProperty("timestamp").GetString()));
        Assert.Equal(new[] { "missing_zero_start", "invalid_timestamp", "invalid_title" },
            review.GetProperty("findings").EnumerateArray().Select(finding => finding.GetProperty("code").GetString()));
    }

    [Theory]
    [InlineData("-00:30")]
    [InlineData("+00:30")]
    [InlineData("\u221200:30")]
    [InlineData("--00:30")]
    public async Task Signed_marker_cannot_disappear_from_otherwise_valid_chapters(string timestamp)
    {
        var input = Write("episode.srt",
            "1\n00:00:00,000 --> 00:02:15,000\nOpening\n\n" +
            "2\n00:02:15,000 --> 00:10:40,000\nRecording\n\n" +
            "3\n00:10:40,000 --> 00:18:00,000\nEditing\n");
        var generator = new FakeGenerator { ChapterResponse = $"00:00 Opening\n{timestamp} Invalid\n02:15 Recording\n10:40 Editing" };
        var result = await Run(["metadata", input, "--artifacts", "Chapters"],
            new CliApplication((_, _) => generator));

        Assert.Equal(4, result.ExitCode);
        var metadata = result.Json.GetProperty("result").GetProperty("metadata");
        Assert.Empty(metadata.GetProperty("chapters").EnumerateArray());
        var review = metadata.GetProperty("chapterReview");
        Assert.Equal(timestamp, review.GetProperty("draftChapters")[1].GetProperty("timestamp").GetString());
        var finding = Assert.Single(review.GetProperty("findings").EnumerateArray());
        Assert.Equal("invalid_timestamp", finding.GetProperty("code").GetString());
        Assert.Equal(timestamp, finding.GetProperty("timestamp").GetString());
    }

    [Theory]
    [InlineData("17:55", 1080)]
    [InlineData("18:01", 1080)]
    [InlineData("02:15", 1080)]
    [InlineData("00:09", 1080)]
    [InlineData("10:99", 1080)]
    [InlineData("60:00", 4000)]
    public void Rejects_invalid_chapter_times(string lastTime, double duration)
    {
        Chapter[] chapters = [
            new() { Timestamp = "00:00", Title = "Opening" },
            new() { Timestamp = "02:15", Title = "Recording" },
            new() { Timestamp = lastTime, Title = "Editing" }];
        Assert.Throws<ArgumentException>(() => CliApplication.ValidateChapters(chapters, duration, 8));
    }

    [Fact]
    public async Task Cancellation_returns_JSON_without_writing()
    {
        var input = Write("input.srt", "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await new CliApplication().RunAsync(
            ["srt", "convert", input, "--output", Path.Combine(_directory, "output.srt")],
            output, error, cancellation.Token);
        Assert.Equal(130, exitCode);
        using var response = JsonDocument.Parse(output.ToString());
        Assert.Equal("cancelled", response.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.False(File.Exists(Path.Combine(_directory, "output.srt")));
    }

    [Fact]
    public async Task Permission_requests_are_escalated_not_auto_approved_or_denied()
    {
        var input = Write("input.txt", "An episode.");
        var app = new CliApplication((_, permissions) => new FakeGenerator
        {
            Permission = () => permissions(new PermissionRequestRead { Path = "/requested/file", Intention = "Read input" },
                new PermissionInvocation { SessionId = "session-one" })
        });
        var result = await Run(["metadata", input, "--artifacts", "Titles"], app);
        Assert.Equal(3, result.ExitCode);
        var request = result.Json.GetProperty("error").GetProperty("details");
        Assert.Equal(64, request.GetProperty("id").GetString()!.Length);
        Assert.Contains("/requested/file", request.GetProperty("description").GetString());
    }

    [Theory]
    [InlineData("accept", true)]
    [InlineData("decline", false)]
    [InlineData("cancel", null)]
    [InlineData(null, null)]
    public async Task Mcp_forwards_the_clients_permission_decision_without_accepting_tool_arguments(string? action, bool? expected)
    {
        var input = Write("input.txt", "An episode.");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = lifetime.Token;
        var toServer = new Pipe();
        var toClient = new Pipe();

        bool? decision = null;
        var app = new CliApplication((_, permissions) => new FakeGenerator
        {
            Permission = async () => (decision = await permissions(
                new PermissionRequestRead { Path = "/requested/file", Intention = "Read input" },
                new PermissionInvocation { SessionId = "session-one" })).Value
        });
        await using var server = new OutroKitMcpServer(app).Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "outrokit"));
        var running = server.RunAsync(token);
        string? message = null;
        var options = new McpClientOptions();
        if (action is not null)
        {
            options.Capabilities = new() { Elicitation = new() { Form = new() } };
            options.Handlers = new()
            {
                ElicitationHandler = (request, _) =>
                {
                    message = request?.Message;
                    return ValueTask.FromResult(new ElicitResult { Action = action, Content = new Dictionary<string, JsonElement>() });
                }
            };
        }

        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
            options, cancellationToken: token))
        {
            var response = await client.CallToolAsync("outrokit_metadata",
                new Dictionary<string, object?> { ["input"] = input, ["artifacts"] = new[] { "Titles" }, ["approvePermission"] = true },
                cancellationToken: token);
            Assert.Equal(expected, decision);
            if (action is not null)
                Assert.Contains("/requested/file", message);
            if (expected is null)
            {
                Assert.True(response.IsError);
                Assert.Equal("permission_required", response.StructuredContent!.Value.GetProperty("error").GetProperty("code").GetString());
            }
            else
            {
                Assert.NotEqual(true, response.IsError);
            }
        }
        await toServer.Writer.CompleteAsync();
        await running.WaitAsync(token);
    }

    [Fact]
    public async Task Exact_permission_approval_is_consumed_once_and_not_reused_for_another_action()
    {
        var request = new PermissionRequestRead { Path = "/requested/file", ToolCallId = "first", Intention = "Read input" };
        using var cancellation = new CancellationTokenSource();
        var gate = new CliPermissionGate([], cancellation);
        await Assert.ThrowsAsync<CliPermissionRequiredException>(
            () => gate.DecideAsync(request, new PermissionInvocation { SessionId = "one" }));
        var id = gate.Pending!.Request.Id;
        using var retryCancellation = new CancellationTokenSource();
        var retry = new CliPermissionGate([id], retryCancellation);
        Assert.True(await retry.DecideAsync(
            new PermissionRequestRead { Path = "/requested/file", ToolCallId = "second", Intention = "Read input" },
            new PermissionInvocation { SessionId = "two" }));
        await Assert.ThrowsAsync<CliPermissionRequiredException>(
            () => retry.DecideAsync(request, new PermissionInvocation { SessionId = "two" }));
        using var otherCancellation = new CancellationTokenSource();
        var other = new CliPermissionGate([id], otherCancellation);
        await Assert.ThrowsAsync<CliPermissionRequiredException>(() => other.DecideAsync(
            new PermissionRequestRead { Path = "/different/file", Intention = "Read input" }, new PermissionInvocation { SessionId = "three" }));
        using var denialCancellation = new CancellationTokenSource();
        var denied = new CliPermissionGate([], denialCancellation, [id]);
        Assert.False(await denied.DecideAsync(request, new PermissionInvocation { SessionId = "four" }));
        Assert.False(denialCancellation.IsCancellationRequested);
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string WriteBatchManifest(string name, string[] inputs, string outputDirectory) =>
        Write(name, JsonSerializer.Serialize(new { inputs, outputDirectory }));

    private async Task<(int ExitCode, JsonElement Json, string Error)> Run(string[] args, CliApplication? app = null,
        CancellationToken cancellationToken = default)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await (app ?? new CliApplication()).RunAsync(
            [.. args, "--settings", Path.Combine(_directory, "settings.json")], output, error, cancellationToken);
        using var response = JsonDocument.Parse(output.ToString());
        return (exitCode, response.RootElement.Clone(), error.ToString());
    }

    private sealed class FakeGenerator : IMetadataGenerator
    {
        public string? Model { get; init; }
        public int TitleCalls { get; private set; }
        public int ChapterCalls { get; private set; }
        public string? ChapterPromptTranscript { get; private set; }
        public List<DescriptionLength> DescriptionCalls { get; } = [];
        public string? SelectedTitle { get; private set; }
        public bool Disposed { get; private set; }
        public bool Fail { get; init; }
        public string ChapterResponse { get; init; } = "00:00 Opening\n02:15 Recording\n10:40 Editing";
        public Func<Task<bool>>? Permission { get; init; }

        public async Task<List<string>> GenerateTitlesAsync(Transcript transcript, TitleStyle? style = null,
            Action<string>? onChunk = null, CancellationToken cancellationToken = default)
        {
            TitleCalls++;
            if (Permission is not null)
                await Permission();
            if (Fail)
                throw new InvalidOperationException("Generation failed.");
            return Enumerable.Range(1, 5).Select(index => $"Recording setup {index}").ToList();
        }

        public Task<string> GenerateDescriptionAsync(Transcript transcript, DescriptionLength length,
            string? selectedTitle = null, Action<string>? onChunk = null, CancellationToken cancellationToken = default)
        {
            DescriptionCalls.Add(length);
            SelectedTitle = selectedTitle;
            return Task.FromResult($"{length} description");
        }

        public Task<List<Chapter>> GenerateChaptersAsync(Transcript transcript, Action<string>? onChunk = null,
            CancellationToken cancellationToken = default)
        {
            ChapterCalls++;
            ChapterPromptTranscript = transcript.GetTextWithTimestamps();
            return Task.FromResult(ChapterValidationService.ParseDraft(ChapterResponse));
        }

        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
