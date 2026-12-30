using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Data;

/// <summary>Platform 数据库上下文，负责 AgentTemplate、用户/组织、会话和运行态持久化。</summary>
public partial class PlatformDbContext(DbContextOptions<PlatformDbContext> options) : DbContext(options)
{
    // Agent 模板
    public DbSet<CapabilityEntity> Capabilities => Set<CapabilityEntity>();
    // GlobalAgentTemplate / WorkspaceAgentTemplate 已迁移到文件管理（AgentTemplateFileService / WorkspaceAgentFileService）

    // 用户 & 权限组
    public DbSet<AppUserEntity> AppUsers => Set<AppUserEntity>();
    public DbSet<AppRoleEntity> AppRoles => Set<AppRoleEntity>();
    public DbSet<AppUserRoleEntity> AppUserRoles => Set<AppUserRoleEntity>();

    // 团队 & 工作区
    public DbSet<TeamEntity> Teams => Set<TeamEntity>();
    public DbSet<TeamMemberEntity> TeamMembers => Set<TeamMemberEntity>();
    public DbSet<WorkspaceEntity> Workspaces => Set<WorkspaceEntity>();
    public DbSet<WorkspaceMemberEntity> WorkspaceMembers => Set<WorkspaceMemberEntity>();

    // 全局 Skill 包
    public DbSet<SkillPackageEntity> SkillPackages => Set<SkillPackageEntity>();

    // 聊天消息持久化
    public DbSet<AgentUserQuestionEntity> AgentUserQuestions => Set<AgentUserQuestionEntity>();
    public DbSet<ChatMessageEntity> ChatMessages => Set<ChatMessageEntity>();

    // 双向消息系统（ADR-045）
    public DbSet<RoomMessageEntity> RoomMessages => Set<RoomMessageEntity>();
    public DbSet<MessageDeliveryEntity> MessageDeliveries => Set<MessageDeliveryEntity>();
    public DbSet<RoomParticipantEntity> RoomParticipants => Set<RoomParticipantEntity>();

    // 消息话题索引
    public DbSet<MessageTopicEntity> MessageTopics => Set<MessageTopicEntity>();

    // 子代理状态追踪（ADR-016）
    public DbSet<SessionSubAgentEntity> SessionSubAgents => Set<SessionSubAgentEntity>();

    // KeyVault 密钥保管箱
    public DbSet<KeyVaultEntity> KeyVaults => Set<KeyVaultEntity>();

    // Token 使用统计（ADR-018 缓存可观测性）
    public DbSet<TokenUsageStatsEntity> TokenUsageStats => Set<TokenUsageStatsEntity>();

    // Token 使用事件明细账本（ADR-043 缓存统计闭环）
    public DbSet<TokenUsageEventEntity> TokenUsageEvents => Set<TokenUsageEventEntity>();

    // LLM 网关逐请求计费事实（与会话归因投影解耦）
    public DbSet<LlmGatewayUsageEventEntity> LlmGatewayUsageEvents => Set<LlmGatewayUsageEventEntity>();

    // Context layer 长期统计事实（上下文缓存可观测性）
    public DbSet<ContextLayerMetricEventEntity> ContextLayerMetricEvents => Set<ContextLayerMetricEventEntity>();

    // 已结束 UTC 日的 Token 用量聚合缓存（stats 页面渐进加载）
    public DbSet<LlmUsageDailyAggregateEntity> LlmUsageDailyAggregates => Set<LlmUsageDailyAggregateEntity>();

    // 已结束 UTC 日的上下文层级分析 rollup 缓存
    public DbSet<ContextLayerDailyRollupEntity> ContextLayerDailyRollups => Set<ContextLayerDailyRollupEntity>();

    // 按日缓存完成标记（cache_key × day）
    public DbSet<StatsDailyCacheDayEntity> StatsDailyCacheDays => Set<StatsDailyCacheDayEntity>();

    // 会话运行中引导消息（下一次 LLM 调用前注入）
    public DbSet<SessionSteeringMessageEntity> SessionSteeringMessages => Set<SessionSteeringMessageEntity>();

    // 运行时活动诊断（Runtime observability foundation）
    public DbSet<RuntimeActivityEntity> RuntimeActivities => Set<RuntimeActivityEntity>();

    // 结构化遥测事实（长期统计与 SQL 聚合）
    public DbSet<TelemetryMetricEventEntity> TelemetryMetricEvents => Set<TelemetryMetricEventEntity>();

    // 内部事件持久队列
    public DbSet<EventQueueEntity> EventQueue => Set<EventQueueEntity>();

    // 工作区扩展资源
    public DbSet<AgentFolder> AgentFolders => Set<AgentFolder>();
    public DbSet<AgentFolderMember> AgentFolderMembers => Set<AgentFolderMember>();
    public DbSet<WorkspaceAgentEntity> WorkspaceAgents => Set<WorkspaceAgentEntity>();
    public DbSet<WorkflowEntity> Workflows => Set<WorkflowEntity>();
    public DbSet<KnowledgeBaseEntity> KnowledgeBases => Set<KnowledgeBaseEntity>();
    public DbSet<WorkspaceSkillEntity> WorkspaceSkills => Set<WorkspaceSkillEntity>();
    public DbSet<WorkspaceChannelEntity> WorkspaceChannels => Set<WorkspaceChannelEntity>();

    // 子代理运行归档索引（ADR-021）
    public DbSet<SubAgentRunEntity> SubAgentRuns => Set<SubAgentRunEntity>();

    // 持久子代理池（S1：仅 schema，暂无读写方）
    public DbSet<AgentPoolEntity> AgentPool => Set<AgentPoolEntity>();
    public DbSet<TaskPlanRunEntity> TaskPlanRuns => Set<TaskPlanRunEntity>();
    public DbSet<TaskNodeEntity> TaskNodes => Set<TaskNodeEntity>();
    public DbSet<WorkUnitAwaitHandleEntity> WorkUnitAwaitHandles => Set<WorkUnitAwaitHandleEntity>();

    // 聊天执行命令队列（ADR-056 Phase 1）
    public DbSet<ChatExecutionCommandEntity> ChatExecutionCommands => Set<ChatExecutionCommandEntity>();

    // Conversation Event Store（ADR-057）
    public DbSet<ConversationHeadEntity> ConversationHeads => Set<ConversationHeadEntity>();
    public DbSet<ConversationEventEntity> ConversationEvents => Set<ConversationEventEntity>();
    public DbSet<ConversationProjectionCheckpointEntity> ConversationProjectionCheckpoints => Set<ConversationProjectionCheckpointEntity>();
    public DbSet<ConversationCatalogEntity> ConversationCatalogs => Set<ConversationCatalogEntity>();

    // 会话首屏读模型（Plan《会话首屏与渐进加载架构优化方案》§3.2）
    public DbSet<ConversationTurnSummaryEntity> ConversationTurnSummaries => Set<ConversationTurnSummaryEntity>();
    public DbSet<ConversationReadStateEntity> ConversationReadStates => Set<ConversationReadStateEntity>();

    // Connector streaming reply projection cursors (Feishu V1; generic storage contract)
    public DbSet<ConnectorStreamProjectionEntity> ConnectorStreamProjections => Set<ConnectorStreamProjectionEntity>();

    // Acceptance Batch（ADR-059）
    public DbSet<AcceptanceBatchEntity> AcceptanceBatches => Set<AcceptanceBatchEntity>();

    // ADR-059: Execution Kernel entities
    public DbSet<ConversationTurnEntity> ConversationTurns => Set<ConversationTurnEntity>();
    public DbSet<ExecutionRunEntity> ExecutionRuns => Set<ExecutionRunEntity>();
    public DbSet<ControlMessageEntity> ControlMessages => Set<ControlMessageEntity>();

