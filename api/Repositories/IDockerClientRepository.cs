using LunaSandboxApi.Models;

namespace LunaSandboxApi.Repositories;

public interface IDockerClientRepository
{
    string DockerContextRoot { get; }
    bool HostDirectoryExists(string path);
    (string BaseDockerfile, string FacetDockerfile) ResolveDockerfiles(string aiFacet);

    Task<DockerCommandResult> RunAsync(
        IEnumerable<string> args,
        Func<string, Task>? onLine = null,
        CancellationToken ct = default);
}
