namespace PuddingCode.Configuration;

public sealed record PuddingSystemConfig
{
    public string Environment { get; init; } = "production";
    public PuddingHttpConfig Http { get; init; } = new();
    public PuddingLoggingConfig Logging { get; init; } = new();
    public PuddingRuntimeConfig Runtime { get; init; } = new();
    public PuddingPathConfig Paths { get; init; } = new();
    public PuddingDesktopConfig Desktop { get; init; } = new();

    /// <summary>
    /// ADR-075 外部任务看板 API 策略。默认关闭；Secret 永不进入此配置。
    /// 缺失节 = 全默认值（Enabled=false）；显式越界值在启动期报配置错误，不静默回默认。
    /// </summary>
    public PuddingExternalTaskApiConfig? ExternalTaskApi { get; init; }

    /// <summary>
    /// ADR-076 存储管理策略（config/system.json → storageManagement）。
    /// 全部字段可空：缺失 = 代码安全默认值；非法值使自动作业 fail closed 并在页面报警。
    /// </summary>
    public PuddingStorageManagementConfig? StorageManagement { get; init; }
}

/// <summary>ADR-076 存储管理策略根（system.json → storageManagement）。</summary>
public sealed record PuddingStorageManagementConfig
{
    /// <summary>乐观并发 revision；API 修改必须携带 expectedRevision。</summary>
    public int? PolicyRevision { get; init; }
    public PuddingStorageAutomaticCleanupConfig? AutomaticCleanup { get; init; }
    /// <summary>调度器持久状态：上次自动清理完成时间（判断是否到期）。</summary>
    public DateTimeOffset? LastCompletedAtUtc { get; init; }
}

public sealed record PuddingStorageAutomaticCleanupConfig
{
    public bool? Enabled { get; init; }
    public int? RunIntervalHours { get; init; }
    public int? StartupDelaySeconds { get; init; }
    public Dictionary<string, PuddingStorageTargetPolicy>? Targets { get; init; }
}

/// <summary>单语义类型策略。缺失 = 目录默认；0 不是合法保留期，禁用用 Enabled=false。</summary>
public sealed record PuddingStorageTargetPolicy
{
    public bool? Enabled { get; init; }
    public int? RetentionDays { get; init; }
}

/// <summary>ADR-075 External Task API 运行策略（config/system.json → externalTaskApi）。</summary>
public sealed record PuddingExternalTaskApiConfig
{
    public bool Enabled { get; init; }
    public string? PublicBaseUrl { get; init; }
    public bool RequireHttps { get; init; } = true;
    public int DefaultTokenLifetimeDays { get; init; } = 90;
    public int MaxTokenLifetimeDays { get; init; } = 365;
    public int MaxActiveTokensPerOwner { get; init; } = 20;
    public int RequestsPerMinutePerToken { get; init; } = 120;
    public int MutationConcurrencyPerToken { get; init; } = 4;
    public int SseConnectionsPerToken { get; init; } = 3;
    public int IdempotencyRetentionDays { get; init; } = 7;
}

public sealed record PuddingDesktopConfig
{
    public PuddingDesktopCoreConfig Core { get; init; } = new();
    public PuddingDesktopBootstrapConfig Bootstrap { get; init; } = new();
    public PuddingDesktopGuardianConfig Guardian { get; init; } = new();
}

/// <summary>Independent process supervising the packaged Desktop/Core pair.</summary>
public sealed record PuddingDesktopGuardianConfig
{
    public bool Enabled { get; init; } = true;
    public int HttpPort { get; init; } = 8200;
    public string? RepositoryRoot { get; init; }
    public string Configuration { get; init; } = "Debug";
    public int StartupTimeoutSeconds { get; init; } = 120;
    public int StableSeconds { get; init; } = 15;
    public int PollSeconds { get; init; } = 5;
    public int FailureThreshold { get; init; } = 3;
    public int BuildTimeoutSeconds { get; init; } = 600;
}

public sealed record PuddingDesktopCoreConfig
{
    public const int DefaultPort = 8080;

