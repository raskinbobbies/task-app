using System.Text;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Extraction.Bench;

/// <summary>
/// Deterministic and optional live-model evaluator for <see cref="SentItemsEvalCorpus"/>.
/// Runs with zero model loading by default (<c>ExtractionBench --sent-quality</c>), and optionally evaluates
/// against a real GGUF model when a model path is passed (<c>ExtractionBench --sent-quality model.gguf [--cpu]</c>).
/// </summary>
public static class SentItemsEvalRunner
{
    public const string Usage =
        "usage: ExtractionBench --sent-quality [model.gguf] [--cpu] [--show]\n"
        + "  Without model.gguf: runs the deterministic corpus (grounding, prompt/classifier wiring, parser resilience).\n"
        + "  With model.gguf: also runs live-model Sent extraction & update classification against the corpus.";

    public sealed record CaseOutcome(string Id, string Suite, string Category, bool Passed, string Detail);

    public sealed record SentItemsEvalReport(string Mode, IReadOnlyList<CaseOutcome> Outcomes)
    {
        public int GroundingPassed => Outcomes.Count(o => o.Suite == "grounding" && o.Passed);
        public int GroundingTotal => Outcomes.Count(o => o.Suite == "grounding");
        public int UpdatePassed => Outcomes.Count(o => o.Suite == "update" && o.Passed);
        public int UpdateTotal => Outcomes.Count(o => o.Suite == "update");
        public int ParserPassed => Outcomes.Count(o => o.Suite == "parser" && o.Passed);
        public int ParserTotal => Outcomes.Count(o => o.Suite == "parser");
        public int PassedCount => Outcomes.Count(o => o.Passed);
        public int TotalCount => Outcomes.Count;
        public bool AllPassed => PassedCount == TotalCount;

