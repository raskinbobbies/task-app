using System.Diagnostics;

namespace TaskApp.Extraction;

/// <summary>Reports whether a user-configured busy process (e.g. a full-screen game in <c>TASK_BUSY_PROCESSES</c>)
/// is currently running so local LLM inference backs off quietly.</summary>
public interface IBusyGuard
{
    bool IsBusy();
}

/// <summary>Checks the comma-separated process list in <c>TASK_BUSY_PROCESSES</c> (process env, then user env on Windows).
/// Unset or <c>-</c> means no busy processes are configured.</summary>
public sealed class BusyProcessGuard : IBusyGuard
{
    public const string EnvVar = "TASK_BUSY_PROCESSES";

    private readonly Func<string?> _readEnv;
    private readonly Func<string, bool> _isRunning;

    public BusyProcessGuard(Func<string?>? readEnv = null, Func<string, bool>? isRunning = null)
    {
        _readEnv = readEnv ?? ReadBusyEnv;
        _isRunning = isRunning ?? IsProcessRunning;
    }

    public bool IsBusy()
    {
        var raw = _readEnv();
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = entry.Trim();
            if (name.Length == 0 || name == "-")
                continue;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            if (name.Length > 0 && _isRunning(name))
                return true;
        }
        return false;
    }

    private static string? ReadBusyEnv()
    {
        var value = Environment.GetEnvironmentVariable(EnvVar);
        if (string.IsNullOrWhiteSpace(value) && OperatingSystem.IsWindows())
        {
            try { value = Environment.GetEnvironmentVariable(EnvVar, EnvironmentVariableTarget.User); }
            catch (Exception) { value = null; }
        }
        return value;
    }

    private static bool IsProcessRunning(string processName)
    {
        try
        {
            var processes = Process.GetProcessesByName(processName);
            try { return processes.Length > 0; }
            finally
            {
                foreach (var p in processes)
                    p.Dispose();
            }
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>Outcome of <see cref="IViewNameSuggester.SuggestAsync"/>.</summary>
public enum ViewNameStatus
{
    Ok,
    ModelUnavailable,
    Busy,
}

/// <summary>Suggested workspace name (populated when <see cref="Status"/> is <see cref="ViewNameStatus.Ok"/>).</summary>
public sealed record ViewNameSuggestion(ViewNameStatus Status, string? Name = null);

/// <summary>Suggests a short workspace view name from open tab titles using Task's local AI model.</summary>
public interface IViewNameSuggester
{
    Task<ViewNameSuggestion> SuggestAsync(IReadOnlyList<string> titles, bool auto, CancellationToken cancellationToken);
}

/// <summary>
/// Wraps an <see cref="ITextGenerator"/> with a single-slot inference gate so callers like <see cref="ViewNameSuggester"/>
/// can attempt a non-blocking <see cref="TryGenerateAsync"/> (<c>Wait(0)</c>) without queuing behind background
/// extraction or triggering a cold reload when <c>requireResident</c> is true.
/// </summary>
public sealed class GatedTextGenerator(ITextGenerator inner) : ITextGenerator, ITryTextGenerator, IResidentModel, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsResident => (inner as IResidentModel)?.IsResident ?? true;

    internal static ITextGenerator Unwrap(ITextGenerator generator) =>
        generator is GatedTextGenerator gated ? gated.Inner : generator;

    private ITextGenerator Inner => inner;

    public async Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await inner.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TryGenerationResult> TryGenerateAsync(GenerationRequest request, bool requireResident, CancellationToken cancellationToken)
    {
        if (requireResident && !IsResident)
            return new TryGenerationResult(TryGenerateStatus.ModelUnavailable);

        if (!_gate.Wait(0))
            return new TryGenerationResult(TryGenerateStatus.Busy);

        try
        {
            if (requireResident && !IsResident)
                return new TryGenerationResult(TryGenerateStatus.ModelUnavailable);

            var result = await inner.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
            return new TryGenerationResult(TryGenerateStatus.Ok, result);
        }
        catch (ModelLoadException)
        {
            return new TryGenerationResult(TryGenerateStatus.ModelUnavailable);
        }
        catch (ObjectDisposedException)
        {
            return new TryGenerationResult(TryGenerateStatus.ModelUnavailable);
        }
        catch (TimeoutException)
        {
            return new TryGenerationResult(TryGenerateStatus.Busy);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => (inner as IDisposable)?.Dispose();
}

/// <summary>
/// Suggests a concise workspace name using Task's shared local <see cref="ITextGenerator"/>.
/// <list type="bullet">
/// <item><c>auto == true</c>: runs only when <see cref="IBusyGuard"/> is clear, the model is already loaded in RAM,
/// and the inference gate is immediately free (zero cold loads or GPU wake-ups).</item>
/// <item><c>auto == false</c>: checks <see cref="IBusyGuard"/> and immediate lock availability, loads the model if
/// idle-unloaded, and runs a short deterministic completion.</item>
/// </list>
/// </summary>
public sealed class ViewNameSuggester : IViewNameSuggester
{
    private readonly Func<ITextGenerator?> _getGenerator;
    private readonly IBusyGuard? _busyGuard;

    public ViewNameSuggester(Func<ITextGenerator?> getGenerator, IBusyGuard? busyGuard = null)
    {
        _getGenerator = getGenerator;
        _busyGuard = busyGuard;
    }

    public async Task<ViewNameSuggestion> SuggestAsync(IReadOnlyList<string> titles, bool auto, CancellationToken cancellationToken)
    {
        if (titles.Count == 0)
            return new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);

        var generator = _getGenerator();
        if (generator is null)
            return new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);

        if (auto && generator is IResidentModel { IsResident: false })
            return new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);

        if (_busyGuard?.IsBusy() == true)
            return new ViewNameSuggestion(ViewNameStatus.Busy);

        var request = ViewNamePrompt.Build(titles);

        GenerationResult? output;
        if (generator is ITryTextGenerator tryGenerator)
        {
            var result = await tryGenerator.TryGenerateAsync(request, requireResident: auto, cancellationToken).ConfigureAwait(false);
            if (result.Status == TryGenerateStatus.Busy)
                return new ViewNameSuggestion(ViewNameStatus.Busy);
            if (result.Status != TryGenerateStatus.Ok || result.Result is null)
                return new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);
            output = result.Result;
        }
        else
        {
            if (auto && generator is IResidentModel { IsResident: false })
                return new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);
            try
            {
                output = await generator.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (ModelLoadException)
            {
                return new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);
            }
            catch (ObjectDisposedException)
            {
                return new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);
            }
            catch (TimeoutException)
            {
                return new ViewNameSuggestion(ViewNameStatus.Busy);
            }
        }

        var clean = ViewNamePrompt.Sanitize(output.Text);
        return clean is not null
            ? new ViewNameSuggestion(ViewNameStatus.Ok, clean)
            : new ViewNameSuggestion(ViewNameStatus.ModelUnavailable);
    }
}
