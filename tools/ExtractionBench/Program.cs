using System.Diagnostics;
using TaskApp.Extraction;
using TaskApp.Extraction.Eval;

// Usage (memory replay: see Memory/MemoryBench.cs): dotnet run --project tools/ExtractionBench -c Release -- --memory [model.gguf] [--fake-model] [--daily]
// Usage (draft reply: see DraftReply/DraftBench.cs): dotnet run --project tools/ExtractionBench -c Release -- --draft-reply [model.gguf] [--heldout] [--cpu] [--show]
// Usage (sent items: see Sent/SentBench.cs): dotnet run --project tools/ExtractionBench -c Release -- --sent [model.gguf] [--heldout] [--cpu] [--show]
// Usage (sent items quality eval: see Sent/SentItemsEvalRunner.cs): dotnet run --project tools/ExtractionBench -c Release -- --sent-quality [model.gguf] [--cpu] [--show]
if (args.Contains("--sent-quality")) return await TaskApp.Extraction.Bench.SentItemsEvalRunner.RunAsync(args, Console.Out, Console.Error);

if (args.Contains("--sent")) return await TaskApp.Extraction.Bench.SentBench.RunAsync(args, Console.Out, Console.Error);

if (args.Contains("--draft-reply")) return await TaskApp.Extraction.Bench.DraftBench.RunAsync(args, Console.Out, Console.Error);

if (args.Contains("--memory")) return await TaskApp.Extraction.Bench.MemoryBench.RunAsync(args, Console.Out, Console.Error);

// Usage: dotnet run --project tools/ExtractionBench -c Release -- <model.gguf> [more.gguf ...] [--eval path] [--cpu] [--no-owner-name]
// Loads one model at a time, runs the eval set, prints per-message latency and an accuracy summary.
// --no-owner-name: as an owner who left Settings > You empty (the prompt says "the owner"; only the addresses are known).

var models = new List<string>();
var evalPath = EvalFile.DefaultPath;
var backend = LlamaBackendPreference.Auto;
var ownerName = true;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--eval": evalPath = args[++i]; break;
        case "--cpu": backend = LlamaBackendPreference.Cpu; break;
        case "--no-owner-name": ownerName = false; break;
        default: models.Add(args[i]); break;
    }
}

if (models.Count == 0)
{
    Console.Error.WriteLine("usage: ExtractionBench <model.gguf> [more.gguf ...] [--eval eval-set.json] [--cpu]");
    return 2;
}

var eval = EvalFile.Load(evalPath);
var summaries = new List<string>();
foreach (var model in models)
{
    Console.WriteLine($"== {Path.GetFileName(model)} ({new FileInfo(model).Length / 1_048_576} MB)");
    var load = Stopwatch.StartNew();
    using var extractor = LlamaAskExtractor.Load(new ExtractorOptions
    {
        ModelPath = model,
        OwnerName = ownerName ? eval.Owner.Name : new ExtractorOptions { ModelPath = model }.OwnerName,
        OwnerAddresses = eval.Owner.Addresses,
        DueDates = eval.Owner.DueDates,
        Backend = backend,
        GpuLayerCount = backend == LlamaBackendPreference.Cpu ? 0 : 99,
    });
    Console.WriteLine($"load {load.Elapsed.TotalSeconds:F1} s | backend {extractor.Backend}, GPU layers {(backend == LlamaBackendPreference.Cpu ? 0 : 99)} | {System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");

    // Warm-up so the first message's latency isn't dominated by shader compilation / page-in.
    await extractor.ExtractAsync(eval.Cases[0].ToMessage(), CancellationToken.None);

    var report = await EvalRunner.RunAsync(eval, async (m, ct) => (await extractor.ExtractAsync(m, ct)).Asks, Console.WriteLine);
    var line = $"{Path.GetFileName(model)}: {report.Summary}";
    Console.WriteLine(line);
    Console.WriteLine(report.EffortTable);
    summaries.Add($"{line}\n{report.EffortTable}");
}

if (summaries.Count > 1)
{
    Console.WriteLine("== summary");
    summaries.ForEach(Console.WriteLine);
}
return 0;
