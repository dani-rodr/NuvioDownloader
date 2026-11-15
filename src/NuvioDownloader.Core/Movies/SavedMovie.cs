using System.Text.Json.Serialization;

namespace NuvioDownloader.Core.Movies;

public sealed record SavedMovie(
    string Id,
    string ContentId,
    string Title,
    string ReleaseInfo,
    DateTimeOffset AddedAt,
    string? PosterUrl,
    string? Description,
    [property: JsonIgnore] DateTimeOffset? FirstSeenAt = null);
