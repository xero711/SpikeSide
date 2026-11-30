using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ValoAutoPick;

public sealed class BrowserIsolationException(string message) : Exception(message);

/// <summary>The browser chosen for the Riot login and how it was chosen.</summary>
/// <param name="IsSystemDefault">The Windows default browser (or the browser holding the saved session) is used.</param>
/// <param name="ReplacedDefault">A default browser exists but cannot keep the login separate, so another browser is used.</param>
internal sealed record BrowserChoice(string Executable, IsolatedBrowser.BrowserKind Kind, bool IsSystemDefault, bool ReplacedDefault)
{
    internal string Id => IsolatedBrowser.BrowserId(Executable);
    internal string DisplayName => IsolatedBrowser.DisplayName(Id);
}

internal static class IsolatedBrowser
{
    internal enum BrowserKind { Chromium, Edge, Firefox }

    // Browsers whose login profile can be isolated, in fallback order. Microsoft Edge
    // comes first because Windows 10 and 11 include it even when another browser is
    // the default, so a PC without the developer's browser can still sign in.
    internal static readonly string[] SupportedBrowserIds = ["msedge", "chrome", "brave", "vivaldi", "chromium", "firefox"];
    private const string HttpsAssociation = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\";

    internal static Task Open(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort ||
            !url.Host.Equals("auth.riotgames.com", StringComparison.OrdinalIgnoreCase))
            throw new BrowserIsolationException("ログイン先を確認できませんでした");
        var executable = ResolveLoginBrowser().Executable;

        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ValoAutoPick-PrivateLogin"));
        if (HasReparseAncestor(root)) throw new BrowserIsolationException("一時ブラウザープロファイルを作成できません");
        Directory.CreateDirectory(root);
        if (HasReparseAncestor(root)) throw new BrowserIsolationException("一時ブラウザープロファイルを作成できません");
        CleanupOldProfiles(root);
        var profile = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        if (HasReparseAncestor(profile)) throw new BrowserIsolationException("一時ブラウザープロファイルを作成できません");
        try
        {
            var process = Process.Start(CreateStartInfo(executable, profile, url))
                ?? throw new BrowserIsolationException("既定ブラウザーを起動できませんでした");
            _ = CleanupWhenClosed(process, root, profile);
        }
        catch
        {
            TryCleanup(root, profile);
            throw;
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Picks the browser for the Riot login: the browser that already holds the saved
    /// session (when known), then the Windows default, then any installed supported
    /// browser. Throws only when no supported browser is installed at all.
    /// </summary>
    internal static BrowserChoice ResolveLoginBrowser(string? preferredId = null)
    {
        if (!OperatingSystem.IsWindows()) throw new BrowserIsolationException("ログイン用のブラウザーを確認できません");
        return SelectLoginBrowser(DefaultBrowserCandidates(), InstalledBrowserCandidates(), preferredId, File.Exists, IsBlockedByPolicy);
    }

    internal static BrowserChoice SelectLoginBrowser(IEnumerable<string?> defaults, IEnumerable<string?> installed, string? preferredId,
        Func<string, bool> exists, Func<BrowserKind, string, bool> blocked)
    {
        var defaultPaths = ExistingPaths(defaults, exists);
        var installedPaths = ExistingPaths(installed, exists);
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            var wanted = preferredId.Trim().ToLowerInvariant();
            foreach (var path in defaultPaths.Concat(installedPaths))
                if (BrowserId(path) == wanted && TryKindOf(path) is { } preferredKind && !blocked(preferredKind, path))
                    return new(path, preferredKind, true, false);
        }
        // A missing default (for example a stale association to an uninstalled browser)
        // is skipped quietly; one that exists but cannot be isolated is replaced.
        var replacedDefault = false;
        foreach (var path in defaultPaths)
        {
            if (TryKindOf(path) is { } defaultKind && !blocked(defaultKind, path)) return new(path, defaultKind, true, false);
            replacedDefault = true;
        }
        foreach (var path in installedPaths)
            if (TryKindOf(path) is { } installedKind && !blocked(installedKind, path)) return new(path, installedKind, false, replacedDefault);
        throw new BrowserIsolationException("ログインに使えるブラウザーが見つかりません。Microsoft Edge、Google Chrome、Firefox のいずれかをインストールしてから、もう一度ログインしてください");
    }

