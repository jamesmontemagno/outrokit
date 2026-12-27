using PodcastMetadataGenerator.Core.Models;
using PodcastMetadataGenerator.Core.Prompts;
using PodcastMetadataGenerator.Core.Services;
using System.Text.Json;

namespace PodcastMetadataGenerator.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"pmg-settings-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_path);

    [Fact]
    public async Task Saves_and_reloads_caption_settings()
    {
        var service = new SettingsService(_path);

        await service.SaveAsync(new AppSettings
        {
            CaptionSize = CaptionSize.Large,
            CaptionPosition = CaptionPosition.Top,
            CaptionAppearance = CaptionAppearance.BoldImpact
        });
        var loaded = await service.LoadAsync();

        Assert.Equal(CaptionSize.Large, loaded.CaptionSize);
        Assert.Equal(CaptionPosition.Top, loaded.CaptionPosition);
        Assert.Equal(CaptionAppearance.BoldImpact, loaded.CaptionAppearance);
        Assert.Contains("\"CaptionSize\": \"Large\"", await File.ReadAllTextAsync(_path));
        Assert.Contains("\"CaptionAppearance\": \"BoldImpact\"", await File.ReadAllTextAsync(_path));
    }

    [Fact]
    public async Task Settings_saved_before_captions_existed_load_with_the_defaults()
    {
        await File.WriteAllTextAsync(_path, """{ "TitleCount": 7, "FfmpegPath": "/somewhere/ffmpeg" }""");

        var loaded = await new SettingsService(_path).LoadAsync();

        Assert.Equal(CaptionSize.Medium, loaded.CaptionSize);
        Assert.Equal(CaptionPosition.Bottom, loaded.CaptionPosition);
        Assert.Equal(CaptionAppearance.ClassicOutline, loaded.CaptionAppearance);
        Assert.Equal(7, loaded.TitleCount);
        Assert.Equal("/somewhere/ffmpeg", loaded.FfmpegPath);
    }

    [Fact]
    public async Task Out_of_range_caption_settings_fall_back_without_losing_the_rest()
    {
        await File.WriteAllTextAsync(
            _path,
            """{ "CaptionSize": 42, "CaptionPosition": 9, "CaptionAppearance": 99, "TitleCount": 7 }""");

        var loaded = await new SettingsService(_path).LoadAsync();

        Assert.Equal(CaptionSize.Medium, loaded.CaptionSize);
        Assert.Equal(CaptionPosition.Bottom, loaded.CaptionPosition);
        Assert.Equal(CaptionAppearance.ClassicOutline, loaded.CaptionAppearance);
        Assert.Equal(7, loaded.TitleCount);
    }

    [Theory]
    [InlineData(2, 2, 3)]
    [InlineData(2, 12, 12)]
    public async Task Legacy_chapter_ranges_match_the_publishing_minimum(int min, int max, int expectedMax)
    {
        await File.WriteAllTextAsync(_path, $$"""{ "MinChapters": {{min}}, "MaxChapters": {{max}} }""");

        var settings = await new SettingsService(_path).LoadAsync();
        Assert.Equal((3, expectedMax), (settings.MinChapters, settings.MaxChapters));

        var rawSettings = new AppSettings { MinChapters = min, MaxChapters = max };
        var prompt = PromptTemplates.GetChapterUserPrompt("[00:00] Opening", 120, rawSettings);
        Assert.Contains($"approximately 3 chapters (minimum 3, maximum {expectedMax})", prompt);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("null")]
    public async Task Strict_loading_surfaces_invalid_settings_but_interactive_loading_keeps_defaults(string content)
    {
        await File.WriteAllTextAsync(_path, content);
        var service = new SettingsService(_path);
        await Assert.ThrowsAsync<JsonException>(() => service.LoadAsync(throwOnError: true));
        var interactive = await service.LoadAsync();
        Assert.Equal(5, interactive.TitleCount);
        Assert.Equal(AvailableModels.PreferredDefaultModelId, interactive.Model);
    }
}
