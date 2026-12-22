using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PodcastMetadataGenerator.Core.Models;
using PodcastMetadataGenerator.Core.Services;

namespace PodcastMetadataGenerator.Core.Batch;

public sealed record BatchRequest(
    IReadOnlyList<string> Inputs, string OutputDirectory, AppSettings Settings,
    bool BurnCaptions = false, bool GenerateMetadata = false, bool RetryFailedOnly = false,
    bool RetryPendingMetadata = false);

public sealed record BatchPreview(IReadOnlyList<BatchItemPreview> Items);
public sealed record BatchItemPreview(string InputPath, string OutputDirectory, string ManifestPath,
    BatchItemState? State = null)
{
    internal string InputFingerprint { get; init; } = "";
    internal string SettingsFingerprint { get; init; } = "";
}
public sealed record BatchItemState(string Status, string? MetadataStatus = null, string? PendingPermissionId = null,
    Guid? MetadataAttemptId = null, IReadOnlyList<string>? PriorPermissionIds = null)
{
    public bool Equals(BatchItemState? other) =>
        other is not null && Status == other.Status && MetadataStatus == other.MetadataStatus &&
        PendingPermissionId == other.PendingPermissionId && MetadataAttemptId == other.MetadataAttemptId &&
        (PriorPermissionIds ?? []).SequenceEqual(other.PriorPermissionIds ?? []);

    public override int GetHashCode() => HashCode.Combine(Status, MetadataStatus, PendingPermissionId, MetadataAttemptId);
}
public sealed record BatchRunResult(IReadOnlyList<BatchItemResult> Items, bool Cancelled);
public sealed record BatchItemResult(string InputPath, string OutputDirectory, BatchItemStatus Status, string? Error);
public enum BatchItemStatus { Succeeded, Failed, Skipped, Cancelled }
public sealed record BatchProgress(string InputPath, string Stage, string Status);

public interface IBatchStages
{
    Task<string> TranscribeAsync(string inputPath, AppSettings settings, CancellationToken cancellationToken);
    Task BurnCaptionsAsync(string inputPath, string captionsPath, string outputPath, AppSettings settings, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GenerateTitlesAsync(Transcript transcript, AppSettings settings, IMetadataGenerator generator, CancellationToken cancellationToken);
    Task ExportAsync(string outputDirectory, Transcript transcript, GenerationResult result, AppSettings settings, CancellationToken cancellationToken);
}

public sealed class BatchService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly IBatchStages _stages;
    private readonly IMetadataGenerator? _metadataGenerator;
    private readonly Func<string, CancellationToken, Task<bool>>? _approveMetadata;
    private readonly Func<string?>? _pendingPermissionId;
    private readonly IProgress<BatchProgress>? _progress;

    public BatchService(IBatchStages? stages = null, IMetadataGenerator? metadataGenerator = null,
        Func<string, CancellationToken, Task<bool>>? approveMetadata = null,
        IProgress<BatchProgress>? progress = null, Func<string?>? pendingPermissionId = null)
    {
        _stages = stages ?? new DefaultBatchStages();
        _metadataGenerator = metadataGenerator;
        _approveMetadata = approveMetadata;
        _progress = progress;
        _pendingPermissionId = pendingPermissionId;
    }

