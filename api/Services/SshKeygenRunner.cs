using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Luna.NetCore.Results;
using LunaSandboxApi.Models;
using Microsoft.Extensions.Options;

namespace LunaSandboxApi.Services;

public sealed class SshKeygenRunner(IOptions<SandboxHostOptions> hostOptions) : ISshKeygenRunner
{
    private const int MaxPrivateKeyBytes = 64 * 1024;
    private const int MaxCommentLength = 120;
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(15);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly byte[] OpenSshMagic = Encoding.ASCII.GetBytes("openssh-key-v1\0");

    private readonly string _executable = string.IsNullOrWhiteSpace(hostOptions.Value.SshKeygenExecutable)
        ? "ssh-keygen"
        : hostOptions.Value.SshKeygenExecutable.Trim();

    private readonly string _workRootDir = Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(
            string.IsNullOrWhiteSpace(hostOptions.Value.DatabasePath) ? "data/sandbox.db" : hostOptions.Value.DatabasePath))
            ?? Directory.GetCurrentDirectory(),
        ".ssh-keygen-work");

    public async Task<LunaResult<SshKeyMaterial>> GenerateEd25519Async(string comment, CancellationToken ct = default)
    {
        var commentRes = SanitizeComment(comment);
        if (!commentRes.IsSuccess) return commentRes.Error!.Value;
        var safeComment = commentRes.Value!;

        var opDir = CreateEphemeralWorkDir();
        var keyPath = Path.Combine(opDir, "id_ed25519");
        var pubPath = keyPath + ".pub";

        try
        {
            var genRes = await RunSshKeygenAsync(
                ["-t", "ed25519", "-N", string.Empty, "-C", safeComment, "-f", keyPath],
                ct);
            if (!genRes.IsSuccess) return genRes.Error!.Value;

            if (genRes.Value.ExitCode != 0)
            {
                return LunaError.Internal("Failed to generate Ed25519 SSH keypair.", code: "ssh_keygen_failed");
            }

            if (!File.Exists(keyPath) || !File.Exists(pubPath))
            {
                return LunaError.Internal("ssh-keygen did not produce expected key files.", code: "ssh_keygen_failed");
            }

            var fpRes = await ExtractFingerprintAndAlgorithmAsync(pubPath, ct);
            if (!fpRes.IsSuccess) return fpRes.Error!.Value;

            var privateKeyPem = await File.ReadAllTextAsync(keyPath, Utf8NoBom, ct);
            var publicKey = (await File.ReadAllTextAsync(pubPath, Utf8NoBom, ct)).Trim();
            if (string.IsNullOrWhiteSpace(privateKeyPem) || string.IsNullOrWhiteSpace(publicKey))
            {
                return LunaError.Internal("Generated SSH key files were empty.", code: "ssh_keygen_failed");
            }

            var algorithm = string.IsNullOrWhiteSpace(fpRes.Value.Algorithm) ? "ED25519" : fpRes.Value.Algorithm;
            return new SshKeyMaterial(
                PrivateKeyPem: NormalizePrivateKeyLineEndings(privateKeyPem),
                PublicKey: publicKey,
                Fingerprint: fpRes.Value.Fingerprint,
                Algorithm: algorithm);
        }
        finally
        {
            ShredAndCleanupDirectory(opDir, keyPath);
        }
    }

    public async Task<LunaResult<SshKeyMaterial>> InspectPrivateKeyAsync(string privateKeyPem, CancellationToken ct = default)
    {
        var precheckRes = PrecheckAndNormalizePrivateKey(privateKeyPem);
        if (!precheckRes.IsSuccess) return precheckRes.Error!.Value;
        var normalizedKey = precheckRes.Value!;

        var opDir = CreateEphemeralWorkDir();
        var keyPath = Path.Combine(opDir, "id_import");
        var pubPath = keyPath + ".pub";

        try
        {
            await WritePrivateKeyFileSecurelyAsync(keyPath, normalizedKey, ct);

            var deriveRes = await RunSshKeygenAsync(["-y", "-P", string.Empty, "-f", keyPath], ct);
            if (!deriveRes.IsSuccess) return deriveRes.Error!.Value;

            if (deriveRes.Value.ExitCode != 0)
            {
                var stderr = deriveRes.Value.Stderr;
                if (stderr.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("incorrect passphrase", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("encrypted", StringComparison.OrdinalIgnoreCase))
                {
                    return PassphraseUnsupportedError();
                }

                return InvalidKeyFormatError("Provided SSH private key is not a valid OpenSSH or PEM private key.");
            }

            var derivedPublicKey = deriveRes.Value.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Length > 0);
            if (string.IsNullOrWhiteSpace(derivedPublicKey))
            {
                return InvalidKeyFormatError("Unable to derive public key from provided SSH private key.");
            }

            await File.WriteAllTextAsync(pubPath, derivedPublicKey + "\n", Utf8NoBom, ct);

            var fpRes = await ExtractFingerprintAndAlgorithmAsync(pubPath, ct);
            if (!fpRes.IsSuccess) return fpRes.Error!.Value;

            var algorithm = !string.IsNullOrWhiteSpace(fpRes.Value.Algorithm)
                ? fpRes.Value.Algorithm
                : InferAlgorithmFromPublicKey(derivedPublicKey);

            return new SshKeyMaterial(
                PrivateKeyPem: normalizedKey,
                PublicKey: derivedPublicKey,
                Fingerprint: fpRes.Value.Fingerprint,
                Algorithm: algorithm);
        }
        finally
        {
            ShredAndCleanupDirectory(opDir, keyPath);
        }
    }

    private async Task<LunaResult<(string Fingerprint, string Algorithm)>> ExtractFingerprintAndAlgorithmAsync(
        string pubPath,
        CancellationToken ct)
    {
        var res = await RunSshKeygenAsync(["-l", "-E", "sha256", "-f", pubPath], ct);
        if (!res.IsSuccess) return res.Error!.Value;

        if (res.Value.ExitCode != 0 || string.IsNullOrWhiteSpace(res.Value.Stdout))
        {
            return InvalidKeyFormatError("Failed to compute SHA256 fingerprint for SSH key.");
        }

        var line = res.Value.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0);
        if (string.IsNullOrWhiteSpace(line))
        {
            return InvalidKeyFormatError("ssh-keygen returned empty fingerprint output.");
        }

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var fingerprint = tokens.FirstOrDefault(t => t.StartsWith("SHA256:", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return InvalidKeyFormatError("ssh-keygen fingerprint output did not contain a SHA256 digest.");
        }

        var algorithm = string.Empty;
        var lastOpen = line.LastIndexOf('(');
        var lastClose = line.LastIndexOf(')');
        if (lastOpen >= 0 && lastClose > lastOpen + 1)
        {
            algorithm = line[(lastOpen + 1)..lastClose].Trim().ToUpperInvariant();
        }

        return (fingerprint, algorithm);
    }

    private async Task<LunaResult<(int ExitCode, string Stdout, string Stderr)>> RunSshKeygenAsync(
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["SSH_ASKPASS_REQUIRE"] = "never";
        psi.Environment["SSH_ASKPASS"] = string.Empty;
        psi.Environment["DISPLAY"] = string.Empty;

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Win32Exception)
        {
            return SshKeygenUnavailableError();
        }
        catch (FileNotFoundException)
        {
            return SshKeygenUnavailableError();
        }

        if (proc is null)
        {
            return SshKeygenUnavailableError();
        }

        using (proc)
        {
            // Close stdin immediately so ssh-keygen can never block waiting for passphrase input
            try { proc.StandardInput.Close(); } catch { /* ignore */ }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ProcessTimeout);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                return (proc.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                return new LunaError(
                    LunaErrorKind.Internal,
                    "ssh-keygen timed out while processing the SSH key.",
                    Code: "ssh_keygen_timeout",
                    StatusCodeOverride: StatusCodes.Status504GatewayTimeout);
            }
        }
    }

    private static LunaResult<string> SanitizeComment(string? rawComment)
    {
        if (rawComment is null)
        {
            return $"luna-sandbox-{Guid.NewGuid().ToString("N")[..8]}";
        }

        foreach (var ch in rawComment)
        {
            if (ch < 0x20 || ch == 0x7F)
            {
                return LunaError.Validation("SSH key comment contains invalid control characters.");
            }
        }

        var trimmed = rawComment.Trim();
        if (trimmed.Length == 0)
        {
            return $"luna-sandbox-{Guid.NewGuid().ToString("N")[..8]}";
        }

        if (trimmed.Length > MaxCommentLength)
        {
            return LunaError.Validation($"SSH key comment must be {MaxCommentLength} characters or fewer.");
        }

        return trimmed;
    }

    private static LunaResult<string> PrecheckAndNormalizePrivateKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return InvalidKeyFormatError("SSH private key is required.");
        }

        if (rawKey.Contains('\0'))
        {
            return InvalidKeyFormatError("SSH private key contains invalid null characters.");
        }

        if (Utf8NoBom.GetByteCount(rawKey) > MaxPrivateKeyBytes)
        {
            return InvalidKeyFormatError($"SSH private key exceeds maximum size of {MaxPrivateKeyBytes} bytes.");
        }

        var normalized = NormalizePrivateKeyLineEndings(rawKey);
        var beginIdx = normalized.IndexOf("-----BEGIN ", StringComparison.Ordinal);
        var endIdx = normalized.IndexOf("-----END ", StringComparison.Ordinal);
        if (beginIdx < 0 || endIdx <= beginIdx)
        {
            return InvalidKeyFormatError("SSH private key must be in OpenSSH or PEM format with BEGIN/END markers.");
        }

        // Reject PEM encrypted headers upfront
        if (normalized.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal)
            || normalized.Contains("DEK-Info:", StringComparison.OrdinalIgnoreCase)
            || ContainsPemEncryptedProcType(normalized))
        {
            return PassphraseUnsupportedError();
        }

        // For OpenSSH private keys, inspect the binary openssh-key-v1 header for ciphername != "none"
        if (normalized.Contains("-----BEGIN OPENSSH PRIVATE KEY-----", StringComparison.Ordinal))
        {
            var openSshCheck = InspectOpenSshCipherName(normalized);
            if (!openSshCheck.IsSuccess) return openSshCheck.Error!.Value;
        }

        return normalized;
    }

    private static bool ContainsPemEncryptedProcType(string normalized)
    {
        foreach (var line in normalized.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Proc-Type:", StringComparison.OrdinalIgnoreCase)
                && trimmed.Contains("ENCRYPTED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static LunaResult InspectOpenSshCipherName(string normalized)
    {
        const string beginMarker = "-----BEGIN OPENSSH PRIVATE KEY-----";
        const string endMarker = "-----END OPENSSH PRIVATE KEY-----";

        var beginIdx = normalized.IndexOf(beginMarker, StringComparison.Ordinal);
        var endIdx = normalized.IndexOf(endMarker, StringComparison.Ordinal);
        if (beginIdx < 0 || endIdx <= beginIdx)
        {
            return InvalidKeyFormatError("Malformed OpenSSH private key block.");
        }

        var bodySlice = normalized[(beginIdx + beginMarker.Length)..endIdx];
        var sb = new StringBuilder(bodySlice.Length);
        foreach (var ch in bodySlice)
        {
            if (!char.IsWhiteSpace(ch)) sb.Append(ch);
        }

        byte[] rawBytes;
        try
        {
            rawBytes = Convert.FromBase64String(sb.ToString());
        }
        catch (FormatException)
        {
            return InvalidKeyFormatError("OpenSSH private key contains invalid Base64 content.");
        }

        if (rawBytes.Length < OpenSshMagic.Length + 4
            || !rawBytes.AsSpan(0, OpenSshMagic.Length).SequenceEqual(OpenSshMagic))
        {
            return InvalidKeyFormatError("OpenSSH private key is missing the openssh-key-v1 header.");
        }

        var offset = OpenSshMagic.Length;
        var cipherLen = BinaryPrimitives.ReadUInt32BigEndian(rawBytes.AsSpan(offset, 4));
        offset += 4;
        if (cipherLen == 0 || cipherLen > 128 || offset + cipherLen > rawBytes.Length)
        {
            return InvalidKeyFormatError("OpenSSH private key cipher header is malformed.");
        }

        var cipherName = Encoding.ASCII.GetString(rawBytes, offset, (int)cipherLen);
        if (!string.Equals(cipherName, "none", StringComparison.Ordinal))
        {
            return PassphraseUnsupportedError();
        }

        return LunaResult.Success();
    }

    private static string NormalizePrivateKeyLineEndings(string pem)
    {
        var normalized = pem
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        return normalized + "\n";
    }

    private string CreateEphemeralWorkDir()
    {
        Directory.CreateDirectory(_workRootDir);
        SetUnixModeBestEffort(_workRootDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var opDir = Path.Combine(_workRootDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(opDir);
        SetUnixModeBestEffort(opDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return opDir;
    }

    private static async Task WritePrivateKeyFileSecurelyAsync(string path, string content, CancellationToken ct)
    {
        var bytes = Utf8NoBom.GetBytes(content);
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllBytesAsync(path, bytes, ct);
            return;
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };
        await using var fs = new FileStream(path, options);
        await fs.WriteAsync(bytes, ct);
        await fs.FlushAsync(ct);
    }

    private static void ShredAndCleanupDirectory(string opDir, string keyPath)
    {
        try
        {
            if (File.Exists(keyPath))
            {
                var length = new FileInfo(keyPath).Length;
                if (length > 0)
                {
                    var zeros = new byte[Math.Min(length, 4096)];
                    using var fs = new FileStream(keyPath, FileMode.Open, FileAccess.Write, FileShare.None);
                    long remaining = length;
                    while (remaining > 0)
                    {
                        var toWrite = (int)Math.Min(remaining, zeros.Length);
                        fs.Write(zeros, 0, toWrite);
                        remaining -= toWrite;
                    }
                    fs.Flush(flushToDisk: true);
                }
            }
        }
        catch
        {
            // Best-effort zero-overwrite before delete
        }

        try
        {
            if (Directory.Exists(opDir))
            {
                Directory.Delete(opDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static void SetUnixModeBestEffort(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch
        {
            // Best effort
        }
    }

    private static string InferAlgorithmFromPublicKey(string publicKey)
    {
        if (publicKey.StartsWith("ssh-ed25519", StringComparison.Ordinal)) return "ED25519";
        if (publicKey.StartsWith("ssh-rsa", StringComparison.Ordinal)) return "RSA";
        if (publicKey.StartsWith("ecdsa-sha2-", StringComparison.Ordinal)) return "ECDSA";
        if (publicKey.StartsWith("sk-ssh-ed25519", StringComparison.Ordinal)) return "ED25519-SK";
        if (publicKey.StartsWith("sk-ecdsa-", StringComparison.Ordinal)) return "ECDSA-SK";
        return "SSH";
    }

    private static LunaError InvalidKeyFormatError(string message) =>
        LunaError.Validation(message, code: "ssh_key_invalid_format");

    private static LunaError PassphraseUnsupportedError() =>
        LunaError.Validation(
            "Passphrase-protected SSH private keys are not supported for non-interactive sandboxes. Remove the passphrase or generate a new keypair.",
            code: "ssh_key_passphrase_unsupported");

    private static LunaError SshKeygenUnavailableError() =>
        new(
            LunaErrorKind.Internal,
            "ssh-keygen is not installed or unavailable on the host.",
            Code: "ssh_keygen_unavailable",
            StatusCodeOverride: StatusCodes.Status503ServiceUnavailable);
}
