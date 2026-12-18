using System.Diagnostics;
using System.Text.Json;
using PodcastMetadataGenerator.Console.Cli;

namespace PodcastMetadataGenerator.Tests;

public sealed class McpServerTests
{
    [Fact]
    public async Task Stdio_discovers_workflows_and_runs_local_tools_without_mixing_output()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var process = new Process
        {
            StartInfo = new("dotnet")
            {
                ArgumentList = { typeof(CliApplication).Assembly.Location, "mcp" },
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        var directory = Directory.CreateTempSubdirectory("outrokit-mcp-");
        try
        {
            Assert.True(process.Start());
            try
            {
                var info = await ExchangeAsync(1, "initialize", new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { },
                    clientInfo = new { name = "outrokit-test", version = "1" }
                });
                Assert.Equal("outrokit", info.GetProperty("serverInfo").GetProperty("name").GetString());
                await WriteAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });

                var listed = await ExchangeAsync(2, "tools/list", new { });
                var tools = listed.GetProperty("tools").EnumerateArray().ToArray();
                Assert.Equal(
                    ["outrokit_audio_extract", "outrokit_audio_replace", "outrokit_captions_burn", "outrokit_captions_check",
                     "outrokit_captions_fix", "outrokit_metadata", "outrokit_models_download", "outrokit_models_list",
                     "outrokit_srt_convert", "outrokit_transcribe"],
                    tools.Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
                var metadata = tools.Single(tool => tool.GetProperty("name").GetString() == "outrokit_metadata");
                var properties = metadata.GetProperty("inputSchema").GetProperty("properties");
                Assert.True(properties.TryGetProperty("input", out _));
                Assert.False(properties.TryGetProperty("server", out _));
                Assert.False(properties.TryGetProperty("approvePermission", out _));

                var models = await InvokeAsync(3, "outrokit_models_list", new { });
                var modelResponse = models.GetProperty("structuredContent");
                Assert.True(modelResponse.GetProperty("success").GetBoolean());
                Assert.NotEmpty(modelResponse.GetProperty("result").EnumerateArray());
                Assert.Equal(modelResponse.GetRawText(), models.GetProperty("content")[0].GetProperty("text").GetString());

                var input = Path.Combine(directory.FullName, "episode transcript.txt");
                var output = Path.Combine(directory.FullName, "episode captions.srt");
                await File.WriteAllTextAsync(input, "00:00:00 - 00:00:03 Welcome to the show.\n", token);
                var converted = await InvokeAsync(4, "outrokit_srt_convert", new { input, output });
                Assert.True(converted.GetProperty("structuredContent").GetProperty("success").GetBoolean(), converted.GetRawText());
                Assert.Contains("Welcome to the show.", await File.ReadAllTextAsync(output, token));

                var refusal = await InvokeAsync(5, "outrokit_srt_convert", new { input, output, overwrite = true });
                Assert.True(refusal.GetProperty("isError").GetBoolean());
                Assert.Contains("Welcome to the show.", await File.ReadAllTextAsync(output, token));

                var missing = await InvokeAsync(6, "outrokit_captions_check", new { input = Path.Combine(directory.FullName, "missing.srt") });
                Assert.True(missing.GetProperty("isError").GetBoolean());
                Assert.Equal("input_not_found", missing.GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString());

                var poorCaptions = Path.Combine(directory.FullName, "too-fast.srt");
                await File.WriteAllTextAsync(poorCaptions, "1\n00:00:00,000 --> 00:00:00,100\nThis caption is much too fast to read.\n", token);
                var findings = await InvokeAsync(7, "outrokit_captions_check", new { input = poorCaptions });
                Assert.False(findings.TryGetProperty("isError", out var flag) && flag.GetBoolean());
                Assert.Equal("quality_issues", findings.GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString());

                process.StandardInput.Close();
                await process.WaitForExitAsync(token);
                Assert.Equal(0, process.ExitCode);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        Task WriteAsync(object message) => process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);

        Task<JsonElement> InvokeAsync(int id, string name, object arguments) =>
            ExchangeAsync(id, "tools/call", new { name, arguments });

        async Task<JsonElement> ExchangeAsync(int id, string method, object parameters)
        {
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters });
            await process.StandardInput.FlushAsync(token);
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement;
                if (!message.TryGetProperty("id", out var responseId))
                    continue;
                Assert.Equal(id, responseId.GetInt32());
                Assert.True(message.TryGetProperty("result", out var result), line);
                return result.Clone();
            }
            Assert.Fail(await process.StandardError.ReadToEndAsync(token));
            return default;
        }
    }
}
