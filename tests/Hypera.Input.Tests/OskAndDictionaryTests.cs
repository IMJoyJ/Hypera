using System.Buffers.Binary;
using System.Text;
using Hypera.Input.Models;
using Hypera.Input.Osk;
using Hypera.Input.Rendering;
using Hypera.Rendering;
using SkiaSharp;
using Xunit;

namespace Hypera.Input.Tests;

public sealed class OskAndDictionaryTests
{
    [Theory]
    [InlineData("aiueo", false, "あいうえお", "")]
    [InlineData("sakura", false, "さくら", "")]
    [InlineData("yuusha", false, "ゆうしゃ", "")]
    [InlineData("tarou", false, "たろう", "")]
    [InlineData("shachou", false, "しゃちょう", "")]
    [InlineData("kyaryo", false, "きゃりょ", "")]
    [InlineData("tsuchi", false, "つち", "")]
    [InlineData("sititu", false, "しちつ", "")]
    [InlineData("kitte", false, "きって", "")]
    [InlineData("gakkou", false, "がっこう", "")]
    [InlineData("kippu", false, "きっぷ", "")]
    [InlineData("zasshi", false, "ざっし", "")]
    [InlineData("matcha", false, "まっちゃ", "")]
    [InlineData("kanji", false, "かんじ", "")]
    [InlineData("senpai", false, "せんぱい", "")]
    [InlineData("kann", false, "かん", "")]
    [InlineData("kannna", false, "かんな", "")]
    [InlineData("kan'na", false, "かんな", "")]
    [InlineData("konnya", false, "こんや", "")]
    [InlineData("kon'ya", false, "こんや", "")]
    [InlineData("ko-hi-", false, "こーひー", "")]
    [InlineData("nihon", false, "にほ", "n")]
    [InlineData("nihon", true, "にほん", "")]
    [InlineData("sh", false, "", "sh")]
    public void RomajiToHiragana_ConvertsExpectedSequences(
        string input,
        bool flushTrailingN,
        string expectedHiragana,
        string expectedPending)
    {
        RomajiConversionResult res = RomajiToHiragana.Convert(input, flushTrailingN);
        Assert.Equal(expectedHiragana, res.CommittedHiragana);
        Assert.Equal(expectedPending, res.PendingRomaji);
    }

