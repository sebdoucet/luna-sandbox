using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface ISandboxSignalPolicyRepository
{
    IReadOnlyList<PersistedSignalSetting> ListSettings();
    void UpsertSetting(PersistedSignalSetting setting);

    IReadOnlyList<PersistedSessionSignalPolicy> ListPolicies(string? workspaceId = null);
    void UpsertPolicy(PersistedSessionSignalPolicy policy);
    void DeleteSessionPolicy(string workspaceId, string sessionId);
    void DeleteWorkspacePolicies(string workspaceId);
}
