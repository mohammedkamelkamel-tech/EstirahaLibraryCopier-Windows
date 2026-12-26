using System.Text.Json;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Security;

namespace EstirahaLibraryCopier.Core.Storage;

/// <summary>
/// Persists independent Estiraha profiles and app preferences locally in JSON,
/// encrypting sensitive tokens/passwords/cookies via ISecretProtector (Windows DPAPI).
/// </summary>
public sealed class SettingsStore
{
    private readonly string _settingsFilePath;
    private readonly ISecretProtector _secretProtector;
    private readonly object _ioLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public SettingsStore(string settingsFilePath, ISecretProtector secretProtector)
    {
        _settingsFilePath = settingsFilePath;
        _secretProtector = secretProtector;
    }

    public static string GetDefaultSettingsPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseDir, "EstirahaLibraryCopier", "settings.json");
    }

    public AppSettings Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_settingsFilePath))
            {
                return CreateDefaultSettings();
            }

            try
            {
                var json = File.ReadAllText(_settingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (settings is null || settings.Profiles.Count == 0)
                {
                    return CreateDefaultSettings();
                }

                EnsureRequiredProfiles(settings);
                return settings;
            }
            catch
            {
                // Quarantine corrupted settings file instead of crashing or hanging on startup
                try
                {
                    var corruptBackup = _settingsFilePath + ".corrupt";
                    File.Copy(_settingsFilePath, corruptBackup, overwrite: true);
                }
                catch { }

                return CreateDefaultSettings();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_ioLock)
        {
            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tempPath = _settingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
    }

    public void SetProfileSecret(EstirahaProfile profile, string? plaintextSecret)
    {
        if (string.IsNullOrWhiteSpace(plaintextSecret) || !profile.RememberCredentials)
        {
            profile.ProtectedSecret = string.Empty;
            return;
        }

        profile.ProtectedSecret = _secretProtector.Protect(plaintextSecret);
    }

    public string GetProfileSecret(EstirahaProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ProtectedSecret))
            return string.Empty;

        try
        {
            return _secretProtector.Unprotect(profile.ProtectedSecret);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static AppSettings CreateDefaultSettings()
    {
        var downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "EstirahaLibrary");

        return new AppSettings
        {
            Profiles =
            [
                EstirahaProfile.CreateDefaultAlHamoor(),
                EstirahaProfile.CreateDefaultSecondEstiraha()
            ],
            ActiveProfileId = "alhamoor-emby",
            DefaultDownloadDirectory = downloadsDir,
            MaxConcurrentDownloads = 2,
            CreateSubfoldersBySeries = true,
            SkipExistingCompletedFiles = true
        };
    }

    private static void EnsureRequiredProfiles(AppSettings settings)
    {
        if (!settings.Profiles.Any(p => p.Id == "alhamoor-emby"))
            settings.Profiles.Insert(0, EstirahaProfile.CreateDefaultAlHamoor());

        if (!settings.Profiles.Any(p => p.Id == "estiraha-portal-2"))
            settings.Profiles.Add(EstirahaProfile.CreateDefaultSecondEstiraha());

        if (!settings.Profiles.Any(p => p.Id == settings.ActiveProfileId))
            settings.ActiveProfileId = settings.Profiles[0].Id;
    }
}
