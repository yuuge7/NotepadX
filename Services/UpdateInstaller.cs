using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using NotepadX.Interop;

namespace NotepadX.Services;

/// <summary>How this copy got here, which decides how it can be replaced.</summary>
public enum InstallKind
{
    /// <summary>A single exe the user put somewhere. Replaced in place.</summary>
    SingleFile,
    /// <summary>Installed by the MSI. Updated by the next MSI, so Windows keeps track of it.</summary>
    Msi,
    /// <summary>A development build, or an architecture no release is published for.</summary>
    Unsupported
}

/// <summary>
/// Puts a verified download in place.
///
/// A single-file app reads parts of itself from its own exe for as long as it runs, so the
/// running copy never touches that file. It starts the new version instead, under a
/// temporary name beside it, and exits; the new version waits for that, copies itself over
/// the old exe and starts it. If anything goes wrong on the way the old exe is still whole.
/// </summary>
public static class UpdateInstaller
{
    private const string FinishSwitch = "--finish-update";
    private const string StagedSuffix = ".update.exe";
    private const string IncomingSuffix = ".incoming";
    private const string ReplacedSuffix = ".replaced";

    // From packaging\wix\NotepadX.wxs.
    private const string MsiUpgradeCode = "{6F2C1D84-9A7E-4A4D-9A1B-2F0A5C7F3D21}";
    private const string MsiExeComponent = "{93F69879-871B-4E5B-8ECE-E28367D0B874}";

    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "NotepadX.exe");

    public static Version CurrentVersion =>
        UpdateClient.Trim(typeof(UpdateInstaller).Assembly.GetName().Version ?? new Version(0, 0));

    // ------------------------------------------------------------------------ before exit

    public static InstallKind Kind => KindLazy.Value;

    private static readonly Lazy<InstallKind> KindLazy = new(() =>
    {
        // A build that is not a single file has its code in a dll beside the exe.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "NotepadX.dll"))) return InstallKind.Unsupported;
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) return InstallKind.Unsupported;
        return IsInstalledByMsi(ExecutablePath) ? InstallKind.Msi : InstallKind.SingleFile;
    });

    /// <summary>Where the download goes. Beside the exe, so putting it in place never crosses a volume.</summary>
    public static string StagingPath(InstallKind kind)
    {
        if (kind != InstallKind.Msi) return StagedPathFor(ExecutablePath);
        Directory.CreateDirectory(AppPaths.UpdateDir);
        return Path.Combine(AppPaths.UpdateDir, "NotepadX-update.msi");
    }

    public static string StagedPathFor(string executable) => executable + StagedSuffix;

    /// <summary>
    /// The checks a checksum cannot make: that the file comes from the same publisher as the
    /// running copy, and that it really is the version it was offered as rather than an
    /// older signed build under a new name.
    /// </summary>
    public static void Verify(string path, InstallKind kind, Version expected)
    {
        if (!Authenticode.IsSamePublisher(path, ExecutablePath))
            throw new UpdateException("The download is not signed by the publisher of this copy of NotepadX, so it was not installed.");

        if (kind == InstallKind.Msi) return;   // the installer refuses to go back a version by itself

        var info = FileVersionInfo.GetVersionInfo(path);
        var actual = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        if (actual != UpdateClient.Trim(expected))
            throw new UpdateException($"The download turned out to be version {UpdateClient.Display(actual)}, so it was not installed.");
    }

    /// <summary>Starts the replacement. Called when every window is closed and this process is about to end.</summary>
    public static void Launch(string staged, InstallKind kind)
    {
        if (kind == InstallKind.Msi) { Process.Start(MsiCommand(staged, ExecutablePath))?.Dispose(); return; }

        var start = new ProcessStartInfo(staged) { UseShellExecute = false };
        start.ArgumentList.Add(FinishSwitch);
        start.ArgumentList.Add(ExecutablePath);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Process.Start(start)?.Dispose();
    }

    /// <summary>
    /// Runs the installer and then opens the app again, whether or not it was updated. The
    /// paths travel in environment variables, so nothing in them can be read as a command.
    /// </summary>
    public static ProcessStartInfo MsiCommand(string msi, string executable)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
            Arguments = "/d /s /c \"start \"\" /wait msiexec.exe /i \"%NOTEPADX_UPDATE_MSI%\" /passive /norestart & start \"\" \"%NOTEPADX_UPDATE_EXE%\"\""
        };
        start.Environment["NOTEPADX_UPDATE_MSI"] = msi;
        start.Environment["NOTEPADX_UPDATE_EXE"] = executable;
        return start;
    }

    // ------------------------------------------------------------------------ in the new version

    public static bool IsFinishRequest(string[] args) => args.Length == 3 && args[0] == FinishSwitch;

    /// <summary>
    /// Copies this exe over the one that started it. Only ever over the file it was staged
    /// for: the arguments cannot point it at anything else.
    /// </summary>
    public static void Finish(string[] args)
    {
        string target = args[1];
        if (!string.Equals(StagedPathFor(target), ExecutablePath, StringComparison.OrdinalIgnoreCase) || !File.Exists(target)) return;

        try
        {
            if (int.TryParse(args[2], out int pid)) WaitForExit(pid);
            WaitUntilUnused(target, TimeSpan.FromSeconds(30));
            Replace(ExecutablePath, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                "The update could not be put in place, so the version you had is opened again.\n\n" + ex.Message,
                "NotepadX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = false })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show("NotepadX was updated but could not be started:\n\n" + ex.Message,
                "NotepadX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static void WaitForExit(int pid)
    {
        try
        {
            using var old = Process.GetProcessById(pid);
            old.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// Windows lets a running program be renamed, but a single-file app keeps reading its
    /// own assemblies from that path and falls over when another version is there. Asking to
    /// write to the file is refused for as long as any process runs it.
    /// </summary>
    private static void EnsureUnused(string path)
    {
        using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static void WaitUntilUnused(string path, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try { EnsureUnused(path); return; }
            catch (IOException) when (watch.Elapsed < timeout) { Thread.Sleep(250); }
        }
    }

    /// <summary>
    /// Swaps <paramref name="target"/> for a copy of <paramref name="source"/>. The copy is
    /// complete before the old file is touched, and the old file comes back if the last step fails.
    /// </summary>
    public static void Replace(string source, string target)
    {
        EnsureUnused(target);
        string incoming = target + IncomingSuffix;
        try
        {
            File.Copy(source, incoming, overwrite: true);

            // Virus scanners like to hold on to an exe for a moment after it exits.
            for (int attempt = 1; ; attempt++)
            {
                try { Swap(incoming, target); return; }
                catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(300);
                }
            }
        }
        finally
        {
            TryDelete(incoming);
        }
    }

    private static void Swap(string incoming, string target)
    {
        // Kept until the new file is in place, so there is something to go back to.
        string aside = target + "." + Guid.NewGuid().ToString("N")[..8] + ReplacedSuffix;
        File.Move(target, aside);
        try
        {
            File.Move(incoming, target);
        }
        catch
        {
            File.Move(aside, target);
            throw;
        }
        TryDelete(aside);   // otherwise the next start clears it
    }

    // ------------------------------------------------------------------------ afterwards

    /// <summary>Removes what an update left behind, giving the helper process time to exit first.</summary>
    public static void CleanUpAsync() => Task.Run(async () =>
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            if (UpdateManager.Instance.IsBusy || CleanUp(ExecutablePath, AppPaths.UpdateDir)) return;
        }
    });

    /// <summary>True when nothing is left to remove.</summary>
    public static bool CleanUp(string executable, string updateDir)
    {
        bool clean = true;
        try
        {
            string dir = Path.GetDirectoryName(executable)!;
            string name = Path.GetFileName(executable);

            clean &= TryDelete(StagedPathFor(executable));
            clean &= TryDelete(executable + IncomingSuffix);
            foreach (var file in Directory.EnumerateFiles(dir, name + ".*" + ReplacedSuffix)) clean &= TryDelete(file);
            if (Directory.Exists(updateDir)) Directory.Delete(updateDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            clean = false;
        }
        return clean;
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ------------------------------------------------------------------------ msi

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumRelatedProductsW(string upgradeCode, uint reserved, uint index, StringBuilder productCode);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiGetComponentPathW(string product, string component, StringBuilder path, ref uint length);

    /// <summary>
    /// Asks Windows Installer where it put the exe. Replacing that file behind its back would
    /// leave Installed apps showing the old version, and could make the next MSI delete it.
    /// </summary>
    public static bool IsInstalledByMsi(string executable)
    {
        try
        {
            var product = new StringBuilder(39);
            for (uint i = 0; MsiEnumRelatedProductsW(MsiUpgradeCode, 0, i, product) == 0; i++)
            {
                uint length = 1024;
                var path = new StringBuilder((int)length);
                const int installedLocally = 3;
                if (MsiGetComponentPathW(product.ToString(), MsiExeComponent, path, ref length) == installedLocally &&
                    string.Equals(path.ToString(), executable, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return false;
    }
}
