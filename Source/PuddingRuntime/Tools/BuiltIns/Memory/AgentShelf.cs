using PuddingCode.Abstractions;
using PuddingMemoryEngine.Data;

namespace PuddingRuntime.Services.Tools;

/// <summary>Short-lived capability for a single tool invocation. Never trust IDs in tool arguments.</summary>
internal sealed class AgentShelf(IMemoryLibrary library, string workspace, string agent)
{
    private readonly Dictionary<string, bool> _books = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _chapters = new(StringComparer.Ordinal);

    public string Agent => agent;
    public bool Visible(ChapterRecord chapter) => chapter.AgentInstanceId == null || chapter.AgentInstanceId == agent;
    public async Task<bool> LibraryAsync(string id, CancellationToken ct)
    {
        var item = await library.GetLibraryAsync(id, ct);
        return item != null && item.WorkspaceId == workspace && (item.AgentId == agent || item.AgentId == null);
    }

    public async Task<bool> BookAsync(string id, CancellationToken ct)
    {
        if (_books.TryGetValue(id, out var allowed)) return allowed;
        var book = await library.GetBookReadOnlyAsync(id, ct);
        return _books[id] = book != null && book.Status == "active" && await LibraryAsync(book.LibraryId, ct);
    }

    public async Task<bool> ChapterAsync(string id, CancellationToken ct)
    {
        if (_chapters.TryGetValue(id, out var allowed)) return allowed;
        var page = await library.GetChapterAsync(id, ct);
        return _chapters[id] = page != null && Visible(page) && page.Status == "active" && await BookAsync(page.BookId, ct);
    }

    public async Task<bool> WholeBookAsync(string id, CancellationToken ct) =>
        await BookAsync(id, ct) && (await library.ListChapterHistoryAsync(id, ct)).All(Visible);

    public async Task<IReadOnlyList<BookRecord>> BooksAsync(int limit, CancellationToken ct)
    {
        var items = new List<BookRecord>();
        foreach (var lib in (await library.ListLibrariesAsync(workspace, ct))
                     .Where(l => l.AgentId == agent || l.AgentId == null).OrderByDescending(l => l.AgentId == agent))
        {
            foreach (var book in await library.ListBooksAsync(lib.LibraryId, limit, ct))
            {
                if (book.Status != "active") continue;
                _books[book.BookId] = true;
                items.Add(book);
                if (items.Count == limit) return items;
            }
        }
        return items;
    }

    public async Task<IReadOnlyList<ChapterRecord>> ChaptersAsync(string bookId, bool history, CancellationToken ct)
    {
        if (!await BookAsync(bookId, ct)) return [];
        var pages = history ? await library.ListChapterHistoryAsync(bookId, ct) : await library.ListChaptersAsync(bookId, ct);
        return pages.Where(Visible).ToArray();
    }

    public async Task<string> OwnerAsync(CancellationToken ct)
    {
        var own = (await library.ListLibrariesAsync(workspace, ct)).FirstOrDefault(l => l.AgentId == agent);
        if (own != null) return own.LibraryId;
        if (library is not MemoryLibrary db) throw new InvalidOperationException("当前智能体没有可写的记忆库。");
        return (await db.AgentLibraryAsync(workspace, agent, ct)).LibraryId;
    }
}
