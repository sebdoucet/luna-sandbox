using System.Diagnostics;
using System.Text;
using LunaSandboxApi.Models;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Repositories;

public sealed class DockerClientRepository : IDockerClientRepository
{
    public string DockerContextRoot { get; }

    public DockerClientRepository(IOptions<SandboxHostOptions> options, IHostEnvironment env)
    {
        var root = options.Value.DockerContextRoot;
        DockerContextRoot = Path.IsPathRooted(root)
            ? root
            : Path.GetFullPath(Path.Combine(env.ContentRootPath, root));
    }

    public bool HostDirectoryExists(string path) => Directory.Exists(path);

    public (string BaseDockerfile, string FacetDockerfile) ResolveDockerfiles(string aiFacet)
    {
        var baseDockerfile = Path.Combine(DockerContextRoot, "docker", "base", "Dockerfile");
        var facetDockerfile = Path.Combine(DockerContextRoot, "docker", "facets", aiFacet, "Dockerfile");
        if (!File.Exists(facetDockerfile))
        {
            facetDockerfile = Path.Combine(DockerContextRoot, "docker", "facets", "generic", "Dockerfile");
        }
        return (baseDockerfile, facetDockerfile);
    }

    public async Task<DockerCommandResult> RunAsync(
        IEnumerable<string> args,
        Func<string, Task>? onLine = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        var sb = new StringBuilder();
        var pendingCallbacks = new List<Task>();
        var cbLock = new object();

        void HandleLine(string? data)
        {
            if (data is null) return;
            lock (cbLock)
            {
                sb.AppendLine(data);
                if (onLine is not null)
                {
                    pendingCallbacks.Add(onLine(data));
                }
            }
        }

        proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
        proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync(ct);
            Task[] toWait;
            lock (cbLock) { toWait = [.. pendingCallbacks]; }
            if (toWait.Length > 0) await Task.WhenAll(toWait);
            return new DockerCommandResult(proc.ExitCode, sb.ToString());
        }
        catch (Exception ex)
        {
            return new DockerCommandResult(-1, $"Unable to invoke docker CLI: {ex.Message}");
        }
    }
}
