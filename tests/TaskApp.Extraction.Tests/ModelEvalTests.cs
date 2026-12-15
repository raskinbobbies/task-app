using TaskApp.Core;
using TaskApp.Extraction.Eval;
using Xunit.Abstractions;

namespace TaskApp.Extraction.Tests;

/// <summary>Runs only when TASK_MODEL_PATH points at a GGUF file. Slow: loads the model and runs the eval set.</summary>
public sealed class ModelFactAttribute : FactAttribute
{
    public ModelFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASK_MODEL_PATH")))
            Skip = "Set TASK_MODEL_PATH to a GGUF file to run the model eval.";
    }
}

public class ModelEvalTests(ITestOutputHelper output)
{
    [ModelFact]
    public async Task Model_meets_the_accuracy_bar_on_the_eval_set()
    {
        var eval = EvalFile.Load(EvalFile.DefaultPath);
        using var extractor = LlamaAskExtractor.Load(new ExtractorOptions
        {
            ModelPath = Environment.GetEnvironmentVariable("TASK_MODEL_PATH")!,
            OwnerName = eval.Owner.Name,
            DueDates = eval.Owner.DueDates,
        });

        var report = await EvalRunner.RunAsync(eval, async (m, ct) => (await extractor.ExtractAsync(m, ct)).Asks, output.WriteLine);
        output.WriteLine(report.Summary);
        output.WriteLine(report.EffortTable);

        Assert.True(report.Precision >= 0.8, report.Summary);
        Assert.True(report.Recall >= 0.8, report.Summary);
        Assert.True(report.RequesterAccuracy >= 0.8, report.Summary);
        Assert.True(report.DueAccuracy >= 0.7, report.Summary);
    }

    [ModelFact]
    public async Task Previous_message_does_not_leak_into_the_next()
    {
        var eval = EvalFile.Load(EvalFile.DefaultPath);
        SourceMessage Case(string id) => eval.Cases.Single(c => c.Id == id).ToMessage();
        using var extractor = LlamaAskExtractor.Load(new ExtractorOptions
        {
            ModelPath = Environment.GetEnvironmentVariable("TASK_MODEL_PATH")!,
            OwnerName = eval.Owner.Name,
            DueDates = eval.Owner.DueDates,
        });

        var alone = await extractor.ExtractAsync(Case("e04"), CancellationToken.None);
        await extractor.ExtractAsync(Case("i01"), CancellationToken.None);
        var after = await extractor.ExtractAsync(Case("e04"), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Completed, after.Status);
        Assert.Equal(alone.Asks, after.Asks);
    }

    [ModelFact]
    public async Task Dispose_during_inference_waits_and_does_not_crash()
    {
        var eval = EvalFile.Load(EvalFile.DefaultPath);
        var extractor = LlamaAskExtractor.Load(new ExtractorOptions
        {
            ModelPath = Environment.GetEnvironmentVariable("TASK_MODEL_PATH")!,
            OwnerName = eval.Owner.Name,
            DueDates = eval.Owner.DueDates,
        });
        var running = extractor.ExtractAsync(eval.Cases[0].ToMessage(), CancellationToken.None);
        await Task.Delay(200);
        extractor.Dispose();
        var result = await running;
        Assert.Contains(result.Status, new[] { ExtractionStatus.RetryLater, ExtractionStatus.Completed });
        var after = await extractor.ExtractAsync(eval.Cases[0].ToMessage(), CancellationToken.None);
        Assert.Equal(ExtractionStatus.RetryLater, after.Status);
    }

    [ModelFact]
    public void A_real_load_logs_the_backend_and_the_layer_count()
    {
        var log = new ListLogger();
        using var extractor = LlamaAskExtractor.Load(new ExtractorOptions
        {
            ModelPath = Environment.GetEnvironmentVariable("TASK_MODEL_PATH")!,
            Logger = log,
        });

        var line = Assert.Single(log.Lines, l => l.StartsWith("Model loaded:", StringComparison.Ordinal));
        Assert.Matches(@"^Model loaded: (file .+, )?backend .+, GPU layers offloaded (\d+/\d+|0), load time [\d.]+ s$", line);
        output.WriteLine(line);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = [];

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

}
