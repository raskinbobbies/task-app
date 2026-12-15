using TaskApp.Extraction;

namespace TaskApp.Speech;

/// <summary>The whisper.cpp model, pinned like the extraction models. Install it with <see cref="ModelInstaller"/>.</summary>
public static class SpeechModelCatalog
{
    private const string WhisperCppRevision = "5359861c739e955e79d9a303bcbc70fb988958b1";

    /// <summary>English-only Whisper small (488 MB). See docs/MODEL.md "Speech model".</summary>
    public static readonly ModelSpec WhisperSmallEn = new(
        "whisper-small-en",
        "ggml-small.en.bin",
        new Uri($"https://huggingface.co/ggerganov/whisper.cpp/resolve/{WhisperCppRevision}/ggml-small.en.bin"),
        "c6138d6d58ecc8322097e0f987c32f1be8bb0a18532a3f88f734d1bbf9c41e5d",
        487_614_201,
        "MIT");

    public static ModelSpec Default => WhisperSmallEn;
}
