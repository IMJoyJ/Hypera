using System.Reflection;
using System.Text;
using Hypera.Input.Models;

namespace Hypera.Input.Osk;

/// <summary>
/// Thread-safe, lazy-loaded IME candidate engine backed by embedded <c>.hime</c> Zstd dictionaries
/// (<c>zh_pinyin.hime</c>, <c>ja_kana.hime</c>) with optional external override directory precedence
/// and an in-memory MRU selection booster.
/// Gracefully returns empty results if a dictionary file is absent or corrupted.
/// </summary>
public sealed class EmbeddedOskCandidateEngine : IOskCandidateEngine
{
    public const string ZhPinyinResourceName = "Hypera.Input.Resources.ime.zh_pinyin.hime";
    public const string JaKanaResourceName = "Hypera.Input.Resources.ime.ja_kana.hime";
    public const string ZhPinyinFileName = "zh_pinyin.hime";
    public const string JaKanaFileName = "ja_kana.hime";
    public const int DefaultMruCapacity = 256;
    private const int MaxMruCandidatesPerReading = 12;

    private static readonly Lazy<EmbeddedOskCandidateEngine> SharedInstance =
        new(() => new EmbeddedOskCandidateEngine(), LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly string[] _overrideDirectories;
    private readonly Assembly _resourceAssembly;
    private readonly int _mruCapacity;
    private readonly Lazy<HimeDictionary?> _zhDict;
    private readonly Lazy<HimeDictionary?> _jaDict;
    private HimeDictionary? _zhInjected;
    private HimeDictionary? _jaInjected;

    private readonly Lock _mruLock = new();
    private readonly Dictionary<(OskLanguage Language, string Reading), LinkedListNode<MruEntry>> _mruMap = [];
    private readonly LinkedList<MruEntry> _mruList = [];

    private sealed class MruEntry(OskLanguage language, string reading)
    {
        public OskLanguage Language { get; } = language;
        public string Reading { get; } = reading;
        public List<string> Candidates { get; } = [];
    }

    public EmbeddedOskCandidateEngine(
        IEnumerable<string>? overrideDirectories = null,
        Assembly? resourceAssembly = null,
        int mruCapacity = DefaultMruCapacity)
    {
        _overrideDirectories = overrideDirectories is null
            ? []
            : NormalizeDirectories(overrideDirectories);
        _resourceAssembly = resourceAssembly ?? typeof(EmbeddedOskCandidateEngine).Assembly;
        _mruCapacity = Math.Max(0, mruCapacity);

        _zhDict = new Lazy<HimeDictionary?>(
            () => LoadDictionarySafe(OskLanguage.ChinesePinyin, ZhPinyinFileName, ZhPinyinResourceName),
            LazyThreadSafetyMode.ExecutionAndPublication);

        _jaDict = new Lazy<HimeDictionary?>(
            () => LoadDictionarySafe(OskLanguage.JapaneseKana, JaKanaFileName, JaKanaResourceName),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// Creates an engine backed directly by pre-loaded in-memory dictionaries (useful for tests and custom hosts).
    /// </summary>
    public EmbeddedOskCandidateEngine(
        HimeDictionary? chineseDictionary,
        HimeDictionary? japaneseDictionary,
        int mruCapacity = DefaultMruCapacity)
    {
        _overrideDirectories = [];
        _resourceAssembly = typeof(EmbeddedOskCandidateEngine).Assembly;
        _mruCapacity = Math.Max(0, mruCapacity);
        _zhDict = new Lazy<HimeDictionary?>(() => chineseDictionary, LazyThreadSafetyMode.ExecutionAndPublication);
        _jaDict = new Lazy<HimeDictionary?>(() => japaneseDictionary, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public static EmbeddedOskCandidateEngine Shared => SharedInstance.Value;

    public static string? GetDictionaryFileName(OskLanguage language) => language switch
    {
        OskLanguage.ChinesePinyin => ZhPinyinFileName,
        OskLanguage.JapaneseKana => JaKanaFileName,
        _ => null,
    };

    public bool HasDictionary(OskLanguage language) => GetDictionary(language) is not null;

    public int GetEntryCount(OskLanguage language) => GetDictionary(language)?.EntryCount ?? 0;

    /// <summary>
    /// Decodes and registers an in-memory <c>.hime</c> dictionary from raw bytes (used by WebAssembly hosts
    /// that strip embedded resources via ILLink and fetch <c>ime/*.hime</c> on demand).
    /// Returns <c>true</c> if the dictionary decoded cleanly and matched <paramref name="expectedLanguage"/>.
    /// </summary>
    public bool LoadDictionaryBytes(OskLanguage expectedLanguage, ReadOnlySpan<byte> himeBytes)
    {
        if (himeBytes.IsEmpty)
        {
            return false;
        }

        try
        {
            HimeDictionary loaded = HimeDictionaryCodec.Read(himeBytes);
            if (loaded.Language != expectedLanguage)
            {
                return false;
            }

            switch (expectedLanguage)
            {
                case OskLanguage.ChinesePinyin:
                    Volatile.Write(ref _zhInjected, loaded);
                    return true;
                case OskLanguage.JapaneseKana:
                    Volatile.Write(ref _jaInjected, loaded);
                    return true;
                default:
                    return false;
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    public OskCandidatePage Query(OskLanguage language, string reading, int page = 0, int pageSize = 8)
    {
        int clampedPageSize = Math.Clamp(pageSize, 1, 64);
        string normalized = NormalizeReading(language, reading);
        if (normalized.Length == 0)
        {
            return OskCandidatePage.Empty(language, string.Empty, clampedPageSize);
        }

        int desiredPool = Math.Max(64, (Math.Max(0, page) + 2) * clampedPageSize);
        HimeDictionary? dict = GetDictionary(language);
        IReadOnlyList<string> baseCandidates = dict is not null
            ? dict.Query(normalized, maxResults: desiredPool)
            : [];

        List<string>? mru = SnapshotMru(language, normalized);

        IReadOnlyList<string> merged;
        if (mru is null || mru.Count == 0)
        {
            merged = baseCandidates;
        }
        else if (baseCandidates.Count == 0)
        {
            merged = mru;
        }
        else
        {
            var combined = new List<string>(mru.Count + baseCandidates.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < mru.Count; i++)
            {
                if (seen.Add(mru[i]))
                {
                    combined.Add(mru[i]);
                }
            }

            for (int i = 0; i < baseCandidates.Count; i++)
            {
                if (seen.Add(baseCandidates[i]))
                {
                    combined.Add(baseCandidates[i]);
                }
            }

            merged = combined;
        }

        int total = merged.Count;
        if (total == 0)
        {
            return OskCandidatePage.Empty(language, normalized, clampedPageSize);
        }

        int pageCount = (total + clampedPageSize - 1) / clampedPageSize;
        int clampedPage = Math.Clamp(page, 0, pageCount - 1);
        int start = clampedPage * clampedPageSize;
        int take = Math.Min(clampedPageSize, total - start);

        var slice = new string[take];
        for (int i = 0; i < take; i++)
        {
            slice[i] = merged[start + i];
        }

        return new OskCandidatePage(normalized, language, clampedPage, clampedPageSize, total, slice);
    }

    public void RecordSelection(OskLanguage language, string reading, string candidate)
    {
        if (_mruCapacity <= 0 || string.IsNullOrEmpty(candidate))
        {
            return;
        }

        string normalized = NormalizeReading(language, reading);
        if (normalized.Length == 0)
        {
            return;
        }

        var key = (language, normalized);
        lock (_mruLock)
        {
            if (_mruMap.TryGetValue(key, out LinkedListNode<MruEntry>? node))
            {
                _mruList.Remove(node);
                _mruList.AddFirst(node);
                List<string> cands = node.Value.Candidates;
                int existingIdx = cands.IndexOf(candidate);
                if (existingIdx >= 0)
                {
                    cands.RemoveAt(existingIdx);
                }

                cands.Insert(0, candidate);
                if (cands.Count > MaxMruCandidatesPerReading)
                {
                    cands.RemoveRange(MaxMruCandidatesPerReading, cands.Count - MaxMruCandidatesPerReading);
                }

                return;
            }

            var entry = new MruEntry(language, normalized);
            entry.Candidates.Add(candidate);
            var newNode = new LinkedListNode<MruEntry>(entry);
            _mruList.AddFirst(newNode);
            _mruMap[key] = newNode;

            while (_mruMap.Count > _mruCapacity && _mruList.Last is { } oldest)
            {
                _mruMap.Remove((oldest.Value.Language, oldest.Value.Reading));
                _mruList.RemoveLast();
            }
        }
    }

    public static string NormalizeReading(OskLanguage language, string? reading)
    {
        if (string.IsNullOrWhiteSpace(reading))
        {
            return string.Empty;
        }

        if (language == OskLanguage.ChinesePinyin)
        {
            var sb = new StringBuilder(reading.Length);
            for (int i = 0; i < reading.Length; i++)
            {
                char c = reading[i];
                if (c is >= 'a' and <= 'z')
                {
                    sb.Append(c);
                }
                else if (c is >= 'A' and <= 'Z')
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                else if (c is 'ü' or 'Ü')
                {
                    sb.Append('v');
                }
                else if (c == ':' && sb.Length > 0 && sb[^1] == 'u')
                {
                    sb[^1] = 'v';
                }
            }

            return sb.ToString();
        }

        string trimmed = reading.Trim();
        return trimmed.IsNormalized(NormalizationForm.FormC)
            ? trimmed
            : trimmed.Normalize(NormalizationForm.FormC);
    }

    private HimeDictionary? GetDictionary(OskLanguage language) => language switch
    {
        OskLanguage.ChinesePinyin => Volatile.Read(ref _zhInjected) ?? _zhDict.Value,
        OskLanguage.JapaneseKana => Volatile.Read(ref _jaInjected) ?? _jaDict.Value,
        _ => null,
    };

    private List<string>? SnapshotMru(OskLanguage language, string normalizedReading)
    {
        if (_mruCapacity <= 0)
        {
            return null;
        }

        lock (_mruLock)
        {
            if (_mruMap.TryGetValue((language, normalizedReading), out LinkedListNode<MruEntry>? node) &&
                node.Value.Candidates.Count > 0)
            {
                return [.. node.Value.Candidates];
            }

            return null;
        }
    }

    private HimeDictionary? LoadDictionarySafe(OskLanguage expectedLanguage, string fileName, string resourceName)
    {
        // 1. Check external override directories first (e.g. system/hypera/ime/, <app|save>/ime/, data/ime/).
        for (int i = 0; i < _overrideDirectories.Length; i++)
        {
            string candidatePath = Path.Combine(_overrideDirectories[i], fileName);
            try
            {
                if (!File.Exists(candidatePath))
                {
                    continue;
                }

                using FileStream fs = File.OpenRead(candidatePath);
                HimeDictionary loaded = HimeDictionaryCodec.Read(fs);
                if (loaded.Language == expectedLanguage)
                {
                    return loaded;
                }
            }
            catch (IOException)
            {
            }
            catch (InvalidDataException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (ArgumentException)
            {
            }
            catch (NotSupportedException)
            {
            }
        }

        // 2. Fallback to embedded .hime resource.
        try
        {
            using Stream? stream = _resourceAssembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                return null;
            }

            HimeDictionary loaded = HimeDictionaryCodec.Read(stream);
            return loaded.Language == expectedLanguage ? loaded : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    private static string[] NormalizeDirectories(IEnumerable<string> dirs)
    {
        var list = new List<string>();
        foreach (string? dir in dirs)
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                list.Add(dir.Trim());
            }
        }

        return [.. list];
    }
}