    // Task Ledger（TB-02 SQLite Task Store）
    public DbSet<WorkspaceTaskEntity> WorkspaceTasks => Set<WorkspaceTaskEntity>();
    public DbSet<TaskEventEntity> TaskEvents => Set<TaskEventEntity>();

    // Task Assignment Attempts（TB-03 Assign/RunNow 记录）
    public DbSet<TaskAssignmentAttemptEntity> TaskAssignmentAttempts => Set<TaskAssignmentAttemptEntity>();

    // Task Comments（TB-11 评论/备注）
    public DbSet<TaskCommentEntity> TaskComments => Set<TaskCommentEntity>();
    public DbSet<TaskPostDetailEntity> TaskPostDetails => Set<TaskPostDetailEntity>();
    public DbSet<TaskMcpAuthorEntity> TaskMcpAuthors => Set<TaskMcpAuthorEntity>();
    public DbSet<TaskPeerAccessEventEntity> TaskPeerAccessEvents => Set<TaskPeerAccessEventEntity>();

    // Task Dispatch Outbox（TB-05 手工派发持久 Outbox）
    public DbSet<TaskDispatchOutboxEntity> TaskDispatchOutbox => Set<TaskDispatchOutboxEntity>();

    // P0 Scheduler 事件驱动层：task_scheduler_intents durable 调度意图队列
    public DbSet<TaskSchedulerIntentEntity> TaskSchedulerIntents => Set<TaskSchedulerIntentEntity>();


    // Task Execution Bindings（TB-05 Task/Assignment/Delivery/Execution 绑定）
    public DbSet<TaskExecutionBindingEntity> TaskExecutionBindings => Set<TaskExecutionBindingEntity>();

    // Provider File 引用（ADR-077 §6.2：llm_provider_file_refs 持久化地基）
    public DbSet<ProviderFileRefEntity> ProviderFileRefs => Set<ProviderFileRefEntity>();

    // Goal 持久控制面（ADR-074；G1 冻结全部 schema，iterations/outbox/verifications/bindings 由后续批次写入）
    public DbSet<GoalRunEntity> GoalRuns => Set<GoalRunEntity>();
    // PA-01 S5: 持久预算账本（账户 + 预留/尝试/结算回执）
    public DbSet<ExecutionBudgetAccountEntity> ExecutionBudgetAccounts => Set<ExecutionBudgetAccountEntity>();
    public DbSet<ExecutionBudgetReservationEntity> ExecutionBudgetReservations => Set<ExecutionBudgetReservationEntity>();
    // PA-03 S5: 持久验收任务（Job + 提交幂等）
    public DbSet<ReviewJobEntity> ReviewJobs => Set<ReviewJobEntity>();
    public DbSet<ReviewJobOperationEntity> ReviewJobOperations => Set<ReviewJobOperationEntity>();
    public DbSet<ReviewEventEntity> ReviewEvents => Set<ReviewEventEntity>();
    // PA-07A S5: 插件后台任务协议（Job + 提交幂等）
    public DbSet<PluginJobEntity> PluginJobs => Set<PluginJobEntity>();
    public DbSet<PluginJobOperationEntity> PluginJobOperations => Set<PluginJobOperationEntity>();
    // PA-07A S5: 订阅 grant/checkpoint 与投递
    public DbSet<EventSubscriptionEntity> EventSubscriptions => Set<EventSubscriptionEntity>();
    public DbSet<EventDeliveryEntity> EventDeliveries => Set<EventDeliveryEntity>();
    // PA-07A S5: 事务性 outbox 待发布事实（UoW 内提交）
    public DbSet<OutboxEventEntity> EventOutbox => Set<OutboxEventEntity>();
    public DbSet<PluginArchiveRecordEntity> PluginArchiveRecords => Set<PluginArchiveRecordEntity>();
    public DbSet<WorkspaceArtifactEntity> WorkspaceArtifacts => Set<WorkspaceArtifactEntity>();
    public DbSet<GoalIterationEntity> GoalIterations => Set<GoalIterationEntity>();
    public DbSet<GoalOutboxEntity> GoalOutbox => Set<GoalOutboxEntity>();
    public DbSet<GoalVerificationEntity> GoalVerifications => Set<GoalVerificationEntity>();
    public DbSet<TodoListEntity> TodoLists => Set<TodoListEntity>();
    public DbSet<TodoItemEntity> TodoItems => Set<TodoItemEntity>();
    public DbSet<TaskGoalBindingEntity> TaskGoalBindings => Set<TaskGoalBindingEntity>();

    // Goal 验收合同与真实检查记录（ADR-092 §5.1/§6.2；G92-2 起写入，G92-1 读取）
    public DbSet<GoalAcceptanceContractEntity> GoalAcceptanceContracts => Set<GoalAcceptanceContractEntity>();
    public DbSet<GoalCheckRecordEntity> GoalCheckRecords => Set<GoalCheckRecordEntity>();

    // Agent 状态感知与自动派发安全底座（ADR-072/074）
    public DbSet<AgentAvailabilityProjectionEntity> AgentAvailabilityProjections => Set<AgentAvailabilityProjectionEntity>();
    public DbSet<AgentExecutionReservationEntity> AgentExecutionReservations => Set<AgentExecutionReservationEntity>();
    public DbSet<TaskDependencyEntity> TaskDependencies => Set<TaskDependencyEntity>();

    // 工作项模块目录（单归属多级树）
    public DbSet<WorkspaceTaskModuleEntity> TaskModules => Set<WorkspaceTaskModuleEntity>();

    // 工作项彩色标签（多选正交）与任务关联
    public DbSet<WorkspaceTaskLabelEntity> TaskLabels => Set<WorkspaceTaskLabelEntity>();
    public DbSet<WorkspaceTaskLabelLinkEntity> TaskLabelLinks => Set<WorkspaceTaskLabelLinkEntity>();

    // 工作项结构化验收清单（逐条可勾验）
    public DbSet<WorkspaceTaskChecklistItemEntity> TaskChecklistItems => Set<WorkspaceTaskChecklistItemEntity>();

    // 工作项排期 / 里程碑（时间维归组容器）
    public DbSet<WorkspaceTaskMilestoneEntity> TaskMilestones => Set<WorkspaceTaskMilestoneEntity>();

    // 用户收藏的自定义任务组合筛选视图
    public DbSet<WorkspaceTaskSavedViewEntity> TaskSavedViews => Set<WorkspaceTaskSavedViewEntity>();

    // External Access Token（ADR-075 第三方任务看板认证）
    public DbSet<ExternalAccessTokenEntity> ExternalAccessTokens => Set<ExternalAccessTokenEntity>();
    public DbSet<ExternalAgentAdapterEntity> ExternalAgentAdapters => Set<ExternalAgentAdapterEntity>();
    public DbSet<ExternalAgentDelegationResultEntity> ExternalAgentDelegationResults => Set<ExternalAgentDelegationResultEntity>();
    public DbSet<ExternalAccessTokenScopeEntity> ExternalAccessTokenScopes => Set<ExternalAccessTokenScopeEntity>();
    public DbSet<ExternalAccessTokenWorkspaceEntity> ExternalAccessTokenWorkspaces => Set<ExternalAccessTokenWorkspaceEntity>();
    public DbSet<ExternalAccessTokenAuditEventEntity> ExternalAccessTokenAuditEvents => Set<ExternalAccessTokenAuditEventEntity>();

