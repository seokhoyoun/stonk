using Stonk.Worker.Virtual;

namespace Stonk.Tests.Virtual;

/// <summary>Writing the virtual account's files when another process briefly holds them.</summary>
public sealed class VirtualAccountWriteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-virtual-write-{Guid.NewGuid():N}");

    public VirtualAccountWriteTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AFileHeldForAMoment_IsStillWritten_AfterAShortRetry()
    {
        var path = Path.Combine(_root, "virtual-account.json");
        File.WriteAllText(path, "old");

        // Another process holds the file (as a virus scanner may on Windows) and lets go soon.
        // Its own thread, not the thread pool: other tests running at the same time must not
        // be able to delay the release past the retry window.
        var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = new Thread(() =>
        {
            Thread.Sleep(60);
            holder.Dispose();
        });
        release.Start();

        VirtualAccount.WriteAtomically(path, "new");
        release.Join();

        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void AFileHeldForLonger_StillFails_AfterABoundedNumberOfTries()
    {
        Assert.True(VirtualAccount.MoveRetryDelays.Sum(d => d.TotalMilliseconds) < 1_000);
        if (!OperatingSystem.IsWindows())
        {
            return; // elsewhere an open file does not stop the rename
        }

        var path = Path.Combine(_root, "virtual-account.json");
        File.WriteAllText(path, "old");
        using var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var error = Record.Exception(() => VirtualAccount.WriteAtomically(path, "new"));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.GetType().Name);
    }
}
