using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface ISandboxWorktreeRepository
{
    Task<IReadOnlyList<PersistedWorktreeRecord>> ListAsync(string workspaceId, CancellationToken ct = default);

    Task<PersistedWorktreeRecord?> GetAsync(string workspaceId, string worktreeId, CancellationToken ct = default);

    Task UpsertAsync(PersistedWorktreeRecord record, CancellationToken ct = default);

    Task SyncLiveWorktreesAsync(
        string workspaceId,
        IReadOnlyList<PersistedWorktreeRecord> liveRecords,
        CancellationToken ct = default);

    Task UpdateStatusAsync(
        string workspaceId,
        string worktreeId,
        string status,
        string updatedAt,
        CancellationToken ct = default);

    Task<bool> DeleteAsync(string workspaceId, string worktreeId, CancellationToken ct = default);

    Task DeleteWorkspaceWorktreesAsync(string workspaceId, CancellationToken ct = default);
}
