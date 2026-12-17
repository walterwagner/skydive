using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Skydive.Win32;

public sealed record InstalledAppEntry(string DisplayName, string Target, bool IsUwpAumid);

public sealed record OpenResolutionResult(bool Ok, string Via, string Detail);

/// <summary>
/// Intelligent Windows 11 app & window resolver:
/// 1. Restores & focuses already-open (including minimized!) windows with fuzzy PT-BR/EN matching.
/// 2. Resolves ANY installed app on the PC via Start Menu (.lnk), Registry App Paths, and UWP Get-StartApps.
/// 3. Handles known folders, URLs, and ms-settings URIs cleanly.
/// </summary>
public sealed class WindowsAppResolver
{
    private static readonly HashSet<string> FillerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "o", "a", "os", "as", "um", "uma", "meu", "minha", "meus", "minhas",
        "do", "da", "dos", "das", "de", "no", "na", "para", "pra",
        "janela", "janelas", "app", "aplicativo", "programa", "tela",
        "the", "my", "window", "application", "program"
    };

    private static readonly Dictionary<string, string[]> FriendlyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["navegador"] = ["chrome", "msedge", "firefox", "brave", "opera"],
        ["browser"] = ["chrome", "msedge", "firefox", "brave", "opera"],
        ["chrome"] = ["chrome", "google chrome"],
        ["edge"] = ["msedge", "microsoft edge"],
        ["vscode"] = ["code", "visual studio code"],
        ["bloco de notas"] = ["notepad", "bloco de notas"],
        ["calculadora"] = ["calculator", "calculadora", "calc"],
        ["explorador"] = ["explorer", "explorador de arquivos", "arquivos"],
        ["arquivos"] = ["explorer", "explorador de arquivos"],
        ["terminal"] = ["windowsterminal", "terminal", "wt"],
        ["configuracoes"] = ["systemsettings", "configuracoes", "settings"],
        ["antigravity"] = ["antigravity", "agy"]
    };

    private readonly object _indexLock = new();
    private List<InstalledAppEntry> _installedApps = [];
    private DateTime _lastIndexUtc = DateTime.MinValue;
    private int _indexing;

    public WindowsAppResolver()
    {
        // Warm index asynchronously in background so first open is instant
        _ = Task.Run(RefreshInstalledAppsIndex);
    }

    public OpenResolutionResult ResolveAndOpen(string rawQuery)
    {
        var query = rawQuery.Trim();
        if (string.IsNullOrEmpty(query))
            return new OpenResolutionResult(false, "error", "empty_target");

        // 1. Safe HTTP/HTTPS URLs
        if (query.Contains("://", StringComparison.Ordinal))
        {
            if (!query.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !query.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return new OpenResolutionResult(false, "error", "open_scheme_refused");

            Process.Start(new ProcessStartInfo(query) { UseShellExecute = true });
            return new OpenResolutionResult(true, "url", query);
        }

        var cleaned = StripFillerWords(query);
        var compactQuery = Compact(cleaned);

        // 2. Known Windows folders & ms-settings
        if (TryResolveFolderOrSystemUri(cleaned, compactQuery, out var sysTarget))
        {
            Process.Start(new ProcessStartInfo(sysTarget) { UseShellExecute = true });
            return new OpenResolutionResult(true, "folder", sysTarget);
        }

        // 3. Tier 1: Already running or MINIMIZED window — restore & bring to foreground!
        var ownPid = (uint)Environment.ProcessId;
        var windows = UiaService.ListDesktopWindows(ownPid, includeMinimized: true);
        var bestWindow = FindBestMatchingWindow(cleaned, compactQuery, windows);
        if (bestWindow is not null)
        {
            var wasMin = bestWindow.IsMinimized;
            var restored = BringWindowToForeground(bestWindow.Handle);
            if (restored)
            {
                return new OpenResolutionResult(true, wasMin ? "window-restore" : "window-focus",
                    $"{bestWindow.ProcessName} ({bestWindow.Title})");
            }
            return new OpenResolutionResult(
                false,
                "uipi-blocked",
                $"uipi_blocked: a janela '{bestWindow.Title}' ({bestWindow.ProcessName}) continuou minimizada — provavelmente está em modo Administrador (o Windows UIPI bloqueia restaurá-la via API; clique no ícone dela na barra de tarefas com click X Y usando norm1000).");
        }

        // 4. Tier 2: Installed Windows apps (Start Menu .lnk + App Paths + UWP StartApps)
        EnsureIndexFresh();
        List<InstalledAppEntry> snapshot;
        lock (_indexLock) snapshot = [.. _installedApps];

        var bestApp = FindBestMatchingApp(cleaned, compactQuery, snapshot);
        if (bestApp is not null)
        {
            LaunchInstalledApp(bestApp);
            return new OpenResolutionResult(true, bestApp.IsUwpAumid ? "uwp-app" : "installed-app", bestApp.DisplayName);
        }

        // 5. Tier 3: Direct executable/path fallback
        if (TryResolveBuiltinExe(cleaned, compactQuery, out var exeName))
        {
            Process.Start(new ProcessStartInfo(exeName) { UseShellExecute = true });
            return new OpenResolutionResult(true, "exe", exeName);
        }

        if (File.Exists(query) || Directory.Exists(query))
        {
            Process.Start(new ProcessStartInfo(query) { UseShellExecute = true });
            return new OpenResolutionResult(true, "path", query);
        }

        try
        {
            Process.Start(new ProcessStartInfo(cleaned) { UseShellExecute = true });
            return new OpenResolutionResult(true, "shell", cleaned);
        }
        catch (Exception ex)
        {
            return new OpenResolutionResult(false, "error", $"open_failed: '{query}' não encontrado ({ex.Message})");
        }
    }

    public static bool BringWindowToForeground(nint hwnd)
    {
        if (hwnd == 0) return false;
        NativeMethods.AllowSetForegroundWindow(-1);
        var wasMinimized = NativeMethods.IsIconic(hwnd);
        if (wasMinimized)
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            NativeMethods.SwitchToThisWindow(hwnd, true);
        }
        else
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
        }

        var fg = NativeMethods.GetForegroundWindow();
        var curTid = NativeMethods.GetCurrentThreadId();
        var fgTid = fg != 0 ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
        var targetTid = NativeMethods.GetWindowThreadProcessId(hwnd, out _);

        var attachedFg = false;
        var attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
                attachedFg = NativeMethods.AttachThreadInput(curTid, fgTid, true);
            if (targetTid != 0 && targetTid != curTid && targetTid != fgTid)
                attachedTarget = NativeMethods.AttachThreadInput(curTid, targetTid, true);

            NativeMethods.BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) NativeMethods.AttachThreadInput(curTid, targetTid, false);
            if (attachedFg) NativeMethods.AttachThreadInput(curTid, fgTid, false);
        }

        if (wasMinimized)
        {
            Thread.Sleep(90);
            // Verify window actually un-minimized (fails honestly if blocked by Windows Admin UIPI)
            if (NativeMethods.IsIconic(hwnd))
                return false;
        }
        return true;
    }

    public static VisibleWindow? FindBestMatchingWindow(string cleanedQuery, string compactQuery, IReadOnlyList<VisibleWindow> windows)
    {
        var candidates = ExpandAliasCandidates(cleanedQuery, compactQuery);
        VisibleWindow? best = null;
        int bestScore = 0;

        foreach (var w in windows)
        {
            var procCompact = Compact(w.ProcessName);
            var titleCompact = Compact(w.Title);
            var titleNorm = Normalize(w.Title);
            var score = 0;

            foreach (var cand in candidates)
            {
                if (string.IsNullOrEmpty(cand)) continue;
                if (procCompact == cand) score = Math.Max(score, 100);
                else if (procCompact.StartsWith(cand, StringComparison.Ordinal) && cand.Length >= 3) score = Math.Max(score, 88);
                else if (cand.Length >= 4 && procCompact.Contains(cand, StringComparison.Ordinal)) score = Math.Max(score, 80);
                else if (cand.Length >= 4 && titleCompact.Contains(cand, StringComparison.Ordinal)) score = Math.Max(score, 74);
                else if (cand.Length >= 4 && titleNorm.Contains(cand, StringComparison.Ordinal)) score = Math.Max(score, 70);
                else if (cand.Length >= 5 && LevenshteinDistance(procCompact, cand) <= 2) score = Math.Max(score, 78);
            }

            // Slight preference for minimized windows when user asks to "open" an app
            if (score > 0 && w.IsMinimized) score += 2;

            if (score > bestScore)
            {
                bestScore = score;
                best = w;
            }
        }

        return bestScore >= 70 ? best : null;
    }

    public static InstalledAppEntry? FindBestMatchingApp(string cleanedQuery, string compactQuery, IReadOnlyList<InstalledAppEntry> apps)
    {
        var candidates = ExpandAliasCandidates(cleanedQuery, compactQuery);
        InstalledAppEntry? best = null;
        int bestScore = 0;

        foreach (var app in apps)
        {
            var nameCompact = Compact(app.DisplayName);
            if (string.IsNullOrEmpty(nameCompact)) continue;
            var score = 0;

            foreach (var cand in candidates)
            {
                if (string.IsNullOrEmpty(cand)) continue;
                if (nameCompact == cand) score = Math.Max(score, 100);
                else if (nameCompact.StartsWith(cand, StringComparison.Ordinal) && cand.Length >= 3) score = Math.Max(score, 88);
                else if (cand.Length >= 4 && nameCompact.Contains(cand, StringComparison.Ordinal)) score = Math.Max(score, 78);
                else if (cand.Length >= 5 && LevenshteinDistance(nameCompact, cand) <= 2) score = Math.Max(score, 74);
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = app;
            }
        }

        return bestScore >= 74 ? best : null;
    }

    private static void LaunchInstalledApp(InstalledAppEntry app)
    {
        if (app.IsUwpAumid)
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{app.Target}")
            {
                UseShellExecute = true
            });
        }
        else
        {
            Process.Start(new ProcessStartInfo(app.Target) { UseShellExecute = true });
        }
    }

    private void EnsureIndexFresh()
    {
        bool empty;
        lock (_indexLock) empty = _installedApps.Count == 0;
        if (empty)
            RefreshInstalledAppsIndex();
        else if ((DateTime.UtcNow - _lastIndexUtc) > TimeSpan.FromMinutes(10))
            _ = Task.Run(RefreshInstalledAppsIndex);
    }

    private void RefreshInstalledAppsIndex()
    {
        if (Interlocked.Exchange(ref _indexing, 1) == 1) return;
        try
        {
            var list = new List<InstalledAppEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Start Menu shortcuts (.lnk) — User & Common
            var startDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            };

            foreach (var dir in startDirs)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                try
                {
                    foreach (var lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                    {
                        var name = Path.GetFileNameWithoutExtension(lnk);
                        if (string.IsNullOrWhiteSpace(name) || name.Contains("uninstall", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (seen.Add($"lnk:{name}"))
                            list.Add(new InstalledAppEntry(name, lnk, IsUwpAumid: false));
                    }
                }
                catch { }
            }

            // 2. Registry App Paths (HKLM + HKCU)
            ReadAppPaths(Registry.CurrentUser, list, seen);
            ReadAppPaths(Registry.LocalMachine, list, seen);

            // 3. UWP / StartApps (WhatsApp, Spotify, Store apps, etc.)
            ReadStartApps(list, seen);

            lock (_indexLock)
            {
                _installedApps = list;
                _lastIndexUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _indexing, 0);
        }
    }

    private static void ReadAppPaths(RegistryKey root, List<InstalledAppEntry> list, HashSet<string> seen)
    {
        try
        {
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
            if (key is null) return;
            foreach (var subName in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(subName);
                var exePath = sub?.GetValue(null) as string;
                if (string.IsNullOrWhiteSpace(exePath)) continue;
                exePath = exePath.Trim().Trim('"');
                var friendly = Path.GetFileNameWithoutExtension(subName);
                if (seen.Add($"reg:{friendly}"))
                    list.Add(new InstalledAppEntry(friendly, exePath, IsUwpAumid: false));
            }
        }
        catch { }
    }

    private static void ReadStartApps(List<InstalledAppEntry> list, HashSet<string> seen)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; Get-StartApps | ConvertTo-Json -Compress");

            using var proc = Process.Start(psi);
            if (proc is null) return;
            var json = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3500);
            if (string.IsNullOrWhiteSpace(json)) return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var name = item.TryGetProperty("Name", out var n) ? n.GetString() : null;
                var appId = item.TryGetProperty("AppID", out var a) ? a.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(appId)) continue;
                if (seen.Add($"uwp:{name}"))
                    list.Add(new InstalledAppEntry(name, appId, IsUwpAumid: true));
            }
        }
        catch { }
    }

    private static bool TryResolveFolderOrSystemUri(string cleaned, string compact, out string target)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        target = compact switch
        {
            "downloads" => Path.Combine(user, "Downloads"),
            "documents" or "documentos" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "desktop" or "areadetrabalho" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "pictures" or "imagens" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "music" or "musica" or "musicas" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "configuracoes" or "settings" => "ms-settings:",
            _ => ""
        };
        return target.Length > 0;
    }

    private static bool TryResolveBuiltinExe(string cleaned, string compact, out string exe)
    {
        exe = compact switch
        {
            "notepad" or "blocodenotas" => "notepad.exe",
            "calculator" or "calculadora" or "calc" => "calc.exe",
            "explorer" or "explorador" or "exploradordearquivos" or "arquivos" => "explorer.exe",
            "chrome" or "googlechrome" or "navegador" or "browser" => "chrome.exe",
            "edge" or "microsoftedge" => "msedge.exe",
            "code" or "vscode" or "visualstudiocode" => "code",
            "terminal" or "windowsterminal" or "novoterminal" => "wt.exe",
            "wsl" or "ubuntu" or "linux" => "wsl.exe",
            "paint" => "mspaint.exe",
            "cmd" or "prompt" or "promptdecomando" => "cmd.exe",
            "powershell" => "powershell.exe",
            _ => ""
        };
        return exe.Length > 0;
    }

    private static List<string> ExpandAliasCandidates(string cleanedQuery, string compactQuery)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(compactQuery)) set.Add(compactQuery);
        var norm = Normalize(cleanedQuery);
        if (!string.IsNullOrEmpty(norm)) set.Add(norm);

        if (FriendlyAliases.TryGetValue(norm, out var aliases)
            || FriendlyAliases.TryGetValue(compactQuery, out aliases))
        {
            foreach (var a in aliases) set.Add(Compact(a));
        }
        return [.. set];
    }

    public static string StripFillerWords(string input)
    {
        var tokens = Normalize(input).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = tokens.Where(t => !FillerWords.Contains(t)).ToArray();
        return kept.Length > 0 ? string.Join(' ', kept) : Normalize(input);
    }

    public static string Normalize(string s)
    {
        var formD = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else sb.Append(' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static string Compact(string s) => Normalize(s).Replace(" ", "");

    private static int LevenshteinDistance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 3) return 99;
        var dp = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) dp[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var prev = dp[0];
            dp[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var tmp = dp[j];
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[j] = Math.Min(Math.Min(dp[j] + 1, dp[j - 1] + 1), prev + cost);
                prev = tmp;
            }
        }
        return dp[b.Length];
    }
}
