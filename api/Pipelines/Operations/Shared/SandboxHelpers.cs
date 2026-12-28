using Luna.NetCore.Results;
using LunaSandboxApi.Models;

namespace LunaSandboxApi.Pipelines.Operations.Shared;

public static class SandboxHelpers
{
    public static LunaResult<string> NormalizeWorkspaceId(string? workspaceId)
    {
        var trimmed = (workspaceId ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed))
        {
            return LunaError.Validation("Workspace UUID is required.");
        }
        return trimmed;
    }

    public static LunaResult<SandboxRuntimeConfig> ValidateAndNormalizeConfig(
        string routeWorkspaceId,
        SandboxRuntimeConfig config)
    {
        var idResult = NormalizeWorkspaceId(string.IsNullOrWhiteSpace(routeWorkspaceId) ? config.WorkspaceId : routeWorkspaceId);
        if (!idResult.IsSuccess) return idResult.Error!.Value;

        if (string.IsNullOrWhiteSpace(config.LocalPath) || !Path.IsPathRooted(config.LocalPath))
        {
            return LunaError.Validation("LocalPath must be an absolute Linux path.");
        }
        if (config.TerminalPort <= 0)
        {
            return LunaError.Validation("TerminalPort must be a valid positive TCP port.");
        }

        var id = idResult.Value!;
        return config with
        {
            WorkspaceId = id,
            WorkspaceName = string.IsNullOrWhiteSpace(config.WorkspaceName) ? id : config.WorkspaceName.Trim(),
            AiFacet = string.IsNullOrWhiteSpace(config.AiFacet) ? "generic" : config.AiFacet.Trim().ToLowerInvariant(),
            Features = config.Features ?? new SandboxFeatures(),
            Proxy = config.Proxy ?? new SandboxProxyConfig(),
            ConfigVersion = Math.Max(1, config.ConfigVersion)
        };
    }

    public static string GetContainerName(string workspaceId) => $"luna-sandbox-{workspaceId}";

    public static string GetBaseImageTag(SandboxRuntimeConfig cfg)
    {
        var flags =
            $"{(cfg.Features.Git ? "g" : "")}" +
            $"{(cfg.Features.Node ? "n" : "")}" +
            $"{(cfg.Features.Dotnet ? "d" : "")}" +
            $"{(cfg.Features.Python ? "p" : "")}";
        return $"luna-sandbox-base:{(string.IsNullOrEmpty(flags) ? "min" : flags)}";
    }

    public static string GetFacetImageTag(SandboxRuntimeConfig cfg) =>
        $"luna-sandbox-{cfg.AiFacet}:{cfg.WorkspaceId}";

    public static string ExtractLastLines(string text, int maxLines)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .TakeLast(maxLines);
        return string.Join(" | ", lines);
    }
}