    public async Task<BatchPreview> PreviewAsync(BatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Settings);
        var root = Path.GetFullPath(request.OutputDirectory);
        var settings = await SettingsFingerprintAsync(request, cancellationToken);
        var items = new List<BatchItemPreview>();
        foreach (var input in request.Inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(input);
            var fingerprint = await InputFingerprintAsync(path, cancellationToken);
            var key = HashText(JsonSerializer.Serialize(new { path, fingerprint, settings }));
            var directory = Path.Combine(root, $"{SafeName(path)}-{key}");
            var manifestPath = Path.Combine(directory, "batch-manifest.json");
            // Bind AI approval to the reviewed retry state, including the exact permission request.
            var state = request.GenerateMetadata ? await ReadStateAsync(manifestPath, cancellationToken) : null;
            items.Add(new BatchItemPreview(path, directory, manifestPath, state)
            {
                InputFingerprint = fingerprint, SettingsFingerprint = settings
            });
        }
        return new BatchPreview(items);
    }

    public static async Task<BatchItemState> ReadStateAsync(string manifestPath, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(manifestPath)) return new("new");
            EnsureNoDirectoryLinks(Path.GetDirectoryName(manifestPath)!);
            if ((File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
                return new("blocked_symlink");
            await using var stream = File.OpenRead(manifestPath);
            var manifest = await JsonSerializer.DeserializeAsync<BatchManifest>(stream, JsonOptions, ct);
            return manifest?.Stages is null ? new("invalid_manifest") : StateOf(manifest);
        }
        catch (JsonException) { return new("invalid_manifest"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new("unavailable"); }
    }

    private static BatchItemState StateOf(BatchManifest manifest)
    {
        var metadata = manifest.Stages.GetValueOrDefault("metadata");
        return new(manifest.Status, metadata?.Status, metadata?.PendingPermissionId,
            metadata?.AttemptId, metadata?.PriorPermissionIds);
    }

    public async Task<BatchRunResult> RunAsync(BatchRequest request, CancellationToken cancellationToken = default)
    {
        BatchPreview preview;
        try { preview = await PreviewAsync(request, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new BatchRunResult([], true);
        }
        return await RunPreviewAsync(request, preview, cancellationToken);
    }

    public async Task<BatchRunResult> RunAsync(BatchRequest request, BatchPreview approvedPreview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approvedPreview);
        var current = await PreviewAsync(request, cancellationToken);
        if (!current.Items.SequenceEqual(approvedPreview.Items))
            throw new InvalidOperationException("The batch inputs or settings changed since preview; review the new preview.");
        return await RunPreviewAsync(request, current, cancellationToken);
    }

    private async Task<BatchRunResult> RunPreviewAsync(BatchRequest request, BatchPreview preview, CancellationToken cancellationToken)
    {
        var results = new List<BatchItemResult>();
        foreach (var item in preview.Items)
        {
            if (cancellationToken.IsCancellationRequested)
                return new BatchRunResult(results, true);
            try
            {
                results.Add(await RunItemAsync(item, request, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                results.Add(new(item.InputPath, item.OutputDirectory, BatchItemStatus.Cancelled, null));
                return new BatchRunResult(results, true);
            }
            catch (Exception ex)
            {
                results.Add(new(item.InputPath, item.OutputDirectory, BatchItemStatus.Failed, ex.Message));
            }
        }
        return new BatchRunResult(results, cancellationToken.IsCancellationRequested);
    }

    private async Task<BatchItemResult> RunItemAsync(BatchItemPreview item, BatchRequest request, CancellationToken ct)
    {
        var current = await PreviewAsync(request with { Inputs = [item.InputPath] }, ct);
        if (current.Items[0] != item)
            throw new IOException("Input or settings changed since the batch preview.");
        if (request.RetryFailedOnly && !File.Exists(item.ManifestPath)
            && !await HasFailedEarlierAsync(item, request, ct))
            return Result(BatchItemStatus.Skipped, "This item has not been run; retry-failed does not start new items.");
        EnsureNoDirectoryLinks(Path.GetFullPath(request.OutputDirectory));
        if (Directory.Exists(item.OutputDirectory)) EnsureNoDirectoryLinks(item.OutputDirectory);
        Directory.CreateDirectory(item.OutputDirectory);
        RejectLink(Path.Combine(item.OutputDirectory, ".batch.lock"));
        RejectLink(item.ManifestPath);
        await using var itemLock = new FileStream(Path.Combine(item.OutputDirectory, ".batch.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        // Always record the identity that selected this directory, even if a later read fails.
        var settingsFingerprint = item.SettingsFingerprint;
        var inputFingerprint = item.InputFingerprint;
        var existing = File.Exists(item.ManifestPath);
        var manifest = existing
            ? JsonSerializer.Deserialize<BatchManifest>(await File.ReadAllTextAsync(item.ManifestPath, ct), JsonOptions)
                ?? throw new InvalidDataException("Invalid batch manifest.")
            : new BatchManifest { InputPath = item.InputPath, InputFingerprint = inputFingerprint, SettingsFingerprint = settingsFingerprint };
        if (!string.Equals(manifest.InputPath, item.InputPath, StringComparison.Ordinal)
            || manifest.InputFingerprint != inputFingerprint || manifest.SettingsFingerprint != settingsFingerprint)
            throw new InvalidDataException("Batch manifest does not match the input and settings.");
        if (item.State is not null && item.State != (existing ? StateOf(manifest) : new BatchItemState("new")))
            throw new InvalidDataException("Batch state changed since preview; review the new preview.");
        var validateOnly = request.RetryFailedOnly && manifest.Status == "succeeded";
        if (request.RetryFailedOnly && existing && manifest.Status != "failed" && !validateOnly)
            return Result(BatchItemStatus.Skipped, "This item is incomplete; run the batch normally to resume it.");
        var metadataCallStarted = false;
        var metadataCallReturned = false;
        try
        {
            if (inputFingerprint == "unreadable")
                throw new IOException($"Cannot read input file: {item.InputPath}");
            if (inputFingerprint == "missing")
                throw new FileNotFoundException("Input file not found.", item.InputPath);
            await VerifyInputsAsync();
            var transcriptPath = Path.Combine(item.OutputDirectory, "transcript.srt");
            await StageAsync("transcription", [transcriptPath], async () =>
            {
                var content = await _stages.TranscribeAsync(item.InputPath, request.Settings, ct);
                var partial = Path.Combine(item.OutputDirectory, $".batch-{Guid.NewGuid():N}.partial");
                var owned = false;
                try
                {
                    await WritePartialAsync(partial, content, ct);
                    owned = true;
                    await PublishAsync("transcription", partial, transcriptPath);
                }
                finally { if (owned) CleanupStaged("transcription", partial); }
            });
            if (request.BurnCaptions)
            {
                var extension = CaptionBurnService.GetOutputExtensions(item.InputPath)[0];
                var captionedPath = Path.Combine(item.OutputDirectory, "captioned" + extension);
                await StageAsync("captions", [captionedPath], async () =>
                {
                    var partial = Path.Combine(item.OutputDirectory, $".batch-{Guid.NewGuid():N}{extension}");
                    var owned = false;
                    try
                    {
                        await using (new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                        owned = true;
                        await _stages.BurnCaptionsAsync(item.InputPath, transcriptPath, partial, request.Settings, ct);
                        ct.ThrowIfCancellationRequested();
                        await PublishAsync("captions", partial, captionedPath);
                    }
                    finally { if (owned) CleanupStaged("captions", partial); }
                });
            }
            async Task<Transcript> ReadVerifiedTranscriptAsync()
            {
                RejectLink(transcriptPath);
                var bytes = await File.ReadAllBytesAsync(transcriptPath, ct);
                if (manifest.Stages["transcription"].Outputs is not [var expected]
                    || Convert.ToHexString(SHA256.HashData(bytes)) != expected)
                    throw new IOException("The transcript changed after transcription; refusing to use it.");
                return new TranscriptParser(request.Settings).ParseContent(transcriptPath, Encoding.UTF8.GetString(bytes));
            }

            var metadataPath = Path.Combine(item.OutputDirectory, "metadata.json");
            if (request.GenerateMetadata)
            {
                await StageAsync("metadata", [metadataPath], async () =>
                {
                    if (_metadataGenerator is null || _approveMetadata is null)
                        throw new InvalidOperationException("Metadata generation requires a generator and explicit approval.");
                    if (!await _approveMetadata(item.InputPath, ct))
                        throw new InvalidOperationException("Metadata generation was not approved.");
                    await VerifyInputsAsync();
                    var transcript = await ReadVerifiedTranscriptAsync();
                    metadataCallStarted = true;
                    var titles = await _stages.GenerateTitlesAsync(transcript, request.Settings, _metadataGenerator, ct);
                    metadataCallReturned = true;
                    manifest.Stages["metadata"].Model = _metadataGenerator.Model;
                    var partial = Path.Combine(item.OutputDirectory, $".batch-{Guid.NewGuid():N}.partial");
                    var owned = false;
                    try
                    {
                        await WritePartialAsync(partial, JsonSerializer.Serialize(titles, JsonOptions), CancellationToken.None);
                        owned = true;
                        await PublishAsync("metadata", partial, metadataPath);
                    }
                    finally { if (owned) CleanupStaged("metadata", partial); }
                });
            }
            var exportDirectory = Path.Combine(item.OutputDirectory, "export");
            await StageAsync("export", [exportDirectory], async () =>
            {
                var transcript = await ReadVerifiedTranscriptAsync();
                var result = new GenerationResult();
                var exportSettings = SettingsService.CreatePersistedCopy(request.Settings);
                if (request.GenerateMetadata)
                {
                    result.Titles = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(metadataPath, ct)) ?? [];
                    result.TitleStyle = request.Settings.TitleStyle;
                    exportSettings.Model = manifest.Stages["metadata"].Model ?? request.Settings.Model;
                }
                var staging = Path.Combine(item.OutputDirectory, $".batch-{Guid.NewGuid():N}.directory");
                var owned = false;
                try
                {
                    if (Directory.Exists(staging) || File.Exists(staging))
                        throw new IOException("The temporary export directory already exists.");
                    Directory.CreateDirectory(staging);
                    RejectLink(staging);
                    owned = true;
                    await _stages.ExportAsync(staging, transcript, result, exportSettings, ct);
                    ct.ThrowIfCancellationRequested();
                    await PublishAsync("export", staging, exportDirectory);
                }
                finally { if (owned) CleanupStaged("export", staging); }
            });
            await VerifyInputsAsync();
            if (validateOnly)
                return Result(BatchItemStatus.Skipped);
            manifest.Status = "succeeded";
            manifest.Error = null;
            await SaveManifestAsync(item.ManifestPath, manifest);
            return Result(BatchItemStatus.Succeeded);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (validateOnly) throw;
            manifest.Status = "cancelled";
            await SaveManifestAsync(item.ManifestPath, manifest);
            throw;
        }
        catch (Exception ex)
        {
            manifest.Status = "failed";
            manifest.Error = ex.Message;
            await SaveManifestAsync(item.ManifestPath, manifest);
            return Result(BatchItemStatus.Failed, ex.Message);
        }

        BatchItemResult Result(BatchItemStatus status, string? error = null) =>
            new(item.InputPath, item.OutputDirectory, status, error);

        async Task StageAsync(string name, string[] paths, Func<Task> execute)
        {
            ct.ThrowIfCancellationRequested();
            if (manifest.Stages.TryGetValue(name, out var previous) && previous.Status == "succeeded")
            {
                var actual = await FingerprintOutputsAsync(paths, ct);
                if (!actual.SequenceEqual(previous.Outputs))
                    throw new IOException($"Completed {name} outputs have changed or are missing; refusing to overwrite them.");
                return;
            }
            if (validateOnly)
                throw new InvalidDataException($"Completed batch is missing a successful {name} stage.");
            if (previous?.Status == "prepared")
            {
                var stagedName = previous.StagedName;
                if (stagedName is null || !stagedName.StartsWith(".batch-", StringComparison.Ordinal)
                    || stagedName != Path.GetFileName(stagedName) || stagedName.Length < 39
                    || !Guid.TryParseExact(stagedName.AsSpan(7, 32), "N", out _)
                    || stagedName[39..] != (name switch
                    {
                        "transcription" or "metadata" => ".partial",
                        "captions" => Path.GetExtension(paths[0]),
                        "export" => ".directory",
                        _ => ""
                    }))
                    throw new InvalidDataException("Invalid staged output in batch manifest.");
                var staged = Path.Combine(item.OutputDirectory, stagedName);
                RejectLink(staged);
                RejectLink(paths[0]);
                if (!File.Exists(paths[0]) && !Directory.Exists(paths[0]))
                {
                    if (!(await FingerprintOutputsAsync([staged], ct)).SequenceEqual(previous.Outputs))
                        throw new IOException($"Staged {name} output has changed.");
                    MoveNew(staged, paths[0]);
                }
                if (!(await FingerprintOutputsAsync(paths, ct)).SequenceEqual(previous.Outputs))
                    throw new IOException($"Completed {name} output has changed.");
                previous.Status = "succeeded";
                previous.StagedName = null;
                await SaveManifestAsync(item.ManifestPath, manifest);
                return;
            }
            var pendingMetadata = name == "metadata" && previous?.Status is "running" or "permission_required";
            if (pendingMetadata && !request.RetryPendingMetadata)
                throw new InvalidOperationException("The previous metadata call may have reached AI. Review and explicitly retry pending metadata.");
            if (paths.Any(path => File.Exists(path) || Directory.Exists(path)))
                throw new IOException($"The {name} output already exists; refusing to overwrite it.");
            var stage = new BatchStageManifest { Status = "running" };
            if (name == "metadata")
            {
                // Even two identical interruptions must require distinct preview approvals.
                stage.AttemptId = Guid.NewGuid();
                stage.PriorPermissionIds = previous?.PriorPermissionIds?.ToList();
                if (previous?.PendingPermissionId is { } pendingId)
                {
                    stage.PriorPermissionIds ??= [];
                    if (!stage.PriorPermissionIds.Contains(pendingId))
                        stage.PriorPermissionIds.Add(pendingId);
                }
            }
            manifest.Stages[name] = stage;
            await SaveManifestAsync(item.ManifestPath, manifest);
            _progress?.Report(new(item.InputPath, name, "running"));
            try
            {
                await execute();
                var outputs = await FingerprintOutputsAsync(paths, CancellationToken.None);
                if (!outputs.SequenceEqual(stage.Outputs))
                    throw new IOException($"The {name} output changed during publication.");
                stage.Status = "succeeded";
                stage.StagedName = null;
                await SaveManifestAsync(item.ManifestPath, manifest);
                _progress?.Report(new(item.InputPath, name, "succeeded"));
            }
            catch (Exception ex)
            {
                // A cancelled or interrupted AI request can have completed remotely.
                if (stage.Status == "running")
                {
                    if (pendingMetadata && !metadataCallStarted)
                        manifest.Stages[name] = previous!;
                    else if (name == "metadata" && !metadataCallReturned && _pendingPermissionId?.Invoke() is { } permissionId)
                    {
                        stage.Status = "permission_required";
                        stage.PendingPermissionId = permissionId;
                    }
                    else if (name != "metadata" || !metadataCallStarted ||
                        (!metadataCallReturned && !ct.IsCancellationRequested && ex is not OperationCanceledException))
                        stage.Status = "failed";
                }
                _progress?.Report(new(item.InputPath, name, "failed"));
                throw;
            }
        }

        async Task PublishAsync(string name, string staged, string destination)
        {
            await VerifyInputsAsync(name == "metadata" ? CancellationToken.None : ct);
            var outputs = await FingerprintOutputsAsync([staged], CancellationToken.None);
            var stage = manifest.Stages[name];
            stage.Status = "prepared";
            stage.Outputs = outputs;
            stage.StagedName = Path.GetFileName(staged);
            await SaveManifestAsync(item.ManifestPath, manifest);
            MoveNew(staged, destination);
        }

        void CleanupStaged(string name, string staged)
        {
            if (manifest.Stages.TryGetValue(name, out var state) && state.Status == "prepared") return;
            if (File.Exists(staged)) File.Delete(staged);
            else if (Directory.Exists(staged)) Directory.Delete(staged, true);
        }

        async Task VerifyInputsAsync(CancellationToken? cancellationToken = null)
        {
            var now = await PreviewAsync(request with { Inputs = [item.InputPath] }, cancellationToken ?? ct);
            if (!string.Equals(now.Items[0].OutputDirectory, item.OutputDirectory, StringComparison.Ordinal))
                throw new IOException("Input or settings changed while the batch was running.");
        }
    }

    private static async Task<List<string>> FingerprintOutputsAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        var outputs = new List<string>();
        foreach (var path in paths)
        {
            RejectLink(path);
            if (File.Exists(path)) outputs.Add(await HashFileAsync(path, ct));
            else if (Directory.Exists(path))
            {
                foreach (var file in EnumerateSafeFiles(path).Order(StringComparer.Ordinal))
                    outputs.Add($"{Path.GetRelativePath(path, file)}:{await HashFileAsync(file, ct)}");
            }
            else throw new IOException($"Expected output is missing: {path}");
        }
        return outputs;
    }

    private static async Task<string> InputFingerprintAsync(string path, CancellationToken ct)
    {
        try { return File.Exists(path) ? await HashFileAsync(path, ct) : "missing"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unreadable"; }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }
    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string SafeName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Select(c => invalid.Contains(c) ? '_' : c).Take(48).ToArray());
        return string.IsNullOrWhiteSpace(name) ? "item" : name;
    }
    private static void MoveNew(string staged, string destination)
    {
        if (Directory.Exists(staged)) Directory.Move(staged, destination);
        else File.Move(staged, destination);
    }
    private static async Task SaveManifestAsync(string path, BatchManifest manifest)
    {
        var partial = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        var owned = false;
        try
        {
            await WritePartialAsync(partial, JsonSerializer.Serialize(manifest, JsonOptions), CancellationToken.None);
            owned = true;
            File.Move(partial, path, overwrite: true);
        }
        finally { if (owned && File.Exists(partial)) File.Delete(partial); }
    }

    private static async Task WritePartialAsync(string path, string content, CancellationToken ct)
    {
        var owned = false;
        try
        {
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            owned = true;
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(content.AsMemory(), ct);
        }
        catch
        {
            if (owned && File.Exists(path)) File.Delete(path);
            throw;
        }
    }

    private sealed class BatchManifest
    {
        public string InputPath { get; set; } = "";
        public string InputFingerprint { get; set; } = "";
        public string SettingsFingerprint { get; set; } = "";
        public string Status { get; set; } = "pending";
        public string? Error { get; set; }
        public Dictionary<string, BatchStageManifest> Stages { get; set; } = [];
    }
    private sealed class BatchStageManifest
    {
        public string Status { get; set; } = "";
        public List<string> Outputs { get; set; } = [];
        public string? StagedName { get; set; }
        public Guid? AttemptId { get; set; }
        public string? Model { get; set; }
        public string? PendingPermissionId { get; set; }
        public List<string>? PriorPermissionIds { get; set; }
    }

    private static async Task<string> SettingsFingerprintAsync(BatchRequest request, CancellationToken ct)
    {
        var modelPath = new WhisperModelService().GetInstalledModelPath(request.Settings);
        var model = modelPath is null ? "missing" : await HashFileAsync(modelPath, ct);
        return HashText(JsonSerializer.Serialize(new { request.Settings, request.BurnCaptions, request.GenerateMetadata, model }));
    }

    private static async Task<bool> HasFailedEarlierAsync(BatchItemPreview item, BatchRequest request, CancellationToken ct)
    {
        var root = Path.GetFullPath(request.OutputDirectory);
        if (!Directory.Exists(root)) return false;
        EnsureNoDirectoryLinks(root);
        var settings = await SettingsFingerprintAsync(request, ct);
        var latest = DateTime.MinValue;
        var failed = false;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            var path = Path.Combine(directory, "batch-manifest.json");
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            try
            {
                var existing = JsonSerializer.Deserialize<BatchManifest>(await File.ReadAllTextAsync(path, ct), JsonOptions);
                if (existing?.InputPath != item.InputPath || existing.SettingsFingerprint != settings) continue;
                // A repaired input gets a new directory. Don't retry a failure superseded by that run.
                var modified = File.GetLastWriteTimeUtc(path);
                if (modified > latest || (modified == latest && existing.Status != "failed"))
                {
                    latest = modified;
                    failed = existing.Status == "failed";
                }
            }
            catch (JsonException) { }
        }
        return failed;
    }

    private static void EnsureNoDirectoryLinks(string directory)
    {
        var current = new DirectoryInfo(directory);
        while (current is not null)
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0
                && !IsMacOsTempAlias(current))
                throw new IOException($"Batch output cannot use a symbolic link: {current.FullName}");
            current = current.Parent;
        }
    }

    // macOS places temporary directories under /var/folders or /tmp, both rooted in /private.
    private static bool IsMacOsTempAlias(DirectoryInfo directory) =>
        OperatingSystem.IsMacOS() && directory.FullName is "/var" or "/tmp"
        && directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName == "/private" + directory.FullName;

    private static void RejectLink(string path)
    {
        FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (entry.LinkTarget is not null)
            throw new IOException($"Batch output cannot use a symbolic link: {path}");
    }

    private static IEnumerable<string> EnumerateSafeFiles(string directory)
    {
        RejectLink(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            RejectLink(entry);
            if (Directory.Exists(entry))
            {
                foreach (var file in EnumerateSafeFiles(entry)) yield return file;
            }
            else yield return entry;
        }
    }
}

