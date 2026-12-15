using Microsoft.Extensions.Logging;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

[Collection(AppLogFileCollection.Name)]
public class ExtractorSettingsTests
{
    private static readonly AppSettings Alex = new()
    {
        OwnerName = " Alex Rivera ", OwnerAliases = ["Lex", " ", "lex", "AR"], EndOfDayAt = "16:15",
        OwnerAddresses = [" alex.rivera@brightwater.example ", ""],
    };

    [Fact]
    public void Owner_name_aliases_and_end_of_day_reach_the_model_options()
    {
        var options = ExtractorSettings.OptionsFor(Alex, "model.gguf");
        Assert.Equal("model.gguf", options.ModelPath);
        Assert.Equal("Alex Rivera", options.OwnerName);
        Assert.Equal(["Lex", "AR"], options.OwnerAliases);
        Assert.Equal(["alex.rivera@brightwater.example"], options.OwnerAddresses);
        Assert.Equal(new TimeSpan(16, 15, 0), options.DueDates.EndOfDay);
    }

    [Fact]
    public void The_model_log_goes_to_the_apps_local_log()
    {
        Assert.Same(AppLogFile.Default, ExtractorSettings.OptionsFor(Alex, "model.gguf").Logger);
        Assert.Equal(Path.Combine(AppPaths.DataDir, "logs", "app.log"), AppLogFile.DefaultPath); // follows TASK_DATA_DIR

        var folder = Path.Combine(Path.GetTempPath(), $"task-log-{Guid.NewGuid():N}");
        try
        {
            var path = Path.Combine(folder, "app.log");
            var log = new AppLogFile(path);
            log.LogInformation("{Line}", "Model loaded: backend CPU");
            log.LogDebug("not written");
            Assert.EndsWith(" Model loaded: backend CPU", Assert.Single(File.ReadAllLines(path)));

            // The app's lines and the model's go to one file at once; none is dropped.
            Parallel.For(0, 200, i =>
            {
                if (i % 2 == 0) log.LogInformation("{Line}", $"model {i}");
                else AppLogFile.Append(path, $"app {i}");
            });
            Assert.Equal(201, File.ReadAllLines(path).Length);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void No_name_and_an_unreadable_time_keep_the_defaults()
    {
        var options = ExtractorSettings.OptionsFor(new AppSettings { EndOfDayAt = "teatime" }, "model.gguf");
        Assert.Equal("the owner", options.OwnerName);
        Assert.Empty(options.OwnerAliases);
        Assert.Equal(new TimeSpan(17, 30, 0), options.DueDates.EndOfDay);
        // "OwnerAliases": null and "OwnerName": null in a hand-edited settings.json.
        var nulls = ExtractorSettings.OptionsFor(new AppSettings { OwnerAliases = null!, OwnerName = null!, OwnerAddresses = null! }, "model.gguf");
        Assert.Empty(nulls.OwnerAddresses);
        Assert.Empty(nulls.OwnerAliases);
        Assert.Equal("the owner", nulls.OwnerName);
    }

    [Fact]
    public void An_update_changes_the_options_the_extractor_reads_next()
    {
        var settings = new ExtractorSettings(new AppSettings());
        Func<ExtractorOptions> read = () => settings.OptionsFor("model.gguf");
        Assert.Equal("the owner", read().OwnerName);

        settings.Update(Alex);

        Assert.Equal("Alex Rivera", read().OwnerName);
        Assert.Contains("for Alex Rivera.", ExtractionPrompt.Single(
            new("m1", TaskApp.Core.SourceKind.Email, "Priya Shah", null, [], [], "Numbers", "Send by Friday", DateTimeOffset.UnixEpoch, null), read()).System);
    }
}
