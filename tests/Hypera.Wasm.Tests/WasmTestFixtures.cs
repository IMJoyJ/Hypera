using System.IO.Compression;
using System.Text;
using Hypera.Rendering;
using Hypera.VirtualFs;
using SkiaSharp;

namespace Hypera.Wasm.Tests;

internal static class WasmTestFixtures
{
    public const string SampleGameTitle = "Hypera WASM Synthetic Game";

    public static byte[] CreateSyntheticPng(int width, int height, SKColor fillColor)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(fillColor);
        return ImageCodecDecoder.EncodeToPng(bmp);
    }

    public static List<(string VirtualPath, byte[] Data)> BuildSampleGameEntries()
    {
        byte[] spritePng = CreateSyntheticPng(16, 16, new SKColor(0xE0, 0x40, 0x80, 0xFF));
        byte[] fakeOgg = Encoding.ASCII.GetBytes("OggS_SYNTHETIC_BGM_PAYLOAD");
        byte[] fakeWav = Encoding.ASCII.GetBytes("RIFF_SYNTHETIC_SE_PAYLOAD");

        const string gameBaseCsv =
            """
            コード,775501
            バージョン,1000
            タイトル,Hypera WASM Synthetic Game
            作者,Hypera Tests
            """;

        const string chara0Csv =
            """
            番号,0
            名前,TestHero
            呼び名,Hero
            基礎,0,100
            """;

        const string spritesCsv = "TEST_SPRITE,test_sprite.png,0,0,16,16\n";

        const string systemErb =
            """
            @SYSTEM_TITLE
            ADDCHARA 0
            DAY = 3
            MONEY = 1234
            FLAG:0 = 42
            GCREATE 1, 32, 32
            GCLEAR 1, 0xFF336699
            PRINTL === HYPERA WASM HARNESS ===
            $MAIN_LOOP
            PRINTFORML FLAG0={FLAG:0} MONEY={MONEY}
            PRINTBUTTON "[10] Increment Flag", 10
            PRINTL
            PRINTBUTTON "[20] Write Save Note", 20
            PRINTL
            PRINTBUTTON "[30] Trigger Audio", 30
            PRINTL
            PRINTBUTTON "[99] Trigger Fault", 99
            PRINTL
            INPUT
            IF RESULT == 10
                FLAG:0 += 1
                PRINTFORML INCREMENTED TO {FLAG:0}
                GOTO MAIN_LOOP
            ELSEIF RESULT == 20
                SAVETEXT "wasm_save_content", "note.txt"
                PRINTL SAVED_NOTE_OK
                GOTO MAIN_LOOP
            ELSEIF RESULT == 30
                PLAYBGM "bgm_test.ogg"
                PLAYSOUND "se_test.wav"
                PRINTL AUDIO_TRIGGERED
                GOTO MAIN_LOOP
            ELSEIF RESULT == 99
                THROW Intentional WASM Test Fault
            ELSE
                PRINTFORML OTHER_INPUT={RESULT}
                GOTO MAIN_LOOP
            ENDIF
            """;

        return
        [
            ("CSV/GameBase.csv", Encoding.UTF8.GetBytes(gameBaseCsv)),
            ("CSV/Chara0.csv", Encoding.UTF8.GetBytes(chara0Csv)),
            ("resources/test_sprite.png", spritePng),
            ("resources/sprites.csv", Encoding.UTF8.GetBytes(spritesCsv)),
            ("sound/bgm_test.ogg", fakeOgg),
            ("sound/se_test.wav", fakeWav),
            ("ERB/SYSTEM.ERB", Encoding.UTF8.GetBytes(systemErb)),
        ];
    }

    public static byte[] BuildSampleHepV2Bytes()
    {
        List<(string VirtualPath, byte[] Data)> entries = BuildSampleGameEntries();
        using var ms = new MemoryStream();
        HepPackageWriter.PackEntriesV2(entries, ms);
        return ms.ToArray();
    }

    public static byte[] BuildSampleZipBytes()
    {
        List<(string VirtualPath, byte[] Data)> entries = BuildSampleGameEntries();
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, byte[] data) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                using Stream s = entry.Open();
                s.Write(data, 0, data.Length);
            }
        }

        return ms.ToArray();
    }
}
