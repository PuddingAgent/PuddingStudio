CREATE TABLE IF NOT EXISTS Sessions (
    SessionId       TEXT PRIMARY KEY,
    ParentSessionId TEXT,
    WorkspaceId     TEXT NOT NULL,
    AgentId         TEXT NOT NULL,
    Title           TEXT,
    Mode            TEXT NOT NULL DEFAULT 'chat',
    Status          TEXT NOT NULL DEFAULT 'active',
    Tags            TEXT,
    CreatedAt       INTEGER NOT NULL,
    LastActivityAt  INTEGER NOT NULL,
        MessageCount    INTEGER NOT NULL DEFAULT 0,
    TokenTotal      INTEGER NOT NULL DEFAULT 0,
    CompactionGeneration INTEGER NOT NULL DEFAULT 0,
    Metadata        TEXT
);

CREATE INDEX IF NOT EXISTS IX_Sessions_Workspace_LastActivity
    ON Sessions(WorkspaceId, LastActivityAt DESC);
CREATE INDEX IF NOT EXISTS IX_Sessions_Status
    ON Sessions(Status, LastActivityAt DESC);

CREATE TABLE IF NOT EXISTS Messages (
    MessageId       TEXT PRIMARY KEY,
    SessionId       TEXT NOT NULL REFERENCES Sessions(SessionId) ON DELETE CASCADE,
    ParentId        TEXT REFERENCES Messages(MessageId),
    BranchType      TEXT NOT NULL DEFAULT 'MAIN',
    Sequence        INTEGER NOT NULL,
    Role            TEXT NOT NULL,
    ContentType     TEXT NOT NULL DEFAULT 'text',
    Content         TEXT,
    ToolCallsJson   TEXT,
    ToolResultJson  TEXT,
    ThinkingJson    TEXT,
    AttachmentsJson TEXT,
    UsageJson       TEXT,
    ModelId         TEXT,
    AgentId         TEXT,
    Source          TEXT,
    CompactedBy     TEXT REFERENCES Messages(MessageId),
    CreatedAt       INTEGER NOT NULL,
    ContextGeneration   INTEGER,
    CanonicalContentHash TEXT,
    Metadata        TEXT
);

CREATE INDEX IF NOT EXISTS IX_Messages_Session_Seq
    ON Messages(SessionId, Sequence);
CREATE INDEX IF NOT EXISTS IX_Messages_Parent
    ON Messages(ParentId);
CREATE INDEX IF NOT EXISTS IX_Messages_Session_Branch_Seq
    ON Messages(SessionId, BranchType, Sequence);
CREATE INDEX IF NOT EXISTS IX_Messages_CompactedBy
    ON Messages(CompactedBy)
    WHERE CompactedBy IS NOT NULL;

CREATE INDEX IF NOT EXISTS IX_Messages_CanonicalContentHash
    ON Messages(CanonicalContentHash)
    WHERE CanonicalContentHash IS NOT NULL;

CREATE TABLE IF NOT EXISTS Memories (
    MemoryId        TEXT PRIMARY KEY,
    Scope           TEXT NOT NULL DEFAULT 'session',
    SessionId       TEXT,
    ParentSessionId TEXT,
    WorkspaceId     TEXT,
    AgentId         TEXT,
    Tag             TEXT NOT NULL DEFAULT 'general',
    Content         TEXT NOT NULL,
    Importance      REAL NOT NULL DEFAULT 0.5,
    Confidence      REAL NOT NULL DEFAULT 0.8,
    SourceMessageId TEXT,
    AccessCount     INTEGER NOT NULL DEFAULT 0,
    LastAccessedAt  INTEGER,
    CreatedAt       INTEGER NOT NULL,
    ExpiresAt       INTEGER,
    SupersededBy    TEXT,
    Metadata        TEXT
);

