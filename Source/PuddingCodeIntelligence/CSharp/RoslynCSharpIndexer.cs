using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Microsoft.Extensions.Logging;

using PuddingCodeIndex.Contracts;
using PuddingCodeIndex.Services;
using PuddingCodeIntelligence.Contracts;

namespace PuddingCodeIntelligence.CSharp;

/// <summary>
/// C# code indexer that extracts declarations, Contains/Calls relations, and references
/// from Roslyn compilations and persists them through <see cref="ICodeIndexStore"/>.
/// </summary>
public sealed class RoslynCSharpIndexer : ICodeIndexer, ICodeIndexFileUpdater, ICodeIndexFileBatchUpdater, ILanguageCodeIndexer
{


    private readonly SemaphoreSlim _workspaceGate = new(1, 1);
    private ProjectDocumentMap? _documentMap;

    private sealed class WorkspaceLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private async Task<WorkspaceLease> EnterWorkspaceAsync(CancellationToken ct)
    {
        await _workspaceGate.WaitAsync(ct).ConfigureAwait(false);
        return new WorkspaceLease(_workspaceGate);
    }

    private readonly ICodeIndexStore _store;
    private readonly ILogger _logger;
    private readonly Func<CodeWorkspaceDescriptor, CancellationToken, Task<Workspace>> _workspaceOpener;

    public RoslynCSharpIndexer(ICodeIndexStore store, ILogger<RoslynCSharpIndexer> logger)
        : this(store, logger, workspaceOpener: null)
    {
    }

    /// <summary>
    /// Creates the indexer with an optional **workspace opener**.
    /// <para>
    /// The seam exists so that the batch seam can be exercised end to end (including the
    /// "one workspace per batch" contract) without MSBuild, and so an alternative host can supply its own
    /// loader. Production passes null and gets <see cref="RoslynWorkspaceBootstrapper"/>.
    /// </para>
    /// </summary>
    /// <param name="store">Index store (batch updates never write to it).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="workspaceOpener">Optional workspace opener (null ⇒ the production bootstrapper).</param>
    public RoslynCSharpIndexer(
        ICodeIndexStore store,
        ILogger<RoslynCSharpIndexer> logger,
        Func<CodeWorkspaceDescriptor, CancellationToken, Task<Workspace>>? workspaceOpener)
    {
        _store = store;
        _logger = logger;
        _workspaceOpener = workspaceOpener
            ?? ((descriptor, cancellationToken) =>
                new RoslynWorkspaceBootstrapper(_logger).OpenWorkspaceAsync(descriptor, cancellationToken));
    }

    /// <inheritdoc />
    public string Language => "C#";

    /// <inheritdoc />
    public IReadOnlyCollection<string> SupportedExtensions => CSharpFileExtensions;

