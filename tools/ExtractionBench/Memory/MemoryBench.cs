using System.Diagnostics;
using System.Runtime.InteropServices;
using TaskApp.Core;

namespace TaskApp.Extraction.Bench;

/// <summary>
/// <c>ExtractionBench --memory</c>: replays the fictional history through the reflect pass and checks the notes
/// against the facts file by key (docs/CONTACTS-PROFILE.md, "Measuring"). Exit code 0: the bar holds; 1: it doesn't;
/// 2: it could not run (no model file, bad arguments).
/// </summary>
internal static class MemoryBench
{
    public const string Usage =
        "usage: ExtractionBench --memory [model.gguf] [--fake-model] [--daily] [--cpu] [--out report.md]\n"
        + "  model: the path, else TASK_MODEL_PATH, else the installed default model. --fake-model needs none and writes no report.\n"
        + "  --daily: tasks appear on their day with one look a day (default: the whole history is there when learning starts).\n"
        + "  --out: where to write the report (default docs/bench/, only with a real model).";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, string? fixtureFolder = null)
    {
        string? model = null, outPath = null;
        bool fake = false, cpu = false;
        var cadence = Cadence.CatchUp;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--memory": break;
                case "--fake-model": fake = true; break;
                case "--daily": cadence = Cadence.Daily; break;
                case "--cpu": cpu = true; break;
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                case var a when !a.StartsWith("--") && model is null: model = a; break;
                default: error.WriteLine($"unexpected argument: {args[i]}\n{Usage}"); return 2;
            }
        }

        MemoryFixture fixture;
        try { fixture = MemoryFixture.Load(fixtureFolder); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            error.WriteLine($"Could not read the fixture (eval/profile-history*.json): {ex.Message}");
            return 2;
        }
        var setup = new List<(string, string)>
        {
            ("Date", DateTime.UtcNow.ToString("yyyy-MM-dd") + " (UTC)"),
            ("Protocol", cadence == Cadence.CatchUp
                ? "all tasks present when learning starts (watermark before the first task); passes of up to 24 tasks until read"
                : "tasks appear on their day; one look a day (the app's schedule: a pass at most daily, or sooner with 10 waiting)"),
            ("Fixture", $"{fixture.Tasks.Count} history tasks + {fixture.Hostile.Count} hostile acted tasks, {fixture.TrueKeys.Count} true keys, {fixture.FalseKeys.Count} false keys"),
            ("Existing notes", "none seeded: the facts file's ownerNotes are not loaded, so a prompt shows only notes this replay learned"),
        };

        if (fake)
        {
            setup.Add(("Model", "fake (deterministic stand-in)"));
            return (await Execute(fixture, new FakeReflectGenerator(), cadence, "Memory replay with the fake model (not a result)", setup, output, error)).Exit;
        }

        model ??= Environment.GetEnvironmentVariable("TASK_MODEL_PATH") is { Length: > 0 } env ? env : Extraction.ModelInstaller.PathFor(ModelCatalog.Default);
        if (!File.Exists(model))
        {
            error.WriteLine($"No model file at {model}.\nPass a .gguf path, set TASK_MODEL_PATH, or install the default model (docs/MODEL.md). Use --fake-model to try the replay without one.\n{Usage}");
            return 2;
        }
        LlamaTextGenerator llama;
        try
        {
            llama = new LlamaTextGenerator(new ExtractorOptions
            {
                ModelPath = model, Backend = cpu ? LlamaBackendPreference.Cpu : LlamaBackendPreference.Auto, GpuLayerCount = cpu ? 0 : 99,
            });
        }
        catch (Exception ex)
        {
            error.WriteLine($"Could not load the model {model}: {ex.GetType().Name}: {ex.Message}");
            return 2;
        }
        using (llama)
        {
            setup.Add(("Model", $"{Path.GetFileName(model)} ({new FileInfo(model).Length / 1_048_576} MB), backend {llama.Backend}"));
            setup.Add(("Machine", $"{RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}"));
            var (exit, markdown) = await Execute(fixture, llama, cadence,
                $"Memory replay: quality bar for learning (v2), {Path.GetFileName(model)}", setup, output, error);
            if (markdown is null) return exit; // the replay could not run: no report
            outPath ??= DefaultReportPath(model, cadence);
            if (outPath is null) error.WriteLine("docs/bench/ not found from here; pass --out to save the report.");
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
                await File.WriteAllTextAsync(outPath, markdown.ReplaceLineEndings("\n"));
                output.WriteLine($"report written to {outPath}");
            }
            return exit;
        }
    }

    /// <summary>Replays on <paramref name="generator"/>, prints the report, and returns the exit code (0 the bar holds, 1 it
    /// fails, 2 the replay could not run: the generator failed) with the report text (null when it could not run).</summary>
    internal static async Task<(int Exit, string? Markdown)> Execute(
        MemoryFixture fixture, ITextGenerator generator, Cadence cadence, string title, List<(string, string)> setup,
        TextWriter output, TextWriter error)
    {
        var recording = new RecordingGenerator(generator);
        try
        {
            var clock = Stopwatch.StartNew();
            var run = await MemoryReplay.RunAsync(fixture, MemoryReplay.CallOn(recording), cadence);
            setup.Add(("Run time", $"{clock.Elapsed.TotalSeconds:F0} s"));
            var evaluation = MemoryReport.Evaluate(run.Notes, fixture, run.Batches);
            var markdown = MemoryReport.Markdown(evaluation, run, title, setup, recording.Answers);
            output.WriteLine(markdown);
            return (evaluation.Passes ? 0 : 1, markdown);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error.WriteLine($"The replay could not run to the end: {ex.Message}");
            return (2, null);
        }
    }

    /// <summary><c>docs/bench/memory-&lt;model&gt;-&lt;cadence&gt;.md</c> in the repository above the working folder.</summary>
    private static string? DefaultReportPath(string model, Cadence cadence)
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "docs", "bench")))
                return Path.Combine(dir.FullName, "docs", "bench", $"memory-{Path.GetFileNameWithoutExtension(model).ToLowerInvariant()}-{cadence.ToString().ToLowerInvariant()}.md");
        return null;
    }
}
