namespace TaskApp.Extraction;

/// <summary>
/// Classifies an owner's sent reply against an open task using Task's shared local <see cref="ITextGenerator"/>.
/// Always non-blocking and resident-only (<c>requireResident: true</c> on <see cref="ITryTextGenerator"/>): backs off
/// immediately when <see cref="IBusyGuard"/> is active, when the inference lock is held, or when the model is unloaded.
/// </summary>
public sealed class SentUpdateClassifier : ISentUpdateClassifier
{
    private readonly Func<ITextGenerator?> _getGenerator;
    private readonly IBusyGuard? _busyGuard;

    public SentUpdateClassifier(Func<ITextGenerator?> getGenerator, IBusyGuard? busyGuard = null)
    {
        _getGenerator = getGenerator;
        _busyGuard = busyGuard;
    }

    public async Task<SentUpdateResult> ClassifyAsync(
        string taskTitle,
        string sentSubject,
        string sentTo,
        string sentBody,
        string? sentCc = null,
        CancellationToken cancellationToken = default)
    {
        if (_busyGuard?.IsBusy() == true)
            return new SentUpdateResult(SentUpdateOutcome.Busy);

        var generator = _getGenerator();
        if (generator is null)
            return new SentUpdateResult(SentUpdateOutcome.ModelUnavailable);

        var request = SentUpdatePrompt.Build(taskTitle, sentSubject, sentTo, sentBody, sentCc);

        GenerationResult output;
        if (generator is ITryTextGenerator tryGenerator)
        {
            var result = await tryGenerator
                .TryGenerateAsync(request, requireResident: true, cancellationToken)
                .ConfigureAwait(false);
            if (result.Status == TryGenerateStatus.Busy)
                return new SentUpdateResult(SentUpdateOutcome.Busy);
            if (result.Status != TryGenerateStatus.Ok || result.Result is null)
                return new SentUpdateResult(SentUpdateOutcome.ModelUnavailable);
            output = result.Result;
        }
        else
        {
            if (generator is IResidentModel { IsResident: false })
                return new SentUpdateResult(SentUpdateOutcome.ModelUnavailable);
            try
            {
                output = await generator.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (ModelLoadException)
            {
                return new SentUpdateResult(SentUpdateOutcome.ModelUnavailable);
            }
            catch (ObjectDisposedException)
            {
                return new SentUpdateResult(SentUpdateOutcome.ModelUnavailable);
            }
            catch (TimeoutException)
            {
                return new SentUpdateResult(SentUpdateOutcome.Busy);
            }
        }

        return SentUpdatePrompt.Parse(output.Text);
    }
}
