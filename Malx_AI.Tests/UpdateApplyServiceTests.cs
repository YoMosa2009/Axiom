using System.Diagnostics;
using Malx_AI;
using Xunit;

namespace Malx_AI.Tests;

[Collection("ProcessLifecycleCollection")]
public sealed class UpdateApplyServiceTests
{
    // FilesAreIdentical gates whether the updater skips replacing a file entirely. A false
    // positive here would silently ship a stale file next to an otherwise-updated app -- these
    // cases exist specifically to catch that before it reaches a real update.
    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"AxiomUpdateApplyTest-{Guid.NewGuid():N}");

        public TempDir() => Directory.CreateDirectory(Path);

        public string WriteFile(string name, byte[] content)
        {
            string path = System.IO.Path.Combine(Path, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    [Fact]
    public void FilesAreIdentical_TrueForByteForByteEqualContent()
    {
        using var dir = new TempDir();
        byte[] content = "same content on both sides"u8.ToArray();
        string a = dir.WriteFile("a.dll", content);
        string b = dir.WriteFile("b.dll", content);

        Assert.True(UpdateApplyService.FilesAreIdentical(a, b));
    }

    [Fact]
    public void FilesAreIdentical_FalseForDifferentContentSameLength()
    {
        using var dir = new TempDir();
        string a = dir.WriteFile("a.dll", "AAAAAAAAAA"u8.ToArray());
        string b = dir.WriteFile("b.dll", "AAAAAAAAAB"u8.ToArray());

        Assert.False(UpdateApplyService.FilesAreIdentical(a, b));
    }

    [Fact]
    public void FilesAreIdentical_FalseForDifferentLength()
    {
        using var dir = new TempDir();
        string a = dir.WriteFile("a.dll", "short"u8.ToArray());
        string b = dir.WriteFile("b.dll", "a fair bit longer"u8.ToArray());

        Assert.False(UpdateApplyService.FilesAreIdentical(a, b));
    }

    [Fact]
    public void FilesAreIdentical_FalseWhenTargetMissing()
    {
        using var dir = new TempDir();
        string a = dir.WriteFile("a.dll", "content"u8.ToArray());
        string missing = System.IO.Path.Combine(dir.Path, "does-not-exist.dll");

        Assert.False(UpdateApplyService.FilesAreIdentical(a, missing));
    }

    [Theory]
    [InlineData((1 << 20) - 1)]  // just under one comparison buffer
    [InlineData(1 << 20)]        // exactly one comparison buffer
    [InlineData((1 << 20) + 1)]  // spills into a second buffer
    public void FilesAreIdentical_HandlesContentAcrossBufferBoundary(int length)
    {
        using var dir = new TempDir();
        var random = new Random(12345);
        byte[] content = new byte[length];
        random.NextBytes(content);

        string a = dir.WriteFile("a.bin", content);
        string b = dir.WriteFile("b.bin", (byte[])content.Clone());
        Assert.True(UpdateApplyService.FilesAreIdentical(a, b));

        // Flip the very last byte -- if chunked reads ever misaligned across the two streams,
        // a mismatch this close to the tail is exactly what that bug would miss.
        byte[] differsAtEnd = (byte[])content.Clone();
        differsAtEnd[^1] ^= 0xFF;
        string c = dir.WriteFile("c.bin", differsAtEnd);
        Assert.False(UpdateApplyService.FilesAreIdentical(a, c));
    }

    // TerminateOtherInstancesAtPath is the fix for a failed update's auto-restart silently
    // orphaning itself behind the single-instance dialog and then blocking every later update
    // attempt by holding the install directory's DLLs open forever. Every real failure this
    // session hit traced back to exactly that -- these cases confirm the path-matching that
    // decides what gets killed is neither too broad (kills the process we were told to leave
    // alone) nor too narrow (misses the process actually sitting at the installed path).
    // Each test runs its own uniquely named copy of ping.exe. TerminateOtherInstancesAtPath kills
    // every process with the given name at the given path, so pointing it at the system's
    // powershell.exe (as these tests once did) also killed unrelated PowerShell processes: other
    // tests' agent commands running in parallel (seen in CI as exit code -1 with no output), and
    // the developer's own shells.
    private sealed class Sleeper : IDisposable
    {
        private readonly string _folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"AxiomUpdateSleeper-{Guid.NewGuid():N}");

        public Sleeper(TimeSpan duration)
        {
            Directory.CreateDirectory(_folder);
            Name = $"AxiomUpdateTestSleeper{Guid.NewGuid():N}";
            ExecutablePath = System.IO.Path.Combine(_folder, Name + ".exe");
            File.Copy(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "PING.EXE"), ExecutablePath);
            Process = Process.Start(new ProcessStartInfo
            {
                FileName = ExecutablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                ArgumentList = { "-n", ((int)duration.TotalSeconds + 1).ToString(), "127.0.0.1" }
            })!;
            Thread.Sleep(250);
        }

        public string Name { get; }
        public string ExecutablePath { get; }
        public Process Process { get; }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException)
            {
            }
            Process.Dispose();
            for (int attempt = 0; attempt < 25 && Directory.Exists(_folder); attempt++)
            {
                try { Directory.Delete(_folder, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
            }
        }
    }

    [Fact]
    public void TerminateOtherInstancesAtPath_KillsMatchingProcessAtExpectedPath()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var sleeper = new Sleeper(TimeSpan.FromSeconds(30));
        Assert.False(sleeper.Process.HasExited);

        UpdateApplyService.TerminateOtherInstancesAtPath(sleeper.ExecutablePath, excludeProcessId: -1, sleeper.Name);

        sleeper.Process.WaitForExit(5000);
        Assert.True(sleeper.Process.HasExited);
    }

    [Fact]
    public void TerminateOtherInstancesAtPath_LeavesExcludedProcessIdRunning()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var sleeper = new Sleeper(TimeSpan.FromSeconds(5));
        Assert.False(sleeper.Process.HasExited);

        UpdateApplyService.TerminateOtherInstancesAtPath(sleeper.ExecutablePath, excludeProcessId: sleeper.Process.Id, sleeper.Name);

        Assert.False(sleeper.Process.HasExited);
    }

    [Fact]
    public void TerminateOtherInstancesAtPath_LeavesNonMatchingPathRunning()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var sleeper = new Sleeper(TimeSpan.FromSeconds(5));
        Assert.False(sleeper.Process.HasExited);

        UpdateApplyService.TerminateOtherInstancesAtPath(@"C:\some\other\install\dir\Malx_AI.exe", excludeProcessId: -1, sleeper.Name);

        Assert.False(sleeper.Process.HasExited);
    }
}
