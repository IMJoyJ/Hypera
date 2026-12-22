using Hypera.Input.Models;

namespace Hypera.Input.Osk;

/// <summary>
/// Paginated IME candidate lookup result returned by <see cref="IOskCandidateEngine"/>.
/// </summary>
public sealed record OskCandidatePage(
    string Reading,
    OskLanguage Language,
    int Page,
    int PageSize,
    int TotalCount,
    IReadOnlyList<string> Candidates)
{
    public int PageCount => PageSize > 0 && TotalCount > 0
        ? (TotalCount + PageSize - 1) / PageSize
        : 0;

    public bool HasPreviousPage => Page > 0 && PageCount > 0;

    public bool HasNextPage => Page + 1 < PageCount;

    public static OskCandidatePage Empty(OskLanguage language, string reading = "", int pageSize = 8) =>
        new(reading ?? string.Empty, language, Page: 0, PageSize: Math.Max(1, pageSize), TotalCount: 0, Candidates: []);
}

/// <summary>
/// Read-mostly IME candidate query and in-memory MRU selection contract shared by
/// Desktop, Libretro, and Web/MAUI server endpoints.
/// </summary>
public interface IOskCandidateEngine
{
    OskCandidatePage Query(OskLanguage language, string reading, int page = 0, int pageSize = 8);

    void RecordSelection(OskLanguage language, string reading, string candidate);
}

/// <summary>
/// Optional extension implemented by browser/WebAssembly hosts whose <c>.hime</c> IME dictionaries are
/// stripped from the initial WASM bundle and fetched asynchronously on first OSK use.
/// </summary>
public interface ILazyOskCandidateEngine : IOskCandidateEngine
{
    event Action<OskLanguage>? DictionaryLoaded;

    Task<bool> EnsureDictionaryLoadedAsync(OskLanguage language, CancellationToken cancellationToken = default);
}
