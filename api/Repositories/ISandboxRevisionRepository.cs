using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface ISandboxRevisionRepository
{
    Task<IReadOnlyList<SandboxRevisionRecord>> GetAllAsync(CancellationToken ct = default);
    Task<SandboxRevisionRecord?> GetAsync(string workspaceId, CancellationToken ct = default);
    Task<SandboxRevisionRecord> SaveAsync(SandboxRevisionRecord record, CancellationToken ct = default);
    Task UpdateBridgeAdminTokenAsync(string workspaceId, string? token, CancellationToken ct = default);
    Task UpdateLastLogAsync(string workspaceId, string? log, CancellationToken ct = default);
    Task<bool> RemoveAsync(string workspaceId, CancellationToken ct = default);
}
