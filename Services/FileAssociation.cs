using Microsoft.Win32;
using NotepadX.Interop;

namespace NotepadX.Services;

/// <summary>
/// Registers NotepadX with the shell so it appears in "Open with" and in Settings ›
/// Default apps.
///
/// Windows deliberately does not let an application make itself the default handler for
/// a file type — that has required an explicit user choice since Windows 8, and any code
/// claiming otherwise is fighting the shell. All this does is register properly and then
/// open the page where the user makes the choice.
///
/// Everything is written under HKEY_CURRENT_USER, so no administrator rights are needed
/// and nothing is changed for other accounts on the machine.
/// </summary>
public static class FileAssociation
{
    private const string ProgId = "NotepadX.Document";
    private const string AppName = "NotepadX";
    private const string CapabilitiesPath = @"Software\NotepadX\Capabilities";

    private static readonly string[] Extensions =
        [".txt", ".log", ".ini", ".md", ".csv", ".json", ".xml", ".yml", ".yaml", ".cfg", ".conf"];

    /// <summary>The two types the "make default" button offers to claim.</summary>
    public static readonly string[] PrimaryExtensions = [".txt", ".md"];

    public static string ExecutablePath
    {
        get
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path)) return path;
            return Path.Combine(AppContext.BaseDirectory, "NotepadX.exe");
        }
    }

    /// <summary>
    /// Registration is only complete when all three pieces are present and current: the
    /// ProgId that says how to open a file, the Capabilities block that puts the app in
    /// Settings, and the RegisteredApplications pointer to it.
    ///
    /// Checking only the ProgId is not enough. An installer can write that one key and
    /// leave the other two out, and then the app opens files it is handed but never shows
    /// up in Settings > Default apps, so the user has no way to choose it. The command is
    /// also compared against this exe: a moved, reinstalled or portable copy leaves the old
    /// path behind, pointing the file type at a binary that may no longer exist.
    /// </summary>
    public static bool IsRegistered()
    {
        try
        {
            using var command = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
            if (command?.GetValue(null) is not string line || !PointsAtThisExe(line)) return false;

            using var associations = Registry.CurrentUser.OpenSubKey($@"{CapabilitiesPath}\FileAssociations");
            if (associations is null) return false;
            if (Extensions.Any(ext => associations.GetValue(ext) is not string)) return false;

            using var registered = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications");
            return registered?.GetValue(AppName) is string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether a registered "exe" "%1" command line names the running binary.</summary>
    private static bool PointsAtThisExe(string command)
    {
        int start = command.IndexOf('"');
        if (start < 0) return false;

        int end = command.IndexOf('"', start + 1);
        if (end < 0) return false;

        string path = command.Substring(start + 1, end - start - 1);

        try { return string.Equals(Path.GetFullPath(path), Path.GetFullPath(ExecutablePath), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    public static bool Register(out string? error)
    {
        error = null;
        string exe = ExecutablePath;

        try
        {
            using (var progId = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
            {
                progId.SetValue(null, "Text Document");
                progId.SetValue("FriendlyTypeName", "Text Document");

                using (var icon = progId.CreateSubKey("DefaultIcon"))
                    icon.SetValue(null, $"\"{exe}\",0");

                using (var command = progId.CreateSubKey(@"shell\open\command"))
                    command.SetValue(null, $"\"{exe}\" \"%1\"");

                using (var print = progId.CreateSubKey(@"shell\print\command"))
                    print.SetValue(null, $"\"{exe}\" /p \"%1\"");
            }

            // Makes the app show up in the "Open with" list for these types.
            using (var app = Registry.CurrentUser.CreateSubKey($@"Software\Classes\Applications\NotepadX.exe"))
            {
                app.SetValue("FriendlyAppName", AppName);

                using (var command = app.CreateSubKey(@"shell\open\command"))
                    command.SetValue(null, $"\"{exe}\" \"%1\"");

                using var supported = app.CreateSubKey("SupportedTypes");
                foreach (var ext in Extensions) supported.SetValue(ext, "");
            }

            foreach (var ext in Extensions)
            {
                using var open = Registry.CurrentUser.CreateSubKey(
                    $@"Software\Classes\{ext}\OpenWithProgids");
                open.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
            }

            // Capabilities are what put the app in Settings › Default apps.
            using (var capabilities = Registry.CurrentUser.CreateSubKey(CapabilitiesPath))
            {
                capabilities.SetValue("ApplicationName", AppName);
                capabilities.SetValue("ApplicationDescription", "Offline-first text editor with tabs");

                using var associations = capabilities.CreateSubKey("FileAssociations");
                foreach (var ext in Extensions) associations.SetValue(ext, ProgId);
            }

            using (var registered = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
                registered.SetValue(AppName, CapabilitiesPath);

            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool Unregister(out string? error)
    {
        error = null;
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Applications\NotepadX.exe", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\NotepadX", throwOnMissingSubKey: false);

            using (var registered = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", writable: true))
            {
                if (registered?.GetValue(AppName) is not null) registered.DeleteValue(AppName, throwOnMissingValue: false);
            }

            foreach (var ext in Extensions)
            {
                using var open = Registry.CurrentUser.OpenSubKey(
                    $@"Software\Classes\{ext}\OpenWithProgids", writable: true);
                if (open?.GetValue(ProgId) is not null) open.DeleteValue(ProgId, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }

    // ------------------------------------------------------------------ default app

    /// <summary>
    /// True when Windows currently opens this extension with NotepadX. The answer lives in
    /// the shell's UserChoice key, which is the only place that actually decides — the
    /// ProgId registrations above merely make the app eligible.
    /// </summary>
    public static bool IsDefaultFor(string extension)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{extension}\UserChoice");

            return key?.GetValue("ProgId") is string progId &&
                   progId.Equals(ProgId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The subset of <paramref name="extensions"/> NotepadX does not own yet.</summary>
    public static IReadOnlyList<string> MissingDefaults(IEnumerable<string> extensions) =>
        extensions.Where(ext => !IsDefaultFor(ext)).ToList();

    /// <summary>
    /// The one button: make sure the registration is complete and current, then put the
    /// user in front of the screen where the choice is made.
    ///
    /// It does not set the default itself, because nothing can. Windows stores the answer
    /// in a UserChoice key signed with a per-user, per-extension hash that only the shell
    /// can produce, and every documented way of asking on the app's behalf has since been
    /// closed: SHOpenWithDialog's registration flags have replied "To change your default
    /// apps, go to Settings > Apps > Default apps" since Windows 10 1803, and
    /// IApplicationAssociationRegistrationUI::LaunchAdvancedAssociationUI now returns S_OK
    /// without opening anything. Forging the hash is what browser hijackers do; it breaks
    /// on every servicing update and gets the binary flagged. So registering properly and
    /// opening the right page is the whole of what an app may honestly do here.
    ///
    /// Returns false only when registration failed; the caller re-reads the state after the
    /// user comes back, since whether they went through with it is not knowable up front.
    /// </summary>
    public static bool MakeDefault(out string? error)
    {
        if (!IsRegistered() && !Register(out error)) return false;

        error = null;
        OpenDefaultAppsSettings();
        return true;
    }

    /// <summary>
    /// Opens the Windows page where the user picks the default app for a type. Windows 11
    /// takes a deep link straight to the app's own page; Windows 10 only understands the
    /// bare page, so it lands on the list.
    /// </summary>
    public static void OpenDefaultAppsSettings()
    {
        string target = NativeMethods.IsWindows11
            ? "ms-settings:defaultapps?registeredAppUser=" + Uri.EscapeDataString(AppName)
            : "ms-settings:defaultapps";

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }
}
