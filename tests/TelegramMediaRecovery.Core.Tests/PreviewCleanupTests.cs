using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class PreviewCleanupTests
{
    [Fact]
    public void StartupLeavesLiveSessionsAndUnmarkedDirectoriesAlone()
    {
        using var fixture = new RecoveryFixture();
        var root = Path.Combine(fixture.Root, "temporary-previews");
        using var live = PreviewCleanup.OpenDirectory(root, Guid.NewGuid());
        var livePath = live.Register($"{Guid.NewGuid():N}.wav");
        var sample = RecoveryFixture.Wave(14);
        File.WriteAllBytes(livePath, sample);

        var unmarked = Path.Combine(root, $"preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(unmarked);
        var unownedPath = Path.Combine(unmarked, $"{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(unownedPath, sample);

        PreviewCleanup.Resume(root);

        Assert.Equal(sample, File.ReadAllBytes(livePath));
        Assert.Equal(sample, File.ReadAllBytes(unownedPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupRetriesAnAbandonedPreviewAfterItsExternalReaderCloses(bool changeExtensionCase)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        var originalRoot = Path.Combine(fixture.Root, "original");
        using var original = PreviewCleanup.OpenDirectory(originalRoot, Guid.NewGuid());
        var name = $"{Guid.NewGuid():N}.wav";
        var originalPath = original.Register(name);
        var sample = RecoveryFixture.Wave(37);
        File.WriteAllBytes(originalPath, sample);
        Assert.True(original.RetainForExternalOpen(originalPath, DateTimeOffset.UtcNow.AddSeconds(-1)));

        // Copy the on-disk state to a directory that has no in-memory retry registration.
        var restartRoot = Path.Combine(fixture.Root, "restart");
        var abandoned = Path.Combine(restartRoot, Path.GetFileName(original.Path));
        Directory.CreateDirectory(abandoned);
        using (File.Open(originalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            original.Dispose();
            foreach (var path in Directory.EnumerateFiles(original.Path))
            {
                File.Copy(path, Path.Combine(abandoned, Path.GetFileName(path)));
            }
        }

        var abandonedPath = Path.Combine(abandoned, name);
        var unregisteredPath = Path.Combine(abandoned, $"{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(unregisteredPath, sample);
        if (changeExtensionCase)
        {
            var renamed = Path.ChangeExtension(abandonedPath, ".WAV");
            File.Move(abandonedPath, renamed);
            Assert.Contains(renamed, Directory.EnumerateFiles(abandoned));
            if (!File.Exists(abandonedPath))
            {
                // A case-sensitive directory treats the renamed path as unregistered.
                PreviewCleanup.Resume(restartRoot);
                Assert.Equal(sample, File.ReadAllBytes(renamed));
                return;
            }
            abandonedPath = renamed;
        }
        using (var player = File.Open(abandonedPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            PreviewCleanup.Resume(restartRoot);
            Assert.True(File.Exists(abandonedPath));
            Assert.Equal(sample[0], player.ReadByte());
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (File.Exists(abandonedPath)) { await Task.Delay(50, timeout.Token); }
        Assert.Equal(sample, File.ReadAllBytes(unregisteredPath));
    }
}