    [Fact]
    public void HimeDictionaryCodec_RoundTripExactPrefixDedupAndHeaderLayout()
    {
        using var ms = new MemoryStream();
        HimeDictionaryCodec.Write(ms, OskLanguage.ChinesePinyin,
        [
            new("xiaoming", ["小明", "晓明"]),
            new("xiao", ["小", "笑", "小明"]),
            new("xiaohong", ["小红"]),
            new("ni", ["你", "泥"]),
        ]);

        byte[] bytes = ms.ToArray();
        Assert.True(bytes.Length > 16);
        Assert.Equal("HIME", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4)));
        uint rawLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4));
        Assert.True(rawLen > 0);

        HimeDictionary dict = HimeDictionaryCodec.Read(bytes);
        Assert.Equal(OskLanguage.ChinesePinyin, dict.Language);
        Assert.Equal(4, dict.EntryCount);
        Assert.Equal((int)rawLen, dict.UncompressedBytes);

        // Exact candidates appear first, then prefix candidates deduplicated ("小明" appears only once!)
        IReadOnlyList<string> results = dict.Query("xiao");
        Assert.Equal(["小", "笑", "小明", "小红", "晓明"], results);

        // Prefix-only query (no exact key "xia")
        IReadOnlyList<string> prefixOnly = dict.Query("xia");
        Assert.Contains("小明", prefixOnly);
        Assert.Contains("小红", prefixOnly);
    }

    [Fact]
    public void HimeDictionaryCodec_RejectsCorruptOrMalformedInputs()
    {
        using var validMs = new MemoryStream();
        HimeDictionaryCodec.Write(validMs, OskLanguage.JapaneseKana, [new("さくら", ["桜"])]);
        byte[] valid = validMs.ToArray();

        // Bad magic
        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => HimeDictionaryCodec.Read(badMagic));

        // Bad version
        byte[] badVersion = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badVersion.AsSpan(4, 2), 2);
        Assert.Throws<InvalidDataException>(() => HimeDictionaryCodec.Read(badVersion));

        // Bad language
        byte[] badLang = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badLang.AsSpan(6, 2), 99);
        Assert.Throws<InvalidDataException>(() => HimeDictionaryCodec.Read(badLang));

        // Wrong uncompressedBytes (mismatch)
        byte[] badLen = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badLen.AsSpan(12, 4), BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(12, 4)) + 1);
        Assert.Throws<InvalidDataException>(() => HimeDictionaryCodec.Read(badLen));

        // Truncated
        Assert.Throws<InvalidDataException>(() => HimeDictionaryCodec.Read(valid.AsSpan(0, 10)));

        // Duplicate key rejected on write
        Assert.Throws<ArgumentException>(() =>
            HimeDictionaryCodec.Write(new MemoryStream(), OskLanguage.ChinesePinyin, [new("ni", ["你"]), new("ni", ["泥"])]));

        // Unsorted keys rejected when sortEntries: false
        Assert.Throws<ArgumentException>(() =>
            HimeDictionaryCodec.Write(new MemoryStream(), OskLanguage.ChinesePinyin, [new("z", ["在"]), new("a", ["啊"])], sortEntries: false));
    }

    [Fact]
    public void EmbeddedOskCandidateEngine_LoadsRealEmbeddedHimeDictionaries_AndMatchesSpotChecks()
    {
        EmbeddedOskCandidateEngine engine = new();

        Assert.True(engine.HasDictionary(OskLanguage.ChinesePinyin), "Embedded zh_pinyin.hime must be present and valid.");
        Assert.True(engine.HasDictionary(OskLanguage.JapaneseKana), "Embedded ja_kana.hime must be present and valid.");
        Assert.True(engine.GetEntryCount(OskLanguage.ChinesePinyin) > 30_000);
        Assert.True(engine.GetEntryCount(OskLanguage.JapaneseKana) > 100_000);

        Assert.Contains("小明", engine.Query(OskLanguage.ChinesePinyin, "xiaoming", 0, 16).Candidates);
        Assert.Contains("勇者", engine.Query(OskLanguage.ChinesePinyin, "yongzhe", 0, 16).Candidates);
        Assert.Contains("你", engine.Query(OskLanguage.ChinesePinyin, "ni", 0, 16).Candidates);
        Assert.Contains("中国", engine.Query(OskLanguage.ChinesePinyin, "zhongguo", 0, 16).Candidates);
        // ü / u: normalization -> v
        Assert.Contains("绿", engine.Query(OskLanguage.ChinesePinyin, "lü", 0, 16).Candidates);
        Assert.Contains("女", engine.Query(OskLanguage.ChinesePinyin, "nu:", 0, 16).Candidates);

        Assert.Contains("勇者", engine.Query(OskLanguage.JapaneseKana, "ゆうしゃ", 0, 16).Candidates);
        Assert.Contains("桜", engine.Query(OskLanguage.JapaneseKana, "さくら", 0, 16).Candidates);
        Assert.Contains("太郎", engine.Query(OskLanguage.JapaneseKana, "たろう", 0, 16).Candidates);
        Assert.Contains("日本", engine.Query(OskLanguage.JapaneseKana, "にほん", 0, 16).Candidates);

        // MRU boosting promotes selected candidate to front
        engine.RecordSelection(OskLanguage.ChinesePinyin, "yongzhe", "勇者");
        OskCandidatePage boosted = engine.Query(OskLanguage.ChinesePinyin, "yongzhe", 0, 8);
        Assert.Equal("勇者", boosted.Candidates[0]);
    }

    [Fact]
    public void EmbeddedOskCandidateEngine_ExternalOverridePrecedenceAndCorruptFallback()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_hime_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string zhOverride = Path.Combine(tempDir, EmbeddedOskCandidateEngine.ZhPinyinFileName);
            using (FileStream fs = File.Create(zhOverride))
            {
                HimeDictionaryCodec.Write(fs, OskLanguage.ChinesePinyin, [new("test", ["覆盖词"])]);
            }

            // Corrupt ja override should gracefully fall back to embedded dictionary without crashing
            string jaCorrupt = Path.Combine(tempDir, EmbeddedOskCandidateEngine.JaKanaFileName);
            File.WriteAllBytes(jaCorrupt, "NOT_HIME"u8.ToArray());

            var engine = new EmbeddedOskCandidateEngine(overrideDirectories: [tempDir]);
            Assert.Equal(["覆盖词"], engine.Query(OskLanguage.ChinesePinyin, "test").Candidates);
            Assert.Contains("桜", engine.Query(OskLanguage.JapaneseKana, "さくら", 0, 16).Candidates);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void EmbeddedOskCandidateEngine_LoadDictionaryBytes_SupportsLazyInjectionAndRejectsInvalidPayloads()
    {
        // Use test assembly (no embedded .hime resources) to simulate ILLink-stripped WASM bundles.
        var engine = new EmbeddedOskCandidateEngine(resourceAssembly: typeof(OskAndDictionaryTests).Assembly);

        Assert.False(engine.HasDictionary(OskLanguage.ChinesePinyin));
        Assert.False(engine.HasDictionary(OskLanguage.JapaneseKana));
        Assert.Empty(engine.Query(OskLanguage.ChinesePinyin, "ni").Candidates);
        Assert.Equal(EmbeddedOskCandidateEngine.ZhPinyinFileName, EmbeddedOskCandidateEngine.GetDictionaryFileName(OskLanguage.ChinesePinyin));
        Assert.Equal(EmbeddedOskCandidateEngine.JaKanaFileName, EmbeddedOskCandidateEngine.GetDictionaryFileName(OskLanguage.JapaneseKana));

        using var zhMs = new MemoryStream();
        HimeDictionaryCodec.Write(zhMs, OskLanguage.ChinesePinyin, [new("ni", ["你", "泥"])]);
        byte[] zhBytes = zhMs.ToArray();

        using var jaMs = new MemoryStream();
        HimeDictionaryCodec.Write(jaMs, OskLanguage.JapaneseKana, [new("さくら", ["桜"])]);
        byte[] jaBytes = jaMs.ToArray();

        // Reject empty, corrupt, and mismatched-language payloads cleanly without throwing
        Assert.False(engine.LoadDictionaryBytes(OskLanguage.ChinesePinyin, ReadOnlySpan<byte>.Empty));
        Assert.False(engine.LoadDictionaryBytes(OskLanguage.ChinesePinyin, "CORRUPT"u8));
        Assert.False(engine.LoadDictionaryBytes(OskLanguage.ChinesePinyin, jaBytes));
        Assert.False(engine.HasDictionary(OskLanguage.ChinesePinyin));

        // Valid lazy injection activates lookup immediately
        Assert.True(engine.LoadDictionaryBytes(OskLanguage.ChinesePinyin, zhBytes));
        Assert.True(engine.HasDictionary(OskLanguage.ChinesePinyin));
        Assert.Equal(["你", "泥"], engine.Query(OskLanguage.ChinesePinyin, "ni").Candidates);

        Assert.True(engine.LoadDictionaryBytes(OskLanguage.JapaneseKana, jaBytes));
        Assert.True(engine.HasDictionary(OskLanguage.JapaneseKana));
        Assert.Equal(["桜"], engine.Query(OskLanguage.JapaneseKana, "さくら").Candidates);
    }

    [Fact]
    public void OskSession_TrilingualFlow_PinyinHiraganaRomajiVoicingAndPresets()
    {
        var session = new OskSession(EmbeddedOskCandidateEngine.Shared)
        {
            NativeImeAvailable = true,
        };
        session.SetPresets(["Hero", "Sakura", "Taro"]);

        // 1. Pinyin -> 小明
        session.Open(OskTab.Pinyin);
        session.TypeText("xiaoming");
        Assert.Contains("小明", session.Candidates);
        Assert.True(session.MoveCursor(-1, 0)); // enter candidate bar from row 0
        Assert.True(session.InCandidateBar);
        int xmIdx = session.Candidates.ToList().IndexOf("小明");
        OskAction zhCommit = session.SelectCandidate(xmIdx);
        Assert.Equal(new OskAction(OskActionKind.InputText, "小明"), zhCommit);
        Assert.False(session.HasComposition);
        Assert.False(session.InCandidateBar);

        // 2. Hiragana gojuon -> ゆうしゃ -> 勇者, plus voicing helper checks
        session.SwitchTab(OskTab.Hiragana);
        Assert.Equal("が", OskLayoutModel.ApplyKanaVoicing("か", KanaVoicingMode.Dakuten));
        Assert.Equal("ぱ", OskLayoutModel.ApplyKanaVoicing("は", KanaVoicingMode.Handakuten));
        Assert.Equal("ゃ", OskLayoutModel.ApplyKanaVoicing("や", KanaVoicingMode.Small));
        session.TypeText("ゆうしゃ");
        Assert.Contains("勇者", session.Candidates);
        int yIdx = session.Candidates.ToList().IndexOf("勇者");
        Assert.Equal(new OskAction(OskActionKind.InputText, "勇者"), session.SelectCandidate(yIdx));

        // 3. Hiragana romaji mode -> sakura -> 桜, nihon -> 日本 (even while trailing 'n' is pending)
        session.ToggleRomajiMode();
        Assert.True(session.RomajiMode);
        session.TypeText("s");
        session.TypeText("a");
        session.TypeText("k");
        session.TypeText("u");
        session.TypeText("r");
        session.TypeText("a");
        Assert.Equal("さくら", session.CompositionText);
        Assert.Contains("桜", session.Candidates);
        session.ClearComposition();

        session.TypeText("nihon");
        Assert.Equal("にほ", session.CompositionText);
        Assert.Equal("n", session.PendingRomaji);
        Assert.Contains("日本", session.Candidates);

        // IME button present when NativeImeAvailable == true
        Assert.Contains(session.GetCurrentRows()[^1], k => k.Kind == OskKeyKind.OpenNativeIme);
    }

    [Fact]
    public void SkiaRenderers_RenderNonBlankPixels_AndHitTestTabsCandidatesKeys()
    {
        var session = new OskSession(EmbeddedOskCandidateEngine.Shared);
        session.Open(OskTab.Pinyin);
        session.TypeText("ni");

        const int w = 960;
        const int h = 540;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        SKCanvas canvas = surface!.Canvas;
        canvas.Clear(SKColors.Transparent);

        InputOverlayRenderer.DrawFocusOutline(canvas, new LogicalRect(40, 40, 120, 32));
        InputOverlayRenderer.DrawFilledFocusRing(canvas, new LogicalRect(200, 40, 120, 32));
        InputOverlayRenderer.DrawScrollBadge(canvas, w, 12);
        SkiaOnScreenKeyboardRenderer.Render(canvas, session, w, h, "你好", "INPUTS (text)");
        InputOverlayRenderer.DrawSoftwareCursor(canvas, 120, 120, interactive: true);
        canvas.Flush();

        using SKPixmap pixmap = surface.PeekPixels();
        ReadOnlySpan<byte> pixels = pixmap.GetPixelSpan();
        int nonZeroAlpha = 0;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                nonZeroAlpha++;
            }
        }

        Assert.True(nonZeroAlpha > 5000, $"Expected rendered overlay pixels, got only {nonZeroAlpha}.");
        Assert.True(SkiaOnScreenKeyboardRenderer.ContainsPoint(session, w * 0.5f, h - 80f, w, h));
        Assert.False(SkiaOnScreenKeyboardRenderer.ContainsPoint(session, 10f, 10f, w, h));

        // Sample scan inside panel to verify Tab, Candidate, and Key hit targets are all reachable
        bool sawTab = false;
        bool sawCandidate = false;
        bool sawKey = false;
        for (int y = h / 2; y < h - 8; y += 6)
        {
            for (int x = 120; x < w - 120; x += 24)
            {
                OskHitResult hit = SkiaOnScreenKeyboardRenderer.HitTest(session, x, y, w, h);
                if (hit.Kind == OskHitKind.Tab) sawTab = true;
                else if (hit.Kind == OskHitKind.Candidate) sawCandidate = true;
                else if (hit.Kind == OskHitKind.Key) sawKey = true;
            }
        }

        Assert.True(sawTab, "Expected at least one Tab hit region.");
        Assert.True(sawCandidate, "Expected at least one Candidate hit region.");
        Assert.True(sawKey, "Expected at least one Key hit region.");
    }
}
