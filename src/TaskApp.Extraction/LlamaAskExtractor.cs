using TaskApp.Core;

namespace TaskApp.Extraction;

/// <summary>
/// On-device ask extraction with a local GGUF model. The model only labels and copies text (grammar-constrained
/// JSON); dates are resolved in code. Unreadable model output is "no asks". A timeout or a model failure is
/// <see cref="ExtractionStatus.RetryLater"/>, so the message is not lost. A message that can't fit the model context
/// even after shortening is <see cref="ExtractionStatus.Failed"/>, and so is an answer cut off at the token cap:
/// generation is deterministic (temperature 0), so a retry would be cut at the same place forever, and "not an
/// ask" would hide the message; Failed keeps it visible to the owner. Never throws for a bad message.
/// Options are read at the start of each message, so a changed owner name or end-of-day time applies to the next one.
/// </summary>
public sealed class LlamaAskExtractor : IAskExtractor, IGeneratorSource, IExtractionStatsSource, IDisposable
{
    private readonly ITextGenerator _generator;
    private readonly Func<ExtractorOptions> _current;
    private readonly TimeProvider _clock;
    private readonly Func<WorkContext?>? _workContext;
    private readonly Dictionary<string, int> _strikes = [];
    private readonly object _statsGate = new();
    private ExtractionStats? _lastStats;

    /// <summary>How many times one message may time out in generation or make the model throw before it is
    /// <see cref="ExtractionStatus.Failed"/> instead of <see cref="ExtractionStatus.RetryLater"/>. Those are
    /// problems with this message (the same input gives the same result), unlike waiting behind other messages,
    /// which is never counted. One more than the pipeline's <c>MaxAttempts</c> (5), which doesn't count a message's
    /// first miss: lower, and this cap fails a mail after a few slow minutes before the pipeline's rules apply.</summary>
    public const int MaxTriesPerMessage = 6;

    public LlamaAskExtractor(ITextGenerator generator, ExtractorOptions options, WorkContext? workContext = null)
        : this(generator, () => options, workContext: workContext is null ? null : () => workContext) { }

    /// <param name="options">Called once per message. Only the prompt, limits and due-date settings can change;
    /// the model settings (path, context size, backend) are fixed when the generator is made.</param>
    /// <param name="clock">Measures <see cref="ExtractorOptions.DigestBudget"/>; the system clock when null.</param>
    /// <param name="workContext">Optional work-memory snapshot read once per message and injected into incoming prompts.</param>
    public LlamaAskExtractor(ITextGenerator generator, Func<ExtractorOptions> options, TimeProvider? clock = null,
        Func<WorkContext?>? workContext = null)
    {
        _generator = generator;
        _current = options;
        _clock = clock ?? TimeProvider.System;
        _workContext = workContext;
    }

    /// <summary>Loads the model at <see cref="ExtractorOptions.ModelPath"/>. Takes a few seconds and ~3 GB of RAM.</summary>
    public static LlamaAskExtractor Load(ExtractorOptions options) => Load(() => options);

    /// <summary>As <see cref="Load(ExtractorOptions)"/>, reading the options again for each message.</summary>
    public static LlamaAskExtractor Load(Func<ExtractorOptions> options, Func<WorkContext?>? workContext = null) =>
        new(new GatedTextGenerator(new LlamaTextGenerator(options())), options, workContext: workContext);

    public ITextGenerator Generator => _generator;

    /// <summary>The native backend, when the generator is llama.cpp (for an About line).</summary>
    public LlamaBackendInfo? Backend => (GatedTextGenerator.Unwrap(_generator) as LlamaTextGenerator)?.Backend;

