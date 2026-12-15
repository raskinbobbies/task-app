using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TaskApp.Core;
using TaskApp.Extraction.Eval;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Extraction.Bench;

/// <summary>
/// <c>ExtractionBench --sent</c>: the Sent Items eval against a real model (docs/SENT-ITEMS.md, "Eval and the bar to
/// ship"). Prints false positives per no-ask mail and recall with Wilson bounds, <c>asked_of</c> and due on found asks.
/// Dev by default; <c>--heldout</c> runs the held-out half and appends a row to <c>docs/bench/sent-heldout-runs.md</c>.
/// Prompt work looks at dev only. The extractor reads <see cref="SourceKind.Sent"/> mail with the Sent prompt and
/// list grammar (<see cref="ExtractionPrompt.Sent"/>, S5); the rule filter isn't applied (every eval mail has a recipient).
/// Each body goes through <see cref="BodyCleaner.CleanSent"/> first, as <c>SentItems.Select</c> does in the app (S6):
/// as plain-text mail by default (the eval set's inline replies are written that way), or with <c>--format html</c> as
/// HTML mail (most real sent mail), where the "&gt;" inline rule doesn't apply.
/// </summary>
public static class SentBench
{
    public const string Usage =
        "usage: ExtractionBench --sent [model.gguf] [--heldout] [--format plain|html] [--cpu] [--backend-name mac-metal] [--out docs/bench] [--show]\n"
        + "  --format: the mail format the body cut assumes (default plain); html writes its report with an -html suffix.\n"
        + "  dev half by default; --heldout runs the held-out half once and logs the run (don't tune on it).\n"
        + "  --show prints each mail's outcome; the report file has the scores and the outcome lines (fictional eval text only).";

    /// <param name="extract">A stand-in for the model (tests). Null loads the model.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        Func<SourceMessage, CancellationToken, Task<IReadOnlyList<ExtractedAsk>>>? extract = null,
        string? backendName = null, string? commit = null)
    {
        string? model = null, outDir = null;
        bool heldout = false, cpu = false, show = false, plainText = true;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--sent": break;
                case "--heldout": heldout = true; break;
                case "--cpu": cpu = true; break;
                case "--show": show = true; break;
                case "--format" when i + 1 < args.Length && args[i + 1] is "plain" or "html": plainText = args[++i] == "plain"; break;
                case "--out" when i + 1 < args.Length: outDir = args[++i]; break;
                case "--backend-name" when i + 1 < args.Length: backendName = args[++i]; break;
                case var a when !a.StartsWith("--") && model is null: model = a; break;
                default: error.WriteLine($"unexpected argument: {args[i]}\n{Usage}"); return 2;
            }
        }

        // A held-out run must be logged: refuse it before anything runs if there is nowhere to append the row.
        if (heldout && (outDir ??= extract is null ? DefaultBenchDir() : null) is null)
        {
            error.WriteLine($"--heldout needs somewhere to log the run: docs/bench/ wasn't found from here; pass --out.\n{Usage}");
            return 2;
        }
        var set = SentSet.Load(heldout ? SentSet.HeldoutPath : SentSet.DevPath, allowHeldout: heldout);

        LlamaAskExtractor? llama = null;
        if (extract is null)
        {
            model ??= Environment.GetEnvironmentVariable("TASK_MODEL_PATH") is { Length: > 0 } env ? env : ModelInstaller.PathFor(ModelCatalog.Default);
            if (!File.Exists(model))
            {
                error.WriteLine($"No model file at {model}. Pass a .gguf path or set TASK_MODEL_PATH.\n{Usage}");
                return 2;
            }
            llama = LlamaAskExtractor.Load(new ExtractorOptions
            {
                ModelPath = model,
                OwnerName = set.Owner.Name,
                DueDates = set.Owner.DueDates,
                Backend = cpu ? LlamaBackendPreference.Cpu : LlamaBackendPreference.Auto,
                GpuLayerCount = cpu ? 0 : 99,
            });
            extract = async (m, ct) => (await llama.ExtractAsync(m, ct)).Asks;
            backendName ??= $"{Os()}-{(llama.Backend?.Name ?? (cpu ? "cpu" : "auto")).ToLowerInvariant()}";
            outDir ??= DefaultBenchDir(); // a fake run writes a report only where it is told to
        }
        using var owned = llama;
        var model0 = extract;
        extract = (m, ct) => model0(m with { Body = BodyCleaner.CleanSent(m.Body, plainText) }, ct);
        var format = plainText ? "" : "-html";
        var modelName = model is null ? "fake" : Path.GetFileNameWithoutExtension(model).ToLowerInvariant();
        backendName ??= "fake";
        commit ??= GitCommit();

        var report = new StringBuilder();
        void Line(string s) { output.WriteLine(s); report.Append(s).Append('\n'); }
        Line($"== sent | {modelName} | backend {backendName} | {set.Split}{format} ({set.Cases.Length} mails) | {DateTime.UtcNow:yyyy-MM-dd} | commit {commit}");

        // Warm-up so the first mail's latency isn't shader compilation and page-in.
        if (llama is not null)
            await extract(set.Cases[0].ToMessage(set.Owner), CancellationToken.None);

        var score = await SentRunner.RunAsync(set, extract, show ? Line : null);
        Line(score.Report);

        if (outDir is null)
            error.WriteLine("No report written: docs/bench/ not found from here (or a fake model); pass --out to save it.");
        else
        {
            Directory.CreateDirectory(outDir);
            var file = Path.Combine(outDir, $"sent-{modelName}-{backendName}-{set.Split}{format}.txt");
            await File.WriteAllTextAsync(file, report + (show ? "" : string.Join('\n', score.Detail) + "\n"));
            output.WriteLine($"report: {file}");
            if (heldout)
                SentSet.AppendHeldoutRun(Path.Combine(outDir, "sent-heldout-runs.md"), DateOnly.FromDateTime(DateTime.UtcNow), backendName, commit, score);
        }
        // The bar (docs/SENT-ITEMS.md) is S5's call on both halves, written up in EXTRACTION.md: a run itself exits 0.
        return 0;
    }

    private static string Os() =>
        OperatingSystem.IsMacOS() ? "mac" : OperatingSystem.IsWindows() ? "win" : RuntimeInformation.OSDescription.Split(' ')[0].ToLowerInvariant();

    private static string? DefaultBenchDir()
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "docs", "bench")))
                return Path.Combine(dir.FullName, "docs", "bench");
        return null;
    }

    /// <summary>The short commit, "+dirty" when code, tests or tools have uncommitted changes.</summary>
    private static string GitCommit()
    {
        static string Run(string args)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("git", args) { RedirectStandardOutput = true, RedirectStandardError = true });
                var text = p!.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                return p.ExitCode == 0 ? text : "";
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return "";
            }
        }
        var sha = Run("rev-parse --short HEAD");
        if (sha.Length == 0) return "unknown";
        return Run("status --porcelain -- src tests tools").Length > 0 ? sha + "+dirty" : sha;
    }
}
