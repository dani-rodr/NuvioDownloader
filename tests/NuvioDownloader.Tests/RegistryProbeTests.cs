using NuvioDownloader.Updater;

namespace NuvioDownloader.Tests;

public sealed class RegistryProbeTests
{
    [Fact]
    public async Task CheckOnly_PullsFixedImageAndWritesValidatedDigestWithoutApplyingIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-probe-" + Guid.NewGuid().ToString("N"));
        var control = Path.Combine(root, "control");
        Directory.CreateDirectory(Path.Combine(control, "docker-config"));
        Directory.CreateDirectory(Path.Combine(control, "status"));
        var tokenPath = Path.Combine(control, "ghcr-read-token");
        await File.WriteAllTextAsync(tokenPath, "synthetic-token");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var runner = new FakeRunner
        {
            Handler = args => args switch
            {
                ["login", "ghcr.io", "--username", "dani-rodr", "--password-stdin"] => new ProcessResult(0, ""),
                ["pull", "ghcr.io/dani-rodr/nuviodownloader:latest"] => new ProcessResult(0, ""),
                ["image", "inspect", "ghcr.io/dani-rodr/nuviodownloader:latest", "--format", "{{range .RepoDigests}}{{println .}}{{end}}"] =>
                    new ProcessResult(0, "ghcr.io/dani-rodr/nuviodownloader@sha256:" + new string('a', 64) + "\n"),
                ["inspect", "--format", "{{.Image}}", "nuvio-downloader"] => new ProcessResult(0, "sha256:old-image\n"),
                ["image", "inspect", "ghcr.io/dani-rodr/nuviodownloader:latest", "--format", "{{.Id}}"] => new ProcessResult(0, "sha256:new-image\n"),
                _ => throw new Xunit.Sdk.XunitException("Unexpected docker invocation.")
            }
        };
        try
        {
            var probe = new RegistryProbe(root, runner, new FixedClock(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero)), enforceLinuxLayout: false);
            var result = await probe.CheckOnlyAsync(new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "CheckOnly", DateTimeOffset.UtcNow, null), CancellationToken.None);

            Assert.Equal("UpdateAvailable", result.Status);
            Assert.Equal(5, runner.Calls.Count);
            Assert.DoesNotContain(runner.Calls, call => call.Contains("compose", StringComparer.Ordinal));
            var status = await File.ReadAllTextAsync(Path.Combine(control, "status", "update-status.json"));
            Assert.Contains("UpdateAvailable", status, StringComparison.Ordinal);
            Assert.Contains("sha256:" + new string('a', 64), status, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-token", status, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CheckOnly_RejectsNonZeroRegistryLoginWithoutLeakingOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-probe-" + Guid.NewGuid().ToString("N"));
        var control = Path.Combine(root, "control");
        Directory.CreateDirectory(Path.Combine(control, "docker-config"));
        Directory.CreateDirectory(Path.Combine(control, "status"));
        var tokenPath = Path.Combine(control, "ghcr-read-token");
        await File.WriteAllTextAsync(tokenPath, "synthetic-token");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var probe = new RegistryProbe(root, new FakeRunner { Handler = _ => new ProcessResult(1, "sensitive output") }, TimeProvider.System, enforceLinuxLayout: false);
            var exception = await Assert.ThrowsAsync<UpdaterOperationException>(() => probe.CheckOnlyAsync(
                new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "CheckOnly", DateTimeOffset.UtcNow, null), CancellationToken.None));
            Assert.Equal("RegistryAuthenticationFailed", exception.Code);
            Assert.DoesNotContain("sensitive", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];
        public Func<string[], ProcessResult> Handler { get; init; } = _ => new ProcessResult(0, "");
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? standardInput,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Assert.Equal("docker", fileName);
            if (arguments[0] == "login") Assert.Equal("synthetic-token", standardInput);
            Calls.Add(arguments.ToArray());
            return Task.FromResult(Handler(arguments.ToArray()));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