    // External Task API v1（ADR-075：追加式评价 + mutation 幂等）
    public DbSet<TaskEvaluationEntity> TaskEvaluations => Set<TaskEvaluationEntity>();
    public DbSet<ExternalApiIdempotencyEntity> ExternalApiIdempotency => Set<ExternalApiIdempotencyEntity>();

    // SKILL Hub 中央技能库（SKILL-Hub 技能中心设计契约 §4.5）
    public DbSet<HubSkillEntity> HubSkills => Set<HubSkillEntity>();
    public DbSet<HubSkillVersionEntity> HubSkillVersions => Set<HubSkillVersionEntity>();
    public DbSet<HubSkillInstallEntity> HubSkillInstalls => Set<HubSkillInstallEntity>();
    public DbSet<HubSkillEventEntity> HubSkillEvents => Set<HubSkillEventEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        ArtifactCatalogModel.Configure(modelBuilder);
        modelBuilder.Entity<OutboxEventEntity>().Property(e => e.TriggerDepth).HasDefaultValue(0);
        modelBuilder.HasDefaultSchema("platform");

        // ── SkillPackage ──────────────────────────────────────────────
        modelBuilder.Entity<SkillPackageEntity>(e =>
        {
            e.HasIndex(s => s.SkillPackageId).IsUnique();
        });

        // ── Capability ─────────────────────────────────
        modelBuilder.Entity<CapabilityEntity>(e =>
        {
            e.HasIndex(c => c.CapabilityId).IsUnique();
        });

        // GlobalAgentTemplate / WorkspaceAgentTemplate — 已迁移到文件管理，不再在 DB 中建表

        // ── AppUser ───────────────────────────────────────────────────
        modelBuilder.Entity<AppUserEntity>(e =>
        {
            e.HasIndex(u => u.UserId).IsUnique();
            e.HasIndex(u => u.Email).IsUnique();
        });

        // ── AppRole ───────────────────────────────────────────────────
        modelBuilder.Entity<AppRoleEntity>(e =>
        {
            e.HasIndex(r => r.RoleId).IsUnique();
        });

