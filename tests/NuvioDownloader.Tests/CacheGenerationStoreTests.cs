using NuvioDownloader.Infrastructure.Library;
using System.Text.Json;

namespace NuvioDownloader.Tests;

public sealed class CacheGenerationStoreTests
{
    [Fact]
    public void Rotate_PersistsOpaqueScopesAndEnvironmentGenerationChangesInvalidateThem()
    {
        var directory = TemporaryDirectory();
        try
        {
            var store = new CacheGenerationStore(directory, "profile-v1", "sources-v1");
            var original = store.Current;

            store.Rotate(library: true, sources: false);
            var afterCredentialUpdate = store.Current;
            Assert.NotEqual(original.ProfileGeneration, afterCredentialUpdate.ProfileGeneration);
            Assert.Equal(original.SourceGeneration, afterCredentialUpdate.SourceGeneration);

            var restarted = new CacheGenerationStore(directory, "profile-v1", "sources-v1");
            Assert.Equal(afterCredentialUpdate, restarted.Current);

            var changedProfile = new CacheGenerationStore(directory, "profile-v2", "sources-v1");
            Assert.NotEqual(afterCredentialUpdate.ProfileGeneration, changedProfile.Current.ProfileGeneration);
            Assert.Equal(original.SourceGeneration, changedProfile.Current.SourceGeneration);

            var labelReused = new CacheGenerationStore(directory, "profile-v1", "sources-v1");
            Assert.NotEqual(original.ProfileGeneration, labelReused.Current.ProfileGeneration);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DeserializeWithNullScope_FailsClosed()
    {
        var directory = TemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "cache-generations.json"),
                "{\"schemaVersion\":1,\"profileGeneration\":null,\"sourceGeneration\":\"sources\",\"configuredProfileGeneration\":\"profile\",\"configuredSourceGeneration\":\"sources\"}");
            Assert.Throws<InvalidOperationException>(() => new CacheGenerationStore(directory, "profile", "sources"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CredentialContextRemainsFencedUntilMatchingResolvedHelperAcknowledgment()
    {
        var directory = TemporaryDirectory();
        try
        {
            var store = new CacheGenerationStore(directory, "profile-v1", "sources-v1");
            var original = store.Current;
            var requestId = Guid.NewGuid().ToString("N");
            store.BeginCredentialChange(requestId, library: true, sources: true);
            var pending = store.Current;

            Assert.NotEqual(original.ProfileGeneration, pending.ProfileGeneration);
            Assert.NotEqual(original.SourceGeneration, pending.SourceGeneration);
            Assert.False(store.IsLibraryTrusted);
            Assert.False(store.AreSourcesTrusted);

            var acknowledgmentPath = Path.Combine(directory, "credential-cache-ack.json");
            WriteAcknowledgment(acknowledgmentPath, requestId, "CredentialRecoveryRequired", resolved: false);
            Assert.False(store.TryResolvePendingFromAcknowledgment(acknowledgmentPath));
            WriteAcknowledgment(acknowledgmentPath, Guid.NewGuid().ToString("N"), "CredentialsApplied", resolved: true);
            Assert.False(store.TryResolvePendingFromAcknowledgment(acknowledgmentPath));
            WriteAcknowledgment(acknowledgmentPath, requestId, "CredentialsApplied", resolved: true);

            Assert.True(store.TryResolvePendingFromAcknowledgment(acknowledgmentPath));
            Assert.True(store.IsLibraryTrusted);
            Assert.True(store.AreSourcesTrusted);
            Assert.Null(store.Current.PendingRequestId);
            Assert.Equal(pending.ProfileGeneration, new CacheGenerationStore(directory, "profile-v1", "sources-v1").Current.ProfileGeneration);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void JellyfinCredentialChangeRotatesOnlyJellyfinScopeAndKeepsItFencedUntilAcknowledged()
    {
        var directory = TemporaryDirectory();
        try
        {
            var store = new CacheGenerationStore(directory, "profile-v1", "sources-v1");
            var original = store.Current;
            var requestId = Guid.NewGuid().ToString("N");
            store.BeginCredentialChange(requestId, library: false, sources: false, jellyfin: true);

            Assert.NotEqual(original.JellyfinGeneration, store.Current.JellyfinGeneration);
            Assert.Equal(original.ProfileGeneration, store.Current.ProfileGeneration);
            Assert.Equal(original.SourceGeneration, store.Current.SourceGeneration);
            Assert.False(store.IsJellyfinTrusted);
            var path = Path.Combine(directory, "credential-cache-ack.json");
            WriteAcknowledgment(path, requestId, "CredentialsApplied", resolved: true);
            Assert.True(store.TryResolvePendingFromAcknowledgment(path));
            Assert.True(store.IsJellyfinTrusted);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void WriteAcknowledgment(string path, string requestId, string status, bool resolved)
    {
        var payload = JsonSerializer.Serialize(new CredentialCacheAcknowledgment(
            1, requestId, status, resolved, DateTimeOffset.UtcNow.ToString("O")), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(path, payload);
    }

    [Fact]
    public void CorruptState_FailsClosedInsteadOfGeneratingReplacementScopes()
    {
        var directory = TemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "cache-generations.json"), "not-json");
            Assert.ThrowsAny<Exception>(() => new CacheGenerationStore(directory, "profile-v1", "sources-v1"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string TemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nuvio-generation-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
