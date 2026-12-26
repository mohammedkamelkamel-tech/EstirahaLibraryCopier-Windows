using System.Text.RegularExpressions;

namespace EstirahaLibraryCopier.Core.Storage;

/// <summary>
/// Manages safe startup/shutdown lockfile detection and persistent diagnostic error logging
/// so the application recovers cleanly from crashes or hangs instead of re-entering a broken state.
/// Never writes plaintext secrets or tokens to disk.
/// </summary>
public sealed partial class AppHealthGuard
{
    private readonly string _dataDirectory;
    private readonly string _lockFilePath;
    private readonly string _logFilePath;
    private readonly object _logLock = new();
    private bool _markedCleanShutdown;

    public bool RecoveredFromUncleanExit { get; private set; }
    public string PreviousLockInfo { get; private set; } = string.Empty;
    public string LogFilePath => _logFilePath;
    public string DataDirectory => _dataDirectory;

    public event Action<string, string, string>? LogWritten;

    public AppHealthGuard(string? customDataDirectory = null)
    {
        _dataDirectory = string.IsNullOrWhiteSpace(customDataDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EstirahaLibraryCopier")
            : customDataDirectory;

        _lockFilePath = Path.Combine(_dataDirectory, "session.lock");
        _logFilePath = Path.Combine(_dataDirectory, "logs", "app.log");
    }

    /// <summary>
    /// Checks if the previous run terminated abnormally (hang/force-close/crash),
    /// writes a fresh lock marker for the current process, and prepares recovery flags.
    /// </summary>
    public void BeginSession()
    {
        Directory.CreateDirectory(_dataDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(_logFilePath)!);

        if (File.Exists(_lockFilePath))
        {
            try
            {
                PreviousLockInfo = File.ReadAllText(_lockFilePath).Trim();
            }
            catch
            {
                PreviousLockInfo = "Unknown previous session";
            }

            RecoveredFromUncleanExit = true;
            Log("WARN", "AppHealth", $"تم اكتشاف إغلاق غير طبيعي للجلسة السابقة ({PreviousLockInfo}) — سيتم البدء بجلسة متصفح آمنة دون استعادة الحالة التالفة.");
        }

        try
        {
            var marker = $"PID={Environment.ProcessId};StartedUtc={DateTimeOffset.UtcNow:O};Version=1.4.0";
            File.WriteAllText(_lockFilePath, marker);
            _markedCleanShutdown = false;
        }
        catch (Exception ex)
        {
            Log("WARN", "AppHealth", $"تعذّر إنشاء ملف قفل الجلسة: {ex.Message}");
        }

        Log("INFO", "AppHealth", $"بدء جلسة جديدة (PID={Environment.ProcessId}).");
    }

    /// <summary>
    /// Marks a clean shutdown and removes the session lockfile so the next launch starts normally.
    /// </summary>
    public void EndSessionCleanly()
    {
        if (_markedCleanShutdown)
            return;

        _markedCleanShutdown = true;
        Log("INFO", "AppHealth", $"إغلاق طبيعي وآمن للبرنامج (PID={Environment.ProcessId}).");

        try
        {
            if (File.Exists(_lockFilePath))
                File.Delete(_lockFilePath);
        }
        catch
        {
            // Ignore lock cleanup race on shutdown
        }
    }

    /// <summary>
    /// Returns a safe WebView2 user-data directory for the given profile key.
    /// If recovering from an unclean exit or manual browser reset, cleans stale WebView2 lockfiles
    /// or switches to a fresh recovery profile directory so Chromium never deadlocks on startup.
    /// </summary>
    public string PrepareSafeWebViewDataFolder(string profileKey, bool forceFreshReset = false)
    {
        var baseWebViewDir = Path.Combine(_dataDirectory, "WebView2");
        Directory.CreateDirectory(baseWebViewDir);

        var primaryDir = Path.Combine(baseWebViewDir, profileKey);

        if (RecoveredFromUncleanExit || forceFreshReset || IsWebViewLockHeld(primaryDir))
        {
            TryCleanStaleWebViewLocks(primaryDir);

            // Switch to a clean isolated recovery slot so a corrupted/locked previous WebView2 session
            // is NEVER restored after a hang, crash, or manual browser restart.
            var recoveryDir = Path.Combine(
                baseWebViewDir,
                $"{profileKey}-recovery-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}");
            Directory.CreateDirectory(recoveryDir);
            Log("WARN", "WebView2", $"تم تجهيز مجلد جلسة متصفح نظيف ({Path.GetFileName(recoveryDir)}) دون استعادة جلسة تالفة.");
            return recoveryDir;
        }

        Directory.CreateDirectory(primaryDir);
        return primaryDir;
    }

    public void Log(string level, string source, string message)
    {
        var sanitized = RedactSecrets(message);
        var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{level}] [{source}] {sanitized}";

        try
        {
            lock (_logLock)
            {
                var logDir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrWhiteSpace(logDir))
                    Directory.CreateDirectory(logDir);

                // Rotate log file if it grows above 2 MB
                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length > 2 * 1024 * 1024)
                {
                    var backup = _logFilePath + ".old";
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Move(_logFilePath, backup, overwrite: true);
                }

                File.AppendAllText(_logFilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Never throw from logging
        }

        LogWritten?.Invoke(level, source, sanitized);
    }

    public static string RedactSecrets(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var step1 = QuerySecretRegex().Replace(input, "$1***");
        return HeaderSecretRegex().Replace(step1, "$1***");
    }

    private void TryCleanStaleWebViewLocks(string profileDir)
    {
        if (!Directory.Exists(profileDir))
            return;

        string[] staleFiles =
        [
            Path.Combine(profileDir, "EBWebView", "Lockfile"),
            Path.Combine(profileDir, "EBWebView", "SingletonLock"),
            Path.Combine(profileDir, "EBWebView", "Default", "Current Session"),
            Path.Combine(profileDir, "EBWebView", "Default", "Current Tabs"),
            Path.Combine(profileDir, "EBWebView", "Default", "Last Session"),
            Path.Combine(profileDir, "EBWebView", "Default", "Last Tabs")
        ];

        foreach (var path in staleFiles)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // File still held by OS — caller will switch to a clean recovery slot
            }
        }
    }

    private static bool IsWebViewLockHeld(string profileDir)
    {
        var lockFile = Path.Combine(profileDir, "EBWebView", "Lockfile");
        if (!File.Exists(lockFile))
            return false;

        try
        {
            using var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch
        {
            return true;
        }
    }

    [GeneratedRegex(@"([?&](?:api_key|token|access_token|password|pw)=)([^&\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(Token=""|X-Emby-Token:\s*|Cookie:\s*)([^""\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderSecretRegex();
}
