using System.Text.Json;
using NuvioDownloader.Updater;

namespace NuvioDownloader.Tests;

public sealed class UpdaterRequestReaderTests
{
    [Fact]
    public async Task Command_ReportsStableProtocolVersionForBootstrapHealthCheck()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var result = await UpdaterCommand.RunAsync(["--version"], output, error, CancellationToken.None);

        Assert.Equal(0, result);
        Assert.Equal("nuvio-downloader-updater protocol=2" + Environment.NewLine, output.ToString());
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task Command_RejectsArbitraryPathsAndShellStyleArguments()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var result = await UpdaterCommand.RunAsync(["--request", "/tmp/request.json"], output, error, CancellationToken.None);

        Assert.Equal(2, result);
        Assert.Contains("Usage:", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task ReadAsync_AcceptsOnlyVersionedBoundedActions()
    {
        var path = CreatePath();
        try
        {
            var id = Guid.NewGuid().ToString("N");
            await WriteAsync(path, new UpdaterRequest(1, id, "CheckOnly", DateTimeOffset.UtcNow, null));
            var parsed = await UpdaterRequestReader.ReadAsync(path, CancellationToken.None);
            Assert.Equal(id, parsed!.RequestId);

            await WriteAsync(path, new UpdaterRequest(1, id, "UpdateNow", DateTimeOffset.UtcNow, null));
            Assert.Equal("UpdateNow", (await UpdaterRequestReader.ReadAsync(path, CancellationToken.None))!.Action);

            await WriteAsync(path, new UpdaterRequest(1, id, "RestartNow", DateTimeOffset.UtcNow, null));
            Assert.Equal("RestartNow", (await UpdaterRequestReader.ReadAsync(path, CancellationToken.None))!.Action);

            await WriteAsync(path, new UpdaterRequest(2, id, "CheckOnly", DateTimeOffset.UtcNow, null));
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));

            await WriteAsync(path, new UpdaterRequest(1, id, "CheckOnly", DateTimeOffset.UtcNow, "sha256:" + new string('a', 64)));
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));

            await File.WriteAllTextAsync(path, new string('x', 4097));
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));

            await File.WriteAllTextAsync(path, "{\"schemaVersion\":1,\"requestId\":\"" + id + "\",\"action\":\"CheckOnly\",\"createdAtUtc\":\"" + DateTimeOffset.UtcNow.ToString("O") + "\",\"targetDigest\":null,\"unexpected\":true}");
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));

            await File.WriteAllTextAsync(path, "{broken");
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadAsync_ReturnsNullForMissingRequestAndRejectsReparsePoint()
    {
        var path = CreatePath();
        Assert.Null(await UpdaterRequestReader.ReadAsync(path, CancellationToken.None));
        if (OperatingSystem.IsWindows()) return;

        var target = CreatePath();
        try
        {
            await File.WriteAllTextAsync(target, "{}");
            File.CreateSymbolicLink(path, target);
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
            File.Delete(target);
        }
    }

    [Fact]
    public async Task ReadAsync_RejectsUnknownActionsAndStaleRequests()
    {
        var path = CreatePath();
        try
        {
            var id = Guid.NewGuid().ToString("N");
            await WriteAsync(path, new UpdaterRequest(1, id, "RunAnything", DateTimeOffset.UtcNow, null));
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));

            await WriteAsync(path, new UpdaterRequest(1, id, "CheckOnly", DateTimeOffset.UtcNow.AddHours(-1), null));
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));

            await WriteAsync(path, new UpdaterRequest(1, id, "Apply", DateTimeOffset.UtcNow, "latest"));
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));

            await WriteAsync(path, new UpdaterRequest(1, id, "UpdateNow", DateTimeOffset.UtcNow, "sha256:" + new string('a', 64)));
            await Assert.ThrowsAsync<UpdaterProtocolException>(() => UpdaterRequestReader.ReadAsync(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string CreatePath() => Path.Combine(Path.GetTempPath(), "nuvio-update-request-" + Guid.NewGuid().ToString("N"));

    private static async Task WriteAsync(string path, UpdaterRequest request) =>
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
}