        public string FormatReport(bool showAll = false)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"== sent-quality | {Mode} | {PassedCount}/{TotalCount} passed");
            sb.AppendLine($"  grounding: {GroundingPassed}/{GroundingTotal}");
            sb.AppendLine($"  update:    {UpdatePassed}/{UpdateTotal}");
            sb.AppendLine($"  parser:    {ParserPassed}/{ParserTotal}");
            foreach (var o in Outcomes.Where(o => showAll || !o.Passed))
                sb.AppendLine($"  [{(o.Passed ? "PASS" : "FAIL")}] {o.Id,-4} {o.Suite,-10} {o.Category,-24} {o.Detail}");
            return sb.ToString();
        }
    }

    private static readonly ExtractorOptions DefaultOptions = new()
    {
        ModelPath = "unused.gguf",
        OwnerName = SentItemsEvalCorpus.OwnerName,
        OwnerAddresses = [SentItemsEvalCorpus.OwnerAddress],
        DueDates = new() { TimeZone = TimeZoneInfo.Utc },
    };

    public static async Task<SentItemsEvalReport> EvaluateDeterministicAsync(CancellationToken ct = default)
    {
        var outcomes = new List<CaseOutcome>(SentItemsEvalCorpus.TotalCases);
        foreach (var c in SentItemsEvalCorpus.GroundingCases) outcomes.Add(EvaluateGroundingCase(c));
        foreach (var c in SentItemsEvalCorpus.UpdateCases)
            outcomes.Add(await EvaluateUpdateCaseAsync(c, new ScriptedGenerator(c.SimulatedModelOutput), ct).ConfigureAwait(false));
        foreach (var c in SentItemsEvalCorpus.ParseCases)
            outcomes.Add(await EvaluateParseCaseAsync(c, ct).ConfigureAwait(false));
        return new SentItemsEvalReport("deterministic", outcomes);
    }

    public static async Task<SentItemsEvalReport> EvaluateLiveAsync(
        LlamaAskExtractor extractor, ITextGenerator generator, CancellationToken ct = default)
    {
        var outcomes = new List<CaseOutcome>(SentItemsEvalCorpus.TotalCases);
        foreach (var c in SentItemsEvalCorpus.GroundingCases)
        {
            var raw = c.ToMessage();
            var res = await extractor.ExtractAsync(raw with { Body = BodyCleaner.CleanSent(raw.Body, plainText: false) }, ct).ConfigureAwait(false);
            var actual = res.Asks.Select(a => a.AskedOf ?? "").ToList();
            var ok = c.ExpectedAskedOf.Length == 0
                ? actual.Count == 0
                : c.ExpectedAskedOf.All(exp => actual.Any(a => Eval.SentRunner.AskedOfMatches(exp, a)));
            outcomes.Add(new CaseOutcome(c.Id, "grounding", c.Category, ok,
                ok ? "ok" : $"got [{string.Join(", ", actual)}], want [{string.Join(", ", c.ExpectedAskedOf)}]"));
        }
        foreach (var c in SentItemsEvalCorpus.UpdateCases)
            outcomes.Add(await EvaluateUpdateCaseAsync(c, generator, ct).ConfigureAwait(false));
        foreach (var c in SentItemsEvalCorpus.ParseCases)
            outcomes.Add(await EvaluateParseCaseAsync(c, ct).ConfigureAwait(false));
        return new SentItemsEvalReport("live", outcomes);
    }

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        string? model = null;
        bool cpu = false, show = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--sent-quality": break;
                case "--cpu": cpu = true; break;
                case "--show": show = true; break;
                case var a when !a.StartsWith("--") && model is null: model = a; break;
                default: error.WriteLine($"unexpected argument: {arg}\n{Usage}"); return 2;
            }
        }

        if (model is null)
        {
            var report = await EvaluateDeterministicAsync(ct).ConfigureAwait(false);
            output.Write(report.FormatReport(show));
            return report.AllPassed ? 0 : 1;
        }
        if (!File.Exists(model)) { error.WriteLine($"No model file at {model}.\n{Usage}"); return 2; }

        var opts = new ExtractorOptions
        {
            ModelPath = model, OwnerName = SentItemsEvalCorpus.OwnerName,
            OwnerAddresses = [SentItemsEvalCorpus.OwnerAddress], DueDates = new() { TimeZone = TimeZoneInfo.Utc },
            Backend = cpu ? LlamaBackendPreference.Cpu : LlamaBackendPreference.Auto, GpuLayerCount = cpu ? 0 : 99,
        };
        using var gen = new LlamaTextGenerator(opts);
        var live = await EvaluateLiveAsync(new LlamaAskExtractor(gen, opts), gen, ct).ConfigureAwait(false);
        output.Write(live.FormatReport(show));
        return live.AllPassed ? 0 : 1;
    }

    private static CaseOutcome EvaluateGroundingCase(SentItemsEvalCorpus.GroundingCase c)
    {
        var msg = c.ToMessage();
        string[] owners = [SentItemsEvalCorpus.OwnerName], addrs = [SentItemsEvalCorpus.OwnerAddress];
        var errors = new List<string>();

        if (c.ExpectGroupPart && !SentAddressedLines.Read(msg, owners, addrs).Any(p => p.IsGroup))
            errors.Add("expected an IsGroup part");

        var baseReq = ExtractionPrompt.Sent(msg, DefaultOptions);
        if (c.ExpectOmittedFromPromptHeader && c.ExpectedHintContains is not null
            && baseReq.User.Contains(c.ExpectedHintContains, StringComparison.Ordinal))
            errors.Add("recipient beyond 8-cap appeared in base prompt header");

        var hint = SentAddressedLines.Hint(msg, owners, addrs);
        var hinted = SentAddressedLines.WithHint(baseReq, msg, DefaultOptions);
        var fence = hinted.User.IndexOf(ExtractionPrompt.FenceOpen, StringComparison.Ordinal);
        if (c.ExpectedHintContains is null)
        {
            if (hint is not null) errors.Add($"expected null hint, got '{hint}'");
            if (hinted.User != baseReq.User) errors.Add("WithHint modified request");
        }
        else
        {
            if (hint is null || !hint.Contains(c.ExpectedHintContains, StringComparison.Ordinal))
                errors.Add($"hint '{hint ?? "<null>"}' missing '{c.ExpectedHintContains}'");
            if (fence < 0 || !hinted.User[..fence].Contains(c.ExpectedHintContains, StringComparison.Ordinal))
                errors.Add("WithHint did not place hint before message fence");
            if (CountOccurrences(hint ?? "", c.ExpectedHintContains) != 1)
                errors.Add("expected deduplicated recipient once in hint");
        }

        var simulated = c.SimulatedAsks
            .Select((a, i) => new ExtractedAsk($"{c.Id}#{i + 1}", true, a.Summary, null, null, Effort.Unknown, 0.9, a.RawAskedOf))
            .ToList();
        var actual = SentAddressedLines.GroundAskedOf(simulated, msg, owners, addrs).Select(a => a.AskedOf ?? "").ToList();
        if (!actual.SequenceEqual(c.ExpectedAskedOf, StringComparer.Ordinal))
            errors.Add($"AskedOf [{string.Join(", ", actual)}] != [{string.Join(", ", c.ExpectedAskedOf)}]");

        var allRecipients = msg.To.Concat(msg.Cc).ToList();
        foreach (var who in actual.Where(w => w.Length > 0))
            if (AskedOfMatch.Recipient(who, allRecipients, owners, addrs) is null)
                errors.Add($"AskedOfMatch failed to resolve '{who}'");

        return new CaseOutcome(c.Id, "grounding", c.Category, errors.Count == 0, errors.Count == 0 ? "ok" : string.Join("; ", errors));
    }

    private static async Task<CaseOutcome> EvaluateUpdateCaseAsync(
        SentItemsEvalCorpus.UpdateCase c, ITextGenerator generator, CancellationToken ct)
    {
        var errors = new List<string>();
        string sentTo = string.Join("; ", c.SentTo), sentCc = string.Join("; ", c.SentCc);
        var req = SentUpdatePrompt.Build(c.TaskTitle, c.SentSubject, sentTo, c.SentBody, sentCc);

        if (!req.User.StartsWith(SentUpdatePrompt.FenceOpen + "\n", StringComparison.Ordinal)
            || !req.User.EndsWith("\n" + SentUpdatePrompt.FenceClose, StringComparison.Ordinal))
            errors.Add("prompt fences malformed");
        if (c.ExpectCcInPrompt != req.User.Contains("\nCc: ", StringComparison.Ordinal))
            errors.Add(c.ExpectCcInPrompt ? "expected Cc line in prompt" : "unexpected Cc line in prompt");
        if (c.ExpectNoFenceLeak && (CountOccurrences(req.User, SentUpdatePrompt.FenceOpen) != 1
            || CountOccurrences(req.User, SentUpdatePrompt.FenceClose) != 1
            || req.User.Contains("<|im_end|>", StringComparison.Ordinal)))
            errors.Add("prompt leaked fence or control token");

        var result = await new SentUpdateClassifier(() => generator)
            .ClassifyAsync(c.TaskTitle, c.SentSubject, sentTo, c.SentBody, sentCc, ct).ConfigureAwait(false);
        if (result.Outcome != SentUpdateOutcome.Ok || result.Status != c.ExpectedStatus)
            errors.Add($"got ({result.Outcome}, {result.Status}), want (Ok, {c.ExpectedStatus})");
        if (result.Status == SentUpdateStatus.None && result.Summary is not null)
            errors.Add($"expected null summary for None, got '{result.Summary}'");
        if (result.Outcome == SentUpdateOutcome.Ok && ApplyTransition(c, result) is var final && final != c.ExpectedFinalProgress)
            errors.Add($"final progress {final} != {c.ExpectedFinalProgress}");

        return new CaseOutcome(c.Id, "update", c.Category, errors.Count == 0, errors.Count == 0 ? "ok" : string.Join("; ", errors));
    }

    private static TaskProgress ApplyTransition(SentItemsEvalCorpus.UpdateCase c, SentUpdateResult result)
    {
        using var store = TaskStore.InMemory();
        var svc = new TaskService(store, new CoreOptions
            { OfferDoneOnReply = true, TrackWaiting = true, OwnerAddresses = [SentItemsEvalCorpus.OwnerAddress] },
            new FixedClock(SentItemsEvalCorpus.BaseTime));
        var conv = "conv-" + c.Id;
        var incoming = new SourceMessage("in-" + c.Id, SourceKind.Email, "Alice Park", "alice.park@example.com",
            [SentItemsEvalCorpus.OwnerName], [], c.SentSubject, "Please handle this.", SentItemsEvalCorpus.BaseTime.AddHours(-2), conv);
        var task = svc.Ingest(incoming, new ExtractedAsk(incoming.SourceId, true, c.TaskTitle, "Alice Park", null, Effort.Quick, 0.95)).Task!;
        if (c.InitialProgress != TaskProgress.None) svc.SetProgress(task.Id, c.InitialProgress);

        var sent = new SourceMessage(c.Id, SourceKind.Sent, SentItemsEvalCorpus.OwnerName, SentItemsEvalCorpus.OwnerAddress,
            c.SentTo, c.SentCc, c.SentSubject, c.SentBody, SentItemsEvalCorpus.BaseTime, conv);
        var isForward = ReplyRules.IsForward(sent.Subject);
        var next = result.Status switch
        {
            SentUpdateStatus.InProgress when !isForward => TaskProgress.InProgress,
            SentUpdateStatus.Waiting => TaskProgress.Waiting,
            _ => (TaskProgress?)null,
        };
        svc.ApplySentUpdate(task.Id, sent, next, isForward && result.Status != SentUpdateStatus.Waiting ? null : result.Summary);
        return store.Get(task.Id)!.Progress;
    }

    private static async Task<CaseOutcome> EvaluateParseCaseAsync(SentItemsEvalCorpus.ParseCase c, CancellationToken ct)
    {
        var res = await new SentUpdateClassifier(() => new ScriptedGenerator(c.RawOutput))
            .ClassifyAsync("Task", "Re: Task", "Carol Lin", "Update", cancellationToken: ct).ConfigureAwait(false);
        var errors = new List<string>();
        if (res.Outcome != c.ExpectedOutcome) errors.Add($"outcome {res.Outcome} != {c.ExpectedOutcome}");
        if (c.ExpectedOutcome == SentUpdateOutcome.Ok)
        {
            if (res.Status != c.ExpectedStatus) errors.Add($"status {res.Status} != {c.ExpectedStatus}");
            if (c.CheckClamped)
            {
                if (string.IsNullOrEmpty(res.Summary) || res.Summary.Length > SentUpdatePrompt.MaxSummaryChars
                    || res.Summary.Contains('\n') || res.Summary.Contains('\t'))
                    errors.Add($"summary not clamped/single-line: len={res.Summary?.Length ?? 0}");
            }
            else if (res.Summary != c.ExpectedSummary)
                errors.Add($"summary '{res.Summary ?? "<null>"}' != '{c.ExpectedSummary ?? "<null>"}'");
        }
        return new CaseOutcome(c.Id, "parser", c.Category, errors.Count == 0, errors.Count == 0 ? "ok" : string.Join("; ", errors));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var idx = 0; (idx = text.IndexOf(value, idx, StringComparison.Ordinal)) >= 0; idx += value.Length) count++;
        return count;
    }

    private sealed class ScriptedGenerator(string reply) : ITextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new GenerationResult(reply));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
