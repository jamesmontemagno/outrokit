namespace PodcastMetadataGenerator.Console.UI;

/// <summary>
/// A single user-facing change shown on the What's New screen.
/// </summary>
public sealed record WhatsNewItem(string Icon, string Title, string Description);

/// <summary>
/// The changes that shipped together. <paramref name="Version"/> is null until the release is tagged.
/// </summary>
public sealed record WhatsNewRelease(string? Version, IReadOnlyList<WhatsNewItem> Items)
{
    public string Heading => Version is null ? "Latest" : $"v{Version}";
}

/// <summary>
/// The content of the What's New screen, newest release first.
/// </summary>
/// <remarks>
/// Add user-facing changes to the unreleased entry (Version: null) at the top, creating it
/// if the first entry already has a version. The release prompt stamps the version.
/// </remarks>
public static class WhatsNew
{
    public static IReadOnlyList<WhatsNewRelease> Releases { get; } =
    [
        new(Version: "2.1.1",
        [
            new("📑", "Keep metadata when chapters need review",
                "Equivalent chapter timestamps now match the transcript. If any markers fail checks, review the draft under View Results or in the metadata command's JSON; unverified chapters stay out of publishing output."),
            new("📂", "Process episodes in a batch",
                "Preview a folder of episodes and process them in a durable queue from the app or command line. Resume interrupted work and retry failed episodes without starting over."),
            new("🔎", "Review interrupted AI calls",
                "In Process a Folder or the batch CLI, decide whether to retry an interrupted title request that may already have reached Copilot. You can approve or deny pending permissions without losing earlier results.")
        ]),
        new(Version: "2.1.0",
        [
            new("🔌", "Use OutroKit from your agent",
                "Connect your agent to transcribe an episode, prepare captions, or generate titles and YouTube chapters. Find setup steps in the Agents guide at outrokit.com, or start the server with 'outrokit mcp'.")
        ]),
        new(Version: "2.0.1",
        [
            new("🔌", "Works with the latest Copilot CLI",
                "OutroKit now runs on the Microsoft Copilot SDK 2.0, so it connects to current Copilot CLI releases again instead of failing with a protocol version error. If your Copilot CLI is too old, OutroKit now tells you to run 'copilot update'.")
        ]),
        new(Version: "1.8.1",
        [
            new("⏱️", "Captions stay in sync when people talk over each other",
                "Converting a Zencastr transcript to SRT now keeps every caption on its own timestamp. Turns listed slightly out of order no longer push later captions late, and turns that start at the same moment share one caption. Short replies such as \"Like this\" are also kept instead of being dropped.")
        ]),
        new(Version: "1.8.0",
        [
            new("🤖", "Commands your agent can call",
                "Run metadata, transcription, caption checks and fixes, caption burns, and audio extraction or replacement straight from the command line without menu prompts. Use outrokit --help for the commands; they return JSON, keep settings unchanged, and protect your original files."),
            new("📦", "Agent skills included",
                "The NuGet package includes skills that teach your coding agent how to call OutroKit for episode metadata, YouTube chapters, captions, and audio workflows. See Agent skills in the package README to enable them in your repository; starting the app without a subcommand still opens the usual menus."),
            new("🎵", "Replace a video's audio",
                "Choose Replace Audio in Video from the main menu to optionally save the original audio, select a processed replacement track, and export a new MP4 without re-encoding the picture. Every file prompt can be backed out of, and a summary at the end shows the files used, the resolution, and the new video's length and size."),
            new("📂", "Cancel or switch drives while picking files",
                "Choose Cancel, leave a typed path blank, or cancel the browser to return to your current task. The file browser also lists available drives, so you can switch drives without typing a path.")
        ]),
        new(Version: "1.7.0",
        [
            new("💾", "Choose what to save",
                "Save Results now lets you choose individual titles, descriptions, chapters, SRT subtitles, or the manifest, or save Everything at once. The suggested folder is next to your transcript unless you have set a different Output Directory in Settings."),
            new("🧹", "Auto-fix SRT captions",
                "Choose Auto Fix SRT from the main menu to check an SRT file and apply safe readability fixes. The corrected captions are saved to a separate file, leaving your original unchanged."),
            new("📝", "Choose which descriptions to generate",
                "Generating descriptions now starts with a checklist of Short, Medium, and Long, so you can generate just the one you need instead of all three. Generate All asks the same question up front, and your choice is remembered for the rest of the session."),
            new("✨", "A shorter What's New",
                "What's New on the main menu keeps full details for the newest release and shows only feature titles for older releases, so you can quickly catch up.")
        ]),
        new(Version: "1.6.0",
        [
            new("✅", "Caption quality checks",
                "Before burning captions into a video, OutroKit checks timing, overlaps, duration, line length, line count, and reading speed. It can safely fix common SRT and WebVTT issues in a temporary copy, so your original captions stay unchanged."),
            new("🎨", "Four caption appearances",
                "Choose Classic Outline, Contrast Panel, Bold Impact, or Clean Shadow each time you burn captions into a video. Set your preferred appearance under Settings → Caption Settings.")
        ]),
        new(Version: "1.5.0",
        [
            new("📼", "Now called OutroKit",
                "Podcast Metadata Generator is now OutroKit, with a new look and a home at outrokit.com. It works the same for podcasts and videos alike. The package has a new name too: start it with dnx OutroKit, or run dotnet tool install -g OutroKit and then outrokit. The old package still works and shows how to switch, and your settings carry over."),
            new("📦", "A much smaller download",
                "OutroKit no longer carries its own copy of the Copilot runtime, so the download is about 11 MB, down from more than 100 MB. It uses the GitHub Copilot CLI installed on your computer, which every system now needs. If the app cannot find it, it shows how to install it."),
            new("🔥", "Burn captions into video",
                "Pick a video and a captions file (.srt, .vtt, .ass, or .ssa) from Burn Captions into Video on the main menu and get a new video with the captions drawn into the picture. You confirm the text size and position each time; set your defaults under Settings → Caption Settings. This needs an ffmpeg that includes libass, such as Homebrew's ffmpeg-full, and the app tells you if yours does not. For captions in another format, or that need more work first, try captionstack.app."),
            new("🤖", "Change Model no longer crashes",
                "Settings → Change Model used to close the app when Copilot offered two models with the same name, such as Auto. The list now opens, and models that share a name show their id so you can tell them apart.")
        ]),
        new(Version: "1.4.0",
        [
            new("🎧", "Transcribe video and audio files",
                "Load a video (.mp4, .mov, .mkv, and more) or audio file (.mp3, .wav) and get an SRT transcript made locally with ffmpeg and Whisper, ready for titles, descriptions, and chapters. Choose a model under Settings → Transcription Settings. Ctrl+C cancels a transcription or model download and returns to the menu."),
            new("🎨", "Title styles",
                "Choose a style each time you generate titles: Balanced, Descriptive, Curiosity Hook, Question, How-To, Playful, Professional, SEO Keywords, or Mixed Variety. Set your default under Settings → Generation Settings → Title Settings."),
            new("📋", "Copy to clipboard",
                "Copy the selected title, all titles, a description, chapters, or everything when a generation finishes, or any time from the main menu. Results are also printed unwrapped so they select cleanly in the terminal."),
            new("🔐", "Permission prompts",
                "When Copilot asks for permission during a generation, you choose whether to approve or deny it instead of the request failing."),
            new("🤖", "Copilot SDK 1.0 and a new default model",
                "Runs on the generally available GitHub Copilot SDK (1.0.16) and uses gpt-6-luna when no model has been chosen. Change it under Settings → Change Model.")
        ])
    ];
}