    /// <summary>
    /// The extension this indexer owns for per-file routing: C# files are normally resolved through the
    /// Roslyn workspace rather than by extension, so this set exists precisely so that the aggregate can
    /// hand a single changed file to its owner instead of guessing.
    /// </summary>
    private static readonly HashSet<string> CSharpFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs",
    };

    /// <inheritdoc />
    public async Task<CodeIndexResult> IndexWorkspaceAsync(
        CodeWorkspaceDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        if (string.IsNullOrWhiteSpace(descriptor.WorkspaceId) || string.IsNullOrWhiteSpace(descriptor.ProjectId))
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                "WorkspaceId and ProjectId are required.");
        }

        if (string.IsNullOrWhiteSpace(descriptor.ProjectPath) || !Directory.Exists(descriptor.ProjectPath))
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                $"Project path does not exist: {descriptor.ProjectPath}",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId);
        }

        var hasWork = descriptor.SolutionPath is { Length: > 0 }
            || (descriptor.ProjectFilePaths is { Count: > 0 }
                && descriptor.ProjectFilePaths.Any(p =>
                    string.Equals(Path.GetExtension(p), ".csproj", StringComparison.OrdinalIgnoreCase)));

        if (!hasWork)
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                "No .sln, .slnx, or .csproj found in the project.",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId);
        }

        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            using var lease = await EnterWorkspaceAsync(cancellationToken).ConfigureAwait(false);
            var bootstrapper = new RoslynWorkspaceBootstrapper(_logger);
            using var roslynWorkspace = await bootstrapper.OpenWorkspaceAsync(descriptor, cancellationToken)
                .ConfigureAwait(false);

            return await IndexWorkspaceCoreAsync(
                roslynWorkspace.CurrentSolution,
                descriptor.WorkspaceId,
                descriptor.ProjectId,
                startedAt,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed, "Indexing was cancelled.",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId, StartedAtUtc: startedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Indexing failed for {ProjectId}", descriptor.ProjectId);
            return new CodeIndexResult(false, CodeIndexStatus.Failed, $"Indexing failed: {ex.Message}",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId, StartedAtUtc: startedAt);
        }
    }

    /// <summary>
    /// Indexes a pre-built compilation. Exposed for test contexts that bypass
    /// MSBuild workspace loading.
    /// </summary>
    internal async Task<CodeIndexResult> IndexCompilationAsync(
        Compilation compilation,
        string workspaceId,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            using var workspace = new AdhocWorkspace();
            var projectInfo = ProjectInfo.Create(
                ProjectId.CreateNewId(), VersionStamp.Default, projectId, projectId, LanguageNames.CSharp)
                .WithMetadataReferences(compilation.References)
                .WithCompilationOptions(compilation.Options);

            var roslynSolution = workspace.CurrentSolution.AddProject(projectInfo);

            var roslynProjectId = roslynSolution.ProjectIds.Single();

            foreach (var tree in compilation.SyntaxTrees)
            {
                var docInfo = DocumentInfo.Create(
                    DocumentId.CreateNewId(roslynProjectId),
                    Path.GetFileName(tree.FilePath),
                    loader: TextLoader.From(TextAndVersion.Create(tree.GetRoot().GetText(), VersionStamp.Default)),
                    filePath: tree.FilePath);
                roslynSolution = roslynSolution.AddDocument(docInfo);
            }

            return await IndexWorkspaceCoreAsync(
                roslynSolution, workspaceId, projectId, startedAt, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed, "Indexing was cancelled.",
                WorkspaceId: workspaceId, ProjectId: projectId, StartedAtUtc: startedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Indexing failed for {ProjectId}", projectId);
            return new CodeIndexResult(false, CodeIndexStatus.Failed, $"Indexing failed: {ex.Message}",
                WorkspaceId: workspaceId, ProjectId: projectId, StartedAtUtc: startedAt);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Per-file increment (U3-B3): only the rows of <paramref name="filePath"/> are replaced instead of
    /// re-reading every file of the scope. A file that was deleted, that is not a C# file of the loaded
    /// workspace, or that lives under a noise directory is reported as <see cref="CodeIndexStatus.Failed"/>:
    /// the caller escalates to a scope-level run rather than trusting a half-done per-file update.
    /// </remarks>
    public async Task<CodeIndexResult> IndexFileAsync(
        CodeWorkspaceDescriptor descriptor,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        if (string.IsNullOrWhiteSpace(descriptor.WorkspaceId) || string.IsNullOrWhiteSpace(descriptor.ProjectId))
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                "WorkspaceId and ProjectId are required.");
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                $"File does not exist: {filePath}",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId);
        }

        if (IsNoiseFile(filePath, descriptor.ProjectPath))
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                $"File is excluded from indexing: {filePath}",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId);
        }

        if (string.IsNullOrWhiteSpace(descriptor.ProjectPath) || !Directory.Exists(descriptor.ProjectPath))
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                $"Project path does not exist: {descriptor.ProjectPath}",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId);
        }

        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            using var lease = await EnterWorkspaceAsync(cancellationToken).ConfigureAwait(false);
            var bootstrapper = new RoslynWorkspaceBootstrapper(_logger);
            using var roslynWorkspace = await bootstrapper.OpenWorkspaceAsync(descriptor, cancellationToken)
                .ConfigureAwait(false);

            var (compilation, syntaxTree) = await FindCompilationForFileAsync(
                roslynWorkspace.CurrentSolution, filePath, cancellationToken).ConfigureAwait(false);

            if (compilation is null || syntaxTree is null)
            {
                return new CodeIndexResult(false, CodeIndexStatus.Failed,
                    $"File is not part of the loaded C# workspace: {filePath}",
                    WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId,
                    StartedAtUtc: startedAt);
            }

            // The previous rows of this file go away as part of the per-file write, exactly like the
            // per-file step of a full run (deleted symbols must never persist).
            await _store.ClearSymbolsForFileAsync(
                descriptor.WorkspaceId, descriptor.ProjectId, filePath, cancellationToken).ConfigureAwait(false);

            var extracted = await ExtractFileAsync(
                compilation, syntaxTree, descriptor.WorkspaceId, descriptor.ProjectId, cancellationToken)
                .ConfigureAwait(false);

            if (extracted.Symbols.Count == 0)
            {
                // A file without declarations has no file record in a full run either, so the record is
                // dropped instead of being left behind as a stale entry.
                await _store.RemoveFilesAsync(
                    descriptor.WorkspaceId, descriptor.ProjectId, [filePath], cancellationToken).ConfigureAwait(false);

                return new CodeIndexResult(true, CodeIndexStatus.Completed,
                    $"File indexed without symbols: {filePath}",
                    WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId,
                    StartedAtUtc: startedAt, CompletedAtUtc: DateTimeOffset.UtcNow);
            }

            await _store.UpsertFilesAsync(
                descriptor.WorkspaceId, descriptor.ProjectId,
                [new CodeFileRecord(descriptor.WorkspaceId, descriptor.ProjectId, filePath, "C#", DateTimeOffset.UtcNow)],
                cancellationToken).ConfigureAwait(false);
            await _store.UpsertSymbolsAsync(
                descriptor.WorkspaceId, descriptor.ProjectId, extracted.Symbols, cancellationToken).ConfigureAwait(false);
            await _store.UpsertRelationsAsync(
                descriptor.WorkspaceId, descriptor.ProjectId, extracted.Relations, cancellationToken).ConfigureAwait(false);
            await _store.UpsertReferencesAsync(
                descriptor.WorkspaceId, descriptor.ProjectId, extracted.References, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Indexed file {FilePath}: {SymbolCount} symbols, {RelationCount} relations, {ReferenceCount} references",
                filePath, extracted.Symbols.Count, extracted.Relations.Count, extracted.References.Count);

            return new CodeIndexResult(true, CodeIndexStatus.Completed,
                $"File indexed: {filePath}",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId,
                StartedAtUtc: startedAt, CompletedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException)
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed, "Indexing was cancelled.",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId, StartedAtUtc: startedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Indexing file {FilePath} failed", filePath);
            return new CodeIndexResult(false, CodeIndexStatus.Failed, $"Indexing failed: {ex.Message}",
                WorkspaceId: descriptor.WorkspaceId, ProjectId: descriptor.ProjectId, StartedAtUtc: startedAt);
        }
    }

    /// <summary>Records extracted from a single syntax tree.</summary>
    private sealed record FileExtraction(
        List<CodeSymbolRecord> Symbols,
        List<CodeRelationRecord> Relations,
        List<CodeReferenceRecord> References);

    /// <summary>
    /// **批量更新**（D4，2026-10-02）：一个批次只打开一次工程/编译快照，逐文件提取并返回结果，
    /// <b>不写任何索引</b> —— 由调用方把 payload 与源指纹在同一个事务里提交。
    /// <para>
    /// 结果语义：非 <c>.cs</c>、噪声路径、不在已加载工作区里的文件都是
    /// <see cref="CodeIndexConsumerStatus.NotApplicable"/>（能力路由，不是失败）；
    /// 工程根缺失、工作区打不开、单文件提取抛错都是 <see cref="CodeIndexConsumerStatus.Retryable"/>
    /// （带路径级原因，按退避重试，而不是升级成整仓重建）。
    /// </para>
    /// <para>
    /// 语义差异（哪些符号消失/签名变了）**不在这里计算**：那需要「上一次已提交的符号」，
    /// 由调用方用自己的持久状态与 <c>CodeFileSemanticDiff</c> 得出，语言侧不读旧索引。
    /// </para>
    /// </summary>
    /// <inheritdoc />
    public async Task<CodeIndexFileBatchResult> UpdateFilesAsync(
        CodeWorkspaceDescriptor workspace,
        IReadOnlyCollection<string> filePaths,
        CodeIndexBatchContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(context);

        var paths = (filePaths ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (paths.Length == 0)
            return new CodeIndexFileBatchResult([], context.ConfigurationFingerprint, SessionKey: null);

        var outcomes = new List<CodeFileIndexOutcome>(paths.Length);
        var csharpPaths = new List<string>();

        foreach (var path in paths)
        {
            if (!CSharpFileExtensions.Contains(Path.GetExtension(path)))
            {
                outcomes.Add(new CodeFileIndexOutcome(
                    path, CodeIndexConsumerStatus.NotApplicable, Reason: "not a C# file"));
                continue;
            }

            if (IsNoiseFile(path, workspace.ProjectPath))
            {
                outcomes.Add(new CodeFileIndexOutcome(
                    path, CodeIndexConsumerStatus.NotApplicable, Reason: "excluded from indexing"));
                continue;
            }

            csharpPaths.Add(path);
        }

        if (csharpPaths.Count == 0)
            return new CodeIndexFileBatchResult(Order(outcomes), context.ConfigurationFingerprint, SessionKey: null);

        if (string.IsNullOrWhiteSpace(workspace.ProjectPath) || !Directory.Exists(workspace.ProjectPath))
        {
            var reason = $"Project path does not exist: {workspace.ProjectPath}";
            foreach (var path in csharpPaths)
                outcomes.Add(new CodeFileIndexOutcome(path, CodeIndexConsumerStatus.Retryable, Reason: reason));

            return new CodeIndexFileBatchResult(Order(outcomes), context.ConfigurationFingerprint, SessionKey: null);
        }

        var sessionKey = $"roslyn:{workspace.ProjectPath}:{context.ConfigurationFingerprint}";

        try
        {
            // ⚠️ 整个批次只打开一次工作区：这是本接缝存在的理由（逐文件打开工程就是被诊断出来的放大）。
            using var lease = await EnterWorkspaceAsync(cancellationToken).ConfigureAwait(false);
            var narrowed = _documentMap?.Narrow(workspace, context.ConfigurationFingerprint, csharpPaths);
            // The maintenance scope includes projects outside the primary solution. On discovery
            // keep the original explicit project set, including tests and linked sources.
            var discovery = workspace.ProjectFilePaths?.Any(ProjectDocumentMap.IsCSharpProject) == true
                ? workspace with { SolutionPath = null }
                : workspace;
            var selected = narrowed ?? discovery;
            if (narrowed is null)
                _documentMap = null;

            _logger.LogInformation("C# batch: {FileCount} files, {ProjectCount} explicit projects, mapped={Mapped}",
                csharpPaths.Count, selected.ProjectFilePaths?.Count, narrowed is not null);
            using var roslynWorkspace = await _workspaceOpener(selected, cancellationToken).ConfigureAwait(false);
            var solution = roslynWorkspace.CurrentSolution;
            if (narrowed is null)
                _documentMap = ProjectDocumentMap.Capture(workspace, context.ConfigurationFingerprint, solution, cancellationToken);
            else if (!_documentMap!.StillOwns(solution, csharpPaths))
            {
                // Never commit NotApplicable on an incomplete reopen. Rediscover on retry.
                _documentMap = null;
                throw new InvalidOperationException("C# project membership changed while reopening the batch.");
            }

            foreach (var path in csharpPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    outcomes.Add(await BuildBatchOutcomeAsync(
                            solution, workspace.WorkspaceId, workspace.ProjectId, path, Language, cancellationToken)
                        .ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Extracting {FilePath} in a batch failed", path);
                    outcomes.Add(new CodeFileIndexOutcome(
                        path,
                        CodeIndexConsumerStatus.Retryable,
                        Reason: $"C# extraction failed: {ex.Message}"));
                }
            }

            return new CodeIndexFileBatchResult(Order(outcomes), context.ConfigurationFingerprint, sessionKey);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opening the C# workspace for a batch failed");

            foreach (var path in csharpPaths)
            {
                outcomes.Add(new CodeFileIndexOutcome(
                    path,
                    CodeIndexConsumerStatus.Retryable,
                    Reason: $"C# workspace could not be opened: {ex.Message}"));
            }

            return new CodeIndexFileBatchResult(Order(outcomes), context.ConfigurationFingerprint, SessionKey: null);
        }
    }

    private static IReadOnlyList<CodeFileIndexOutcome> Order(List<CodeFileIndexOutcome> outcomes) =>
        outcomes.OrderBy(outcome => outcome.FilePath, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Extracts one file from an already-open solution and returns it as a payload (writes nothing).</summary>
    private static async Task<CodeFileIndexOutcome> BuildBatchOutcomeAsync(
        Solution solution,
        string workspaceId,
        string projectId,
        string filePath,
        string language,
        CancellationToken cancellationToken)
    {
        var (compilation, syntaxTree) = await FindCompilationForFileAsync(solution, filePath, cancellationToken)
            .ConfigureAwait(false);

        if (compilation is null || syntaxTree is null)
        {
            return new CodeFileIndexOutcome(
                filePath,
                CodeIndexConsumerStatus.NotApplicable,
                Reason: $"File is not part of the loaded C# workspace: {filePath}");
        }

        var extracted = await ExtractFileAsync(compilation, syntaxTree, workspaceId, projectId, cancellationToken)
            .ConfigureAwait(false);

        return new CodeFileIndexOutcome(
            filePath,
            CodeIndexConsumerStatus.Applied,
            new CodeFileIndexPayload(filePath, extracted.Symbols, extracted.References, extracted.Relations, language));
    }

    /// <summary>Extracts the records of one syntax tree. Reads no cross-file state and writes nothing.</summary>
    private static async Task<FileExtraction> ExtractFileAsync(
        Compilation compilation,
        SyntaxTree syntaxTree,
        string workspaceId,
        string projectId,
        CancellationToken cancellationToken)
    {
        var filePath = syntaxTree.FilePath;
        var semanticModel = compilation.GetSemanticModel(syntaxTree);
        var root = await syntaxTree.GetRootAsync(cancellationToken).ConfigureAwait(false);

        var symbols = new List<CodeSymbolRecord>();
        var relations = new List<CodeRelationRecord>();
        var references = new List<CodeReferenceRecord>();

        ExtractSymbols(root, semanticModel, workspaceId, projectId, filePath,
            symbols, relations, cancellationToken);
        ExtractReferences(root, semanticModel, workspaceId, projectId, filePath,
            relations, references, cancellationToken);

        return new FileExtraction(symbols, relations, references);
    }

    /// <summary>Finds the compilation and syntax tree that own <paramref name="filePath"/>.</summary>
    private static async Task<(Compilation? Compilation, SyntaxTree? SyntaxTree)> FindCompilationForFileAsync(
        Solution solution,
        string filePath,
        CancellationToken cancellationToken)
    {
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;

            var document = project.Documents.FirstOrDefault(
                candidate => candidate.FilePath is { Length: > 0 } candidatePath && IsSamePath(candidatePath, filePath));

            if (document is null)
                continue;

            var syntaxTree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);

            if (syntaxTree is not null && compilation is not null)
                return (compilation, syntaxTree);
        }

        return (null, null);
    }

    private static bool IsSamePath(string candidate, string filePath)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(candidate), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private async Task<CodeIndexResult> IndexWorkspaceCoreAsync(
        Solution solution,
        string workspaceId,
        string projectId,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        var projectIds = solution.ProjectIds;
        if (projectIds.Count == 0)
        {
            return new CodeIndexResult(false, CodeIndexStatus.Failed,
                "No C# projects loaded from the workspace.",
                WorkspaceId: workspaceId, ProjectId: projectId, StartedAtUtc: startedAt);
        }

        var allSymbols = new List<CodeSymbolRecord>();
        var allRelations = new List<CodeRelationRecord>();
        var allReferences = new List<CodeReferenceRecord>();
        var allFiles = new List<CodeFileRecord>();
        var now = DateTimeOffset.UtcNow;

        foreach (var pid in projectIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var project = solution.GetProject(pid);
            if (project is null || project.Language != LanguageNames.CSharp)
                continue;

            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
                continue;

            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var filePath = syntaxTree.FilePath;
                // 根取该项目自己的目录（csproj 所在目录）；跨项目/链接文件由 IsNoisePathBelow 降级处理。
                if (string.IsNullOrWhiteSpace(filePath) ||
                    IsNoiseFile(filePath, Path.GetDirectoryName(project.FilePath)))
                    continue;

                // Clear stale symbols for this file before re-indexing.
                // Ensures deleted symbols don't persist across re-index runs.
                await _store.ClearSymbolsForFileAsync(workspaceId, projectId, filePath, cancellationToken)
                    .ConfigureAwait(false);

                var extracted = await ExtractFileAsync(
                        compilation, syntaxTree, workspaceId, projectId, cancellationToken)
                    .ConfigureAwait(false);

                if (extracted.Symbols.Count > 0)
                {
                    allSymbols.AddRange(extracted.Symbols);
                    allRelations.AddRange(extracted.Relations);
                    allReferences.AddRange(extracted.References);
                    allFiles.Add(new CodeFileRecord(workspaceId, projectId, filePath,
                        "C#", now));
                }
            }
        }

        await _store.UpsertFilesAsync(workspaceId, projectId, allFiles, cancellationToken)
            .ConfigureAwait(false);
        await _store.UpsertSymbolsAsync(workspaceId, projectId, allSymbols, cancellationToken)
            .ConfigureAwait(false);
        await _store.UpsertRelationsAsync(workspaceId, projectId, allRelations, cancellationToken)
            .ConfigureAwait(false);
        await _store.UpsertReferencesAsync(workspaceId, projectId, allReferences, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Indexed {ProjectId}: {SymbolCount} symbols, {RelationCount} relations, {ReferenceCount} references in {FileCount} files",
            projectId, allSymbols.Count, allRelations.Count, allReferences.Count, allFiles.Count);

        return new CodeIndexResult(true, CodeIndexStatus.Completed,
            "Indexing complete.",
            WorkspaceId: workspaceId, ProjectId: projectId,
            StartedAtUtc: startedAt, CompletedAtUtc: DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public async Task<CodeIndexResult> RemoveWorkspaceIndexAsync(
        string workspaceId,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        await _store.RemoveProjectAsync(workspaceId, projectId, removeIndexedArtifacts: true, cancellationToken)
            .ConfigureAwait(false);

        return new CodeIndexResult(true, CodeIndexStatus.Completed, "Project index removed.",
            WorkspaceId: workspaceId, ProjectId: projectId);
    }

    private static void ExtractSymbols(
        SyntaxNode root,
        SemanticModel semanticModel,
        string workspaceId,
        string projectId,
        string filePath,
        List<CodeSymbolRecord> symbols,
        List<CodeRelationRecord> relations,
        CancellationToken cancellationToken)
    {
        foreach (var node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProcessNode(node, semanticModel, workspaceId, projectId, filePath, symbols, relations);
        }
    }

    private static void ProcessNode(
        SyntaxNode node,
        SemanticModel semanticModel,
        string workspaceId,
        string projectId,
        string filePath,
        List<CodeSymbolRecord> symbols,
        List<CodeRelationRecord> relations)
    {
        switch (node)
        {
            case NamespaceDeclarationSyntax ns:
            {
                var symbol = semanticModel.GetDeclaredSymbol(ns);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case FileScopedNamespaceDeclarationSyntax ns:
            {
                var symbol = semanticModel.GetDeclaredSymbol(ns);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case TypeDeclarationSyntax type:
            {
                var symbol = semanticModel.GetDeclaredSymbol(type);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case EnumDeclarationSyntax _:
            case DelegateDeclarationSyntax _:
            {
                var symbol = semanticModel.GetDeclaredSymbol(node);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case MethodDeclarationSyntax method:
            {
                var symbol = semanticModel.GetDeclaredSymbol(method);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case ConstructorDeclarationSyntax ctor:
            {
                var symbol = semanticModel.GetDeclaredSymbol(ctor);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case PropertyDeclarationSyntax prop:
            {
                var symbol = semanticModel.GetDeclaredSymbol(prop);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case FieldDeclarationSyntax field:
            {
                foreach (var variable in field.Declaration.Variables)
                {
                    var symbol = semanticModel.GetDeclaredSymbol(variable);
                    if (symbol is not null)
                        AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                }
                break;
            }
            case EventDeclarationSyntax evt:
            case EventFieldDeclarationSyntax evtField:
            {
                var symbol = semanticModel.GetDeclaredSymbol(node);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
            case ParameterSyntax param:
            {
                var symbol = semanticModel.GetDeclaredSymbol(param);
                if (symbol is not null)
                    AddDeclaration(workspaceId, projectId, filePath, symbol, symbols, relations);
                break;
            }
        }
    }

    private static void AddDeclaration(
        string workspaceId,
        string projectId,
        string filePath,
        ISymbol symbol,
        List<CodeSymbolRecord> symbols,
        List<CodeRelationRecord> relations)
    {
        var symbolId = RoslynSymbolId.GetId(symbol);
        var kind = ToSymbolKind(symbol);

        // partial 类型有多个声明：跨度必须取**所有声明的并集**。
        // 只取 FirstOrDefault 会让索引里只剩第一个声明，打开它就只看到一半（R1-02 门禁）。
        //
        // 另：ISymbol.Locations 指向**名称标识符**（单行），不是声明跨度 ⇒ 会恒等于 StartLine；
        // 所以优先用语法声明跨度，无声明语法时才回退到标识符位置。
        var declarationSpans = symbol.DeclaringSyntaxReferences
            .Select(reference => reference.GetSyntax().GetLocation().GetLineSpan())
            .Where(span => span.IsValid)
            .ToArray();

        int startLine;
        int endLine;
        if (declarationSpans.Length > 0)
        {
            startLine = declarationSpans.Min(item => item.StartLinePosition.Line) + 1;
            endLine = declarationSpans.Max(item => item.EndLinePosition.Line) + 1;
        }
        else
        {
            // 无声明语法（元数据符号等）时才回退到标识符位置。
            var fallbackSpan = symbol.Locations.FirstOrDefault(location => location.IsInSource)?.GetLineSpan();
            startLine = fallbackSpan is { IsValid: true } valid ? valid.StartLinePosition.Line + 1 : 0;
            endLine = fallbackSpan is { IsValid: true } validEnd ? validEnd.EndLinePosition.Line + 1 : startLine;
        }
        var containerId = GetContainerSymbolId(symbol);
        var signature = GetSignature(symbol);

        symbols.Add(new CodeSymbolRecord(
            workspaceId,
            projectId,
            filePath,
            symbolId,
            symbol.Name,
            kind,
            startLine,
            startLine > 0 ? endLine : startLine,
            signature,
            containerId));

        if (containerId is not null)
        {
            relations.Add(new CodeRelationRecord(
                workspaceId,
                projectId,
                containerId,
                symbolId,
                CodeRelationKind.Contains,
                startLine,
                filePath));
        }

        AddInheritanceRelations(workspaceId, projectId, filePath, symbol, symbolId, startLine, relations);
    }

    /// <summary>
    /// 继承类关系边（R1-04）：base ⇒ <c>Inherits</c>、interface ⇒ <c>Implements</c>
    /// （接口继承接口仍算 <c>Inherits</c>）、override 方法 ⇒ <c>Overrides</c>。
    /// 端点方向固定为「派生 → 基」，与其它关系边一致。
    /// <para>
    /// 只对<b>源内定义</b>的基类型建边：外部类型（如 <c>System.IDisposable</c>）在索引里没有对应符号，
    /// 建边只会产生悬挂引用，让「谁实现了 X」的回答掺入无法打开的端点。
    /// </para>
    /// </summary>
    private static void AddInheritanceRelations(
        string workspaceId,
        string projectId,
        string filePath,
        ISymbol symbol,
        string symbolId,
        int line,
        List<CodeRelationRecord> relations)
    {
        switch (symbol)
        {
            case INamedTypeSymbol type:
            {
                if (type.BaseType is { } baseType
                    && baseType.SpecialType != SpecialType.System_Object
                    && IsDefinedInSource(baseType))
                {
                    relations.Add(Relation(RoslynSymbolId.GetId(baseType), CodeRelationKind.Inherits));
                }

                foreach (var iface in type.Interfaces)
                {
                    if (!IsDefinedInSource(iface)) continue;
                    var kind = type.TypeKind == TypeKind.Interface
                        ? CodeRelationKind.Inherits
                        : CodeRelationKind.Implements;
                    relations.Add(Relation(RoslynSymbolId.GetId(iface), kind));
                }

                break;
            }
            case IMethodSymbol method when method.IsOverride:
            {
                if (method.OverriddenMethod is { } overridden && IsDefinedInSource(overridden))
                    relations.Add(Relation(RoslynSymbolId.GetId(overridden), CodeRelationKind.Overrides));
                break;
            }
        }

        CodeRelationRecord Relation(string targetId, CodeRelationKind kind) =>
            new(workspaceId, projectId, symbolId, targetId, kind, line, filePath);
    }

    private static bool IsDefinedInSource(ISymbol symbol) =>
        symbol.Locations.Any(location => location.IsInSource);

    private static void ExtractReferences(
        SyntaxNode root,
        SemanticModel semanticModel,
        string workspaceId,
        string projectId,
        string filePath,
        List<CodeRelationRecord> relations,
        List<CodeReferenceRecord> references,
        CancellationToken cancellationToken)
    {
        foreach (var node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                {
                    var targetSymbol = semanticModel.GetSymbolInfo(invocation).Symbol;
                    if (targetSymbol is not null)
                        AddCallOrReference(workspaceId, projectId, filePath, semanticModel, invocation,
                            targetSymbol, relations, references, isCall: true);
                    break;
                }
                case ObjectCreationExpressionSyntax creation:
                {
                    if (semanticModel.GetSymbolInfo(creation).Symbol is ISymbol target)
                        AddCallOrReference(workspaceId, projectId, filePath, semanticModel, creation,
                            target, relations, references, isCall: true);
                    break;
                }
                case MemberAccessExpressionSyntax member:
                {
                    var targetSymbol = semanticModel.GetSymbolInfo(member).Symbol;
                    if (targetSymbol is not null
                        && !IsNamespace(targetSymbol)
                        && !IsStaticTypeAccess(member, targetSymbol, semanticModel))
                    {
                        AddCallOrReference(workspaceId, projectId, filePath, semanticModel, member,
                            targetSymbol, relations, references, isCall: false);
                    }
                    break;
                }
                case IdentifierNameSyntax identifier:
                {
                    var parent = identifier.Parent;
                    if (parent is InvocationExpressionSyntax or MemberAccessExpressionSyntax
                        or ObjectCreationExpressionSyntax)
                        break;

                    var targetSymbol = semanticModel.GetSymbolInfo(identifier).Symbol;
                    if (targetSymbol is not null
                        && !IsNamespace(targetSymbol)
                        && targetSymbol is not ILocalSymbol
                        && targetSymbol is not IParameterSymbol)
                    {
                        AddCallOrReference(workspaceId, projectId, filePath, semanticModel, identifier,
                            targetSymbol, relations, references, isCall: false);
                    }
                    break;
                }
            }
        }
    }

    private static void AddCallOrReference(
        string workspaceId,
        string projectId,
        string filePath,
        SemanticModel semanticModel,
        SyntaxNode node,
        ISymbol targetSymbol,
        List<CodeRelationRecord> relations,
        List<CodeReferenceRecord> references,
        bool isCall)
    {
        var targetId = RoslynSymbolId.GetId(targetSymbol);
        var sourceLine = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var sourceText = node.ToString().Trim();
        if (sourceText.Length > 200)
            sourceText = sourceText[..200];

        var enclosingSymbol = FindEnclosingSymbol(semanticModel, node);
        if (enclosingSymbol is not null)
        {
            var sourceId = RoslynSymbolId.GetId(enclosingSymbol);

            references.Add(new CodeReferenceRecord(
                workspaceId,
                projectId,
                sourceId,
                targetId,
                filePath,
                sourceLine,
                sourceText,
                DateTimeOffset.UtcNow));

            // 只有真正的调用位置才产生 calls 边。
            // `Action a = Target;` 是方法组转换：符号被引用，但没有发生调用，
            // 只能留在 references 里（R1-04 门禁）。
            if (isCall && targetSymbol is IMethodSymbol)
            {
                relations.Add(new CodeRelationRecord(
                    workspaceId,
                    projectId,
                    sourceId,
                    targetId,
                    CodeRelationKind.Calls,
                    sourceLine,
                    filePath));
            }
        }
    }

    private static ISymbol? FindEnclosingSymbol(SemanticModel semanticModel, SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            ISymbol? symbol = current switch
            {
                MethodDeclarationSyntax m => semanticModel.GetDeclaredSymbol(m),
                ConstructorDeclarationSyntax c => semanticModel.GetDeclaredSymbol(c),
                PropertyDeclarationSyntax p => semanticModel.GetDeclaredSymbol(p),
                _ => null,
            };

            if (symbol is not null)
                return symbol;
        }

        return null;
    }

    private static string? GetContainerSymbolId(ISymbol symbol)
    {
        var container = symbol.ContainingSymbol;
        if (container is null || container is INamespaceSymbol { IsGlobalNamespace: true })
            return null;

        return RoslynSymbolId.GetId(container);
    }

    private static string? GetSignature(ISymbol symbol) =>
        symbol switch
        {
            IMethodSymbol m => m.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            IPropertySymbol p => p.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            IEventSymbol e => e.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            IFieldSymbol f => f.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            INamedTypeSymbol t => t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            _ => null,
        };

    private static CodeSymbolKind ToSymbolKind(ISymbol symbol) =>
        symbol switch
        {
            INamespaceSymbol => CodeSymbolKind.Namespace,
            INamedTypeSymbol t => t.TypeKind switch
            {
                TypeKind.Class => CodeSymbolKind.Class,
                TypeKind.Struct => CodeSymbolKind.Struct,
                TypeKind.Interface => CodeSymbolKind.Interface,
                TypeKind.Enum => CodeSymbolKind.Enum,
                TypeKind.Delegate => CodeSymbolKind.Delegate,
                _ => CodeSymbolKind.Type,
            },
            IMethodSymbol m => m.MethodKind switch
            {
                MethodKind.Constructor or MethodKind.StaticConstructor => CodeSymbolKind.Constructor,
                _ => CodeSymbolKind.Method,
            },
            IPropertySymbol => CodeSymbolKind.Property,
            IFieldSymbol => CodeSymbolKind.Field,
            IEventSymbol => CodeSymbolKind.Event,
            IParameterSymbol => CodeSymbolKind.Parameter,
            _ => CodeSymbolKind.Unknown,
        };

    // ADR-089 U4-4 D4: 原先是一份 5 项、且靠“含分隔符片段 Contains”判定的私有副本
    //（因此 path 首/尾段与大小写边界都与其它消费者不一致）；现统一走单一真源。
    /// <summary>
    /// 噪声判定必须喂「相对扫描根（项目根）」的路径。喂绝对路径会把宿主自身的目录名当噪声：
    /// 例如工作区在 <c>%TEMP%</c> 下时段名 <c>Temp</c> 命中 <c>temp</c>，整个项目会被静默排除。
    /// </summary>
    private static bool IsNoiseFile(string filePath, string? projectRoot)
        => string.IsNullOrWhiteSpace(projectRoot)
            // 拿不到项目根（例如 ad-hoc 编译没有 csproj）：只能按最后一段判定。
            // 绝不能用绝对路径做整串段匹配 —— 宿主自己的目录名（%TEMP% 里的 Temp）会命中。
            ? IndexExcludePatterns.IsNoiseDirectoryName(Path.GetFileName(filePath))
            : IndexExcludePatterns.IsNoisePathBelow(projectRoot, filePath);

    private static bool IsNamespace(ISymbol symbol) =>
        symbol is INamespaceSymbol;

    private static bool IsStaticTypeAccess(MemberAccessExpressionSyntax member, ISymbol targetSymbol, SemanticModel semanticModel)
    {
        if (targetSymbol is INamedTypeSymbol)
        {
            var exprSymbol = semanticModel.GetSymbolInfo(member.Expression).Symbol;
            return exprSymbol is INamedTypeSymbol;
        }

        return false;
    }
}
