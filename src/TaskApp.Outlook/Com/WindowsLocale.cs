using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace TaskApp.Outlook.Com;

/// <summary>
/// The Windows user locale (Region settings, including custom date formats), which is what Outlook uses to parse
/// Restrict filter dates. Deliberately not <see cref="CultureInfo.CurrentCulture"/>, which the app may change.
/// </summary>
public static class WindowsLocale
{
    public static CultureInfo UserCulture()
    {
        var buffer = new StringBuilder(85); // LOCALE_NAME_MAX_LENGTH
        return GetUserDefaultLocaleName(buffer, buffer.Capacity) > 0
            ? new CultureInfo(buffer.ToString(), useUserOverride: true)
            : CultureInfo.InstalledUICulture;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetUserDefaultLocaleName(StringBuilder lpLocaleName, int cchLocaleName);
}