        // ── AppUserRole (composite PK) ────────────────────────────────
        modelBuilder.Entity<AppUserRoleEntity>(e =>
        {
            e.HasKey(ur => new { ur.UserEntityId, ur.RoleEntityId });
            e.HasOne(ur => ur.User)
             .WithMany(u => u.UserRoles)
             .HasForeignKey(ur => ur.UserEntityId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(ur => ur.Role)
             .WithMany(r => r.UserRoles)
             .HasForeignKey(ur => ur.RoleEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Team ──────────────────────────────────────────────────────
        modelBuilder.Entity<TeamEntity>(e =>
        {
            e.HasIndex(t => t.TeamId).IsUnique();
        });

        // ── TeamMember (composite PK) ─────────────────────────────────
        modelBuilder.Entity<TeamMemberEntity>(e =>
        {
            e.HasKey(m => new { m.TeamEntityId, m.UserEntityId });
            e.HasOne(m => m.Team)
             .WithMany(t => t.Members)
             .HasForeignKey(m => m.TeamEntityId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(m => m.User)
             .WithMany(u => u.TeamMemberships)
             .HasForeignKey(m => m.UserEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Workspace ─────────────────────────────────────────────────
        modelBuilder.Entity<WorkspaceEntity>(e =>
        {
            e.HasIndex(w => w.WorkspaceId).IsUnique();
            e.HasIndex(w => new { w.TeamEntityId, w.Slug }).IsUnique();
            e.HasOne(w => w.Team)
             .WithMany(t => t.Workspaces)
             .HasForeignKey(w => w.TeamEntityId)
             .OnDelete(DeleteBehavior.Restrict);
        });

        // ── WorkspaceMember ───────────────────────────────────────────
        modelBuilder.Entity<WorkspaceMemberEntity>(e =>
        {
            e.Property(m => m.Role).HasColumnName("role").HasDefaultValue("");
            e.HasIndex(m => new { m.WorkspaceEntityId, m.UserEntityId }).IsUnique();
            e.HasOne(m => m.Workspace)
             .WithMany(w => w.Members)
             .HasForeignKey(m => m.WorkspaceEntityId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(m => m.User)
             .WithMany(u => u.WorkspaceMemberships)
             .HasForeignKey(m => m.UserEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AgentFolder>(e =>
        {
            e.HasKey(f => new { f.WorkspaceId, f.Id });
            e.HasOne<WorkspaceEntity>().WithMany().HasForeignKey(f => f.WorkspaceId)
                .HasPrincipalKey(w => w.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AgentFolder>().WithMany().HasForeignKey(f => new { f.WorkspaceId, f.ParentId })
                .OnDelete(DeleteBehavior.NoAction);
        });
        modelBuilder.Entity<AgentFolderMember>(e =>
        {
            e.HasKey(m => new { m.WorkspaceId, m.AgentId });
            e.HasOne<AgentFolder>().WithMany().HasForeignKey(m => new { m.WorkspaceId, m.FolderId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── WorkspaceAgent ────────────────────────────────────────
        modelBuilder.Entity<WorkspaceAgentEntity>(e =>
        {
            e.HasIndex(a => a.AgentId).IsUnique();
            e.HasOne(a => a.Workspace)
             .WithMany()
             .HasForeignKey(a => a.WorkspaceEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Workflow ──────────────────────────────────────────────
        modelBuilder.Entity<WorkflowEntity>(e =>
        {
            e.HasIndex(w => w.WorkflowId).IsUnique();
            e.HasOne(w => w.Workspace)
             .WithMany()
             .HasForeignKey(w => w.WorkspaceEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ── KnowledgeBase ─────────────────────────────────────────
        modelBuilder.Entity<KnowledgeBaseEntity>(e =>
        {
            e.HasIndex(k => k.KbId).IsUnique();
            e.HasOne(k => k.Workspace)
             .WithMany()
             .HasForeignKey(k => k.WorkspaceEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ── WorkspaceSkill ────────────────────────────────────────
        modelBuilder.Entity<WorkspaceSkillEntity>(e =>
        {
            e.HasIndex(s => s.SkillId).IsUnique();
            e.HasOne(s => s.Workspace)
             .WithMany()
             .HasForeignKey(s => s.WorkspaceEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ── WorkspaceChannel ──────────────────────────────────────
        modelBuilder.Entity<WorkspaceChannelEntity>(e =>
        {
            e.HasIndex(c => c.ChannelId).IsUnique();
            e.HasOne(c => c.Workspace)
             .WithMany()
             .HasForeignKey(c => c.WorkspaceEntityId)
             .OnDelete(DeleteBehavior.Cascade);
        });
        // ── TokenUsageStats (ADR-018) ─────────────────────────
        modelBuilder.Entity<TokenUsageStatsEntity>(e =>
        {
            e.ToTable("TokenUsageStats", "platform");
            e.HasIndex(s => new { s.YearMonth, s.ProviderId, s.ModelId }).IsUnique();
            e.Property(s => s.TotalCost).HasColumnType("decimal(18,6)");
        });

        // ── TokenUsageEvents (ADR-043) ─────────────────────────
        modelBuilder.Entity<TokenUsageEventEntity>(e =>
        {
            e.ToTable("TokenUsageEvents", "platform");
            e.HasIndex(ev => new { ev.SourceType, ev.SourceId }).IsUnique();
            e.HasIndex(ev => ev.YearMonth);
            e.HasIndex(ev => ev.SessionId);
            e.HasIndex(ev => ev.PrefixHash);
            e.HasIndex(ev => new { ev.ProviderId, ev.ModelId });
            e.HasIndex(ev => ev.OccurredAtUtc);
            e.HasIndex(ev => ev.ParentSessionId);
            e.Property(ev => ev.InputCost).HasColumnType("decimal(18,10)");
            e.Property(ev => ev.OutputCost).HasColumnType("decimal(18,10)");
            e.Property(ev => ev.CacheHitCost).HasColumnType("decimal(18,10)");
            e.Property(ev => ev.TotalCost).HasColumnType("decimal(18,10)");
            e.Property(ev => ev.RawUsageJson).HasColumnType("TEXT");
        });

        // ── LlmGatewayUsageEvents (gateway billing ledger) ─────
        modelBuilder.Entity<LlmGatewayUsageEventEntity>(e =>
        {
            e.ToTable("llm_gateway_usage_events");
            e.HasIndex(ev => ev.SourceId).IsUnique();
            e.HasIndex(ev => ev.YearMonth);
            e.HasIndex(ev => ev.OccurredAtUtc);
            e.HasIndex(ev => new { ev.ProviderId, ev.ModelId });
            e.Property(ev => ev.RawUsageJson).HasColumnType("TEXT");
        });

        // ── ContextLayerMetricEvents (context cache observability) ──
        modelBuilder.Entity<ContextLayerMetricEventEntity>(e =>
        {
            e.ToTable("context_layer_metric_events");
            e.HasIndex(ev => new { ev.SourceType, ev.SourceId, ev.LayerName }).IsUnique();
            e.HasIndex(ev => new { ev.SessionId, ev.LayerName, ev.OccurredAtUtc, ev.Id, ev.ContentHash })
                .HasDatabaseName("IX_context_layer_metric_events_session_layer_time_id_hash")
                .IsDescending(false, false, true, true, false);
            e.HasIndex(ev => ev.SessionId);
            e.HasIndex(ev => new { ev.ProviderId, ev.ModelId });
            e.HasIndex(ev => ev.OccurredAtUtc);
            e.HasIndex(ev => ev.LayerName);
            e.HasIndex(ev => ev.ContentHash);
        });

        // ── LlmUsageDailyAggregates (closed-day token stats cache) ──
        modelBuilder.Entity<LlmUsageDailyAggregateEntity>(e =>
        {
            e.ToTable("llm_usage_daily_aggregates");
            e.HasIndex(a => new { a.DayUtc, a.Source, a.ProviderId, a.ModelId }).IsUnique();
            e.HasIndex(a => a.YearMonth);
        });

        // ── ContextLayerDailyRollups (closed-day layer analysis cache) ──
        modelBuilder.Entity<ContextLayerDailyRollupEntity>(e =>
        {
            e.ToTable("context_layer_daily_rollups");
            e.HasIndex(r => r.DayUtc);
        });

        // ── StatsDailyCacheDays (per-cache completed-day markers) ──
        modelBuilder.Entity<StatsDailyCacheDayEntity>(e =>
        {
            e.ToTable("stats_daily_cache_days");
            e.HasKey(d => new { d.CacheKey, d.DayUtc });
        });

        // ── SessionSteeringMessages (runtime steering injection) ──
        modelBuilder.Entity<SessionSteeringMessageEntity>(e =>
        {
            e.ToTable("session_steering_messages");
            e.HasIndex(m => m.SteeringId).IsUnique();
            e.HasIndex(m => new { m.SessionId, m.TargetTurnId, m.Status, m.Priority });
            e.HasIndex(m => new { m.WorkspaceId, m.CreatedAtUtc });
            e.Property(m => m.MessageText).HasColumnType("TEXT");
        });

        // ── RuntimeActivity (observability foundation) ──────────
        modelBuilder.Entity<RuntimeActivityEntity>(e =>
        {
            e.ToTable("runtime_activity");
            e.HasIndex(a => a.ActivityId).IsUnique();
            e.HasIndex(a => a.TraceId);
            e.HasIndex(a => a.SessionId);
            e.HasIndex(a => a.ExecutionId);
            e.HasIndex(a => a.Component);
            e.HasIndex(a => a.StartedAtUtc);
            e.Property(a => a.MetadataJson).HasColumnType("TEXT");
        });

        // ── TelemetryMetricEvents (long-term metrics facts) ─────
        modelBuilder.Entity<TelemetryMetricEventEntity>(e =>
        {
            e.ToTable("telemetry_metric_events");
            e.HasIndex(m => m.MetricId).IsUnique();
            e.HasIndex(m => m.TraceId);
            e.HasIndex(m => m.SessionId);
            e.HasIndex(m => new { m.WorkspaceId, m.OccurredAtUtc });
            e.HasIndex(m => new { m.Category, m.Name, m.OccurredAtUtc });
            e.HasIndex(m => m.Status);
            // ADR-076 retention 索引：时间列单列正式声明（终止运行时 ix_prune_* 补建双轨）。
            e.HasIndex(m => m.OccurredAtUtc);
            e.Property(m => m.DimensionsJson).HasColumnType("TEXT");
            e.Property(m => m.DebugJson).HasColumnType("TEXT");
        });

        // ── EventQueue ───────────────────────────────────────
        modelBuilder.Entity<EventQueueEntity>(e =>
        {
            e.ToTable("event_queue");
            e.HasIndex(q => q.EventId).IsUnique();
            e.HasIndex(q => new { q.Status, q.AvailableAt, q.Priority, q.CreatedAt });
            e.HasIndex(q => q.TraceId);
            e.HasIndex(q => q.SessionId);
            e.HasIndex(q => q.WorkspaceId);
            e.Property(q => q.Payload).HasColumnType("TEXT");
        });

        // ── ChatMessage (ADR-058: stable business ID) ──────────
        modelBuilder.Entity<ChatMessageEntity>(e =>
        {
            e.HasIndex(m => m.SessionId);
            e.HasIndex(m => m.MessageId).IsUnique();
            e.HasIndex(m => new { m.SessionId, m.CreatedAt });
            e.HasIndex(m => new { m.WorkspaceId, m.CreatedAt });
            e.HasIndex(m => new { m.WorkspaceId, m.AgentInstanceId, m.CreatedAt });
            e.HasIndex(m => new { m.SessionId, m.TurnId });
            e.Property(m => m.WorkspaceId).HasMaxLength(64);
            e.Property(m => m.AgentInstanceId).HasMaxLength(128);
            e.Property(m => m.AgentTemplateId).HasMaxLength(128);
            e.Property(m => m.MessageId).HasMaxLength(64);
        });

        // ── Message Fabric (ADR-045) ───────────────────────────
        modelBuilder.Entity<RoomMessageEntity>(e =>
        {
            e.ToTable("room_messages");
            e.HasIndex(m => m.MessageId).IsUnique();
            e.HasIndex(m => new { m.WorkspaceId, m.RoomId, m.CreatedAt });
            e.Property(m => m.Content).HasColumnType("TEXT");
        });

        modelBuilder.Entity<MessageDeliveryEntity>(e =>
        {
            e.ToTable("message_deliveries");
            e.HasIndex(d => d.DeliveryId).IsUnique();
            e.HasIndex(d => d.MessageId);
            e.HasIndex(d => new { d.MessageId, d.TargetKind, d.TargetId }).IsUnique();
            e.HasIndex(d => new { d.WorkspaceId, d.TargetKind, d.TargetId, d.Status });
            e.HasIndex(d => new { d.WorkspaceId, d.TargetKind, d.TargetId, d.HandlingMode, d.Status });
            e.HasIndex(d => new { d.WorkspaceId, d.TargetKind, d.TargetId, d.Status, d.AvailableAt, d.Priority, d.CreatedAt });
            e.HasIndex(d => new { d.WorkspaceId, d.RoomId, d.CreatedAt });
            e.HasIndex(d => d.LeaseUntil);
        });

        modelBuilder.Entity<RoomParticipantEntity>(e =>
        {
            e.ToTable("room_participants");
            e.HasIndex(p => p.ParticipantId).IsUnique();
            e.HasIndex(p => new { p.WorkspaceId, p.RoomId, p.Kind, p.EndpointId }).IsUnique();
        });

        // ── SessionSubAgent (ADR-016) ─────────────────────────
        modelBuilder.Entity<SessionSubAgentEntity>(e =>
        {
            e.ToTable("session_sub_agents");
            e.HasIndex(e => e.SubSessionId).IsUnique();
            e.HasIndex(e => new { e.ParentSessionId, e.Status });
        });

        // ── KeyVault ──────────────────────────────────────────
        modelBuilder.Entity<KeyVaultEntity>(e =>
        {
            e.HasIndex(k => k.KeyVaultId).IsUnique();
            e.HasIndex(k => k.Name).IsUnique();
            e.Property(k => k.Name).HasMaxLength(128);
            e.Property(k => k.Description).HasMaxLength(1024);
            e.Property(k => k.Category).HasMaxLength(64);
        });

        // ── SubAgentRun（ADR-021：运行归档 DB 索引）──────────────
        modelBuilder.Entity<SubAgentRunEntity>(e =>
        {
            e.ToTable("sub_agent_runs");
            e.HasIndex(r => r.RunId).IsUnique();
            e.HasIndex(r => r.ParentSessionId);
            e.HasIndex(r => r.WorkspaceId);
            e.HasIndex(r => r.Status);
        });

        // ── AgentPool（持久子代理池：S1 仅 schema）─────────────────
        // 索引名与 AgentPoolSchemaBootstrapper 中逐字一致：新库由这里的模型建，
        // 存量库由 bootstrapper 的 CREATE INDEX IF NOT EXISTS 建，两边同名才不会重复。
        modelBuilder.Entity<AgentPoolEntity>(e =>
        {
            e.ToTable("agent_pool");
            // 软删后允许同名复用，因此 name 是「未删除行唯一」的部分索引。
            e.HasIndex(x => x.Name)
                .IsUnique()
                .HasFilter("\"deleted_at\" IS NULL")
                .HasDatabaseName(AgentPoolEntity.NameIndexName);
            // 复用键全局唯一：同一个会话不能被两个池条目同时认领。
            e.HasIndex(x => x.SubSessionId)
                .IsUnique()
                .HasDatabaseName(AgentPoolEntity.SubSessionIndexName);
            // 选池主查询：按状态过滤后按最近使用时间排序。
            e.HasIndex(x => new { x.Status, x.LastUsedAt })
                .HasDatabaseName(AgentPoolEntity.StatusLastUsedIndexName);
            // 与 raw DDL 保持同一默认值，避免两条建表路径产生差异。
            e.Property(x => x.TaskCount).HasDefaultValue(0);
            e.Property(x => x.Version).HasDefaultValue(0);
        });

        // ── Task Planning Run / Node（ADR-XXX）───────────────────
        modelBuilder.Entity<TaskPlanRunEntity>(e =>
        {
            e.ToTable("task_plan_runs");
            e.HasIndex(x => x.PlanId).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.Status, x.UpdatedAt });
            e.HasIndex(x => new { x.WorkspaceId, x.WorkspaceTaskId, x.WorkspaceTaskVersion, x.PlanVersion })
                .IsUnique()
                .HasFilter("workspace_task_id IS NOT NULL")
                .HasDatabaseName("UX_task_plan_runs_workspace_task_version");
            e.HasIndex(x => x.PlanFingerprint)
                .HasFilter("plan_fingerprint IS NOT NULL");
        });

        modelBuilder.Entity<TaskNodeEntity>(e =>
        {
            e.ToTable("task_nodes");
            e.HasIndex(x => x.TaskNodeId).IsUnique();
            e.HasIndex(x => new { x.PlanId, x.ParentTaskNodeId, x.Status });
            e.HasIndex(x => new { x.PlanId, x.Depth, x.Status });
            e.HasIndex(x => new { x.PlanId, x.SequenceNo });
        });

        modelBuilder.Entity<WorkUnitAwaitHandleEntity>(e =>
        {
            e.ToTable("work_unit_await_handles");
            e.HasKey(x => x.AwaitHandleId);
            e.HasIndex(x => new { x.PlanId, x.TaskNodeId, x.Status });
            e.HasIndex(x => new { x.Kind, x.ExternalId })
                .HasFilter("external_id IS NOT NULL");
        });

        // ── Chat Execution Commands（ADR-056 Phase 1）──────────────────
        modelBuilder.Entity<ChatExecutionCommandEntity>(e =>
        {
            e.ToTable("chat_execution_commands");
            e.HasIndex(x => x.CommandId).IsUnique();
            e.HasIndex(x => new { x.BatchId, x.AgentInstanceId }).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.ClientRequestId });
            e.HasIndex(x => new { x.SessionId, x.Status });
            e.HasIndex(x => new { x.Status, x.LeaseUntil });
            e.HasIndex(x => new { x.Status, x.CreatedAt });
        });

        // ── Acceptance Batches（ADR-059）───────────────────────────────
        modelBuilder.Entity<AcceptanceBatchEntity>(e =>
        {
            e.ToTable("acceptance_batches");
            e.HasIndex(x => x.BatchId).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.ClientRequestId }).IsUnique();
            e.HasIndex(x => x.ConversationId);
        });

        // ── Conversation Turns（ADR-059 Execution Kernel）──────────────
        modelBuilder.Entity<ConversationTurnEntity>(e =>
        {
            e.ToTable("conversation_turns");
            e.HasIndex(x => x.TurnId).IsUnique();
            e.HasIndex(x => new { x.ConversationId, x.Status });
            e.HasIndex(x => new { x.ConversationId, x.CreatedAt });
            e.HasIndex(x => x.CommandId);
        });

        // ── Execution Runs（ADR-059 Execution Kernel）──────────────────
        modelBuilder.Entity<ExecutionRunEntity>(e =>
        {
            e.ToTable("execution_runs");
            e.HasIndex(x => x.RunId).IsUnique();
            e.HasIndex(x => new { x.ConversationId, x.Status });
            e.HasIndex(x => new { x.CommandId, x.Attempt }).IsUnique();
            e.HasIndex(x => new { x.Status, x.LeaseUntil });
        });

        // ── Control Messages（ADR-059 Execution Kernel）────────────────
        modelBuilder.Entity<ControlMessageEntity>(e =>
        {
            e.ToTable("execution_control_messages");
            e.HasIndex(x => x.ControlId).IsUnique();
            e.HasIndex(x => new { x.ConversationId, x.Sequence }).IsUnique();
            e.HasIndex(x => new { x.ConversationId, x.Status });
            e.HasIndex(x => new { x.ConversationId, x.TurnId, x.Status });
            e.Property(x => x.Payload).HasColumnType("TEXT");
        });

        // ── Conversation Event Store（ADR-057）─────────────────────
        modelBuilder.Entity<ConversationEventEntity>(e =>
        {
            e.ToTable("conversation_events");
            e.HasIndex(x => new { x.ConversationId, x.Sequence }).IsUnique();
            e.HasIndex(x => x.EventId).IsUnique();
            e.HasIndex(x => new { x.TurnId, x.Type });
            // ADR-076 retention 索引：证据保留裁剪按 committed_at 定位。
            e.HasIndex(x => x.CommittedAt);
            // 会话首屏读模型查询收敛（Plan §6）：按 message/turn 等值收敛，禁止全会话扫描。
            // 存量库由 ConversationReadModelSchemaBootstrapper.EnsureConversationEventIndexesAsync 显式维护创建。
            e.HasIndex(x => new { x.ConversationId, x.MessageId, x.Sequence })
                .HasDatabaseName(ConversationReadModelSchema.ConversationEventsConversationMessageSequenceIndex);
            e.HasIndex(x => new { x.ConversationId, x.TurnId, x.Sequence })
                .HasDatabaseName(ConversationReadModelSchema.ConversationEventsConversationTurnSequenceIndex);
            // G4 读放大修复（2026-10-28）：流式投影按 command_id 拉事件，此前该列无索引，
            // 3.7M 行表被全表扫 + TEMP B-TREE 排序（EXPLAIN 实测）；正对照：同样的 sequence>?
            // 换成 conversation_id 过滤即可走 covering index。
            e.HasIndex(x => new { x.CommandId, x.Sequence })
                .HasDatabaseName(ConversationReadModelSchema.ConversationEventsCommandIdSequenceIndex);
        });

        modelBuilder.Entity<ConversationHeadEntity>(e =>
        {
            e.ToTable("conversation_heads");
        });

        modelBuilder.Entity<ConversationProjectionCheckpointEntity>(e =>
        {
            e.ToTable("conversation_projection_checkpoints");
        });

        modelBuilder.Entity<ConversationTurnSummaryEntity>(e =>
        {
            e.ToTable(ConversationReadModelSchema.TurnSummariesTable);
            e.HasKey(x => new { x.ConversationId, x.TurnId });
            e.HasIndex(x => new { x.ConversationId, x.LastSequence })
                .HasDatabaseName(ConversationReadModelSchema.TurnSummariesConversationLastSequenceIndex);
        });

        modelBuilder.Entity<ConversationReadStateEntity>(e =>
        {
            e.ToTable(ConversationReadModelSchema.ReadStateTable);
            e.HasKey(x => x.ConversationId);
        });

        modelBuilder.Entity<ConversationCatalogEntity>(e =>
        {
            e.ToTable("conversation_catalog");
            e.HasIndex(x => x.WorkspaceId);
            e.HasIndex(x => x.Status);
        });

        // ── Task Ledger（TB-02 SQLite Task Store）─────────────────────
        modelBuilder.Entity<WorkspaceTaskEntity>(e =>
        {
            e.ToTable("workspace_tasks");
            e.Property(t => t.DeliveryRevision).HasDefaultValue(1L);
            e.Property(t => t.TestSpecVersion).HasDefaultValue(0);
            e.Property(t => t.WorkItemKind).HasDefaultValue("task");
            e.Property(t => t.TriageState).HasDefaultValue("accepted");
            e.Property(t => t.TaskNumber).HasDefaultValue(0L);
            e.Property(t => t.DisplayKey).HasDefaultValue("");
            e.HasIndex(t => new { t.WorkspaceId, t.TaskNumber, t.SubtaskNumber, t.TaskId })
                .IsDescending(false, true, false, false).HasDatabaseName("IX_workspace_tasks_number");
            e.HasIndex(t => new { t.WorkspaceId, t.ParentTaskId, t.SubtaskNumber })
                .HasDatabaseName("IX_workspace_tasks_parent_number");
            e.HasIndex(t => new { t.WorkspaceId, t.DisplayKey }).IsUnique()
                .HasFilter("task_number > 0").HasDatabaseName("UX_workspace_tasks_display_key");
            e.HasKey(t => t.TaskId);
            e.HasIndex(t => new { t.WorkspaceId, t.TaskId }).IsUnique();
            e.HasIndex(t => new { t.WorkspaceId, t.Status });
            e.HasIndex(t => new { t.WorkspaceId, t.SortOrder });
            // Stage 1 母/子层级（D1）：按工作区 + 母任务 ID 查子卡；既有行 parent_task_id 为 NULL。
            e.HasIndex(t => new { t.WorkspaceId, t.ParentTaskId });
        });

        // SQL-only counters must survive hard deletes. An empty parent key denotes the workspace sequence.
        modelBuilder.Entity("workspace_task_number_counters", e =>
        {
            e.ToTable("workspace_task_number_counters");
            e.Property<string>("workspace_id");
            e.Property<string>("parent_task_id");
            e.Property<long>("last_number");
            e.HasKey("workspace_id", "parent_task_id");
        });

        modelBuilder.Entity<TaskDependencyEntity>(e =>
        {
            e.ToTable("task_dependencies");
            e.HasKey(d => d.DependencyId);
            e.Property(d => d.Condition).HasDefaultValue("on_completed");
            e.Property(d => d.AllowEarlyResearch).HasDefaultValue(false);
            e.HasIndex(d => new
            {
                d.WorkspaceId,
                d.PredecessorTaskId,
                d.SuccessorTaskId,
            }).IsUnique();
            e.HasIndex(d => new { d.WorkspaceId, d.SuccessorTaskId });
            e.HasIndex(d => new { d.WorkspaceId, d.PredecessorTaskId });
        });

        modelBuilder.Entity<WorkspaceTaskModuleEntity>(e =>
        {
            e.ToTable("workspace_task_modules");
            e.HasKey(m => m.ModuleId);
            e.Property(m => m.DefaultWriteScopesJson).HasDefaultValue("[]");
            e.HasIndex(m => new { m.WorkspaceId, m.ParentModuleId });
        });

        modelBuilder.Entity<WorkspaceTaskLabelEntity>(e =>
        {
            e.ToTable("workspace_task_labels");
            e.HasKey(l => l.LabelId);
            e.Property(l => l.ColorToken).HasDefaultValue("gray");
            // 名称大小写不敏感唯一性由 TaskLabelStore 代码强制（SQLite NOCASE 由 bootstrapper DDL 索引兜底）。
            e.HasIndex(l => new { l.WorkspaceId, l.Name }).IsUnique();
        });

        modelBuilder.Entity<WorkspaceTaskLabelLinkEntity>(e =>
        {
            e.ToTable("workspace_task_label_links");
            e.HasKey(l => new { l.WorkspaceId, l.TaskId, l.LabelId });
            e.HasIndex(l => new { l.WorkspaceId, l.LabelId });
            e.HasIndex(l => new { l.WorkspaceId, l.TaskId });
        });

        modelBuilder.Entity<WorkspaceTaskChecklistItemEntity>(e =>
        {
            e.ToTable("workspace_task_checklist_items");
            e.HasKey(i => i.ItemId);
            e.Property(i => i.CheckKind).HasDefaultValue("manual");
            e.Property(i => i.Status).HasDefaultValue("pending");
            e.HasIndex(i => new { i.WorkspaceId, i.TaskId });
        });

        modelBuilder.Entity<WorkspaceTaskMilestoneEntity>(e =>
        {
            e.ToTable("workspace_task_milestones");
            e.HasKey(m => m.MilestoneId);
            e.Property(m => m.Status).HasDefaultValue("active");
            e.HasIndex(m => new { m.WorkspaceId, m.Status });
        });

        modelBuilder.Entity<WorkspaceTaskSavedViewEntity>(e =>
        {
            e.ToTable("workspace_saved_task_views");
            e.HasKey(v => v.ViewId);
            e.HasIndex(v => new { v.WorkspaceId, v.OwnerId });
            // 名称大小写不敏感唯一性由 TaskSavedViewStore 代码强制（SQLite NOCASE 由 bootstrapper DDL 索引兜底）。
            e.HasIndex(v => new { v.WorkspaceId, v.OwnerId, v.Name }).IsUnique();
        });

        modelBuilder.Entity<AgentAvailabilityProjectionEntity>(e =>
        {
            e.ToTable("agent_availability_projection");
            e.HasKey(a => a.Id);
            e.Property(a => a.Id).ValueGeneratedOnAdd();
            e.HasIndex(a => new { a.WorkspaceId, a.AgentId }).IsUnique();
            e.HasIndex(a => new { a.WorkspaceId, a.State, a.ValidUntilUtc });
        });

        modelBuilder.Entity<AgentExecutionReservationEntity>(e =>
        {
            e.ToTable("agent_execution_reservations");
            e.HasKey(r => r.FencingToken);
            e.Property(r => r.FencingToken).ValueGeneratedOnAdd();
            e.HasIndex(r => r.ReservationId).IsUnique();
            e.HasIndex(r => new { r.WorkspaceId, r.AgentId })
                .IsUnique()
                .HasFilter("status = 'active'");
            e.HasIndex(r => new { r.WorkspaceId, r.TaskId })
                .IsUnique()
                .HasFilter("status = 'active'");
            e.HasIndex(r => new { r.Status, r.LeaseUntilUtc });
        });

        modelBuilder.Entity<TaskEventEntity>(e =>
        {
            e.ToTable("task_events");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).ValueGeneratedOnAdd();
            e.HasIndex(t => new { t.TaskId, t.Sequence }).IsUnique();
            e.HasIndex(t => t.EventId).IsUnique();
            e.HasIndex(t => new { t.WorkspaceId, t.TaskId });
            e.HasIndex(t => new { t.WorkspaceId, t.Id }).HasDatabaseName("IX_task_events_workspace_cursor");
        });

        // ── Task Assignment Attempts（TB-03）───────────────────────
        modelBuilder.Entity<TaskAssignmentAttemptEntity>(e =>
        {
            e.ToTable("task_assignment_attempts");
            e.HasKey(a => a.AttemptId);
            e.HasIndex(a => a.TaskId);
            e.HasIndex(a => a.WorkspaceId);
            // partial unique index：(task_id) WHERE released_at_utc IS NULL（每 task 最多一个 active assignment）。
            e.HasIndex(a => a.TaskId)
                .IsUnique()
                .HasFilter("released_at_utc IS NULL")
                .HasDatabaseName("UX_task_assignment_attempts_task_active");
        });

        modelBuilder.Entity<TaskPeerAccessEventEntity>(e =>
        {
            e.HasIndex(a => new { a.TaskId, a.WorkspaceId, a.AgentId, a.Id })
                .HasDatabaseName("IX_task_peer_access_latest");
            e.HasOne<WorkspaceTaskEntity>().WithMany().HasForeignKey(a => a.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Task Comments（TB-11 评论/备注）────────────────────────
        modelBuilder.Entity<TaskCommentEntity>(e =>
        {
            e.ToTable("task_comments");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).ValueGeneratedOnAdd();
            e.HasIndex(c => c.CommentId).IsUnique().HasDatabaseName("UX_task_comments_comment_id");
        });

        // ── Task Dispatch Outbox（TB-05）──────────────────────────
        

        // ── Task Dispatch Outbox（TB-05）──────────────────────
        modelBuilder.Entity<TaskDispatchOutboxEntity>(e =>
        {
            e.ToTable("task_dispatch_outbox");
            e.HasKey(o => o.Id);
            e.HasIndex(o => o.IdempotencyKey).IsUnique();
            e.HasIndex(o => new { o.Status, o.LeaseUntilUtc });
            e.HasIndex(o => o.AssignmentId);
        });

        // ── Task Scheduler Intents（P0 Scheduler 事件驱动层）──────
        modelBuilder.Entity<TaskSchedulerIntentEntity>(e =>
        {
            e.ToTable("task_scheduler_intents");
            e.HasKey(i => i.IntentId);
            e.HasIndex(i => new { i.Source, i.SourceEventId }).IsUnique()
                .HasDatabaseName("UX_task_scheduler_intents_source_event");
            e.HasIndex(i => new { i.Status, i.CreatedAtUtc })
                .HasDatabaseName("IX_task_scheduler_intents_status_created");
            e.HasIndex(i => i.TaskId).HasDatabaseName("IX_task_scheduler_intents_task");
        });

        // ── Task Execution Bindings（TB-05）────────────────────────
        modelBuilder.Entity<TaskExecutionBindingEntity>(e =>
        {
            e.ToTable("task_execution_bindings");
            e.HasKey(b => b.Id);
            e.HasIndex(b => new { b.TaskId, b.AssignmentId, b.DeliveryId }).IsUnique();
            e.HasIndex(b => b.DeliveryId);
        });

        // ── Provider File 引用（ADR-077 §6.2）──────────────────────
        modelBuilder.Entity<ProviderFileRefEntity>(e =>
        {
            e.ToTable("llm_provider_file_refs");
            // 唯一键 = (provider_id, credential_epoch, artifact_sha256)，主键即唯一约束。
            e.HasKey(r => new { r.ProviderId, r.CredentialEpoch, r.ArtifactSha256 });
            e.HasIndex(r => r.Status);
            e.HasIndex(r => r.ExpiresAt);
        });

        // ── Goal 持久控制面（ADR-074 §12）─────────────────────────
        modelBuilder.Entity<GoalRunEntity>(e =>
        {
            e.ToTable("goal_runs");
            e.HasKey(g => g.GoalRunId);
            // partial unique：同一 (conversation, agent) 最多一个非终态 Goal（Active=1/Paused=2/Blocked=3）。
            e.HasIndex(g => new { g.CurrentConversationId, g.AgentInstanceId })
                .IsUnique()
                .HasFilter("status IN (1, 2, 3)")
                .HasDatabaseName("UX_goal_runs_active");
            e.HasIndex(g => g.SourceCommandId)
                .IsUnique()
                .HasFilter("source_command_id IS NOT NULL")
                .HasDatabaseName("UX_goal_runs_source_command");
            e.HasIndex(g => new { g.WorkspaceId, g.UpdatedAtUtc });
        });

        modelBuilder.Entity<GoalIterationEntity>(e =>
        {
            e.ToTable("goal_iterations");
            e.HasKey(i => i.GoalIterationId);
            e.HasIndex(i => new { i.GoalRunId, i.ActivationEpoch, i.IterationNo }).IsUnique();
            e.HasIndex(i => new { i.GoalRunId, i.Status });
        });

        modelBuilder.Entity<GoalOutboxEntity>(e =>
        {
            e.ToTable("goal_outbox");
            e.HasKey(o => o.OutboxId);
            e.HasIndex(o => o.IdempotencyKey).IsUnique();
            e.HasIndex(o => new { o.Status, o.DueAtUtc });
            e.HasIndex(o => o.GoalRunId);
        });

        modelBuilder.Entity<GoalVerificationEntity>(e =>
        {
            e.ToTable("goal_verifications");
            e.HasKey(v => v.VerificationId);
            e.HasIndex(v => new { v.GoalRunId, v.ActivationEpoch, v.SourceTurnId, v.ContractVersion }).IsUnique();
            e.HasIndex(v => new { v.GoalRunId, v.IterationNo });
        });

        // ── Todo 拆解表（设计 2026-09-16 §3，TD-1；TD-1b 对齐用户裁决）────────────────
        modelBuilder.Entity<TodoListEntity>(e =>
        {
            e.ToTable("todo_lists");
            e.HasKey(l => l.ListId);
            // (agent_id, scope_kind, scope_id) 唯一定位一个列表（TD-1b：跨 Agent 隔离，同名 scope 各 Agent 独立）。
            e.HasIndex(l => new { l.AgentId, l.ScopeKind, l.ScopeId })
                .IsUnique()
                .HasDatabaseName("UX_todo_lists_agent_scope");
        });

        modelBuilder.Entity<TodoItemEntity>(e =>
        {
            e.ToTable("todo_items");
            e.HasKey(i => i.ItemId);
            e.HasOne(i => i.List)
             .WithMany()
             .HasForeignKey(i => i.ListId)
             .OnDelete(DeleteBehavior.Cascade);
            // slug 由写方提供、列表内唯一（全量替换 diff 的键）。
            e.HasIndex(i => new { i.ListId, i.Slug }).IsUnique();
            e.HasIndex(i => new { i.ListId, i.OrderIndex });
        });

        modelBuilder.Entity<TaskGoalBindingEntity>(e =>
        {
            e.ToTable("task_goal_bindings");
            e.HasKey(b => b.BindingId);
            e.HasIndex(b => b.GoalRunId).IsUnique();
            e.HasIndex(b => b.TaskId)
                .IsUnique()
                .HasFilter("status = 'active'")
                .HasDatabaseName("UX_task_goal_bindings_task_active");
            e.HasIndex(b => new { b.WorkspaceId, b.Status });
            e.HasIndex(b => b.TaskPlanId)
                .HasFilter("task_plan_id IS NOT NULL");
            e.HasIndex(b => b.IdempotencyKey)
                .IsUnique()
                .HasFilter("idempotency_key IS NOT NULL")
                .HasDatabaseName("UX_task_goal_bindings_idempotency");
        });

        // ── External Access Token（ADR-075）──────────────────────────
        modelBuilder.Entity<ExternalAccessTokenEntity>(e =>
        {
            e.ToTable("external_access_tokens");
            e.HasKey(t => t.TokenId);
            e.HasIndex(t => t.KeyId).IsUnique();
            e.HasIndex(t => t.OwnerUserId);
            e.HasMany(t => t.Scopes)
                .WithOne()
                .HasForeignKey(s => s.TokenId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.Workspaces)
                .WithOne()
                .HasForeignKey(w => w.TokenId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ExternalAccessTokenScopeEntity>(e =>
        {
            e.ToTable("external_access_token_scopes");
            e.HasKey(s => new { s.TokenId, s.Scope });
            e.HasIndex(s => s.Scope);
        });

        modelBuilder.Entity<ExternalAccessTokenWorkspaceEntity>(e =>
        {
            e.ToTable("external_access_token_workspaces");
            e.HasKey(w => new { w.TokenId, w.WorkspaceId });
            e.HasIndex(w => w.WorkspaceId);
        });

        modelBuilder.Entity<ExternalAccessTokenAuditEventEntity>(e =>
        {
            e.ToTable("external_access_token_audit_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasIndex(x => x.EventId).IsUnique();
            e.HasIndex(x => new { x.TokenId, x.OccurredAtUtc });
        });

        // ── External Task API v1（ADR-075）──────────────────────────
        modelBuilder.Entity<TaskEvaluationEntity>(e =>
        {
            e.ToTable("task_evaluations");
            e.HasKey(x => x.EvaluationId);
            e.HasIndex(x => new { x.TaskId, x.CreatedAtUtc });
            e.HasIndex(x => x.WorkspaceId);
        });

        modelBuilder.Entity<ExternalApiIdempotencyEntity>(e =>
        {
            e.ToTable("external_api_idempotency");
            e.HasKey(x => x.IdempotencyKeyHash);
            e.HasIndex(x => x.CreatedAtUtc);
        });

        modelBuilder.Entity<ConnectorStreamProjectionEntity>(e =>
        {
            e.ToTable("connector_stream_projections");
            e.HasIndex(x => x.ProjectionId).IsUnique();
            e.HasIndex(x => new { x.CommandId, x.ConnectorId }).IsUnique();
            e.HasIndex(x => new { x.Status, x.AvailableAt, x.UpdatedAt });
            e.Property(x => x.Content).HasColumnType("TEXT");
        });

        // ── 注意：配置类 seed 数据已废弃（ADR-036）────────────────────
        // CapabilityEntity / GlobalAgentTemplateEntity 等配置类数据的唯一来源已迁移至
        // data/config/ 和 data/agent-templates/ 文件。
        // 不再通过 DB seed 维护。旧 SQLite 配置数据可直接丢弃。
        // 此处保留 AppRole seed（属于运行态/业务态数据）。
        SeedBuiltInRoles(modelBuilder);

        // ── SKILL Hub 中央技能库（SKILL-Hub 设计契约 §4.5）──────────
        modelBuilder.Entity<HubSkillEntity>(e => e.HasIndex(s => s.SkillId).IsUnique());
        modelBuilder.Entity<HubSkillVersionEntity>(e =>
        {
            e.HasIndex(v => new { v.SkillId, v.Version }).IsUnique();
            e.HasIndex(v => v.SkillId);
            e.HasIndex(v => v.ParentVersion);
        });
        modelBuilder.Entity<HubSkillInstallEntity>(e =>
        {
            e.HasIndex(i => new { i.SkillId, i.AgentInstanceId }).IsUnique();
            e.HasIndex(i => i.AgentInstanceId);
        });
        modelBuilder.Entity<HubSkillEventEntity>(e => e.HasIndex(ev => new { ev.SkillId, ev.CreatedAt }));
    }

    private static void SeedBuiltInRoles(ModelBuilder modelBuilder)
    {

        // ── Seed：系统内置角色 ────────────────────────────────────────
        modelBuilder.Entity<AppRoleEntity>().HasData(
            new AppRoleEntity
            {
                Id = 1, RoleId = "workspace-admin", Name = "Workspace 管理员",
                Description = "可管理所属 Workspace 的配置、成员和 Agent 模板",
                PermissionsJson = "[\"workspace:manage\",\"workspace:write\",\"workspace:read\",\"agent:manage\",\"template:manage\"]",
                IsSystemRole = true,
                CreatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            new AppRoleEntity
            {
                Id = 2, RoleId = "workspace-editor", Name = "Workspace 编辑",
                Description = "可在 Workspace 内创建/使用 Session 和 Agent",
                PermissionsJson = "[\"workspace:write\",\"workspace:read\",\"agent:run\",\"template:read\"]",
                IsSystemRole = true,
                CreatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            new AppRoleEntity
            {
                Id = 3, RoleId = "workspace-viewer", Name = "Workspace 查看者",
                Description = "只读访问 Workspace 内容",
                PermissionsJson = "[\"workspace:read\",\"template:read\"]",
                IsSystemRole = true,
                CreatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            new AppRoleEntity
            {
                Id = 4, RoleId = "llm-admin", Name = "LLM 资源管理员",
                Description = "可管理 LLM 资源池（服务商/模型/配额）",
                PermissionsJson = "[\"llm:manage\",\"llm:read\"]",
                IsSystemRole = true,
                CreatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            }
        );

        // ── Seed：默认团队 ────────────────────────────────────────────
        modelBuilder.Entity<TeamEntity>().HasData(
            new TeamEntity
            {
                Id = 1, TeamId = "platform-team", Name = "平台团队",
                Description = "平台默认团队",
                IsEnabled = true,
                CreatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            }
        );

        // ── Seed：默认 Workspace ──────────────────────────────────────
        modelBuilder.Entity<WorkspaceEntity>().HasData(
            new WorkspaceEntity
            {
                Id = 1, WorkspaceId = "default", Slug = "default",
                TeamEntityId = 1,
                Name = "默认工作空间",
                Description = "平台内置默认工作空间",
                TeamAccessPolicy = WorkspaceAccessPolicy.Write,
                CompanyAccessPolicy = WorkspaceAccessPolicy.None,
                IsEnabled = true, IsFrozen = false,
                CreatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            }
        );
    }
}
