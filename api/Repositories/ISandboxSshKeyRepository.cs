using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface ISandboxSshKeyRepository
{
    Task<SandboxSshKeyRecord?> GetAsync(string workspaceId, CancellationToken ct = default);
    Task<SandboxSshKeyRecord> UpsertAsync(SandboxSshKeyRecord record, CancellationToken ct = default);
    Task<bool> DeleteAsync(string workspaceId, CancellationToken ct = default);
}
