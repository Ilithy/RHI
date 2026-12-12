// SteamDirectUninstall.cs -- uninstalling a Steam game without Steam's own "Are you sure?" window.
// Steam has no silent uninstall, and it keeps its list of installed games in memory, so Steam is closed first: then the
// game's folder goes and its appmanifest with it, which is what Steam goes by when it starts again.
// Anything unusual (a Steam game running, a folder two games share) is left to Steam's own uninstall: Problem().

using System.Diagnostics;
using System.Security;
using Microsoft.Win32;

namespace RenoDXCommander.Services;

public static class SteamDirectUninstall
{
    private const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Why Steam has to uninstall this game itself (for the log), or null when RHI can. File reads: off the UI thread.</summary>
    public static string? Problem(GameUninstallPlan plan, string root, IEnumerable<string> otherGames, string? steamExe)
    {
        if (plan.SteamAppId == null || plan.MarkerFile == null) return "not a Steam game";
        if (string.IsNullOrEmpty(steamExe) || !File.Exists(steamExe)) return "steam.exe wasn't found";
        if (!IsGameFolderOf(plan.MarkerFile, root)) return $"'{root}' isn't in the library of '{plan.MarkerFile}'";
        if (GameUninstallService.FolderDeleteProblem(root, GameUninstallService.ProtectedFolders(), otherGames) is { } unsafeFolder) return unsafeFolder;
        try
        {
            if (Directory.Exists(root) && File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) return "its folder is a link";
            if (SteamUpdateBlocker.FindOtherAppManifest(root, plan.MarkerFile) is { } other) return $"it shares its folder with '{Path.GetFileName(other)}'";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
        return RunningApp() is var id && id != 0 ? $"a Steam game is running ({id})" : null;
    }

    /// <summary>True when <paramref name="root"/> is a folder directly under the appmanifest's own steamapps\common.</summary>
    internal static bool IsGameFolderOf(string appManifest, string root)
        => Path.GetDirectoryName(appManifest) is { } steamapps
           && GameUninstallService.SameFolder(Path.GetDirectoryName(GameUninstallService.Normalise(root)), Path.Combine(steamapps, "common"));

    private static int RunningApp()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return IsSteamRunning() && key?.GetValue("RunningAppID") is int id ? id : 0;
        }
        catch (Exception ex) when (ex is SecurityException or IOException or UnauthorizedAccessException)
        {
            CrashReporter.Log($"[SteamDirectUninstall.RunningApp] {ex.Message}");
            return 0;
        }
    }

    public static bool IsSteamRunning()
    {
        var found = Process.GetProcessesByName("steam");
        foreach (var p in found) p.Dispose();
        return found.Length > 0;
    }

    /// <summary>Asks Steam to close and waits for it. False when it's still open after 45 s (nothing is ever killed).</summary>
    public static async Task<bool> CloseSteamAsync(string steamExe, CancellationToken token)
    {
        CrashReporter.Log("[SteamDirectUninstall.CloseSteamAsync] Asking Steam to close");
        Process.Start(new ProcessStartInfo(steamExe, "-shutdown") { UseShellExecute = false })?.Dispose();
        for (int i = 0; i < 45; i++)
        {
            await Task.Delay(1000, token).ConfigureAwait(false);
            if (IsSteamRunning()) continue;
            await Task.Delay(1500, token).ConfigureAwait(false); // it writes its files on the way out
            return true;
        }
        CrashReporter.Log("[SteamDirectUninstall.CloseSteamAsync] Steam is still open");
        return false;
    }

    /// <summary>Opens Steam again, without RHI's admin rights (an elevated Steam ignores links from normal programs).</summary>
    public static void StartSteam(string steamExe)
    {
        try
        {
            if (IsSteamRunning()) return;
            var start = VulkanLayerService.IsRunningAsAdmin()
                ? new ProcessStartInfo("explorer.exe", "\"" + steamExe + "\"") { UseShellExecute = false }
                : new ProcessStartInfo(steamExe, "-silent") { UseShellExecute = false };
            Process.Start(start)?.Dispose();
            CrashReporter.Log("[SteamDirectUninstall.StartSteam] Steam opened again");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            CrashReporter.Log($"[SteamDirectUninstall.StartSteam] Failed — {ex.Message}");
        }
    }

    /// <summary>
    /// Makes Steam (closed) and Windows forget the game once its folder is gone: the appmanifest, shader cache, unfinished
    /// downloads and Windows' installed programs entry. Saves in Steam's userdata folder stay, as with Steam's own uninstall.
    /// </summary>
    public static void ForgetGame(GameUninstallPlan plan)
    {
        var id = plan.SteamAppId!.Value;
        var steamapps = Path.GetDirectoryName(plan.MarkerFile!)!;
        Try("appmanifest", () =>
        {
            if (!File.Exists(plan.MarkerFile)) return;
            File.SetAttributes(plan.MarkerFile!, FileAttributes.Normal); // read-only with Block Steam updates
            File.Delete(plan.MarkerFile!);
        });
        foreach (var cache in new[] { "shadercache", "downloading", "temp" })
            Try(cache, () =>
            {
                var dir = Path.Combine(steamapps, cache, id.ToString());
                if (Directory.Exists(dir) && !File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(dir, recursive: true);
            });
        Try("registry", () =>
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Valve\Steam\Apps\{id}", writable: true);
            key?.SetValue("Installed", 0, RegistryValueKind.DWord);
        });
        // Needs admin rights; without them the entry stays in Windows' list until it's removed there
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            Try("installed programs entry", () =>
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using (var entry = hklm.OpenSubKey($@"{UninstallKeyPath}\Steam App {id}")) { if (entry == null) return; }
                using var list = hklm.OpenSubKey(UninstallKeyPath, writable: true);
                list?.DeleteSubKeyTree($"Steam App {id}", throwOnMissingSubKey: false);
            });

        static void Try(string what, Action remove)
        {
            try { remove(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                CrashReporter.Log($"[SteamDirectUninstall.ForgetGame] {what} — {ex.Message}");
            }
        }
    }
}
