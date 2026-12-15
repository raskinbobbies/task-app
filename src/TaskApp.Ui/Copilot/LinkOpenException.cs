using System.ComponentModel;

namespace TaskApp.Ui.Copilot;

/// <summary>What the log may hold when a Copilot link won't open: the failure's type and Windows error code. The failure's own
/// text names the whole link, so it is neither kept nor passed on.</summary>
public sealed class LinkOpenException(Exception failure)
    : Exception(failure.GetType().Name + (failure is Win32Exception w ? " " + w.NativeErrorCode : ""));
