using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Security;
using EstirahaLibraryCopier.Core.Storage;
using EstirahaLibraryCopier.Core.Utilities;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

public sealed class SettingsAndPathTests
{
    [Fact]
    public void PathSanitizer_StripsInvalidCharsAndPreventsPathTraversal()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "EstirahaSafeRoot");
        var sanitized = PathSanitizer.SanitizeFileName("Movie: Part 1? <HD>.mkv");
        Assert.DoesNotContain(':', sanitized);
        Assert.DoesNotContain('?', sanitized);
        Assert.DoesNotContain('<', sanitized);

        var combined = PathSanitizer.CombineSafeDestination(baseDir, "../../escape/Series 01", "ep1.mkv");
        Assert.StartsWith(Path.GetFullPath(baseDir), combined, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("ep1.mkv", combined, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsStore_PreservesIndependentProfilesWithoutHardcodedSecrets()
    {
        var settingsPath = Path.Combine(Path.GetTempPath(), "EstirahaSettings_" + Guid.NewGuid().ToString("N"), "settings.json");

        try
        {
            var store = new SettingsStore(settingsPath, new InMemoryPlainSecretProtector());
            var loaded = store.Load();

            Assert.Equal(2, loaded.Profiles.Count);
            Assert.Equal("http://30.30.30.30:8096", loaded.Profiles[0].BaseUrl);
            Assert.Equal(EstirahaKind.EmbyServer, loaded.Profiles[0].Kind);
            Assert.Empty(loaded.Profiles[0].ProtectedSecret);

            Assert.Equal("http://30.10.10.10/", loaded.Profiles[1].BaseUrl);
            Assert.Equal(EstirahaKind.WebPortal, loaded.Profiles[1].Kind);
            Assert.Empty(loaded.Profiles[1].ProtectedSecret);

            store.SetProfileSecret(loaded.Profiles[0], "user-entered-token");
            store.Save(loaded);

            var reloaded = store.Load();
            Assert.Equal("user-entered-token", store.GetProfileSecret(reloaded.Profiles[0]));
            Assert.Equal(string.Empty, store.GetProfileSecret(reloaded.Profiles[1]));
        }
        finally
        {
            var dir = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
