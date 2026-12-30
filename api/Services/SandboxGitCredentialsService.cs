using System.Text.Json;
using Luna.NetCore.Bus;
using Luna.NetCore.Results;
using LunaSandboxApi.Dtos;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines.Operations.Shared;
using LunaSandboxApi.Repositories;

namespace LunaSandboxApi.Services;

public sealed class SandboxGitCredentialsService(
    ISandboxRevisionRepository revisions,
    ISandboxSshKeyRepository sshKeys,
    ISandboxSshKeyCryptoService crypto,
    ISshKeygenRunner keygen,
    ISandboxBridgeClient bridgeClient,
    ILunaBusClient busClient,
    ILogger<SandboxGitCredentialsService> logger)
{
    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public async Task<LunaResult<SandboxGitCredentialsDto>> GetCredentialsAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        var key = await sshKeys.GetAsync(wsId, ct);
        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.GitOps, ct);

        var synced = cap.IsSupported;
        var syncWarning = cap.UpgradeRequired
            ? "Running sandbox container does not support Git operations. Rebuild the sandbox container to sync credentials live."
            : null;

        return BuildDto(wsId, rev, key, synced, syncWarning);
    }

    public async Task<LunaResult<SandboxGitCredentialsDto>> UpdateIdentityAsync(
        string workspaceId,
        UpdateSandboxGitIdentityRequestDto req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        var key = await sshKeys.GetAsync(wsId, ct);
        var existingGit = rev?.LastAppliedConfig?.Git;

        var candidate = new SandboxGitConfig(
            UserName: req.UserName,
            UserEmail: req.UserEmail,
            SshMode: req.SshMode ?? existingGit?.SshMode ?? key?.SshMode ?? SandboxSshModes.ContainerKey,
            StrictHostKeyChecking: req.StrictHostKeyChecking
                ?? existingGit?.StrictHostKeyChecking
                ?? key?.StrictHostKeyChecking
                ?? SandboxSshHostKeyPolicies.AcceptNew);

        var validated = SandboxHelpers.ValidateAndNormalizeGitConfig(candidate);
        if (!validated.IsSuccess) return validated.Error!.Value;
        var normalizedGit = validated.Value!;

        // Persist into cached LastAppliedConfig.Git without bumping AppliedConfigVersion
        if (rev?.LastAppliedConfig is not null)
        {
            var updatedRev = rev with
            {
                LastAppliedConfig = rev.LastAppliedConfig with { Git = normalizedGit }
            };
            rev = await revisions.SaveAsync(updatedRev, ct);
        }

        var sshSettingsChanged = req.SshMode is not null || req.StrictHostKeyChecking is not null;
        if (key is not null && sshSettingsChanged)
        {
            var nowIso = DateTime.UtcNow.ToString("O");
            key = await sshKeys.UpsertAsync(
                key with
                {
                    SshMode = req.SshMode is not null ? normalizedGit.SshMode : key.SshMode,
                    StrictHostKeyChecking = req.StrictHostKeyChecking is not null
                        ? normalizedGit.StrictHostKeyChecking
                        : key.StrictHostKeyChecking,
                    UpdatedAtUtc = nowIso
                },
                ct);
        }

        var (synced, syncWarning) = await SyncIdentityAndOptionalKeyLiveAsync(
            wsId,
            normalizedGit,
            key,
            syncSshKeyState: sshSettingsChanged,
            ct);

        await PublishCredentialsUpdatedBestEffortAsync(
            wsId,
            action: "identity_updated",
            sshMode: normalizedGit.SshMode,
            configured: key is not null,
            syncedToRunningContainer: synced,
            ct);

        return BuildDto(wsId, rev, key, synced, syncWarning, gitOverride: normalizedGit);
    }

    public async Task<LunaResult<SandboxGitCredentialsDto>> GenerateSshKeyAsync(
        string workspaceId,
        GenerateSandboxSshKeyRequestDto? req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        var existingKey = await sshKeys.GetAsync(wsId, ct);

        var rawPolicy = req?.StrictHostKeyChecking
            ?? existingKey?.StrictHostKeyChecking
            ?? rev?.LastAppliedConfig?.Git?.StrictHostKeyChecking
            ?? SandboxSshHostKeyPolicies.AcceptNew;

        var policyRes = SandboxHelpers.ValidateAndNormalizeGitConfig(
            new SandboxGitConfig(SshMode: SandboxSshModes.ContainerKey, StrictHostKeyChecking: rawPolicy));
        if (!policyRes.IsSuccess) return policyRes.Error!.Value;
        var normalizedPolicy = policyRes.Value!.StrictHostKeyChecking;

        var shortId = wsId.Length > 8 ? wsId[..8] : wsId;
        var comment = req?.Comment is null || req.Comment.Trim(' ').Length == 0
            ? $"luna-sandbox-{shortId}"
            : req.Comment;

        var genRes = await keygen.GenerateEd25519Async(comment, ct);
        if (!genRes.IsSuccess) return genRes.Error!.Value;
        var material = genRes.Value!;

        var protectedPrivateKey = crypto.Protect(material.PrivateKeyPem);
        var nowIso = DateTime.UtcNow.ToString("O");
        var savedKey = await sshKeys.UpsertAsync(
            new SandboxSshKeyRecord(
                WorkspaceId: wsId,
                SshMode: SandboxSshModes.ContainerKey,
                Algorithm: material.Algorithm,
                Fingerprint: material.Fingerprint,
                PublicKey: material.PublicKey,
                ProtectedPrivateKey: protectedPrivateKey,
                StrictHostKeyChecking: normalizedPolicy,
                CreatedAtUtc: existingKey?.CreatedAtUtc ?? nowIso,
                UpdatedAtUtc: nowIso),
            ct);

        if (rev?.LastAppliedConfig is not null)
        {
            var curGit = rev.LastAppliedConfig.Git ?? new SandboxGitConfig();
            var updatedGit = curGit with
            {
                SshMode = SandboxSshModes.ContainerKey,
                StrictHostKeyChecking = normalizedPolicy
            };
            rev = await revisions.SaveAsync(
                rev with { LastAppliedConfig = rev.LastAppliedConfig with { Git = updatedGit } },
                ct);
        }

        var (synced, syncWarning) = await PushSshKeyLiveAsync(
            wsId,
            material.PrivateKeyPem,
            material.PublicKey,
            normalizedPolicy,
            ct);

        await PublishCredentialsUpdatedBestEffortAsync(
            wsId,
            action: "ssh_key_generated",
            sshMode: savedKey.SshMode,
            configured: true,
            syncedToRunningContainer: synced,
            ct);

        return BuildDto(wsId, rev, savedKey, synced, syncWarning);
    }

    public async Task<LunaResult<SandboxGitCredentialsDto>> ImportSshKeyAsync(
        string workspaceId,
        ImportSandboxSshKeyRequestDto req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var rev = await revisions.GetAsync(wsId, ct);
        var existingKey = await sshKeys.GetAsync(wsId, ct);

        var rawPolicy = req.StrictHostKeyChecking
            ?? existingKey?.StrictHostKeyChecking
            ?? rev?.LastAppliedConfig?.Git?.StrictHostKeyChecking
            ?? SandboxSshHostKeyPolicies.AcceptNew;

        var policyRes = SandboxHelpers.ValidateAndNormalizeGitConfig(
            new SandboxGitConfig(SshMode: SandboxSshModes.ContainerKey, StrictHostKeyChecking: rawPolicy));
        if (!policyRes.IsSuccess) return policyRes.Error!.Value;
        var normalizedPolicy = policyRes.Value!.StrictHostKeyChecking;

        var inspectRes = await keygen.InspectPrivateKeyAsync(req.PrivateKeyPem, ct);
        if (!inspectRes.IsSuccess) return inspectRes.Error!.Value;
        var material = inspectRes.Value!;

        var protectedPrivateKey = crypto.Protect(material.PrivateKeyPem);
        var nowIso = DateTime.UtcNow.ToString("O");
        var savedKey = await sshKeys.UpsertAsync(
            new SandboxSshKeyRecord(
                WorkspaceId: wsId,
                SshMode: SandboxSshModes.ContainerKey,
                Algorithm: material.Algorithm,
                Fingerprint: material.Fingerprint,
                PublicKey: material.PublicKey,
                ProtectedPrivateKey: protectedPrivateKey,
                StrictHostKeyChecking: normalizedPolicy,
                CreatedAtUtc: existingKey?.CreatedAtUtc ?? nowIso,
                UpdatedAtUtc: nowIso),
            ct);

        if (rev?.LastAppliedConfig is not null)
        {
            var curGit = rev.LastAppliedConfig.Git ?? new SandboxGitConfig();
            var updatedGit = curGit with
            {
                SshMode = SandboxSshModes.ContainerKey,
                StrictHostKeyChecking = normalizedPolicy
            };
            rev = await revisions.SaveAsync(
                rev with { LastAppliedConfig = rev.LastAppliedConfig with { Git = updatedGit } },
                ct);
        }

        var (synced, syncWarning) = await PushSshKeyLiveAsync(
            wsId,
            material.PrivateKeyPem,
            material.PublicKey,
            normalizedPolicy,
            ct);

        await PublishCredentialsUpdatedBestEffortAsync(
            wsId,
            action: "ssh_key_imported",
            sshMode: savedKey.SshMode,
            configured: true,
            syncedToRunningContainer: synced,
            ct);

        return BuildDto(wsId, rev, savedKey, synced, syncWarning);
    }

    public async Task<LunaResult<SandboxGitCredentialsDto>> DeleteSshKeyAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        await sshKeys.DeleteAsync(wsId, ct);
        var rev = await revisions.GetAsync(wsId, ct);

        var (synced, syncWarning) = await DeleteSshKeyLiveAsync(wsId, ct);

        var effectiveSshMode = rev?.LastAppliedConfig?.Git?.SshMode ?? SandboxSshModes.ContainerKey;
        await PublishCredentialsUpdatedBestEffortAsync(
            wsId,
            action: "ssh_key_deleted",
            sshMode: effectiveSshMode,
            configured: false,
            syncedToRunningContainer: synced,
            ct);

        return BuildDto(wsId, rev, key: null, synced, syncWarning);
    }

    public async Task<LunaResult<RawJsonPayload>> TestSshConnectionAsync(
        string workspaceId,
        TestSandboxSshRequestDto? req,
        CancellationToken ct = default)
    {
        var idRes = SandboxHelpers.NormalizeWorkspaceId(workspaceId);
        if (!idRes.IsSuccess) return idRes.Error!.Value;
        var wsId = idRes.Value!;

        var cap = await bridgeClient.CheckCapabilityAsync(wsId, BridgeCapability.GitOps, ct);
        if (cap.UpgradeRequired)
        {
            return SandboxBridgeClient.CreateUpgradeRequiredPayload(wsId, BridgeCapability.GitOps);
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }

        var payload = req ?? new TestSandboxSshRequestDto();
        try
        {
            var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
                wsId,
                cap.TerminalPort.Value,
                HttpMethod.Post,
                "/git/ssh-test",
                JsonSerializer.Serialize(payload, CamelJson),
                ct);

            return await bridgeClient.ToRawJsonOrLegacyUpgradeAsync(
                wsId,
                cap.TerminalPort.Value,
                BridgeCapability.GitOps,
                res,
                ct);
        }
        catch (HttpRequestException)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(wsId);
            return SandboxBridgeClient.CreateOfflinePayload(wsId);
        }
    }

    internal static async Task<bool> PushIdentityToBridgeAsync(
        ISandboxBridgeClient bridgeClient,
        string workspaceId,
        int terminalPort,
        string? userName,
        string? userEmail,
        CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { userName, userEmail }, CamelJson);
        var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
            workspaceId,
            terminalPort,
            HttpMethod.Put,
            "/git/identity",
            body,
            ct);
        return res.IsSuccessStatusCode;
    }

    internal static async Task<bool> PushSshKeyToBridgeAsync(
        ISandboxBridgeClient bridgeClient,
        string workspaceId,
        int terminalPort,
        string privateKeyPem,
        string? publicKey,
        string strictHostKeyChecking,
        CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(
            new { privateKeyPem, publicKey, strictHostKeyChecking },
            CamelJson);
        var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
            workspaceId,
            terminalPort,
            HttpMethod.Put,
            "/git/ssh-key",
            body,
            ct);
        return res.IsSuccessStatusCode;
    }

    internal static async Task<bool> DeleteSshKeyFromBridgeAsync(
        ISandboxBridgeClient bridgeClient,
        string workspaceId,
        int terminalPort,
        CancellationToken ct)
    {
        var res = await bridgeClient.SendJsonWithTokenRecoveryAsync(
            workspaceId,
            terminalPort,
            HttpMethod.Delete,
            "/git/ssh-key",
            null,
            ct);
        return res.IsSuccessStatusCode;
    }

    private async Task<(bool Synced, string? Warning)> SyncIdentityAndOptionalKeyLiveAsync(
        string workspaceId,
        SandboxGitConfig gitConfig,
        SandboxSshKeyRecord? key,
        bool syncSshKeyState,
        CancellationToken ct)
    {
        var cap = await bridgeClient.CheckCapabilityAsync(workspaceId, BridgeCapability.GitOps, ct);
        if (cap.UpgradeRequired)
        {
            return (false, "Running sandbox container does not support Git operations. Rebuild the sandbox container to apply credentials live.");
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return (false, null);
        }

        try
        {
            var identityOk = await PushIdentityToBridgeAsync(
                bridgeClient,
                workspaceId,
                cap.TerminalPort.Value,
                gitConfig.UserName,
                gitConfig.UserEmail,
                ct);

            var keyOk = true;
            if (syncSshKeyState)
            {
                if (string.Equals(gitConfig.SshMode, SandboxSshModes.None, StringComparison.OrdinalIgnoreCase))
                {
                    keyOk = await DeleteSshKeyFromBridgeAsync(bridgeClient, workspaceId, cap.TerminalPort.Value, ct);
                }
                else if (key is not null)
                {
                    var plaintextKey = crypto.Unprotect(key.ProtectedPrivateKey);
                    keyOk = await PushSshKeyToBridgeAsync(
                        bridgeClient,
                        workspaceId,
                        cap.TerminalPort.Value,
                        plaintextKey,
                        key.PublicKey,
                        gitConfig.StrictHostKeyChecking,
                        ct);
                }
            }

            if (identityOk && keyOk) return (true, null);
            return (false, "Saved credentials, but the running sandbox container rejected live synchronization.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(workspaceId);
            logger.LogWarning(ex, "Live Git identity sync failed for workspace {WorkspaceId}", workspaceId);
            return (false, "Saved credentials, but live sync to the running container failed.");
        }
    }

    private async Task<(bool Synced, string? Warning)> PushSshKeyLiveAsync(
        string workspaceId,
        string privateKeyPem,
        string publicKey,
        string strictHostKeyChecking,
        CancellationToken ct)
    {
        var cap = await bridgeClient.CheckCapabilityAsync(workspaceId, BridgeCapability.GitOps, ct);
        if (cap.UpgradeRequired)
        {
            return (false, "Running sandbox container does not support Git operations. Rebuild the sandbox container to install the SSH key live.");
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return (false, null);
        }

        try
        {
            var ok = await PushSshKeyToBridgeAsync(
                bridgeClient,
                workspaceId,
                cap.TerminalPort.Value,
                privateKeyPem,
                publicKey,
                strictHostKeyChecking,
                ct);
            return ok
                ? (true, null)
                : (false, "Saved encrypted SSH key, but the running sandbox container rejected live installation.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(workspaceId);
            logger.LogWarning(ex, "Live SSH key install failed for workspace {WorkspaceId}", workspaceId);
            return (false, "Saved encrypted SSH key, but live installation into the running container failed.");
        }
    }

    private async Task<(bool Synced, string? Warning)> DeleteSshKeyLiveAsync(
        string workspaceId,
        CancellationToken ct)
    {
        var cap = await bridgeClient.CheckCapabilityAsync(workspaceId, BridgeCapability.GitOps, ct);
        if (cap.UpgradeRequired)
        {
            return (false, "Running sandbox container does not support Git operations. Rebuild the sandbox container to update SSH credentials.");
        }
        if (cap.IsOffline || !cap.TerminalPort.HasValue)
        {
            return (false, null);
        }

        try
        {
            var ok = await DeleteSshKeyFromBridgeAsync(bridgeClient, workspaceId, cap.TerminalPort.Value, ct);
            return ok
                ? (true, null)
                : (false, "Deleted stored SSH key, but removing it from the running container failed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            bridgeClient.InvalidateHealthCache(workspaceId);
            logger.LogWarning(ex, "Live SSH key delete failed for workspace {WorkspaceId}", workspaceId);
            return (false, "Deleted stored SSH key, but live removal from the running container failed.");
        }
    }

    private async Task PublishCredentialsUpdatedBestEffortAsync(
        string workspaceId,
        string action,
        string sshMode,
        bool configured,
        bool syncedToRunningContainer,
        CancellationToken ct)
    {
        try
        {
            var headers = new Dictionary<string, object?>
            {
                [LunaBusHeaders.WorkspaceId] = workspaceId
            };
            var payload = new
            {
                workspaceId,
                action,
                sshMode,
                configured,
                syncedToRunningContainer,
                timestampUtc = DateTime.UtcNow.ToString("O")
            };
            await busClient.PublishAsync(
                LunaBusExchanges.ShellEvents,
                "sandbox.git.credentials.updated",
                payload,
                headers: headers,
                targetId: null,
                ct: ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Best-effort publish of sandbox.git.credentials.updated failed for {WorkspaceId}", workspaceId);
        }
    }

    private static SandboxGitCredentialsDto BuildDto(
        string workspaceId,
        SandboxRevisionRecord? rev,
        SandboxSshKeyRecord? key,
        bool syncedToRunningContainer,
        string? syncWarning,
        SandboxGitConfig? gitOverride = null)
    {
        var gitCfg = gitOverride ?? rev?.LastAppliedConfig?.Git;
        var sshMode = gitCfg?.SshMode ?? key?.SshMode ?? SandboxSshModes.ContainerKey;
        var strictHostKeyChecking = gitCfg?.StrictHostKeyChecking
            ?? key?.StrictHostKeyChecking
            ?? SandboxSshHostKeyPolicies.AcceptNew;

        return new SandboxGitCredentialsDto(
            WorkspaceId: workspaceId,
            Configured: key is not null,
            SshMode: sshMode,
            StrictHostKeyChecking: strictHostKeyChecking,
            UserName: gitCfg?.UserName,
            UserEmail: gitCfg?.UserEmail,
            Algorithm: key?.Algorithm,
            Fingerprint: key?.Fingerprint,
            PublicKey: key?.PublicKey,
            UpdatedAtUtc: key?.UpdatedAtUtc,
            SyncedToRunningContainer: syncedToRunningContainer,
            SyncWarning: syncWarning);
    }
}
