using NuvioDownloader.Updater;

namespace NuvioDownloader.Tests;

public sealed class UpdateApplierSafetyTests
{
    [Fact]
    public async Task RestartAsync_DrainsAndRestartsCurrentContainerWithoutChangingImageConfiguration()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var requestId = Guid.NewGuid().ToString("N");
        var environment = "IMAGE_TAG=sha256:" + new string('a', 64) + "\nMEDIA_STORAGE_ID=test-storage\n";
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, ".env"), environment);
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, "compose.lxc.yaml"), "services: {}\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "ack", "maintenance-ack.json"),
            $$"""{"schemaVersion":1,"requestId":"{{requestId}}","state":"Idle","activeOperations":0,"updatedAt":"{{now:O}}"}""");
        var runner = new RestartRunner(now.AddMinutes(-1));
        var timeouts = new UpdaterTimeouts(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(20), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10));
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, timeouts: timeouts);

        var result = await applier.RestartAsync(new UpdaterRequest(1, requestId, "RestartNow", now, null), CancellationToken.None);

        Assert.Equal("Restarted", result.Status);
        Assert.Contains(runner.Calls, call => call.Contains("restart", StringComparer.Ordinal) && call.Contains("nuvio-downloader", StringComparer.Ordinal));
        Assert.DoesNotContain(runner.Calls, call => call.Contains("--force-recreate", StringComparer.Ordinal));
        Assert.Equal(environment, await File.ReadAllTextAsync(Path.Combine(sandbox.Root, ".env")));
        Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
        Assert.Contains("Restarted", await File.ReadAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestartAsync_DefersWhenApplicationDoesNotBecomeIdle()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, ".env"), "IMAGE_TAG=sha256:" + new string('a', 64) + "\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, "compose.lxc.yaml"), "services: {}\n");
        var runner = new RestartRunner(now.AddMinutes(-1));
        var timeouts = new UpdaterTimeouts(TimeSpan.FromMilliseconds(30), TimeSpan.FromMinutes(20), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(5));
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, timeouts: timeouts);

        var result = await applier.RestartAsync(new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "RestartNow", now, null), CancellationToken.None);

        Assert.Equal("DeferredBusy", result.Status);
        Assert.DoesNotContain(runner.Calls, call => call.Contains("restart", StringComparer.Ordinal));
        Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
    }

    [Fact]
    public async Task ApplyAsync_RejectsDigestNotPublishedByCheckOnlyWithoutDockerOrMaintenance()
    {
        await using var sandbox = await Sandbox.CreateAsync();
        var publishedDigest = "sha256:" + new string('a', 64);
        var requestedDigest = "sha256:" + new string('b', 64);
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json"),
            $$"""{"schemaVersion":1,"status":"UpdateAvailable","availableDigest":"{{publishedDigest}}","updatedAt":"{{DateTimeOffset.UtcNow:O}}"}""");
        var runner = new FakeRunner();
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false);

        var exception = await Assert.ThrowsAsync<UpdaterOperationException>(() => applier.ApplyAsync(
            new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "Apply", DateTimeOffset.UtcNow, requestedDigest), CancellationToken.None));

        Assert.Equal("TargetDigestNotAvailable", exception.Code);
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
        Assert.False(File.Exists(Path.Combine(sandbox.Control, "update-transaction.json")));
    }

    [Fact]
    public async Task RecoverAsync_ExpiredTransactionFailsClosedAndKeepsTransactionForOperator()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var requestId = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "update-transaction.json"),
            $$"""{"schemaVersion":1,"requestId":"{{requestId}}","previousTag":"latest@sha256:{{new string('a', 64)}}","newTag":"latest@sha256:{{new string('b', 64)}}","recoveryExpiresAtUtc":"{{now.AddMinutes(-1):O}}"}""");
        var runner = new FakeRunner();
        var applier = new UpdateApplier(sandbox.Root, runner, new FixedClock(now), enforceLinuxLayout: false);

        var exception = await Assert.ThrowsAsync<UpdaterOperationException>(() => applier.RecoverAsync(CancellationToken.None));

        Assert.Equal("RecoveryRequired", exception.Code);
        Assert.Empty(runner.Calls);
        Assert.True(File.Exists(Path.Combine(sandbox.Control, "update-transaction.json")));
        var status = await File.ReadAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json"));
        Assert.Contains("UpdateRecoveryRequired", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyAsync_UpdatesOnlyAfterDrainAndFreshPostRestartAcknowledgment()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var digest = "sha256:" + new string('b', 64);
        var previousDigest = "sha256:" + new string('a', 64);
        var media = Path.Combine(sandbox.Root, "media");
        var movies = Path.Combine(media, "movies");
        var staging = Path.Combine(media, ".nuvio-staging");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(staging);
        await File.WriteAllTextAsync(Path.Combine(movies, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(staging, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, ".env"), "IMAGE_TAG=latest@" + previousDigest + "\nMEDIA_STORAGE_ID=test-storage\nOTHER_SETTING=preserved\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, "compose.lxc.yaml"), "services: {}\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "ghcr-read-token"), "synthetic-token");
        var mountInfo = Path.Combine(sandbox.Root, "mountinfo");
        await File.WriteAllTextAsync(mountInfo, "29 23 0:27 / " + media + " rw,relatime - ext4 /dev/test rw\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json"),
            $$"""{"schemaVersion":1,"status":"UpdateAvailable","availableDigest":"{{digest}}","updatedAt":"{{now:O}}"}""");
        var runner = new ApplyRunner(sandbox.Control, previousDigest, digest, now);
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, media, mountInfo);
        using var acknowledgmentPump = new CancellationTokenSource();
        var pump = runner.WriteFreshAcknowledgmentsAsync(acknowledgmentPump.Token);
        try
        {
            var result = await applier.ApplyAsync(new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "Apply", now, digest), CancellationToken.None);

            Assert.Equal("Updated", result.Status);
            Assert.Contains(runner.Calls, call => call.Contains("--force-recreate", StringComparer.Ordinal));
            Assert.Contains(runner.Calls, call => call.Contains("--pull", StringComparer.Ordinal) && call.Contains("never", StringComparer.Ordinal));
            var environment = await File.ReadAllTextAsync(Path.Combine(sandbox.Root, ".env"));
            Assert.Contains("IMAGE_TAG=latest@" + digest, environment, StringComparison.Ordinal);
            Assert.Contains("OTHER_SETTING=preserved", environment, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(sandbox.Control, "update-transaction.json")));
            Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
            Assert.Contains("Updated", await File.ReadAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json")), StringComparison.Ordinal);
        }
        finally
        {
            acknowledgmentPump.Cancel();
            await pump;
        }
    }

    [Fact]
    public async Task ApplyAsync_CancellationBeforeTransactionReleasesMaintenanceGate()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var digest = "sha256:" + new string('b', 64);
        var previousDigest = "sha256:" + new string('a', 64);
        var media = Path.Combine(sandbox.Root, "media");
        var movies = Path.Combine(media, "movies");
        var staging = Path.Combine(media, ".nuvio-staging");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(staging);
        await File.WriteAllTextAsync(Path.Combine(movies, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(staging, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, ".env"), "IMAGE_TAG=latest@" + previousDigest + "\nMEDIA_STORAGE_ID=test-storage\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, "compose.lxc.yaml"), "services: {}\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "ghcr-read-token"), "synthetic-token");
        var mountInfo = Path.Combine(sandbox.Root, "mountinfo");
        await File.WriteAllTextAsync(mountInfo, "29 23 0:27 / " + media + " rw,relatime - ext4 /dev/test rw\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json"),
            $$"""{"schemaVersion":1,"status":"UpdateAvailable","availableDigest":"{{digest}}","updatedAt":"{{now:O}}"}""");
        var runner = new ApplyRunner(sandbox.Control, previousDigest, digest, now);
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, media, mountInfo);
        using var cancellation = new CancellationTokenSource();
        var applyTask = applier.ApplyAsync(
            new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "Apply", now, digest), cancellation.Token);
        await runner.ConfigurationValidated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applyTask);

        Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
        Assert.False(File.Exists(Path.Combine(sandbox.Control, "update-transaction.json")));
        Assert.DoesNotContain(runner.Calls, call => call.Contains("--force-recreate", StringComparer.Ordinal));
    }

    [Fact]
    public async Task ApplyAsync_BusyApplicationIsDeferredWithoutChangingDeployment()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var digest = "sha256:" + new string('b', 64);
        var previousDigest = "sha256:" + new string('a', 64);
        var media = Path.Combine(sandbox.Root, "media");
        var movies = Path.Combine(media, "movies");
        var staging = Path.Combine(media, ".nuvio-staging");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(staging);
        await File.WriteAllTextAsync(Path.Combine(movies, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(staging, ".nuvio-storage-id"), "test-storage");
        var envPath = Path.Combine(sandbox.Root, ".env");
        var originalEnvironment = "IMAGE_TAG=latest@" + previousDigest + "\nMEDIA_STORAGE_ID=test-storage\n";
        await File.WriteAllTextAsync(envPath, originalEnvironment);
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, "compose.lxc.yaml"), "services: {}\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "ghcr-read-token"), "synthetic-token");
        var mountInfo = Path.Combine(sandbox.Root, "mountinfo");
        await File.WriteAllTextAsync(mountInfo, "29 23 0:27 / " + media + " rw,relatime - ext4 /dev/test rw\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json"),
            $$"""{"schemaVersion":1,"status":"UpdateAvailable","availableDigest":"{{digest}}","updatedAt":"{{now:O}}"}""");
        var runner = new ApplyRunner(sandbox.Control, previousDigest, digest, now);
        var timeouts = new UpdaterTimeouts(TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(5));
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, media, mountInfo, timeouts);

        var result = await applier.ApplyAsync(new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "Apply", now, digest), CancellationToken.None);

        Assert.Equal("DeferredBusy", result.Status);
        Assert.Equal(originalEnvironment, await File.ReadAllTextAsync(envPath));
        Assert.DoesNotContain(runner.Calls, call => call.Contains("--force-recreate", StringComparer.Ordinal));
        Assert.False(File.Exists(Path.Combine(sandbox.Control, "update-transaction.json")));
        Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
    }

    [Fact]
    public async Task RecoverAsync_HealthyNewImageWithFreshIdleAckCompletesInterruptedTransaction()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var requestId = Guid.NewGuid().ToString("N");
        var runningDigest = "sha256:" + new string('b', 64);
        var previousDigest = "sha256:" + new string('a', 64);
        var media = Path.Combine(sandbox.Root, "media");
        var movies = Path.Combine(media, "movies");
        var staging = Path.Combine(media, ".nuvio-staging");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(staging);
        await File.WriteAllTextAsync(Path.Combine(movies, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(staging, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, ".env"), "MEDIA_STORAGE_ID=test-storage\n");
        var mountInfo = Path.Combine(sandbox.Root, "mountinfo");
        await File.WriteAllTextAsync(mountInfo, "29 23 0:27 / " + media + " rw,relatime - ext4 /dev/test rw\n");
        var transactionPath = Path.Combine(sandbox.Control, "update-transaction.json");
        await File.WriteAllTextAsync(transactionPath,
            $$"""{"schemaVersion":1,"requestId":"{{requestId}}","previousTag":"latest@{{previousDigest}}","newTag":"latest@{{runningDigest}}","recoveryExpiresAtUtc":"{{now.AddMinutes(10):O}}"}""");
        var runner = new ApplyRunner(sandbox.Control, runningDigest, runningDigest, now);
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, media, mountInfo);
        using var acknowledgmentPump = new CancellationTokenSource();
        var pump = runner.WriteFreshAcknowledgmentsAsync(acknowledgmentPump.Token);
        try
        {
            var result = await applier.RecoverAsync(CancellationToken.None);

            Assert.NotNull(result);
            Assert.Equal("Updated", result.Status);
            Assert.False(File.Exists(transactionPath));
            Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
            Assert.Contains("Updated", await File.ReadAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json")), StringComparison.Ordinal);
        }
        finally
        {
            acknowledgmentPump.Cancel();
            await pump;
        }
    }

    [Fact]
    public async Task ApplyAsync_ReadinessFailureRollsBackAndRequiresFreshRollbackAcknowledgment()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var digest = "sha256:" + new string('b', 64);
        var previousDigest = "sha256:" + new string('a', 64);
        var media = Path.Combine(sandbox.Root, "media");
        var movies = Path.Combine(media, "movies");
        var staging = Path.Combine(media, ".nuvio-staging");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(staging);
        await File.WriteAllTextAsync(Path.Combine(movies, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(staging, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, ".env"), "IMAGE_TAG=latest@" + previousDigest + "\nMEDIA_STORAGE_ID=test-storage\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, "compose.lxc.yaml"), "services: {}\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "ghcr-read-token"), "synthetic-token");
        var mountInfo = Path.Combine(sandbox.Root, "mountinfo");
        await File.WriteAllTextAsync(mountInfo, "29 23 0:27 / " + media + " rw,relatime - ext4 /dev/test rw\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json"),
            $$"""{"schemaVersion":1,"status":"UpdateAvailable","availableDigest":"{{digest}}","updatedAt":"{{now:O}}"}""");
        var runner = new ApplyRunner(sandbox.Control, previousDigest, digest, now, failFirstReadiness: true);
        var timeouts = new UpdaterTimeouts(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(5));
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, media, mountInfo, timeouts);
        using var acknowledgmentPump = new CancellationTokenSource();
        var pump = runner.WriteFreshAcknowledgmentsAsync(acknowledgmentPump.Token);
        try
        {
            var result = await applier.ApplyAsync(new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "Apply", now, digest), CancellationToken.None);

            Assert.Equal("RolledBack", result.Status);
            Assert.Equal(2, runner.RecreateCount);
            Assert.Contains("IMAGE_TAG=latest@" + previousDigest, await File.ReadAllTextAsync(Path.Combine(sandbox.Root, ".env")), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(sandbox.Control, "update-transaction.json")));
            Assert.False(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
        }
        finally
        {
            acknowledgmentPump.Cancel();
            await pump;
        }
    }

    [Fact]
    public async Task ApplyAsync_CancellationAfterDurableTransactionLeavesRecoveryFenceInPlace()
    {
        var now = DateTimeOffset.UtcNow;
        await using var sandbox = await Sandbox.CreateAsync();
        var digest = "sha256:" + new string('b', 64);
        var previousDigest = "sha256:" + new string('a', 64);
        var media = Path.Combine(sandbox.Root, "media");
        var movies = Path.Combine(media, "movies");
        var staging = Path.Combine(media, ".nuvio-staging");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(staging);
        await File.WriteAllTextAsync(Path.Combine(movies, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(staging, ".nuvio-storage-id"), "test-storage");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, ".env"), "IMAGE_TAG=latest@" + previousDigest + "\nMEDIA_STORAGE_ID=test-storage\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Root, "compose.lxc.yaml"), "services: {}\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "ghcr-read-token"), "synthetic-token");
        var mountInfo = Path.Combine(sandbox.Root, "mountinfo");
        await File.WriteAllTextAsync(mountInfo, "29 23 0:27 / " + media + " rw,relatime - ext4 /dev/test rw\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Control, "status", "update-status.json"),
            $$"""{"schemaVersion":1,"status":"UpdateAvailable","availableDigest":"{{digest}}","updatedAt":"{{now:O}}"}""");
        using var cancellation = new CancellationTokenSource();
        var runner = new ApplyRunner(sandbox.Control, previousDigest, digest, now, cancelOnRecreate: cancellation);
        var applier = new UpdateApplier(sandbox.Root, runner, TimeProvider.System, enforceLinuxLayout: false, media, mountInfo);
        using var acknowledgmentPump = new CancellationTokenSource();
        var pump = runner.WriteFreshAcknowledgmentsAsync(acknowledgmentPump.Token);
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applier.ApplyAsync(
                new UpdaterRequest(1, Guid.NewGuid().ToString("N"), "Apply", now, digest), cancellation.Token));

            Assert.True(File.Exists(Path.Combine(sandbox.Control, "update-transaction.json")));
            Assert.True(File.Exists(Path.Combine(sandbox.Control, "maintenance", "maintenance-request.json")));
            Assert.Contains("IMAGE_TAG=latest@" + digest, await File.ReadAllTextAsync(Path.Combine(sandbox.Root, ".env")), StringComparison.Ordinal);
        }
        finally
        {
            acknowledgmentPump.Cancel();
            await pump;
        }
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? standardInput,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(arguments.ToArray());
            return Task.FromResult(new ProcessResult(0, ""));
        }
    }

    private sealed class RestartRunner(DateTimeOffset startedAt) : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? standardInput,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(arguments.ToArray());
            if (arguments.Contains("--format", StringComparer.Ordinal)
                && arguments.Contains("{{.State.Health.Status}}", StringComparer.Ordinal))
                return Task.FromResult(new ProcessResult(0, "healthy"));
            if (arguments.Contains("--format", StringComparer.Ordinal)
                && arguments.Contains("{{.State.StartedAt}}", StringComparer.Ordinal))
                return Task.FromResult(new ProcessResult(0, startedAt.ToString("O")));
            return Task.FromResult(new ProcessResult(0, ""));
        }
    }

    private sealed class ApplyRunner(string control, string previousDigest, string latestDigest, DateTimeOffset startedAt,
        bool failFirstReadiness = false, CancellationTokenSource? cancelOnRecreate = null) : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];
        public TaskCompletionSource ConfigurationValidated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RecreateCount { get; private set; }
        private DateTimeOffset _containerStartedAt = startedAt;

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? standardInput,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(arguments.ToArray());
            if (arguments.Contains("config", StringComparer.Ordinal) && arguments.Contains("--quiet", StringComparer.Ordinal))
                ConfigurationValidated.TrySetResult();
            if (arguments.Contains("up", StringComparer.Ordinal) && arguments.Contains("--force-recreate", StringComparer.Ordinal))
            {
                RecreateCount++;
                _containerStartedAt = DateTimeOffset.UtcNow.AddMilliseconds(-25);
                if (RecreateCount == 1) cancelOnRecreate?.Cancel();
            }
            if (arguments.SequenceEqual(["login", "ghcr.io", "--username", "dani-rodr", "--password-stdin"]))
                return Task.FromResult(new ProcessResult(0, ""));
            if (arguments.SequenceEqual(["inspect", "--format", "{{.Image}}", "nuvio-downloader"]))
                return Task.FromResult(new ProcessResult(0, "sha256:old-image"));
            if (arguments.SequenceEqual(["image", "inspect", "sha256:old-image", "--format", "{{.Os}}/{{.Architecture}}"]))
                return Task.FromResult(new ProcessResult(0, "linux/amd64"));
            if (arguments.SequenceEqual(["manifest", "inspect", "--verbose", "ghcr.io/dani-rodr/nuviodownloader:latest"]))
                return Task.FromResult(new ProcessResult(0, Manifest(latestDigest[7..])));
            if (arguments.SequenceEqual(["pull", "ghcr.io/dani-rodr/nuviodownloader@" + latestDigest]))
                return Task.FromResult(new ProcessResult(0, ""));
            if (arguments.SequenceEqual(["image", "inspect", "ghcr.io/dani-rodr/nuviodownloader@" + latestDigest, "--format", "{{.Id}}"]))
                return Task.FromResult(new ProcessResult(0, "sha256:new-image"));
            if (arguments.SequenceEqual(["image", "inspect", "sha256:old-image", "--format", "{{range .RepoDigests}}{{println .}}{{end}}"]))
                return Task.FromResult(new ProcessResult(0, "ghcr.io/dani-rodr/nuviodownloader@" + previousDigest));
            if (arguments.SequenceEqual(["inspect", "--format", "{{.State.Health.Status}}", "nuvio-downloader"]))
                return Task.FromResult(new ProcessResult(0, failFirstReadiness && RecreateCount == 1 ? "starting" : "healthy"));
            if (arguments.SequenceEqual(["inspect", "--format", "{{.State.StartedAt}}", "nuvio-downloader"]))
                return Task.FromResult(new ProcessResult(0, _containerStartedAt.ToString("O")));
            return Task.FromResult(new ProcessResult(0, ""));
        }

        private static string Manifest(string digest) =>
            $"[{{\"Descriptor\":{{\"digest\":\"sha256:{digest}\",\"platform\":{{\"architecture\":\"amd64\",\"os\":\"linux\"}}}}}}]";

        public async Task WriteFreshAcknowledgmentsAsync(CancellationToken cancellationToken)
        {
            var requestPath = Path.Combine(control, "maintenance", "maintenance-request.json");
            var ackPath = Path.Combine(control, "ack", "maintenance-ack.json");
            string? lastRequestId = null;
            var lastRecreateCount = -1;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        if (File.Exists(requestPath))
                        {
                            using var request = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(requestPath, cancellationToken));
                            var id = request.RootElement.GetProperty("requestId").GetString();
                            if (string.Equals(id, lastRequestId, StringComparison.Ordinal) && lastRecreateCount == RecreateCount)
                            {
                                await Task.Delay(20, cancellationToken);
                                continue;
                            }
                            lastRequestId = id;
                            lastRecreateCount = RecreateCount;
                            var ack = System.Text.Json.JsonSerializer.Serialize(new
                            {
                                schemaVersion = 1,
                                requestId = id,
                                state = "Idle",
                                activeOperations = 0,
                                updatedAt = DateTimeOffset.UtcNow
                            }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                            var temp = ackPath + ".tmp";
                            await File.WriteAllTextAsync(temp, ack, cancellationToken);
                            File.Move(temp, ackPath, overwrite: true);
                        }
                    }
                    catch (FileNotFoundException) { }
                    await Task.Delay(20, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Sandbox : IAsyncDisposable
    {
        private Sandbox(string root)
        {
            Root = root;
            Control = Path.Combine(root, "control");
        }

        public string Root { get; }
        public string Control { get; }

        public static Task<Sandbox> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "nuvio-applier-" + Guid.NewGuid().ToString("N"));
            var sandbox = new Sandbox(root);
            Directory.CreateDirectory(Path.Combine(sandbox.Control, "maintenance"));
            Directory.CreateDirectory(Path.Combine(sandbox.Control, "ack"));
            Directory.CreateDirectory(Path.Combine(sandbox.Control, "status"));
            return Task.FromResult(sandbox);
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(Root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
