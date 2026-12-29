using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface ISandboxSessionRepository
{
    Task<IReadOnlyList<PersistedSessionRecord>> ListSessionsAsync(
        string workspaceId,
        string? folder = null,
        string? umbrellaId = null,
        string? worktreeId = null,
        CancellationToken ct = default);

    Task<PersistedSessionRecord?> GetSessionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default);

    Task UpsertSessionAsync(PersistedSessionRecord session, CancellationToken ct = default);

    Task UpdateSessionNameAsync(string workspaceId, string sessionId, string name, CancellationToken ct = default);

    Task UpdateSessionMetadataAsync(
        string workspaceId,
        string sessionId,
        SessionGroupingMetadata metadata,
        CancellationToken ct = default);

    Task UpdateSessionActivityAsync(
        string workspaceId,
        string sessionId,
        string lastActivityAt,
        string? activityState = null,
        CancellationToken ct = default);

    Task UpdateSessionOutputHistoryAsync(
        string workspaceId,
        string sessionId,
        string? outputHistory,
        string? status = null,
        string? activityState = null,
        int? exitCode = null,
        string? lastActivityAt = null,
        CancellationToken ct = default);

    Task MarkAllWorkspaceSessionsExitedAsync(string workspaceId, CancellationToken ct = default);

    Task DeleteSessionAsync(string workspaceId, string sessionId, CancellationToken ct = default);

    Task DeleteSessionsByUmbrellaAsync(string workspaceId, string umbrellaId, CancellationToken ct = default);

    Task DeleteWorkspaceSessionsAsync(string workspaceId, CancellationToken ct = default);
}
