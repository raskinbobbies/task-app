using Microsoft.Extensions.Logging;

namespace TaskApp.Extraction;

public sealed class ExtractorOptions
{
    /// <summary>Path to the GGUF file (see <see cref="ModelInstaller"/>).</summary>
    public required string ModelPath { get; init; }

    /// <summary>How the prompt refers to the owner ("Decide whether the message asks Alex ...").</summary>
    public string OwnerName { get; init; } = "the owner";

    /// <summary>Other names people use for the owner (a nickname, initials). The prompt lists them once.</summary>
    public IReadOnlyList<string> OwnerAliases { get; init; } = [];

    /// <summary>The owner's mail addresses. Sent mail: a To or Cc recipient at one of them is never the person asked.</summary>
    public IReadOnlyList<string> OwnerAddresses { get; init; } = [];

    /// <summary>Limit per model call (a Teams digest makes one call per chat message). On timeout the message comes
    /// back as <c>RetryLater</c>.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a message may wait for the model while other messages run, before it comes back as
    /// <c>RetryLater</c>. Separate from <see cref="Timeout"/>, which starts once the model is free.</summary>
    public TimeSpan QueueTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long one Teams digest may take in all (its waits for the model included). Checked between chat
    /// messages: once it has passed, the chats read so far count and the rest are named in the result's note, so a
    /// huge digest or a slow model can't hold the worker for long. The chat in progress still finishes.</summary>
    public TimeSpan DigestBudget { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Model context in tokens. 4096 fits a trimmed email plus the prompt with room to spare.</summary>
    public uint ContextSize { get; init; } = 4096;

    /// <summary>Body characters sent to the model after quoted history is removed (~4 chars per token). If the prompt
    /// still overflows <see cref="ContextSize"/> the body is cut further and retried once.</summary>
    public int MaxBodyChars { get; init; } = 6000;

    /// <summary>Free the model (weights and context, about 3 GB on the CPU backend) after this long with no model call;
    /// the next call loads it again, which takes a few seconds. Null or zero keeps it loaded for good.</summary>
    public TimeSpan? UnloadAfterIdle { get; init; } = DefaultUnloadAfterIdle;

    public static readonly TimeSpan DefaultUnloadAfterIdle = TimeSpan.FromMinutes(5);

    /// <summary>Layers to offload to the GPU (Metal/Vulkan). Ignored on the CPU backend. 0 forces CPU work.</summary>
    public int GpuLayerCount { get; init; } = 99;

    /// <summary>CPU threads; null lets llama.cpp choose.</summary>
    public int? Threads { get; init; }

    /// <summary>Owner time zone, end-of-day time and numeric date order used to turn due phrases into times.</summary>
    public DueDateOptions DueDates { get; init; } = new();

    public LlamaBackendPreference Backend { get; init; } = LlamaBackendPreference.Auto;

    /// <summary>Where <see cref="ModelLoadMarker"/> keeps its file; null turns the crash fallback off.</summary>
    public string? LoadMarkerPath { get; init; }

    /// <summary>Local log (never uploaded). Gets one line at Information when the model has loaded:
    /// backend, GPU layers and load time.</summary>
    public ILogger? Logger { get; init; }
}
