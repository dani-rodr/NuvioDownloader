using NuvioDownloader.Updater;

namespace NuvioDownloader.Tests;

public sealed class RegistryProbeTests
{
    [Fact]
    public async Task UpdateNowProbe_AlreadyCurrentDoesNotRequestMaintenance()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-probe-" + Guid.NewGuid().ToString("N"));
        var control = Path.Combine(root, "control");
        Directory.CreateDirectory(Path.Combine(control, "docker-config"));
        Directory.CreateDirectory(Path.Combine(control, "status"));
        var tokenPath = Path.Combine(control, "ghcr-read-token");
        await File.WriteAllTextAsync(tokenPath, "synthetic-token");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var digest = new string('a', 64);
        try
        {
            var runner = new FakeRunner { Handler = args =>
            {
                if (args[0] == "login") return new ProcessResult(0, "");
                if (args.SequenceEqual(["inspect", "--format", "{{.Image}}", "nuvio-downloader"])) return new ProcessResult(0, "sha256:same");
                if (args.SequenceEqual(["image", "inspect", "sha256:same", "--format", "{{range .RepoDigests}}{{println .}}{{end}}"])
                    || args.SequenceEqual(["image", "inspect", "ghcr.io/dani-rodr/nuviodownloader:latest", "--format", "{{range .RepoDigests}}{{println .}}{{end}}"]))
                    return new ProcessResult(0, $"ghcr.io/dani-rodr/nuviodownloader@sha256:{digest}");
                if (args.SequenceEqual(["image", "inspect", "sha256:same", "--format", "{{.Os}}/{{.Architecture}}"])) return new ProcessResult(0, "linux/amd64");
                if (args.SequenceEqual(["manifest", "inspect", "--verbose", "ghcr.io/dani-rodr/nuviodownloader:latest"])) return new ProcessResult(0, Manifest(digest));
                if (args.SequenceEqual(["image", "inspect", "sha256:same", "--format", "{{json .Config.Labels}}"]))
                    return new ProcessResult(0, "{\"org.opencontainers.image.revision\":\"abcdef1234567890\"}");
                throw new Xunit.Sdk.XunitException("Unexpected docker invocation.");
            } };
            var probe = new RegistryProbe(root, runner, TimeProvider.System, enforceLinuxLayout: false);

            var result = await probe.CheckOnlyAsync(new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "UpdateNow", DateTimeOffset.UtcNow, null), CancellationToken.None);