public sealed class DefaultBatchStages : IBatchStages
{
    public async Task<string> TranscribeAsync(string inputPath, AppSettings settings, CancellationToken cancellationToken)
    {
        if (!MediaTranscriptService.HasMediaExtension(inputPath))
        {
            if (!string.Equals(Path.GetExtension(inputPath), ".srt", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Batch inputs must be media files or timed SRT transcripts.");
            var content = await File.ReadAllTextAsync(inputPath, cancellationToken);
            if (!new TranscriptParser(settings).ParseContent(inputPath, content).HasTimestamps)
                throw new InvalidOperationException("The SRT transcript has no readable timed captions.");
            return content;
        }
        return await new MediaTranscriptService(settings).TranscribeToSrtAsync(inputPath, cancellationToken: cancellationToken);
    }
    public Task BurnCaptionsAsync(string inputPath, string captionsPath, string outputPath, AppSettings settings, CancellationToken cancellationToken) =>
        new CaptionBurnService(settings).BurnAsync(inputPath, captionsPath, outputPath,
            new CaptionStyle(settings.CaptionSize, settings.CaptionPosition, settings.CaptionAppearance), cancellationToken: cancellationToken);
    public async Task<IReadOnlyList<string>> GenerateTitlesAsync(Transcript transcript, AppSettings settings, IMetadataGenerator generator, CancellationToken cancellationToken) =>
        await generator.GenerateTitlesAsync(transcript, settings.TitleStyle, cancellationToken: cancellationToken);
    public async Task ExportAsync(string outputDirectory, Transcript transcript, GenerationResult result, AppSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await new OutputService(new SrtConverter()).SaveSelectedAsync(outputDirectory, transcript, result, settings,
            result.Titles.Count > 0 ? [OutputArtifact.Titles, OutputArtifact.Srt, OutputArtifact.Manifest] : [OutputArtifact.Srt]);
        cancellationToken.ThrowIfCancellationRequested();
    }
}
