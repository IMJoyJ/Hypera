using System.Collections.Concurrent;
using Hypera.Input.Models;
using Hypera.Input.Osk;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// WebAssembly <see cref="ILazyOskCandidateEngine"/> that wraps <see cref="EmbeddedOskCandidateEngine"/>
/// and lazily fetches stripped <c>ime/*.hime</c> dictionaries over HTTP on first OSK use.
/// </summary>
public sealed class BrowserLazyOskCandidateEngine : ILazyOskCandidateEngine, IDisposable
{
    private readonly EmbeddedOskCandidateEngine _inner = new();
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ConcurrentDictionary<OskLanguage, Task<bool>> _loadTasks = new();
    private bool _disposed;

    public BrowserLazyOskCandidateEngine(Uri baseAddress)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        _http = new HttpClient { BaseAddress = baseAddress };
        _ownsHttpClient = true;
    }

    public BrowserLazyOskCandidateEngine(HttpClient httpClient, bool ownsHttpClient = false)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
    }

    public event Action<OskLanguage>? DictionaryLoaded;

    public OskCandidatePage Query(OskLanguage language, string reading, int page = 0, int pageSize = 8)
    {
        if (!_disposed && !_inner.HasDictionary(language))
        {
            _ = EnsureDictionaryLoadedAsync(language);
        }

        return _inner.Query(language, reading, page, pageSize);
    }

    public void RecordSelection(OskLanguage language, string reading, string candidate)
    {
        _inner.RecordSelection(language, reading, candidate);
    }

    public Task<bool> EnsureDictionaryLoadedAsync(OskLanguage language, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return Task.FromResult(false);
        }

        if (_inner.HasDictionary(language))
        {
            return Task.FromResult(true);
        }

        string? fileName = EmbeddedOskCandidateEngine.GetDictionaryFileName(language);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return Task.FromResult(false);
        }

        Task<bool> sharedTask = _loadTasks.GetOrAdd(language, lang => FetchAndLoadCoreAsync(lang, fileName));
        return cancellationToken.CanBeCanceled
            ? sharedTask.WaitAsync(cancellationToken)
            : sharedTask;
    }

    private async Task<bool> FetchAndLoadCoreAsync(OskLanguage language, string fileName)
    {
        bool loaded = false;
        try
        {
            using HttpResponseMessage resp = await _http.GetAsync($"ime/{fileName}");
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
            if (_disposed)
            {
                return false;
            }

            loaded = _inner.LoadDictionaryBytes(language, bytes);
            if (loaded)
            {
                DictionaryLoaded?.Invoke(language);
            }

            return loaded;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!loaded && !_inner.HasDictionary(language))
            {
                _loadTasks.TryRemove(language, out _);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
