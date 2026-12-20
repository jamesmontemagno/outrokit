using PodcastMetadataGenerator.Console.UI;

namespace PodcastMetadataGenerator.Tests;

public class BatchConsoleTests
{
    [Theory]
    [InlineData("episode.SRT", "SRT transcripts", true)]
    [InlineData("episode.txt", "SRT transcripts", false)]
    [InlineData("episode.vtt", "SRT transcripts", false)]
    [InlineData("episode.mp4", "SRT transcripts", false)]
    [InlineData("episode.MP4", "Video", true)]
    [InlineData("episode.mp3", "Audio", true)]
    [InlineData("episode.mp3", "Video", false)]
    [InlineData("episode.txt", "Unknown", false)]
    public void BatchInputFilterMatchesSelectedKind(string path, string kind, bool expected)
    {
        Assert.Equal(expected, AppWorkflow.IsBatchInput(path, kind));
    }
}
