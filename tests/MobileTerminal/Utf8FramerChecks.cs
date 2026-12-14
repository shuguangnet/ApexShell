// tests/MobileTerminal/Utf8FramerChecks.cs（新增）
using System.Text;
using ApexShell.Mobile.Security;

internal static class Utf8FramerChecks
{
    private const string Sample = "ASCII|中文漢字|ひらがな|한국어|emoji😀🚀|combining e\u0301|end";

    internal static void Run()
    {
        SplitsOnCharacterBoundary();
        CarriesIncompleteTail();
        NeverEmitsReplacementChar();
        LargeInputSplitsInTwo();
        InvalidContinuationDoesNotThrow();
        Harness.Pass("Utf8Framer: boundary split, carry, no U+FFFD, 24KB split, invalid bytes");
    }

    private static void SplitsOnCharacterBoundary()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Sample);
        var framer = new Utf8Framer(7);
        List<byte[]> chunks = framer.Split(bytes).ToList();
        Harness.Check(chunks.Count > 1, "7 字节块必须切出多块");
        foreach (byte[] chunk in chunks)
            Harness.Check(chunk.Length <= 7, "每块不得超过 ChunkBytes");
        Harness.Equal(Sample, Harness.Text(chunks), "切块后拼接必须与原文逐字相同");
    }

    private static void CarriesIncompleteTail()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("你");     // E4 BD A0
        var framer = new Utf8Framer(64);
        var chunks = new List<byte[]>();

        framer.Push(bytes.AsSpan(0, 2), chunks);
        Harness.Equal(0, chunks.Count, "不完整码点不得发出");
        Harness.Equal(2, framer.CarriedBytes, "carry 必须保留 2 字节");

        framer.Push(bytes.AsSpan(2, 1), chunks);
        Harness.Equal(1, chunks.Count, "补足后必须发出一块");
        Harness.Equal("你", Encoding.UTF8.GetString(chunks[0]), "补足后的块必须是完整的「你」");
        Harness.Equal(0, framer.CarriedBytes, "carry 必须清空");
    }

    private static void NeverEmitsReplacementChar()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Sample);
        var framer = new Utf8Framer(5);
        List<byte[]> chunks = framer.Split(bytes).ToList();
        foreach (byte[] chunk in chunks)
        {
            string text = Encoding.UTF8.GetString(chunk);
            Harness.Check(!text.Contains('\uFFFD'), "任何块单独解码都不得出现 U+FFFD: " + text);
        }
        Harness.Equal(Sample, string.Concat(chunks.Select(Encoding.UTF8.GetString)), "逐块解码拼接 == 原文");
    }

    private static void LargeInputSplitsInTwo()
    {
        var payload = new byte[32 * 1024];
        Array.Fill(payload, (byte)'a');
        var framer = new Utf8Framer(24 * 1024);
        List<byte[]> chunks = framer.Split(payload).ToList();
        Harness.Equal(2, chunks.Count, "32KB 输入按 24KB 切成 2 块");
        Harness.Equal(24 * 1024, chunks[0].Length, "第 1 块 24KB");
        Harness.Equal(8 * 1024, chunks[1].Length, "第 2 块 8KB");
    }

    private static void InvalidContinuationDoesNotThrow()
    {
        // 非法字节（0xFF 0x80）不得抛异常、不得死循环；块总数有限。
        byte[] invalid = [0xFF, 0x80, 0x80, 0x80, 0x80, 0x41];
        var framer = new Utf8Framer(3);
        List<byte[]> chunks = framer.Split(invalid).ToList();
        Harness.Check(chunks.Count is > 0 and < 10, "非法字节必须有限步切完");
        Harness.Equal(invalid.Length, chunks.Sum(chunk => chunk.Length), "非法字节不得丢失（交给 xterm 替换）");
    }
}
