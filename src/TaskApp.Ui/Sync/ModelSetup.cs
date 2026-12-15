using TaskApp.Extraction;

namespace TaskApp.Ui.Sync;

/// <summary>Finding, downloading and importing the model file. The download is the app's only network call.</summary>
public interface IModelSetup : IDisposable
{
    long SizeBytes { get; }
    Task<string?> FindInstalledAsync(CancellationToken cancellationToken);
    Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken);
    Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken);
}

/// <summary><see cref="IModelSetup"/> over <see cref="ModelInstaller"/> for one model. The HTTP client is made on first download.</summary>
public sealed class ModelSetup(ModelSpec spec, string? directory = null) : IModelSetup
{
    private HttpClient? _http;
    private ModelInstaller? _installer;
    private ModelInstaller Installer => _installer ??= new ModelInstaller(_http = ModelInstaller.CreateHttpClient());

    /// <summary>Closes the download connection (app exit; cancel the download first).</summary>
    public void Dispose() => _http?.Dispose();

    public long SizeBytes => spec.SizeBytes;

    public Task<string?> FindInstalledAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ModelInstaller.FindInstalledAsync(spec, directory, cancellationToken), cancellationToken);

    public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
        Task.Run(() => Installer.InstallAsync(spec, directory, progress, cancellationToken), cancellationToken);

    public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
        Task.Run(() => Installer.ImportAsync(file, spec, directory, progress, cancellationToken), cancellationToken);
}
