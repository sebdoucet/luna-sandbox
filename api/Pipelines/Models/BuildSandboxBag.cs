using System.Text;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Pipelines.Models;

public sealed class BuildSandboxBag(
    string workspaceId,
    SandboxRuntimeConfig rawConfig,
    Func<string, Task>? onOutput = null,
    bool preserveTransientState = false)
{
    public string WorkspaceId { get; } = workspaceId;
    public SandboxRuntimeConfig RawConfig { get; } = rawConfig;
    public Func<string, Task>? OnOutput { get; } = onOutput;
    public bool PreserveTransientState { get; } = preserveTransientState;

    public SandboxRuntimeConfig? NormalizedConfig { get; set; }
    public string BaseImageTag { get; set; } = string.Empty;
    public string FacetImageTag { get; set; } = string.Empty;
    public string ContainerName { get; set; } = string.Empty;
    public string BaseDockerfile { get; set; } = string.Empty;
    public string FacetDockerfile { get; set; } = string.Empty;
    public bool SupportsProgressPlain { get; set; }
    public StringBuilder LogBuffer { get; } = new();
    public SandboxRevisionRecord? SavedRevision { get; set; }
}
