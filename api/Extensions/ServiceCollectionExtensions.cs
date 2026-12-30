using Luna.NetCore.Http;
using Luna.NetCore.Pipeline;
using Luna.NetCore.Sqlite;
using LunaSandboxApi.Models;
using LunaSandboxApi.Pipelines;
using LunaSandboxApi.Repositories;
using LunaSandboxApi.Services;
using LunaSandboxApi.Signals;
using LunaSandboxApi.Signals.Strategies;
using Microsoft.AspNetCore.DataProtection;

namespace LunaSandboxApi.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSandboxApiServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<SandboxHostOptions>(configuration.GetSection(SandboxHostOptions.SectionName));
        services.Configure<SandboxSignalOptions>(configuration.GetSection(SandboxSignalOptions.SectionName));

        services.AddHttpClient(TerminalBridgeRepository.ClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        });

        var dbPath = configuration[$"{SandboxHostOptions.SectionName}:DatabasePath"] ?? "data/sandbox.db";
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? Directory.GetCurrentDirectory();
        var configuredDpPath = configuration[$"{SandboxHostOptions.SectionName}:DataProtectionKeysPath"];
        var dpKeysDir = !string.IsNullOrWhiteSpace(configuredDpPath)
            ? Path.GetFullPath(configuredDpPath)
            : Path.Combine(dbDir, "dataprotection-keys");
        Directory.CreateDirectory(dpKeysDir);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(dpKeysDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Best effort
            }
        }

        services.AddDataProtection()
            .SetApplicationName("LunaSandboxApi")
            .PersistKeysToFileSystem(new DirectoryInfo(dpKeysDir));

        services.AddLunaSqlite(options =>
            {
                options.DatabasePath = dbPath;
            })
            .AddMigration<SandboxSchemaMigration>()
            .AddMigration<PersistentSandboxStateMigration>()
            .AddMigration<SandboxWorktreesMigration>()
            .AddMigration<SandboxGitCredentialsMigration>();

        services.AddSingleton<ISandboxRevisionRepository, SqliteSandboxRevisionRepository>();
        services.AddSingleton<ISandboxSessionGroupRepository, SqliteSandboxSessionGroupRepository>();
        services.AddSingleton<ISandboxSessionRepository, SqliteSandboxSessionRepository>();
        services.AddSingleton<ISandboxSignalPolicyRepository, SqliteSandboxSignalPolicyRepository>();
        services.AddSingleton<ISandboxWorktreeRepository, SqliteSandboxWorktreeRepository>();
        services.AddSingleton<ISandboxSshKeyRepository, SqliteSandboxSshKeyRepository>();
        services.AddSingleton<ISandboxSshKeyCryptoService, DataProtectionSandboxSshKeyCryptoService>();
        services.AddSingleton<ISshKeygenRunner, SshKeygenRunner>();
        services.AddSingleton<IDockerClientRepository, DockerClientRepository>();
        services.AddSingleton<ITerminalBridgeRepository, TerminalBridgeRepository>();
        services.AddSingleton<ISandboxRuntimeStateStore, SqliteSandboxRuntimeStateStore>();
        services.AddSingleton<ISandboxBridgeClient, SandboxBridgeClient>();

        // Terminal signal authorization strategy chain, spam manager, per-terminal async queues & outbound SSE relay
        services.AddSingleton<ISignalAuthorizationStrategy, SignalTypeWhitelistStrategy>();
        services.AddSingleton<ISignalAuthorizationStrategy, SignalContextAuthorizationStrategy>();
        services.AddSingleton<ISignalAuthorizationStrategy, SignalSchemaValidationStrategy>();
        services.AddSingleton<ISignalAuthorizationStrategy, SignalDataFilterStrategy>();
        services.AddSingleton<SandboxSignalGatekeeper>();
        services.AddSingleton<ISignalSpamManager, SandboxSignalSpamManager>();
        services.AddSingleton<ISandboxSignalStore, SqliteSandboxSignalStore>();
        services.AddSingleton<TerminalSignalQueueHub>();
        services.AddSingleton<SandboxSignalRelayHostedService>();
        services.AddSingleton<ISandboxSignalRelayCoordinator>(sp => sp.GetRequiredService<SandboxSignalRelayHostedService>());
        services.AddHostedService(sp => sp.GetRequiredService<SandboxSignalRelayHostedService>());

        services.AddLunaPipelines(p => p.UseMiddleware<PipelineLoggingMiddleware>());
        services.AddBuildSandboxPipeline();
        services.AddStartSandboxPipeline();
        services.AddRebuildSandboxPipeline();

        services.AddScoped<SandboxManagerService>();
        services.AddScoped<TerminalBridgeService>();
        services.AddScoped<SandboxFilesystemService>();
        services.AddScoped<SandboxWorktreeService>();
        services.AddScoped<SandboxGitCredentialsService>();
        services.AddScoped<SandboxGitService>();

        services.AddLunaCors();

        return services;
    }
}
