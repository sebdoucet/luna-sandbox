using Luna.NetCore.Results;

namespace LunaSandboxApi.Services;

public sealed record SshKeyMaterial(
    string PrivateKeyPem,
    string PublicKey,
    string Fingerprint,
    string Algorithm
);

public interface ISshKeygenRunner
{
    Task<LunaResult<SshKeyMaterial>> GenerateEd25519Async(string comment, CancellationToken ct = default);
    Task<LunaResult<SshKeyMaterial>> InspectPrivateKeyAsync(string privateKeyPem, CancellationToken ct = default);
}