            Assert.Equal("UpToDate", result.Status);
            Assert.False(File.Exists(Path.Combine(control, "maintenance", "maintenance-request.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateNowProbe_ChecksManifestWithoutPullingImageAndWritesValidatedDigest()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-probe-" + Guid.NewGuid().ToString("N"));
        var control = Path.Combine(root, "control");
        Directory.CreateDirectory(Path.Combine(control, "docker-config"));
        Directory.CreateDirectory(Path.Combine(control, "status"));
        var tokenPath = Path.Combine(control, "ghcr-read-token");
        await File.WriteAllTextAsync(tokenPath, "synthetic-token");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var oldDigest = new string('b', 64);
        var newDigest = new string('a', 64);
        var runner = new FakeRunner
        {
            Handler = args =>
            {
                if (args.SequenceEqual(["login", "ghcr.io", "--username", "dani-rodr", "--password-stdin"])) return new ProcessResult(0, "");
                if (args.SequenceEqual(["inspect", "--format", "{{.Image}}", "nuvio-downloader"])) return new ProcessResult(0, "sha256:old-image\n");
                if (args.SequenceEqual(["image", "inspect", "sha256:old-image", "--format", "{{range .RepoDigests}}{{println .}}{{end}}"])) return new ProcessResult(0, "");
                if (args.SequenceEqual(["inspect", "--format", "{{.Config.Image}}", "nuvio-downloader"])) return new ProcessResult(0, $"ghcr.io/dani-rodr/nuviodownloader:latest@sha256:{oldDigest}\n");
                if (args.SequenceEqual(["image", "inspect", $"ghcr.io/dani-rodr/nuviodownloader:latest@sha256:{oldDigest}", "--format", "{{.Id}}"])) return new ProcessResult(0, "sha256:old-image\n");
                if (args.SequenceEqual(["image", "inspect", "sha256:old-image", "--format", "{{.Os}}/{{.Architecture}}"])) return new ProcessResult(0, "linux/amd64");
                if (args.SequenceEqual(["manifest", "inspect", "--verbose", "ghcr.io/dani-rodr/nuviodownloader:latest"])) return new ProcessResult(0, Manifest(newDigest));
                if (args.SequenceEqual(["inspect", "--format", "{{.Config.Image}}", "nuvio-downloader"])) return new ProcessResult(0, $"ghcr.io/dani-rodr/nuviodownloader:latest@sha256:{oldDigest}\n");
                if (args.SequenceEqual(["image", "inspect", $"ghcr.io/dani-rodr/nuviodownloader:latest@sha256:{oldDigest}", "--format", "{{.Id}}"])) return new ProcessResult(0, "sha256:old-image\n");
                if (args.SequenceEqual(["image", "inspect", "sha256:old-image", "--format", "{{json .Config.Labels}}"])
                    || args.SequenceEqual(["image", "inspect", "sha256:new-image", "--format", "{{json .Config.Labels}}"]))
                    return new ProcessResult(0, "{\"org.opencontainers.image.revision\":\"abcdef1234567890\",\"org.opencontainers.image.version\":\"v1.2.3\"}");
                throw new Xunit.Sdk.XunitException("Unexpected docker invocation.");
            }
        };
        try
        {
            var probe = new RegistryProbe(root, runner, new FixedClock(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero)), enforceLinuxLayout: false);
            var result = await probe.CheckOnlyAsync(new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "UpdateNow", DateTimeOffset.UtcNow, null), CancellationToken.None);

            Assert.Equal("UpdateAvailable", result.Status);
            Assert.DoesNotContain(runner.Calls, call => call[0] == "pull");
            Assert.Contains(runner.Calls, call => call.SequenceEqual(["manifest", "inspect", "--verbose", "ghcr.io/dani-rodr/nuviodownloader:latest"]));
            Assert.DoesNotContain(runner.Calls, call => call.Contains("compose", StringComparer.Ordinal));
            var status = await File.ReadAllTextAsync(Path.Combine(control, "status", "update-status.json"));
            Assert.Contains("UpdateAvailable", status, StringComparison.Ordinal);
            Assert.Contains("sha256:" + new string('a', 64), status, StringComparison.Ordinal);
            Assert.Contains("abcdef1", status, StringComparison.Ordinal);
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

    [Fact]
    public async Task CheckOnly_FailedManifestInspectionDoesNotOpenMaintenance()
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
            var runner = new FakeRunner { Handler = args =>
            {
                if (args.SequenceEqual(["manifest", "inspect", "--verbose", "ghcr.io/dani-rodr/nuviodownloader:latest"])) return new ProcessResult(1, "private registry detail");
                if (args.SequenceEqual(["inspect", "--format", "{{.Image}}", "nuvio-downloader"])) return new ProcessResult(0, "sha256:old-image");
                if (args.SequenceEqual(["image", "inspect", "sha256:old-image", "--format", "{{range .RepoDigests}}{{println .}}{{end}}" ]))
                    return new ProcessResult(0, "ghcr.io/dani-rodr/nuviodownloader@sha256:" + new string('b', 64));
                if (args.SequenceEqual(["image", "inspect", "sha256:old-image", "--format", "{{.Os}}/{{.Architecture}}"])) return new ProcessResult(0, "linux/amd64");
                return new ProcessResult(0, "");
            } };
            var probe = new RegistryProbe(root, runner, TimeProvider.System, enforceLinuxLayout: false);
            var exception = await Assert.ThrowsAsync<UpdaterOperationException>(() => probe.CheckOnlyAsync(
                new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "UpdateNow", DateTimeOffset.UtcNow, null), CancellationToken.None));

            Assert.Equal("DockerOperationFailed", exception.Code);
            Assert.DoesNotContain("private", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(control, "maintenance", "maintenance-request.json")));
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

    private static string Manifest(string digest) =>
        $"[{{\"Descriptor\":{{\"digest\":\"sha256:{digest}\",\"platform\":{{\"architecture\":\"amd64\",\"os\":\"linux\"}}}}}}]";

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