    /// <summary>
    /// Every ask in the message. A Teams digest is split into its chat messages and each is read on its own (ask ids
    /// "&lt;SourceId&gt;#&lt;chat number&gt;"); other kinds hold zero or one ask. A chat that can't fit the context or
    /// times out in generation is skipped and named in the note, and so are the chats left when
    /// <see cref="ExtractorOptions.DigestBudget"/> runs out: the asks already found are never thrown away for them.
    /// Caller cancellation throws; nothing else does.
    /// </summary>
    public async Task<ExtractionResult> ExtractAsync(SourceMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var options = _current();
            var tally = new Tally();
            try
            {
                var result = await ExtractAsync(message, options, new DueDateResolver(options.DueDates), tally, cancellationToken).ConfigureAwait(false);
                return CapRetries(message, result);
            }
            finally
            {
                lock (_statsGate) _lastStats = tally.Calls > 0 ? new ExtractionStats(tally.ModelTime, tally.PromptTokens, tally.OutputTokens, tally.Wait, tally.TimedOut) : null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The options or the answer failed in a way nothing above expected. Same result next time, so not RetryLater.
            return new ExtractionResult(message.SourceId, ExtractionStatus.Failed, [], $"extraction failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public ExtractionStats? TakeStats()
    {
        lock (_statsGate)
        {
            var stats = _lastStats;
            _lastStats = null;
            return stats;
        }
    }

    /// <summary>What one message's model calls added up to (a digest has one call per chat).</summary>
    private sealed class Tally
    {
        public int Calls, PromptTokens, OutputTokens;
        public TimeSpan ModelTime, Wait;
        public bool TimedOut;
    }

    private async Task<ExtractionResult> ExtractAsync(
        SourceMessage message, ExtractorOptions options, DueDateResolver dates, Tally tally, CancellationToken cancellationToken)
    {
        if (message.Kind == SourceKind.Sent)
        {
            var sent = await GenerateAsync(options, max => SentAddressedLines.WithHint(ExtractionPrompt.Sent(message, options, max), message, options), message.Body, tally, cancellationToken).ConfigureAwait(false);
            if (sent.Failure is { } f)
                return f.Result(message);
            var ownerNames = (options.OwnerAliases ?? []).Append(options.OwnerName).ToList();
            var parsed = ExtractionParser.ParseSent(sent.Output!, message, dates, ownerNames, options.OwnerAddresses);
            return Completed(message, SentAddressedLines.GroundAskedOf(parsed, message, ownerNames, options.OwnerAddresses));
        }

        var context = _workContext?.Invoke();

        if (message.Kind != SourceKind.TeamsDigest)
        {
            var single = await GenerateAsync(options, max => ExtractionPrompt.WithWorkContext(
                AddressedLines.WithHint(ExtractionPrompt.Single(message, options, max), message, options),
                message, options, context), message.Body, tally, cancellationToken).ConfigureAwait(false);
            if (single.Failure is { } f)
                return f.Result(message);
            return Completed(message, ExtractionParser.ParseSingle(single.Output!, message, dates) is { IsAsk: true } ask
                && !ForSomeoneElse(ask, message, options)
                ? [NotFromOwner(ask, options, message.Kind == SourceKind.Email ? message.From : null)] : []);
        }

        var chats = TeamsDigest.Split(message.Body);
        if (chats.Count == 0)
        {
            // Not in the usual digest layout: read it whole.
            var whole = await GenerateAsync(options, max => ExtractionPrompt.Digest(message, options, context, max), message.Body, tally, cancellationToken).ConfigureAwait(false);
            return whole.Failure is { } f ? f.Result(message)
                : Completed(message, ExtractionParser.ParseDigest(whole.Output!, message, dates).Select(a => NotFromOwner(a, options, null)).ToList());
        }

        var asks = new List<ExtractedAsk>();
        var skipped = new List<string>();
        var (read, timedOut, started) = (0, false, _clock.GetTimestamp());
        foreach (var chat in chats)
        {
            if (chat.Index > 1 && _clock.GetElapsedTime(started) >= options.DigestBudget)
            {
                // Keep what is done; a retry would start again from the first chat and run out at the same place.
                var rest = chat.Index == chats.Count ? $"chat {chat.Index}" : $"chats {chat.Index} to {chats.Count}";
                skipped.Add($"{rest} of {chats.Count}: not read, the digest took over {options.DigestBudget.TotalMinutes:0.#} minutes");
                break;
            }
            var run = await GenerateAsync(options, max => ExtractionPrompt.Chat(message, chat, options, context, max), chat.Text, tally, cancellationToken).ConfigureAwait(false);
            if (run.Failure is { Status: ExtractionStatus.Failed, CutOff: false } or { TimedOut: true })
            {
                // This chat can never fit, or is too slow for the model; the others still count.
                skipped.Add($"chat {chat.Index} of {chats.Count}: {run.Failure.Error}");
                timedOut |= run.Failure.TimedOut;
                continue;
            }
            if (run.Failure is { } f)
                return f.Result(message, $"chat {chat.Index} of {chats.Count}: ");
            var ask = ExtractionParser.ParseSingle(run.Output!, message, dates, $"{message.SourceId}#{chat.Index}", chat.Sender);
            read++;
            if (ask.IsAsk)
                asks.Add(NotFromOwner(ask, options, chat.Sender));
        }

        var note = skipped.Count == 0 ? null : string.Join("; ", skipped);
        if (read > 0)
            return new ExtractionResult(message.SourceId, ExtractionStatus.Completed, asks, note);
        // No chat could be read. If any only timed out, the model may just have been busy: try the digest again
        // (counted towards MaxTriesPerMessage). Otherwise none can ever fit.
        return new ExtractionResult(message.SourceId, timedOut ? ExtractionStatus.RetryLater : ExtractionStatus.Failed, [], (timedOut ? PerMessage : "") + note);
    }

    /// <summary>
    /// One model call. <see cref="ExtractorOptions.Timeout"/> covers the generation (the generator starts it once the
    /// model is free); <see cref="ExtractorOptions.QueueTimeout"/> on top bounds the wait behind other messages. If the
    /// prompt overflows the context, the body is cut to at most half its real length (less if the overflow is
    /// bigger) and retried once.
    /// </summary>
    private async Task<Run> GenerateAsync(
        ExtractorOptions options, Func<int, GenerationRequest> build, string body, Tally tally, CancellationToken cancellationToken)
    {
        var maxBodyChars = options.MaxBodyChars;
        for (var attempt = 0; ; attempt++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(options.QueueTimeout + options.Timeout);
            var meter = new GenerationMeter();
            try
            {
                var request = build(maxBodyChars) with { Timeout = options.Timeout, Meter = meter };
                var output = await _generator.GenerateAsync(request, limit.Token).ConfigureAwait(false);
                return ExtractionParser.IsCutOff(output)
                    ? new Run(null, new Failure(ExtractionStatus.Failed, $"the model's answer was cut off at {request.MaxTokens} tokens", CutOff: true))
                    : new Run(output.Text, null);
            }
            catch (UserTurnNotFoundException ex)
            {
                return new Run(null, new Failure(ExtractionStatus.Failed, ex.Message));
            }
            catch (PromptTooLongException ex) when (attempt == 0 && ex.AvailableTokens > 0)
            {
                var actual = Math.Min(ExtractionPrompt.TrimBody(body, maxBodyChars).Length, maxBodyChars);
                var scale = Math.Min(0.5, 0.8 * ex.AvailableTokens / ex.PromptTokens);
                maxBodyChars = Math.Max(1, (int)(actual * scale));
            }
            catch (PromptTooLongException ex)
            {
                return new Run(null, new Failure(ExtractionStatus.Failed, $"message too long for the model even after shortening ({ex.Message})"));
            }
            catch (TimeoutException)
            {
                tally.TimedOut = true;
                return new Run(null, new Failure(ExtractionStatus.RetryLater, $"timed out after {options.Timeout.TotalSeconds:F0} s", ThisMessage: true, TimedOut: true));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new Run(null, new Failure(ExtractionStatus.RetryLater,
                    $"timed out waiting for the model ({(options.QueueTimeout + options.Timeout).TotalSeconds:F0} s)"));
            }
            catch (ModelLoadException ex)
            {
                // Not this message's fault: the pipeline holds the queue (growing backoff) and every message waits.
                return new Run(null, new Failure(ExtractionStatus.RetryLater, $"waiting for the model: {ex.Message}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A model being unloaded is not this message's fault.
                return new Run(null, new Failure(ExtractionStatus.RetryLater, $"model error: {ex.GetType().Name}: {ex.Message}", ThisMessage: ex is not ObjectDisposedException));
            }
            finally
            {
                tally.Calls++;
                tally.ModelTime += meter.Generation;
                tally.Wait += meter.Wait;
                tally.PromptTokens += meter.PromptTokens;
                tally.OutputTokens += meter.OutputTokens;
            }
        }
    }

    /// <summary>A received mail's ask taken from lines addressed to someone else ("@Okafor, Daniel could you …")
    /// is that person's, not the owner's (<see cref="AddressedLines.ForSomeoneElse"/>).</summary>
    private static bool ForSomeoneElse(ExtractedAsk ask, SourceMessage message, ExtractorOptions options) =>
        message.Kind == SourceKind.Email
        && AddressedLines.ForSomeoneElse(ask.Summary, AddressedLines.Read(message.Body, AddressedLines.OwnerNames(options), message.To.Concat(message.Cc)));

    /// <summary>The model sometimes names the owner as the requester ("@Alex can you …"). The owner never asks
    /// themselves in someone else's message, so that becomes <paramref name="sender"/> (or nobody).</summary>
    private static ExtractedAsk NotFromOwner(ExtractedAsk ask, ExtractorOptions options, string? sender)
    {
        if (ask.Requester?.TrimStart('@').Trim() is not { Length: > 0 } requester)
            return ask;
        var owner = options.OwnerName.Trim();
        var isOwner = (options.OwnerAliases ?? []).Append(owner).Append(owner.Split(' ')[0])
            .Any(n => n.Trim().Equals(requester, StringComparison.OrdinalIgnoreCase));
        return isOwner ? ask with { Requester = sender } : ask;
    }

    private static ExtractionResult Completed(SourceMessage message, IReadOnlyList<ExtractedAsk> asks) =>
        new(message.SourceId, ExtractionStatus.Completed, asks);

    private sealed record Run(string? Output, Failure? Failure);

    /// <param name="CutOff">The answer hit the token cap. In a digest this fails the whole digest (a skipped chat
    /// would be a silently lost ask), unlike a chat too long for the context.</param>
    /// <param name="ThisMessage">A RetryLater caused by this message, counted towards <see cref="MaxTriesPerMessage"/>.</param>
    /// <param name="TimedOut">The generation itself ran out of time (not the wait for the model). In a digest only
    /// this chat is skipped.</param>
    private sealed record Failure(ExtractionStatus Status, string Error, bool CutOff = false, bool ThisMessage = false, bool TimedOut = false)
    {
        public ExtractionResult Result(SourceMessage message, string prefix = "") =>
            new(message.SourceId, Status, [], (ThisMessage ? PerMessage : "") + prefix + Error);
    }

    /// <summary>Starts the error of a RetryLater that counts towards <see cref="MaxTriesPerMessage"/>.</summary>
    public const string PerMessage = "this message: ";

    private ExtractionResult CapRetries(SourceMessage message, ExtractionResult result)
    {
        lock (_strikes)
        {
            if (result.Status != ExtractionStatus.RetryLater)
                _strikes.Remove(message.SourceId);
            if (result is not { Status: ExtractionStatus.RetryLater, Error: { } error } || !error.StartsWith(PerMessage, StringComparison.Ordinal))
                return result;
            if (_strikes.Count > 500)
                _strikes.Clear(); // old ids of messages that never came back
            var tries = _strikes[message.SourceId] = _strikes.GetValueOrDefault(message.SourceId) + 1;
            if (tries < MaxTriesPerMessage)
                return result;
            _strikes.Remove(message.SourceId);
            return result with { Status = ExtractionStatus.Failed, Error = $"gave up after {tries} tries; last: {error[PerMessage.Length..]}" };
        }
    }

    public void Dispose() => (_generator as IDisposable)?.Dispose();
}
