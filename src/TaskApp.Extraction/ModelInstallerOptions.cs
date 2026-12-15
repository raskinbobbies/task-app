namespace TaskApp.Extraction;

public sealed class ModelInstallerOptions
{
    /// <summary>No bytes for this long (waiting for headers or mid-body) fails with <see cref="ModelDownloadStalledException"/>.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Free space required on top of the bytes still to download.</summary>
    public long FreeSpaceMarginBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Free bytes for a directory, or null when unknown (the check is then skipped). Defaults to <see cref="DriveInfo"/>.</summary>
    public Func<string, long?> FreeSpaceProbe { get; init; } = DefaultFreeSpace;

    private static long? DefaultFreeSpace(string directory)
    {
        try
        {
            return new DriveInfo(directory).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>The server sent nothing for <see cref="ModelInstallerOptions.StallTimeout"/>. The partial file is kept; calling
/// <see cref="ModelInstaller.InstallAsync"/> again resumes it.</summary>
public sealed class ModelDownloadStalledException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Not enough free disk space to finish the download. Nothing was requested from the server.</summary>
public sealed class InsufficientDiskSpaceException(string message, long requiredBytes, long availableBytes) : IOException(message)
{
    public long RequiredBytes { get; } = requiredBytes;
    public long AvailableBytes { get; } = availableBytes;
}
