namespace LunaSandboxApi.Services;

public interface ISandboxSshKeyCryptoService
{
    string Protect(string plaintextPrivateKey);
    string Unprotect(string protectedPrivateKey);
}
