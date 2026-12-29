using LunaSandboxApi.Models;

namespace LunaSandboxApi.Pipelines.Models;

public sealed class StartSandboxBag(
    string workspaceId,
    SandboxRuntimeConfig? requestedConfig = null,
    Func<string, Task>? onOutput = null)
{
    public string WorkspaceId { get; } = workspaceId;
    public SandboxRuntimeConfig? RequestedConfig { get; } = requestedConfig;
    public Func<string, Task>? OnOutput { get; } = onOutput;

    public SandboxRuntimeConfig? NormalizedConfig { get; set; }
    public string ContainerName { get; set; } = string.Empty;
    public string ImageTag { get; set; } = string.Empty;
    public int EffectiveImageVersion { get; set; }
    public string[] VolumeMounts { get; set; } = [];
    public string WorktreesVolumeMount { get; set; } = string.Empty;
    public bool IsNamedWorktreesVolume { get; set; } = true;
    public SandboxRevisionRecord? SavedRevision { get; set; }
}