    private static List<string> ExistingPaths(IEnumerable<string?> candidates, Func<string, bool> exists)
    {
        var paths = new List<string>();
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate)) continue;
            string path;
            try { path = Path.GetFullPath(candidate); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { continue; }
            if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase) && exists(path)) paths.Add(path);
        }
        return paths;
    }

    /// <summary>Executables Windows may treat as the default for https links, most reliable first.</summary>
    internal static List<string?> DefaultBrowserCandidates()
    {
        // Windows' own lookup applies the newer UserChoiceLatest store (Windows 11) and
        // ignores a stale or invalid UserChoice exactly like a clicked link does. The raw
        // keys are only a fallback: UserChoice can still name a browser that was removed.
        return [AssociatedExecutable("https"), ProgIdExecutable(UserChoiceProgId(@"UserChoiceLatest\ProgId")), ProgIdExecutable(UserChoiceProgId("UserChoice"))];
    }

    internal static List<string?> InstalledBrowserCandidates()
    {
        var candidates = new List<string?>();
        foreach (var id in SupportedBrowserIds)
        {
            candidates.AddRange(AppPaths(id + ".exe"));
            candidates.AddRange(KnownLocations(id));
        }
        return candidates;
    }

    // AssocQueryString resolves a protocol handler the same way the shell does when a
    // link is opened, so it follows the user's current choice on every Windows version.
    internal static string? AssociatedExecutable(string protocol)
    {
        try
        {
            var length = 1024u;
            var buffer = new StringBuilder((int)length);
            return AssocQueryString(AssocfIsProtocol | AssocfNoTruncate, AssocstrExecutable, protocol, "open", buffer, ref length) == 0
                ? CleanPath(buffer.ToString()) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static string? UserChoiceProgId(string subKey)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(HttpsAssociation + subKey);
            return key?.GetValue("ProgId") as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static string? ProgIdExecutable(string? progId)
    {
        if (string.IsNullOrWhiteSpace(progId) || progId.Contains('\\')) return null;
        try
        {
            using var command = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command");
            return ExtractExecutable(command?.GetValue(null) as string);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static List<string?> AppPaths(string executableName)
    {
        var paths = new List<string?>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + executableName);
                    paths.Add(CleanPath(key?.GetValue(null) as string));
                }
                catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
            }
        }
        return paths;
    }

    private static IEnumerable<string> KnownLocations(string id)
    {
        var relative = id switch
        {
            "msedge" => @"Microsoft\Edge\Application\msedge.exe",
            "chrome" => @"Google\Chrome\Application\chrome.exe",
            "brave" => @"BraveSoftware\Brave-Browser\Application\brave.exe",
            "vivaldi" => @"Vivaldi\Application\vivaldi.exe",
            "firefox" => @"Mozilla Firefox\firefox.exe",
            _ => null
        };
        if (relative == null) yield break;
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
        {
            var root = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(root)) yield return Path.Combine(root, relative);
        }
    }

    private static bool IsBlockedByPolicy(BrowserKind kind, string executable)
    {
        try { return HasUserDataDirectoryPolicy(kind, executable); }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return true; }
    }

    /// <summary>Browser names and association sources only: no paths, URLs or account data.</summary>
    internal static string DescribeForDiagnostics()
    {
        static string Name(string? path) => string.IsNullOrWhiteSpace(path) ? "-" : Path.GetFileName(path) + (File.Exists(path) ? "" : "(missing)");
        var latest = UserChoiceProgId(@"UserChoiceLatest\ProgId");
        var legacy = UserChoiceProgId("UserChoice");
        var installed = ExistingPaths(InstalledBrowserCandidates(), File.Exists).Select(BrowserId).Distinct();
        return $"assoc={Name(AssociatedExecutable("https"))}; userChoiceLatest={latest ?? "-"}>{Name(ProgIdExecutable(latest))}; " +
            $"userChoice={legacy ?? "-"}>{Name(ProgIdExecutable(legacy))}; installed={string.Join(",", installed)}";
    }

    internal static string? ExtractExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.TrimStart();
        string path;
        if (command[0] == '"')
        {
            var end = command.IndexOf('"', 1);
            if (end < 2) return null;
            path = command[1..end];
        }
        else
        {
            // Unquoted commands can still contain spaces: C:\Program Files\App\app.exe %1
            path = "";
            for (var index = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); index >= 0;
                 index = command.IndexOf(".exe", index + 4, StringComparison.OrdinalIgnoreCase))
            {
                var end = index + 4;
                if (end == command.Length || char.IsWhiteSpace(command[end])) { path = command[..end]; break; }
            }
            if (path.Length == 0)
            {
                var end = command.IndexOfAny([' ', '\t']);
                path = end < 0 ? command : command[..end];
            }
        }
        return Environment.ExpandEnvironmentVariables(path);
    }

    internal static string? CleanPath(string? value)
    {
        var path = value?.Trim().Trim('"').Trim();
        return string.IsNullOrEmpty(path) ? null : Environment.ExpandEnvironmentVariables(path);
    }

    internal static string BrowserId(string executable) => Path.GetFileNameWithoutExtension(executable).ToLowerInvariant();

    internal static string DisplayName(string browserId) => browserId switch
    {
        "msedge" => "Microsoft Edge",
        "chrome" => "Google Chrome",
        "brave" => "Brave",
        "vivaldi" => "Vivaldi",
        "chromium" => "Chromium",
        "firefox" => "Firefox",
        _ => browserId
    };

    internal static BrowserKind? TryKindOf(string executable) => Path.GetFileName(executable).ToLowerInvariant() switch
    {
        "brave.exe" or "chrome.exe" or "chromium.exe" or "vivaldi.exe" => BrowserKind.Chromium,
        "msedge.exe" => BrowserKind.Edge,
        "firefox.exe" => BrowserKind.Firefox,
        _ => null
    };

    internal static BrowserKind KindOf(string executable) =>
        TryKindOf(executable) ?? throw new BrowserIsolationException("既定ブラウザーでログイン情報を分離できません");

    private const int AssocfNoTruncate = 0x20, AssocfIsProtocol = 0x1000, AssocstrExecutable = 2;

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryString(int flags, int str, string assoc, string? extra, StringBuilder output, ref uint length);

    internal static ProcessStartInfo CreateStartInfo(string executable, string profile, Uri url)
    {
        var kind = KindOf(executable);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (kind == BrowserKind.Firefox)
        {
            start.ArgumentList.Add("-no-remote");
            start.ArgumentList.Add("-profile");
            start.ArgumentList.Add(profile);
            start.ArgumentList.Add("-private-window");
        }
        else
        {
            start.ArgumentList.Add("--user-data-dir=" + profile);
            start.ArgumentList.Add(kind == BrowserKind.Edge ? "--inprivate" : "--incognito");
            start.ArgumentList.Add("--no-first-run");
            start.ArgumentList.Add("--no-default-browser-check");
            start.ArgumentList.Add("--disable-sync");
            start.ArgumentList.Add("--disable-extensions");
        }
        start.ArgumentList.Add(url.AbsoluteUri);
        return start;
    }

    internal static bool HasUserDataDirectoryPolicy(BrowserKind kind, string executable)
    {
        if (!OperatingSystem.IsWindows() || kind == BrowserKind.Firefox) return false;
        var name = Path.GetFileName(executable).ToLowerInvariant();
        var policy = name switch
        {
            "brave.exe" => @"Software\Policies\BraveSoftware\Brave",
            "msedge.exe" => @"Software\Policies\Microsoft\Edge",
            "chrome.exe" => @"Software\Policies\Google\Chrome",
            "chromium.exe" => @"Software\Policies\Chromium",
            "vivaldi.exe" => @"Software\Policies\Vivaldi",
            _ => ""
        };
        using var user = Registry.CurrentUser.OpenSubKey(policy);
        using var machine = Registry.LocalMachine.OpenSubKey(policy);
        return user?.GetValue("UserDataDir") != null || machine?.GetValue("UserDataDir") != null;
    }

    private static async Task CleanupWhenClosed(Process process, string root, string profile)
    {
        try { await process.WaitForExitAsync().ConfigureAwait(false); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return; }
        finally { process.Dispose(); }
        TryCleanup(root, profile);
    }

    internal static bool IsOwnedProfilePath(string root, string profile)
    {
        var parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(profile).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(Path.GetDirectoryName(candidate), parent, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(Path.GetFileName(candidate), "N", out _);
    }

    internal static void CleanupOldProfiles(string root)
    {
        try
        {
            if (!Directory.Exists(root) || HasReparseAncestor(root)) return;
            // Do not touch a profile while any supported browser might still use it.
            foreach (var name in new[] { "chrome", "msedge", "chromium", "brave", "vivaldi", "firefox" })
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Length != 0) return; }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            foreach (var profile in Directory.EnumerateDirectories(root))
                if (IsOwnedProfilePath(root, profile) && Directory.GetLastWriteTimeUtc(profile) < DateTime.UtcNow.AddDays(-7))
                    TryCleanup(root, profile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception) { }
    }

    internal static bool HasReparseAncestor(string path)
    {
        for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    internal static bool ContainsReparsePoint(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        return false;
    }

    private static void TryCleanup(string root, string profile)
    {
        try
        {
            if (!IsOwnedProfilePath(root, profile) || !Directory.Exists(profile) ||
                HasReparseAncestor(profile) || ContainsReparsePoint(profile)) return;
            Directory.Delete(profile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The isolated browser may still hold files open; cleanup is best-effort.
        }
    }
}
