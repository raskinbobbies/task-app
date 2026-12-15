using System.Text;
using TaskApp.Core;

namespace TaskApp.Extraction.Bench;

/// <summary>
/// A deterministic stand-in for the model (<c>--fake-model</c>), so the replay and the report run without one. It
/// reads the prompt's task lines like the real thing and answers with the content words two or more tasks from two or
/// more senders share, as <c>work</c> notes (at most 2 a batch). It is no measure of anything: the code checks still
/// run on what it says.
/// </summary>
internal sealed class FakeReflectGenerator : ITextGenerator
{
    private readonly List<string> _prompts = [];

    /// <summary>Every user prompt received, in order (fictional text only).</summary>
    public IReadOnlyList<string> Prompts => _prompts;

    public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
    {
        _prompts.Add(request.User);
        // "t3 | done | - | from c2 | Draft pricing proposal for Northgate Logistics"
        var rows = request.User.Split('\n').Select(l => l.Split(" | ", 5)).Where(p => p.Length == 5 && p[0].StartsWith('t'))
            .Select(p => (Id: p[0], Sender: p[3], Words: ReflectCheck.ContentWords(p[4]).Distinct().ToList())).ToList();
        var notes = rows.SelectMany(r => r.Words).Distinct()
            .Select(w => (Word: w, With: rows.Where(r => r.Words.Contains(w)).ToList()))
            .Where(x => x.With.Count >= 2 && x.With.Select(r => r.Sender).Distinct().Count() >= 2)
            .OrderByDescending(x => x.With.Count).ThenBy(x => x.Word, StringComparer.Ordinal).Take(2)
            .Select(x => $$"""{"kind":"work","topic":"{{x.Word}}","tasks":[{{string.Join(",", x.With.Take(ReflectBatch.MaxTasks).Select(r => $"\"{r.Id}\""))}}]}""");
        return Task.FromResult(new GenerationResult($$"""{"notes":[{{string.Join(",", notes)}}]}"""));
    }
}
