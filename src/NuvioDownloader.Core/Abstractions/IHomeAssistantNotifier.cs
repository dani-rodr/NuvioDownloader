using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface IHomeAssistantNotifier
{
    Task NotifyMovieAvailableAsync(SavedMovie movie, CancellationToken cancellationToken = default);
}
