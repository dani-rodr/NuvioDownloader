using System.Text.Json;
using NuvioDownloader.Updater;

namespace NuvioDownloader.Tests;

public sealed class CredentialRequestReaderTests
{
    [Fact]
    public void ValidateRequest_AcceptsOnlyAllowlistedIntegrationKeys()
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new CredentialChangeRequest(1, requestId, "CredentialChange",
            new Dictionary<string, string> { ["NUVIO_EMAIL"] = "person@example.test" }, Array.Empty<string>());

        CredentialRequestReader.ValidateRequest(request, requestId);
    }

    [Fact]
    public void ValidateRequest_AcceptsPositiveNuvioProfileIndex()
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new CredentialChangeRequest(1, requestId, "CredentialChange",
            new Dictionary<string, string> { ["NUVIO_PROFILE_ID"] = "2" }, Array.Empty<string>());

        CredentialRequestReader.ValidateRequest(request, requestId);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("two")]
    public void ValidateRequest_RejectsInvalidNuvioProfileIndex(string value)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new CredentialChangeRequest(1, requestId, "CredentialChange",
            new Dictionary<string, string> { ["NUVIO_PROFILE_ID"] = value }, Array.Empty<string>());

        Assert.Throws<JsonException>(() => CredentialRequestReader.ValidateRequest(request, requestId));
    }

    [Theory]
    [InlineData("ADMIN_PASSWORD")]
    [InlineData("IMAGE_TAG")]
    public void ValidateRequest_RejectsOutOfScopeKeys(string key)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new CredentialChangeRequest(1, requestId, "CredentialChange",
            new Dictionary<string, string> { [key] = "synthetic-value" }, Array.Empty<string>());

        Assert.Throws<JsonException>(() => CredentialRequestReader.ValidateRequest(request, requestId));
    }

    [Fact]
    public void ValidateRequest_RequiresHttpsManifestWithoutUserInfo()
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new CredentialChangeRequest(1, requestId, "CredentialChange",
            new Dictionary<string, string> { ["AIOSTREAMS_MANIFEST_URL"] = "http://example.test/manifest.json" }, Array.Empty<string>());

        Assert.Throws<JsonException>(() => CredentialRequestReader.ValidateRequest(request, requestId));
    }
}
