using LunaSandboxApi.Models;

namespace LunaSandboxApi.Pipelines.Models;

public sealed class RebuildSandboxBag(
    string workspaceId,
    SandboxRuntimeConfig rawConfig,
    Func<string, Task>? onOutput = null,
    Func<string, Task>? onPhase = null)
{
    public string WorkspaceId { get; } = workspaceId;
    public SandboxRuntimeConfig RawConfig { get; } = rawConfig;
    public Func<string, Task>? OnOutput { get; } = onOutput;
    public Func<string, Task>? OnPhase { get; } = onPhase;

    public SandboxRuntimeConfig? NormalizedConfig { get; set; }
}
