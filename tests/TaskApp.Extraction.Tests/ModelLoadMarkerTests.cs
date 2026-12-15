using TaskApp.Extraction;

namespace TaskApp.Extraction.Tests;

public sealed class ModelLoadMarkerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private string Marker => Path.Combine(_folder, ModelLoadMarker.FileName);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private (LlamaBackendPreference Preference, bool AfterUnfinished, bool MarkerDuringLoad) Load() =>
        ModelLoadMarker.Run(Marker, LlamaBackendPreference.Auto, null,
            (preference, after) => (preference, after, File.Exists(Marker)));

    [Fact]
    public void A_finished_load_leaves_no_marker()
    {
        Assert.Equal((LlamaBackendPreference.Auto, false, true), Load());
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void A_marker_left_behind_means_the_CPU_once()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Marker, "");

        Assert.Equal((LlamaBackendPreference.Cpu, true, true), Load());
        Assert.False(File.Exists(Marker));
        Assert.Equal(LlamaBackendPreference.Auto, Load().Preference);
    }

    [Fact]
    public void A_load_that_throws_has_finished()
    {
        Assert.Throws<InvalidOperationException>(() => ModelLoadMarker.Run<int>(Marker, LlamaBackendPreference.Auto, null,
            (_, _) => throw new InvalidOperationException()));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void A_marker_that_cannot_be_written_does_not_stop_the_load()
    {
        File.WriteAllText(_folder, "a file where the folder should be");
        try { Assert.Equal(LlamaBackendPreference.Auto, Load().Preference); }
        finally { File.Delete(_folder); }
    }
}