    public bool AutoStart { get; init; } = true;
    public bool AutoRestart { get; init; } = true;
    public int RestartMaxAttempts { get; init; } = 3;
    public int RestartWindowSeconds { get; init; } = 60;
    public int RestartInitialDelaySeconds { get; init; } = 2;
    public int RestartMaxDelaySeconds { get; init; } = 30;
    /// <summary>Fixed IPv4 wildcard listen port used by the Desktop-managed Core.</summary>
    public int Port { get; init; } = DefaultPort;
    public int StartupTimeoutSeconds { get; init; } = 60;
    public int ShutdownTimeoutSeconds { get; init; } = 15;
    public string? ControlToken { get; init; }
}

/// <summary>
/// Desktop guided-bootstrap configuration (system.json → desktop.bootstrap).
/// The Desktop exposes a loopback HTTP control endpoint (default on) plus an
/// opt-in signal-file polling loop. On a valid "rebuild-restart" trigger it
/// stops Core, prepares a Core artifact, deploys it into the actual Core launch
/// directory, optionally writes yolo.signal and restarts Core.
/// All paths are dynamic; nothing is hardcoded at runtime.
/// </summary>
public sealed record PuddingDesktopBootstrapConfig
{
    /// <summary>Master switch for the signal-file polling loop. Defaults to false — polling is opt-in; the HTTP endpoint is the primary trigger.</summary>
    public bool Enabled { get; init; } = false;

    /// <summary>When true (default), starts the loopback-only HTTP control endpoint (POST /desktop/bootstrap/start, GET /desktop/bootstrap/status).</summary>
    public bool HttpEnabled { get; init; } = true;

    /// <summary>Loopback-only HTTP port for the control endpoint. Default 8199, deliberately away from the Core HTTP port (8080). Only 127.0.0.1 is bound — never a LAN interface.</summary>
    public int HttpPort { get; init; } = 8199;

    /// <summary>
    /// Default deployment mode used when a caller omits deploymentMode.
    /// desktop-build: Desktop builds, transactionally deploys and verifies the
    /// Core artifact; prebuilt-artifact: caller supplies a prepared directory;
    /// restart-only: explicitly restart without changing assemblies.
    /// </summary>
    public string DefaultDeploymentMode { get; init; } = "desktop-build";

    /// <summary>Absolute signal file path. When null/empty defaults to &lt;DataRoot&gt;\config\rebuild.signal.</summary>
    public string? SignalPath { get; init; }

    /// <summary>Project to build, relative to the repository root. Default matches dev-up.py backend_build_command.</summary>
    public string BuildProjectRelativePath { get; init; } = "Source/PuddingAgent/PuddingAgent.csproj";

    /// <summary>
    /// Absolute path of the csproj to build. When set, it takes precedence over
    /// BuildProjectRelativePath (absolute path prevents accidental re-routing).
    /// </summary>
    public string? BuildProjectPath { get; init; }

    /// <summary>Extra arguments appended to "dotnet build &lt;project&gt;". Empty by default.</summary>
    public string BuildArguments { get; init; } = "";

    /// <summary>When true, write yolo.signal after a successful build (Core enters YOLO mode on restart).</summary>
    public bool AutoYolo { get; init; } = true;

    /// <summary>Build timeout in seconds. Default 300.</summary>
    public int BuildTimeoutSeconds { get; init; } = 300;
}

public sealed record PuddingHttpConfig
{
    public int Port { get; init; } = 8080;
    public string? PublicBaseUrl { get; init; }
}

public sealed record PuddingLoggingConfig
{
    public string Level { get; init; } = "Information";
    public bool StructuredJson { get; init; }
}

public sealed record PuddingRuntimeConfig
{
    public int MaxAgentRounds { get; init; } = 200;
    public bool EnableRuntimeDiagnostics { get; init; } = true;
    public bool EnableFrontendDebug { get; init; }
    public bool EnableFakeLlm { get; init; }
    public PuddingFuseConfig? Fuse { get; init; }
}

/// <summary>Session-level sliding-window fuse configuration.</summary>
public sealed record PuddingFuseConfig
{
    /// <summary>Maximum errors within the sliding window before fuse triggers (default 10).</summary>
    public int MaxErrorsInWindow { get; init; } = 10;

    /// <summary>Error count at which warnings begin (default 5).</summary>
    public int WarningThreshold { get; init; } = 5;

    /// <summary>Sliding window duration in seconds (default 60).</summary>
    public int WindowSeconds { get; init; } = 60;
}

public sealed record PuddingPathConfig
{
    public string? DataRoot { get; init; }
}
