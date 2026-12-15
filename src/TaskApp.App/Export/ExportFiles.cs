using System.IO;
using System.Text;
using System.Windows;
using TaskApp.Ui.Export;

namespace TaskApp.App.Export;

/// <summary>The Save dialog and the file write for exports. Writes only the path the owner picked.</summary>
public sealed class ExportFiles : IExportFiles
{
    /// <summary>The window the Save dialog belongs to.</summary>
    public Window? Owner { get; set; }

    public string? PickPath(string suggestedName, ExportFormat format)
    {
        var csv = format == ExportFormat.Csv;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export tasks",
            FileName = suggestedName,
            DefaultExt = csv ? ".csv" : ".md",
            Filter = csv ? "CSV file (*.csv)|*.csv|All files (*.*)|*.*" : "Markdown file (*.md)|*.md|All files (*.*)|*.*",
            AddExtension = true,
            OverwritePrompt = true,
        };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    /// <summary>CSV is UTF-8 with a byte order mark (Excel reads it as UTF-8); Markdown is plain UTF-8.</summary>
    /// <remarks>
    /// Writes a temporary file beside the target, then moves it over the target. A failed write leaves the owner's
    /// existing file as it was, never a truncated one. The temporary file is removed if anything fails.
    /// </remarks>
    public void Write(string path, string text, ExportFormat format)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: format == ExportFormat.Csv);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, text, encoding);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
