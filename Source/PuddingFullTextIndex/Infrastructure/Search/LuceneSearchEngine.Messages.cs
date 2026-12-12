using System.Globalization;
using System.Text;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Core;
using Lucene.Net.Analysis.NGram;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Store;
using PuddingFullTextIndex.Contracts;

namespace PuddingFullTextIndex.Infrastructure.Search;

public sealed partial class LuceneSearchEngine
{
    // Positional, single-codepoint terms preserve Chinese substrings, punctuation
    // and identifiers. User input never goes through Lucene query syntax.
    private sealed class MessageAnalyzer : Analyzer
    {
        protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader)
        {
            var tokenizer = new NGramTokenizer(MatchVersion, reader, 1, 1);
            return new(tokenizer, new LowerCaseFilter(MatchVersion, tokenizer));
        }
    }

    public async Task<IReadOnlyList<long>> SearchMessagesAsync(
        string workspaceId, string query, long from, long until, int limit,
        Func<long, CancellationToken, IAsyncEnumerable<MessageIndexChange>> changes,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var root = Path.Combine(_options.IndexRootDirectory, "workspace-messages-v1");
        var key = Convert.ToHexString(Encoding.UTF8.GetBytes(workspaceId));
        var path = FullTextIndexPaths.ResolveIndexDirectory(root, Path.Combine(root, key));
        var gate = GetScopeGate(path);
        await gate.WaitAsync(ct);
        try
        {
            using var directory = FSDirectory.Open(new DirectoryInfo(path));
            using var analyzer = new MessageAnalyzer();
            long revision = 0;
            if (DirectoryReader.IndexExists(directory))
            {
                using var current = DirectoryReader.Open(directory);
                if (current.IndexCommit.UserData.TryGetValue("revision", out var value))
                    revision = long.Parse(value, CultureInfo.InvariantCulture);
            }

            // The cursor and documents commit together. Cancellation cannot make
            // the next search skip a partially processed batch.
            IndexWriter? writer = null;
            try
            {
                var initial = revision == 0;
                var batchSize = 0;
                await foreach (var row in changes(revision, ct).WithCancellation(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    writer ??= new IndexWriter(directory, new IndexWriterConfig(MatchVersion, analyzer)
                    {
                        OpenMode = initial ? OpenMode.CREATE : OpenMode.CREATE_OR_APPEND
                    });
                    var id = row.Id.ToString(CultureInfo.InvariantCulture);
                    if (!initial) writer.DeleteDocuments(new Term("id", id));
                    if (!string.IsNullOrEmpty(row.Body))
                    {
                        writer.AddDocument(new Document
                        {
                            new StringField("id", id, Field.Store.YES),
                            new Int64Field("time", row.CreatedAt, Field.Store.NO),
                            new NumericDocValuesField("order", row.Id),
                            new TextField("body", row.Body, Field.Store.NO)
                        });
                    }
                    revision = row.Revision;
                    if (++batchSize % 2048 == 0) CommitBatch(writer, revision);
                }
                if (writer != null && batchSize % 2048 != 0) CommitBatch(writer, revision);
            }
            catch
            {
                writer?.Rollback();
                throw;
            }
            finally
            {
                writer?.Dispose();
            }

            ct.ThrowIfCancellationRequested();
            if (revision == 0) return [];
            using var reader = DirectoryReader.Open(directory);
            var searcher = new IndexSearcher(reader);
            var filter = new BooleanQuery
            {
                { NumericRangeQuery.NewInt64Range("time", from, until, true, false), Occur.MUST }
            };
            var builder = new Lucene.Net.Util.QueryBuilder(analyzer);
            foreach (var part in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct())
                filter.Add(builder.CreatePhraseQuery("body", part), Occur.MUST);
            var sort = new Sort(new SortField("time", SortFieldType.INT64, true),
                new SortField("order", SortFieldType.INT64, true));
            var hits = searcher.Search(filter, limit, sort);
            ct.ThrowIfCancellationRequested();
            return hits.ScoreDocs.Select(hit =>
                long.Parse(searcher.Doc(hit.Doc).Get("id"), CultureInfo.InvariantCulture)).ToArray();
        }
        finally { gate.Release(); }
    }

    private static void CommitBatch(IndexWriter writer, long revision)
    {
        writer.SetCommitData(new Dictionary<string, string> { ["revision"] = revision.ToString(CultureInfo.InvariantCulture) });
        writer.Commit();
    }
}
