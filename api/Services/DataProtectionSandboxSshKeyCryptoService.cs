using Microsoft.AspNetCore.DataProtection;

namespace LunaSandboxApi.Services;

public sealed class DataProtectionSandboxSshKeyCryptoService(
    IDataProtectionProvider dataProtectionProvider) : ISandboxSshKeyCryptoService
{
    private const string Purpose = "LunaSandboxApi.SshPrivateKey.v1";

    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector(Purpose);

    public string Protect(string plaintextPrivateKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(plaintextPrivateKey);
        return _protector.Protect(plaintextPrivateKey);
    }

    public string Unprotect(string protectedPrivateKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedPrivateKey);
        return _protector.Unprotect(protectedPrivateKey);
    }
}
