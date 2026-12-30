using Luna.NetCore.Http;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Extensions;

public static class SandboxEndpoints
{
    public static WebApplication MapSandboxEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/sandboxes");

        group.MapGet("/health", () => TypedResults.Ok(new { ok = true, service = "luna-sandbox" }));

        group.MapGet("/facets", (SandboxManagerService mgr) =>
            mgr.ListFacets().ToHttpResult());

        group.MapGet("/diagnostics", async (SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.GetDiagnosticsAsync(ct)).ToHttpResult());

        group.MapGet("/signals/catalog", (IOptions<SandboxSignalOptions> sigOpts, ISignalSpamManager spam) =>
        {
            var allowed = SandboxSignalCatalog.IntersectAllowed(sigOpts.Value.AllowedTypes);
            var enabledList = SandboxSignalCatalog.All
                .Where(d => allowed.Contains(d.Type))
                .ToList();
            return TypedResults.Ok(new SandboxSignalCatalogDto(
                Enabled: spam.IsGlobalEnabled,
                EnabledTypes: enabledList.Select(x => x.Type).ToList(),
                Signals: enabledList));
        });

        group.MapGet("/signals/kill-switch", (ISignalSpamManager spam) =>
            TypedResults.Ok(new SignalKillSwitchStatusDto(spam.IsGlobalEnabled)));

        group.MapPut("/signals/kill-switch", (SignalKillSwitchRequestDto req, ISandboxSignalRelayCoordinator relay, ISignalSpamManager spam) =>
        {
            relay.SetGlobalKillSwitch(req.Enabled, req.Reason);
            return TypedResults.Ok(new SignalKillSwitchStatusDto(spam.IsGlobalEnabled, Reason: req.Reason));
        });

        group.MapGet("/", async (SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.ListStatusesAsync(ct)).ToHttpResult());

        var wsGroup = group.MapGroup("/{workspaceId}")
            .WithLunaConfigVersionAlways(async (http, result) =>
            {
                if (!http.Request.RouteValues.TryGetValue("workspaceId", out var rawWsId)
                    || rawWsId?.ToString() is not string wsId
                    || string.IsNullOrWhiteSpace(wsId))
                {
                    return null;
                }

                var mgr = http.RequestServices.GetRequiredService<SandboxManagerService>();
                var stored = await mgr.GetRevisionAsync(wsId.Trim().ToLowerInvariant(), http.RequestAborted);
                int? version = stored?.AppliedConfigVersion;

                if (result is IValueHttpResult valueResult && valueResult.Value is SandboxRuntimeStatusDto statusDto)
                {
                    version = statusDto.RunningConfigVersion ?? statusDto.AppliedConfigVersion ?? version;
                }

                return version;
            });

        wsGroup.MapGet("/", async (string workspaceId, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.GetStatusAsync(workspaceId, ct)).ToHttpResult());

        wsGroup.MapGet("/config", async (string workspaceId, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.GetStoredConfigAsync(workspaceId, ct)).ToHttpResult());

        wsGroup.MapPost("/build", async (string workspaceId, SandboxRuntimeConfigDto config, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.BuildAsync(workspaceId, config, null, ct)).ToHttpResult());

        wsGroup.MapPost("/start", async (string workspaceId, SandboxRuntimeConfigDto? config, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.StartAsync(workspaceId, config, null, ct)).ToHttpResult());

        wsGroup.MapPost("/stop", async (string workspaceId, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.StopAsync(workspaceId, ct)).ToHttpResult());

        wsGroup.MapDelete("/", async (string workspaceId, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.RemoveAsync(workspaceId, ct)).ToHttpResult());

        wsGroup.MapPost("/rebuild", async (string workspaceId, SandboxRuntimeConfigDto config, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.RebuildAsync(workspaceId, config, null, null, ct)).ToHttpResult());

        wsGroup.MapPost("/rebuild/stream", (string workspaceId, SandboxRuntimeConfigDto config, SandboxManagerService mgr) =>
            LunaSseResults.Stream(
                (_, writer, streamCt) => mgr.StreamRebuildAsync(workspaceId, config, writer, streamCt),
                http =>
                {
                    var requested = LunaConfigHeaders.ParseRequestedVersion(http.Request);
                    LunaConfigHeaders.ApplyResponseHeaders(http.Response, config.ConfigVersion, requested, "upgrading");
                }));

        wsGroup.MapGet("/logs", async (string workspaceId, SandboxManagerService mgr, CancellationToken ct) =>
            (await mgr.GetContainerLogsAsync(workspaceId, ct)).ToHttpResult());

        wsGroup.MapSandboxSessionEndpoints();
        wsGroup.MapSandboxFilesystemEndpoints();
        wsGroup.MapSandboxWorktreeEndpoints();
        wsGroup.MapSandboxGitEndpoints();

        return app;
    }
}
