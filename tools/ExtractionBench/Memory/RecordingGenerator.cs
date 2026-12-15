namespace TaskApp.Extraction.Bench;

/// <summary>Passes calls on and keeps what the generator answered, for the report (fictional text only).</summary>
internal sealed class RecordingGenerator(ITextGenerator inner) : ITextGenerator
{
    private readonly List<string> _answers = [];
    public IReadOnlyList<string> Answers => _answers;

    public async Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
    {
        var result = await inner.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
        _answers.Add(result.Text);
        return result;
    }
}