CREATE INDEX IF NOT EXISTS IX_Memories_Scope_Workspace_Agent_CreatedAt
    ON Memories(Scope, WorkspaceId, AgentId, CreatedAt DESC);
CREATE INDEX IF NOT EXISTS IX_Memories_Workspace_Tag
    ON Memories(WorkspaceId, Tag);
CREATE INDEX IF NOT EXISTS IX_Memories_Workspace_Active
    ON Memories(WorkspaceId)
    WHERE SupersededBy IS NULL;

CREATE TABLE IF NOT EXISTS AgentMemories (
    Id              INTEGER PRIMARY KEY AUTOINCREMENT,
    MemoryId        TEXT NOT NULL,
    AgentInstanceId TEXT NOT NULL,
    MemoryType      TEXT NOT NULL DEFAULT 'long_term',
    Content         TEXT NOT NULL,
    DateKey         TEXT,
    ImportanceScore INTEGER NOT NULL DEFAULT 50,
    AccessedAt      INTEGER NOT NULL,
    CreatedAt       INTEGER NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS IX_AgentMemories_MemoryId
    ON AgentMemories(MemoryId);

CREATE INDEX IF NOT EXISTS IX_AgentMemories_AgentInstance_MemoryType_CreatedAt
    ON AgentMemories(AgentInstanceId, MemoryType, CreatedAt DESC);

-- Keep substring recall for Chinese. Long tool output remains intact in Messages.
-- The external-content view makes FTS5 rebuilds use the same text as the triggers.
CREATE VIEW IF NOT EXISTS MessageSearchContent AS
SELECT rowid AS rowid, CASE WHEN Role='tool' THEN substr(Content,1,4096) ELSE Content END AS Content
FROM Messages;

CREATE INDEX IF NOT EXISTS IX_Messages_LongTool ON Messages(CreatedAt DESC)
    WHERE Role='tool' AND length(Content)>4096;

CREATE VIRTUAL TABLE IF NOT EXISTS Messages_fts USING fts5(
    Content,
    content='MessageSearchContent',
    content_rowid='rowid',
    tokenize='trigram'
);

CREATE TRIGGER IF NOT EXISTS trg_Messages_ai AFTER INSERT ON Messages BEGIN
  INSERT INTO Messages_fts(rowid, Content)
    SELECT rowid, Content FROM MessageSearchContent WHERE rowid=new.rowid;
END;

CREATE TRIGGER IF NOT EXISTS trg_Messages_ad AFTER DELETE ON Messages BEGIN
  INSERT INTO Messages_fts(Messages_fts, rowid, Content)
    VALUES('delete', old.rowid, CASE WHEN old.Role='tool' THEN substr(old.Content,1,4096) ELSE old.Content END);
END;

CREATE TRIGGER IF NOT EXISTS trg_Messages_au AFTER UPDATE OF Content, Role ON Messages
WHEN old.Content IS NOT new.Content OR old.Role IS NOT new.Role BEGIN
  INSERT INTO Messages_fts(Messages_fts, rowid, Content)
    VALUES('delete', old.rowid, CASE WHEN old.Role='tool' THEN substr(old.Content,1,4096) ELSE old.Content END);
  INSERT INTO Messages_fts(rowid, Content)
    SELECT rowid, Content FROM MessageSearchContent WHERE rowid=new.rowid;
END;

CREATE TABLE IF NOT EXISTS LegacyMemoryFacts (
    FactId           TEXT PRIMARY KEY,
    WorkspaceId      TEXT NOT NULL,
    Statement        TEXT NOT NULL,
    Confidence       REAL NOT NULL DEFAULT 0.8,
    Category         TEXT NOT NULL DEFAULT 'general',
    SourceSessionId  TEXT,
    SourceMessageId  TEXT,
    Tags             TEXT,
    Embedding        BLOB,
    AgentInstanceId  TEXT,
    Status           TEXT NOT NULL DEFAULT 'active',
    MergedInto       TEXT,
    AccessCount      INTEGER NOT NULL DEFAULT 0,
    CreatedAt        INTEGER NOT NULL,
    UpdatedAt        INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS IX_LegacyMemoryFacts_Workspace_Category
    ON LegacyMemoryFacts(WorkspaceId, Category);
CREATE INDEX IF NOT EXISTS IX_LegacyMemoryFacts_SourceSession
    ON LegacyMemoryFacts(SourceSessionId);

CREATE TABLE IF NOT EXISTS MemoryPreferences (
    PreferenceId     TEXT PRIMARY KEY,
    WorkspaceId      TEXT NOT NULL,
    Category         TEXT NOT NULL,
    Key              TEXT NOT NULL,
    Value            TEXT NOT NULL,
    SourceSessionId  TEXT,
    SourceMessageId  TEXT,
    AgentInstanceId  TEXT,
    CreatedAt        INTEGER NOT NULL,
    UpdatedAt        INTEGER NOT NULL,
    UNIQUE(WorkspaceId, Category, Key)
);

CREATE INDEX IF NOT EXISTS IX_MemoryPreferences_Workspace
    ON MemoryPreferences(WorkspaceId, Category);

CREATE TABLE IF NOT EXISTS SubconsciousJobLogs (
    JobId             TEXT PRIMARY KEY,
    SessionId         TEXT NOT NULL,
    Status            TEXT NOT NULL DEFAULT 'pending',
    FactsExtracted    INTEGER NOT NULL DEFAULT 0,
    FactsMerged       INTEGER NOT NULL DEFAULT 0,
    FactsDiscarded    INTEGER NOT NULL DEFAULT 0,
    ChaptersCreated   INTEGER NOT NULL DEFAULT 0,
    LlmTokensUsed     INTEGER NOT NULL DEFAULT 0,
    LlmModelId        TEXT,
    ElapsedMs         INTEGER NOT NULL DEFAULT 0,
    ErrorMessage      TEXT,
    StartedAt         INTEGER,
    CompletedAt       INTEGER,
    CreatedAt         INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS IX_SubconsciousJobLogs_Session
    ON SubconsciousJobLogs(SessionId);

CREATE TABLE IF NOT EXISTS SubconsciousJobs (
    JobId               TEXT PRIMARY KEY,
    JobType             TEXT NOT NULL,
    IdempotencyKey      TEXT NOT NULL UNIQUE,
    Status              TEXT NOT NULL DEFAULT 'pending',
    WorkspaceId         TEXT NOT NULL,
    SessionId           TEXT NOT NULL,
    AgentId             TEXT NOT NULL,
    AgentTemplateId     TEXT NOT NULL,
    SourceHookName      TEXT,
    SourceEventId       TEXT,
    SourceCompactionId  TEXT,
    PayloadJson         TEXT NOT NULL DEFAULT '{}',
    ResultJson          TEXT,
    RetryCount          INTEGER NOT NULL DEFAULT 0,
    LeaseOwner          TEXT,
    LeaseUntil          INTEGER,
    AvailableAt         INTEGER NOT NULL,
    StartedAt           INTEGER,
    CompletedAt         INTEGER,
    ErrorMessage        TEXT,
    CreatedAt           INTEGER NOT NULL,
    UpdatedAt           INTEGER NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS UX_SubconsciousJobs_IdempotencyKey
    ON SubconsciousJobs(IdempotencyKey);

CREATE INDEX IF NOT EXISTS IX_SubconsciousJobs_Status_AvailableAt
    ON SubconsciousJobs(Status, AvailableAt);

CREATE INDEX IF NOT EXISTS IX_SubconsciousJobs_LeaseUntil
    ON SubconsciousJobs(LeaseUntil);

CREATE INDEX IF NOT EXISTS IX_SubconsciousJobs_Workspace_Session
    ON SubconsciousJobs(WorkspaceId, SessionId);

CREATE TABLE IF NOT EXISTS EventQueue (
    Id            TEXT PRIMARY KEY,
    Priority      INTEGER NOT NULL DEFAULT 0,
    EventType     TEXT NOT NULL,
    SourceType    TEXT,
    SourceId      TEXT,
    WorkspaceId   TEXT NOT NULL,
    AgentId       TEXT,
    Payload       TEXT NOT NULL DEFAULT '{}',
    IsolationMode TEXT NOT NULL DEFAULT 'isolated',
    Status        TEXT NOT NULL DEFAULT 'pending',
    CreatedAt     INTEGER NOT NULL,
    StartedAt     INTEGER,
    CompletedAt   INTEGER,
    RetryCount    INTEGER NOT NULL DEFAULT 0,
    ErrorMessage  TEXT
);

CREATE INDEX IF NOT EXISTS IX_EventQueue_Status_Priority_CreatedAt
    ON EventQueue(Status, Priority, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_EventQueue_WorkspaceId
    ON EventQueue(WorkspaceId);

CREATE TABLE IF NOT EXISTS EventDiagnosticLogs (
    LogId      TEXT PRIMARY KEY,
    EventId    TEXT NOT NULL,
    Stage      TEXT NOT NULL,
    Timestamp  INTEGER NOT NULL,
    Detail     TEXT,
    DurationMs INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS IX_EventDiagnosticLogs_EventId
    ON EventDiagnosticLogs(EventId);
CREATE INDEX IF NOT EXISTS IX_EventDiagnosticLogs_Timestamp
    ON EventDiagnosticLogs(Timestamp);

CREATE TABLE IF NOT EXISTS EventSubscriptions (
    SubscriptionId  TEXT PRIMARY KEY,
    AgentId          TEXT NOT NULL,
    WorkspaceId      TEXT NOT NULL,
    EventTypePattern TEXT NOT NULL,
    FilterExpression TEXT,
    CreatedAt        INTEGER NOT NULL,
    Status           TEXT NOT NULL DEFAULT 'active'
);

CREATE INDEX IF NOT EXISTS IX_EventSubscriptions_Workspace_Agent_Pattern
    ON EventSubscriptions(WorkspaceId, AgentId, EventTypePattern);
CREATE INDEX IF NOT EXISTS IX_EventSubscriptions_Status
    ON EventSubscriptions(Status);

-- P1-1 Task A：ContextSegmentLedger（设计方案 §6.1 数据合同，additive 新表）
-- 注意：MemoryDbInitializer.EnsureContextSegmentsTableAsync 持有与本表一致的
-- CREATE TABLE IF NOT EXISTS 自愈 DDL（供旧库缺表时兜底），两处需保持同步。
CREATE TABLE IF NOT EXISTS ContextSegments (
    SegmentId            TEXT PRIMARY KEY,
    SessionId            TEXT NOT NULL,
    RunId                TEXT,
    TurnId               TEXT,
    SourceKind           TEXT NOT NULL,
    SourceId             TEXT NOT NULL,
    SequenceStart        INTEGER NOT NULL,
    SequenceEnd          INTEGER NOT NULL,
    Role                 TEXT NOT NULL,
    ContentType          TEXT NOT NULL DEFAULT 'text',
    CanonicalContentHash TEXT NOT NULL,
    RawUtf8Bytes         INTEGER NOT NULL,
    EstimatedTokens      INTEGER,
    ProviderTokens       INTEGER,
    ArtifactRef          TEXT,
    ContextGeneration    INTEGER,
    CoveredByManifestId  TEXT,
    Tier                 TEXT NOT NULL DEFAULT 'T0',
    IsAtomicToolGroup    INTEGER NOT NULL DEFAULT 0,
    AuthorizationScope   TEXT,
    CreatedAt            INTEGER NOT NULL,
    Metadata             TEXT
);

CREATE INDEX IF NOT EXISTS IX_ContextSegments_Session_SeqStart
    ON ContextSegments(SessionId, SequenceStart);
CREATE INDEX IF NOT EXISTS IX_ContextSegments_SourceKind_SourceId
    ON ContextSegments(SourceKind, SourceId);
CREATE INDEX IF NOT EXISTS IX_ContextSegments_ContentHash
    ON ContextSegments(CanonicalContentHash);
CREATE INDEX IF NOT EXISTS IX_ContextSegments_CoveredBy
    ON ContextSegments(CoveredByManifestId)
    WHERE CoveredByManifestId IS NOT NULL;
CREATE INDEX IF NOT EXISTS IX_ContextSegments_Generation
    ON ContextSegments(ContextGeneration)
    WHERE ContextGeneration IS NOT NULL;

CREATE TABLE IF NOT EXISTS CompactionCoverageManifests (
    CompactionId       TEXT PRIMARY KEY,
    SessionId          TEXT NOT NULL,
    SourceGeneration   INTEGER NOT NULL DEFAULT 0,
    TargetGeneration   INTEGER NOT NULL DEFAULT 0,
    SourceMessageIds   TEXT,
    SourceHashes       TEXT,
    CoveredCount       INTEGER NOT NULL DEFAULT 0,
    OmittedCount       INTEGER NOT NULL DEFAULT 0,
    DuplicateCount     INTEGER NOT NULL DEFAULT 0,
    RawUtf8BytesBefore INTEGER NOT NULL DEFAULT 0,
    RawUtf8BytesAfter  INTEGER NOT NULL DEFAULT 0,
    TokensBefore       INTEGER NOT NULL DEFAULT 0,
    TokensAfter        INTEGER NOT NULL DEFAULT 0,
    FinalSummaryId     TEXT,
    FinalSummaryHash   TEXT,
    Generator          TEXT NOT NULL DEFAULT '',
    Degraded           INTEGER NOT NULL DEFAULT 0,
    FailureReason      TEXT,
    CreatedAtUtc       INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS IX_CompactionCoverageManifests_Session
    ON CompactionCoverageManifests(SessionId);
CREATE INDEX IF NOT EXISTS IX_CompactionCoverageManifests_Session_Generation
    ON CompactionCoverageManifests(SessionId, TargetGeneration);

-- P0-5 步骤 1：Session Composition 不可变快照表（append-only，复合主键 (SessionId, CompositionVersion)）。
-- 只存指纹与元数据，不存 prompt 正文 / 工具 schema 全文；
-- CompositionVersion = revision，严格单调递增不复用（A→B→A = 1/2/3）；
-- ContentId = 内容身份（sha256 hex），内容相同可跨 revision 复用（A→B→A = A/B/A）；历史行为 NULL。
-- ToolBindings = 工具定义身份（toolId + definitionHash 的 JSON 数组，C01-B-3），只存指纹不存 schema 正文；
-- 与 ToolIds 同序；NULL（历史行）= 无法证明定义级精确恢复，读取方不得谎称精确。
CREATE TABLE IF NOT EXISTS CompositionSnapshots (
    SessionId               TEXT NOT NULL,
    CompositionVersion      INTEGER NOT NULL,
    ContentId               TEXT,
    SystemPromptHash        TEXT NOT NULL,
    ToolSpecHash            TEXT NOT NULL,
    PrefixHash              TEXT NOT NULL,
    SkillManifestHash       TEXT,
    SerializationVersion    TEXT NOT NULL DEFAULT 'prefix-v1',
    ToolIds                 TEXT,
    ToolBindings            TEXT,
    ChangeReason            TEXT,
    PermissionEpoch         INTEGER NOT NULL DEFAULT 0,
    CreatedAtUtc            INTEGER NOT NULL,
    CanonicalSystemPrefixHash TEXT,
    PRIMARY KEY (SessionId, CompositionVersion)
);
