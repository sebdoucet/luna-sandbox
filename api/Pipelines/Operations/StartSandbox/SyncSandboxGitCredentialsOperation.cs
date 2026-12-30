using System.Diagnostics;
using Luna.NetCore.Pipeline;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Models;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;

namespace LunaSandboxApi.Pipelines.Operations.StartSandbox;

[PipelineLifetime(ServiceLifetime.Scoped)]
public sealed class SyncSandboxGitCredentialsOperation : IPipelineOperation<StartSandboxBag>
{
    private static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    private readonly ISandboxSshKeyRepository _sshKeys;
    private readonly ISandboxSshKeyCryptoService _crypto;
    private readonly ISandboxBridgeClient _bridgeClient;
    private readonly ILogger<SyncSandboxGitCredentialsOperation> _logger;
    private readonly TimeSpan _maxWait;
    private readonly TimeSpan _pollInterval;

    [ActivatorUtilitiesConstructor]
    public SyncSandboxGitCredentialsOperation(
        ISandboxSshKeyRepository sshKeys,
        ISandboxSshKeyCryptoService crypto,
        ISandboxBridgeClient bridgeClient,
        ILogger<SyncSandboxGitCredentialsOperation> logger)
        : this(sshKeys, crypto, bridgeClient, logger, DefaultMaxWait, DefaultPollInterval)
    {
    }

    public SyncSandboxGitCredentialsOperation(
        ISandboxSshKeyRepository sshKeys,
        ISandboxSshKeyCryptoService crypto,
        ISandboxBridgeClient bridgeClient,
        ILogger<SyncSandboxGitCredentialsOperation> logger,
        TimeSpan maxWait,
        TimeSpan pollInterval)
    {
        _sshKeys = sshKeys;
        _crypto = crypto;
        _bridgeClient = bridgeClient;
        _logger = logger;
        _maxWait = maxWait < TimeSpan.Zero ? TimeSpan.Zero : maxWait;
        _pollInterval = pollInterval <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(25) : pollInterval;
    }

    public async ValueTask ExecuteAsync(PipelineContext<StartSandboxBag> context)
    {
        var bag = context.Payload;
        var cfg = bag.NormalizedConfig;
        if (cfg is null) return;

        var ct = context.CancellationToken;
        try
        {
            var hasIdentity = !string.IsNullOrWhiteSpace(cfg.Git?.UserName)
                || !string.IsNullOrWhiteSpace(cfg.Git?.UserEmail);
            var storedKey = await _sshKeys.GetAsync(cfg.WorkspaceId, ct);
            var effectiveSshMode = cfg.Git?.SshMode ?? storedKey?.SshMode ?? SandboxSshModes.ContainerKey;
            var shouldInstallKey = storedKey is not null
                && !string.Equals(effectiveSshMode, SandboxSshModes.None, StringComparison.OrdinalIgnoreCase);

            if (!hasIdentity && !shouldInstallKey)
            {
                return;
            }

            var health = await WaitForBridgeReadyAsync(cfg.WorkspaceId, cfg.TerminalPort, ct);
            if (health is null || !health.Ok)
            {
                _logger.LogWarning(
                    "Sandbox bridge for workspace {WorkspaceId} was not reachable within {MaxWaitMs}ms; skipping startup Git credentials sync.",
                    cfg.WorkspaceId,
                    (int)_maxWait.TotalMilliseconds);
                return;
            }

            if (!health.GitOpsSupported)
            {
                _logger.LogWarning(
                    "Sandbox bridge for workspace {WorkspaceId} does not support GitOps; skipping startup Git credentials sync.",
                    cfg.WorkspaceId);
                return;
            }

            var appliedAny = false;
            if (hasIdentity)
            {
                var identityOk = await SandboxGitCredentialsService.PushIdentityToBridgeAsync(
                    _bridgeClient,
                    cfg.WorkspaceId,
                    cfg.TerminalPort,
                    cfg.Git?.UserName,
                    cfg.Git?.UserEmail,
                    ct);
                if (identityOk)
                {
                    appliedAny = true;
                }
                else
                {
                    _logger.LogWarning(
                        "Failed to apply Git identity during sandbox startup for workspace {WorkspaceId}.",
                        cfg.WorkspaceId);
                }
            }

            if (shouldInstallKey && storedKey is not null)
            {
                // Decrypt strictly in memory (never written to host disk or logged)
                var plaintextPrivateKey = _crypto.Unprotect(storedKey.ProtectedPrivateKey);
                var strictPolicy = !string.IsNullOrWhiteSpace(cfg.Git?.StrictHostKeyChecking)
                    ? cfg.Git.StrictHostKeyChecking
                    : (!string.IsNullOrWhiteSpace(storedKey.StrictHostKeyChecking)
                        ? storedKey.StrictHostKeyChecking
                        : SandboxSshHostKeyPolicies.AcceptNew);

                var keyOk = await SandboxGitCredentialsService.PushSshKeyToBridgeAsync(
                    _bridgeClient,
                    cfg.WorkspaceId,
                    cfg.TerminalPort,
                    plaintextPrivateKey,
                    storedKey.PublicKey,
                    strictPolicy,
                    ct);
                if (keyOk)
                {
                    appliedAny = true;
                }
                else
                {
                    _logger.LogWarning(
                        "Failed to install SSH key during sandbox startup for workspace {WorkspaceId}.",
                        cfg.WorkspaceId);
                }
            }

            if (appliedAny && bag.OnOutput is not null)
            {
                await bag.OnOutput("=== Synced Git credentials into sandbox ===");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Startup Git credentials sync encountered an error for workspace {WorkspaceId}; continuing sandbox startup.",
                cfg.WorkspaceId);
        }
    }

    private async Task<BridgeHealthProbe?> WaitForBridgeReadyAsync(
        string workspaceId,
        int terminalPort,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var probe = await _bridgeClient.ProbeHealthAsync(workspaceId, terminalPort, bypassCache: true, ct);
            if (probe is not null && probe.Ok)
            {
                return probe;
            }

            var remaining = _maxWait - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return probe;
            }

            var delay = remaining < _pollInterval ? remaining : _pollInterval;
            await Task.Delay(delay, ct);
        }
    }
}
