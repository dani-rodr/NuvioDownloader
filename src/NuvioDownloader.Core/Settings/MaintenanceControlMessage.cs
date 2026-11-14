namespace NuvioDownloader.Core.Settings;

public sealed record MaintenanceRequestMessage(
    int SchemaVersion,
    string RequestId,
    string Operation,
    DateTimeOffset ExpiresAt);

public sealed record MaintenanceAcknowledgment(
    int SchemaVersion,
    string RequestId,
    string State,
    int ActiveOperations,
    DateTimeOffset UpdatedAt);
