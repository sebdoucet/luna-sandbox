using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface ISandboxSessionGroupRepository
{
    Task<IReadOnlyList<SessionGroupRecord>> ListGroupsAsync(string workspaceId, CancellationToken ct = default);
    Task<SessionGroupRecord?> GetGroupAsync(string workspaceId, string umbrellaId, CancellationToken ct = default);
    Task<SessionGroupRecord?> FindGroupByWorkitemAsync(string workspaceId, string workitemId, CancellationToken ct = default);
    Task<SessionGroupRecord> UpsertGroupAsync(SessionGroupRecord group, CancellationToken ct = default);
    Task<(bool Found, IReadOnlyList<string> ChildSessionIds)> RemoveGroupAsync(
        string workspaceId,
        string umbrellaId,
        bool removeChildMetadata = true,
        CancellationToken ct = default);

    Task<SessionGroupingMetadata?> GetSessionMetadataAsync(string workspaceId, string sessionId, CancellationToken ct = default);
    Task UpsertSessionMetadataAsync(string workspaceId, string sessionId, SessionGroupingMetadata metadata, CancellationToken ct = default);
    Task RemoveSessionMetadataAsync(string workspaceId, string sessionId, CancellationToken ct = default);
}
