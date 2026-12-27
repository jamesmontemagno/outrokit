using System.Text.RegularExpressions;
using PodcastMetadataGenerator.Core.Models;

namespace PodcastMetadataGenerator.Core.Services;

public static partial class ChapterValidationService
{
    [GeneratedRegex(@"^[ \t]*(?<timestamp>[-+\u2212]?[0-9]+:[^ \t\r\n]*)(?:[ \t]+(?<title>[^\r\n]*))?\r?$", RegexOptions.Multiline)]
    private static partial Regex ChapterLineRegex();

    internal static List<Chapter> ParseDraft(string response) =>
        ChapterLineRegex().Matches(response).Select(match => new Chapter
        {
            Timestamp = match.Groups["timestamp"].Value,
            Title = match.Groups["title"].Value.Trim()
        }).ToList();

    public static void Apply(GenerationResult result, List<Chapter> draft, Transcript transcript, int titleMaxWords)
    {
        var findings = Validate(draft, transcript.DurationSeconds, titleMaxWords,
            transcript.Segments.Select(segment => segment.StartTimeSeconds).ToHashSet());
        result.Chapters = findings.Count == 0
            ? draft.Select(chapter =>
            {
                ChapterTimestamp.TryParse(chapter.Timestamp, out var seconds);
                return chapter with { Timestamp = ChapterTimestamp.Format(seconds) };
            }).ToList()
            : [];
        result.ChapterReview = findings.Count == 0 ? null : new(draft, findings);
    }

    public static IReadOnlyList<ChapterFinding> Validate(
        IReadOnlyList<Chapter> chapters, double durationSeconds, int titleMaxWords,
        IReadOnlySet<long>? cueStarts = null)
    {
        var findings = new List<ChapterFinding>();
        if (chapters.Count < AppSettings.MinimumPublishableChapters)
            findings.Add(new("too_few_chapters", "YouTube chapters need at least three timestamped topic boundaries."));

        long? previous = null;
        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];
            void Add(string code, string message) => findings.Add(new(code, message, i + 1, chapter.Timestamp));

            if (string.IsNullOrWhiteSpace(chapter.Title) ||
                chapter.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > titleMaxWords)
                Add("invalid_title", "The chapter title is empty or exceeds the configured word limit.");

            if (!ChapterTimestamp.TryParse(chapter.Timestamp, out var time))
            {
                Add("invalid_timestamp", "Use MM:SS or HH:MM:SS with minutes and seconds below 60.");
                continue;
            }

            if (i == 0 && time != 0)
                Add("missing_zero_start", "The first chapter must start at 00:00.");
            if (time >= durationSeconds)
                Add("timestamp_out_of_range", "The chapter starts at or beyond the end of the transcript.");
            if (previous is { } start && time - start < 10)
                Add("invalid_spacing", "Chapter starts must be in order and at least 10 seconds apart.");
            if (i > 0 && cueStarts is not null && !cueStarts.Contains(time))
                Add("unsupported_timestamp", "The timestamp does not match a transcript cue start truncated to whole seconds.");
            if (i == chapters.Count - 1 && time < durationSeconds && durationSeconds - time < 10)
                Add("short_final_chapter", "The final chapter must last at least 10 seconds.");
            previous = time;
        }

        return findings;
    }
}
