namespace NuvioDownloader.Core.Settings;

public sealed record MaintenanceRequestMessage(
    int SchemaVersion,
    string RequestId,
    string Operation,
    DateTimeOffset ExpiresAt,
    bool CancelQueuedWork = false);

public sealed record MaintenanceAcknowledgment(
    int SchemaVersion,
    string RequestId,
    string State,
    int ActiveOperations,
    DateTimeOffset UpdatedAt);
