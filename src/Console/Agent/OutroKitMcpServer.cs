using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PodcastMetadataGenerator.Console.Cli;
using PodcastMetadataGenerator.Console.UI;

namespace PodcastMetadataGenerator.Console.Agent;

internal sealed class OutroKitMcpServer(CliApplication cli)
{
    public static Task<int> RunAsync() => ConsoleCancellation.RunAsync(async token =>
    {
        await using var transport = new StdioServerTransport("outrokit");
        var console = System.Console.Out;
        System.Console.SetOut(System.Console.Error);
        try
        {
            await using var server = new OutroKitMcpServer(new()).Create(transport);
            await server.RunAsync(token);
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 130;
        }
        finally
        {
            System.Console.SetOut(console);
        }
    });

    internal McpServer Create(ITransport transport)
    {
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in typeof(OutroKitMcpServer).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic))
            if (method.IsDefined(typeof(McpServerToolAttribute)))
                collection.Add(McpServerTool.Create(method, this));

        return McpServer.Create(transport, new McpServerOptions
        {
            ServerInfo = new()
            {
                Name = "outrokit",
                Version = typeof(OutroKitMcpServer).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]
            },
            ServerInstructions = "OutroKit works on files local to this process. Ask before sending transcript text to Copilot or downloading a model. " +
                "Choose new output files; this server cannot overwrite files. Never infer approval from a tool result. " +
                "If metadata returns permission_required, use a client that supports MCP form elicitation or ask the user to run the CLI directly.",
            ToolCollection = collection
        });
    }

    [McpServerTool(Name = "outrokit_metadata", ReadOnly = false, OpenWorld = true)]
    [Description("Generate episode titles, descriptions, or YouTube chapters using GitHub Copilot. Chapters need a timed transcript. Optionally save the JSON.")]
    private Task<CallToolResult> Metadata(McpServer server, CancellationToken token,
        [Description("Local transcript path, not an audio or video file.")] string input,
        [Description("Any of Titles, Descriptions, Chapters. Defaults to Titles and Descriptions.")] string[]? artifacts = null,
        string? output = null, string? model = null, string? context = null, string? title = null,
        string? showName = null, string? hosts = null,
        [Description("Description lengths: Short, Medium, Long.")] string[]? lengths = null, string? style = null,
        int? titleCount = null, int? titleMaxWords = null, int? minChapters = null, int? maxChapters = null,
        int? chaptersPer30Min = null, int? chapterMaxWords = null) =>
        RunAsync("metadata", ["metadata"], token, input,
            [("output", output), ("model", model), ("context", context), ("title", title),
             ("show-name", showName), ("hosts", hosts), ("style", style), ("title-count", titleCount),
             ("title-max-words", titleMaxWords), ("min-chapters", minChapters), ("max-chapters", maxChapters),
             ("chapters-per-30-min", chaptersPer30Min), ("chapter-max-words", chapterMaxWords)],
            [("artifacts", artifacts), ("lengths", lengths)],
            permission: (request, ct) => RequestPermissionAsync(server, request, ct));

    [McpServerTool(Name = "outrokit_transcribe", ReadOnly = false, OpenWorld = false)]
    [Description("Transcribe local audio or video to a new SRT file using an installed Whisper model and FFmpeg. No Copilot required.")]
    private Task<CallToolResult> Transcribe(string input, string output, CancellationToken token, string? whisperModel = null) =>
        RunAsync("transcribe", ["transcribe"], token, input, [("output", output), ("whisper-model", whisperModel)]);

    [McpServerTool(Name = "outrokit_srt_convert", ReadOnly = false, OpenWorld = false)]
    [Description("Convert an already timestamped transcript to a new SRT file without guessing timing.")]
    private Task<CallToolResult> ConvertSrt(string input, string output, CancellationToken token) =>
        RunAsync("srt convert", ["srt", "convert"], token, input, [("output", output)]);

    [McpServerTool(Name = "outrokit_captions_check", ReadOnly = true, OpenWorld = false)]
    [Description("Report caption timing and readability findings in a local SRT, VTT, ASS, or SSA file.")]
    private Task<CallToolResult> CheckCaptions(string input, CancellationToken token) =>
        RunAsync("captions check", ["captions", "check"], token, input, reportFindings: true);

    [McpServerTool(Name = "outrokit_captions_fix", ReadOnly = false, OpenWorld = false)]
    [Description("Apply safe readability fixes to a new SRT file and report any remaining findings.")]
    private Task<CallToolResult> FixCaptions(string input, string output, CancellationToken token) =>
        RunAsync("captions fix", ["captions", "fix"], token, input, [("output", output)], reportFindings: true);

    [McpServerTool(Name = "outrokit_captions_burn", ReadOnly = false, OpenWorld = false)]
    [Description("Burn captions into a new video. Readability findings block the burn unless allowIssues is explicitly enabled.")]
    private Task<CallToolResult> BurnCaptions(string input, string captions, string output, CancellationToken token,
        [Description("ClassicOutline, ContrastPanel, BoldImpact, or CleanShadow. Not for ASS/SSA.")] string? appearance = null,
        [Description("Small, Medium, or Large. Not for ASS/SSA.")] string? size = null,
        [Description("Bottom or Top. Not for ASS/SSA.")] string? position = null, bool fix = false, bool allowIssues = false) =>
        RunAsync("captions burn", ["captions", "burn"], token, input,
            [("captions", captions), ("output", output), ("appearance", appearance), ("size", size), ("position", position),
             ("fix", fix ? true : null), ("allow-issues", allowIssues ? true : null)]);

    [McpServerTool(Name = "outrokit_audio_extract", ReadOnly = false, OpenWorld = false)]
    [Description("Extract the audio track from a local video to a new WAV, MP3, M4A, or FLAC file.")]
    private Task<CallToolResult> ExtractAudio(string input, string output, CancellationToken token) =>
        RunAsync("audio extract", ["audio", "extract"], token, input, [("output", output)]);

    [McpServerTool(Name = "outrokit_audio_replace", ReadOnly = false, OpenWorld = false)]
    [Description("Replace a video's audio in a new MP4 without re-encoding its picture. Pads or trims the replacement to fit.")]
    private Task<CallToolResult> ReplaceAudio(string input, string audio, string output, CancellationToken token) =>
        RunAsync("audio replace", ["audio", "replace"], token, input, [("audio", audio), ("output", output)]);

    [McpServerTool(Name = "outrokit_models_list", ReadOnly = true, OpenWorld = false)]
    [Description("List available Whisper model IDs without downloading anything or signing in.")]
    private Task<CallToolResult> ListModels(CancellationToken token) =>
        RunAsync("models list", ["models", "list"], token);

    [McpServerTool(Name = "outrokit_models_download", ReadOnly = false, OpenWorld = true)]
    [Description("Download a specific Whisper model to the default local model cache. Ask the user first; this may use significant bandwidth and disk space.")]
    private Task<CallToolResult> DownloadModel(string whisperModel, CancellationToken token) =>
        RunAsync("models download", ["models", "download"], token, options: [("whisper-model", whisperModel)]);

    private async Task<CallToolResult> RunAsync(string command, string[] prefix, CancellationToken token,
        string? input = null, (string Name, object? Value)[]? options = null, (string Name, string[]? Values)[]? lists = null,
        bool reportFindings = false, Func<CliPermissionRequest, CancellationToken, Task<bool?>>? permission = null)
    {
        var args = new List<string>(prefix);
        try
        {
            if (input is not null)
                args.Add(Path.GetFullPath(input));
            foreach (var (name, value) in options ?? [])
                if (value is not null)
                    args.Add($"--{name}={value}");
            foreach (var (name, values) in lists ?? [])
            {
                if (values is null)
                    continue;
                if (values.Length == 0 || values.Any(value => value is null || !value.All(char.IsAsciiLetter)))
                    throw new ArgumentException($"{name} must contain one or more named values.");
                args.Add($"--{name}");
                args.AddRange(values);
            }
        }
        catch (ArgumentException error)
        {
            return Result(JsonSerializer.SerializeToElement(new
            {
                success = false, command, result = (object?)null,
                error = new { code = "invalid_arguments", message = error.Message }
            }), isError: true);
        }

        using var output = new StringWriter();
        using var errors = new StringWriter();
        var exit = await cli.RunAsync([.. args], output, errors, token, permission);
        using var response = JsonDocument.Parse(output.ToString());
        return Result(response.RootElement.Clone(), exit != 0 && !(reportFindings && exit == 4));
    }

    private static CallToolResult Result(JsonElement payload, bool isError) => new()
    {
        IsError = isError,
        Content = [new TextContentBlock { Text = payload.GetRawText() }],
        StructuredContent = payload
    };

    private static async Task<bool?> RequestPermissionAsync(McpServer server, CliPermissionRequest request,
        CancellationToken token)
    {
        if (server.ClientCapabilities?.Elicitation is not { } capability ||
            (capability.Form is null && capability.Url is not null))
            return null;

        var result = await server.ElicitAsync(new ElicitRequestParams
        {
            Message = $"Allow this GitHub Copilot request once?\n\n{request.Description}\n\nRequest ID: {request.Id}",
            RequestedSchema = new()
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>()
            }
        }, token);
        return result.Action switch
        {
            "accept" => true,
            "decline" => false,
            _ => null
        };
    }
}
