// tests/MobileTerminal/OutputWindowChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class OutputWindowChecks
{
    internal static void Run()
    {
        BlocksAtFifthChunk();
        CumulativeAck();
        RejectsFutureAndForeignSequence();
        ByteLimitBeforeChunkLimit();
        CloseReleasesWaiter();
        SequenceIsMonotonic();
        Harness.Pass("OutputWindow: 5th chunk blocks, cumulative ACK, epoch isolation, byte/chunk limits, close");
    }

    private static void BlocksAtFifthChunk()
    {
        var window = new TerminalOutputWindow();
        Task[] rooms = new Task[5];
        long[] sequences = new long[5];
        for (int index = 0; index < 5; index++)
        {
            sequences[index] = window.NextSequence();
            rooms[index] = window.Posted(sequences[index], TerminalOutputWindow.ChunkBytes);
        }
        Harness.Check(rooms[0].IsCompleted && rooms[1].IsCompleted && rooms[2].IsCompleted && rooms[3].IsCompleted,
            "前 4 块必须立即完成（bytes 98304 <= 104857）");
        Harness.Check(!rooms[4].IsCompleted, "第 5 块必须阻塞（bytes 122880 > 104857）");
        Harness.Equal(5, window.PendingChunks, "5 条在途记录");

        window.Acknowledge(sequences[2]);
        Harness.Check(rooms[4].IsCompleted, "ACK 前 3 块后第 5 块必须被释放（bytes 49152）");
        Harness.Equal(2, window.PendingChunks, "剩 2 条在途");
        Harness.Equal(2 * TerminalOutputWindow.ChunkBytes, window.PendingBytes, "剩 48KB 在途");
    }

    private static void CumulativeAck()
    {
        var window = new TerminalOutputWindow();
        long[] sequences = new long[5];
        for (int index = 0; index < 5; index++)
        {
            sequences[index] = window.NextSequence();
            _ = window.Posted(sequences[index], TerminalOutputWindow.ChunkBytes);
        }
        window.Acknowledge(sequences[4]);
        Harness.Equal(0, window.PendingChunks, "累积 ACK 必须清空全部在途");
        Harness.Equal(0, window.PendingBytes, "累积 ACK 必须归还全部字节");
        Harness.Check(window.Idle, "Idle 必须为 true");
    }

    private static void RejectsFutureAndForeignSequence()
    {
        var window = new TerminalOutputWindow();
        long first = window.NextSequence();
        _ = window.Posted(first, TerminalOutputWindow.ChunkBytes);
        window.Acknowledge(first + 1);                 // 未来序号（> lastPosted）
        Harness.Equal(TerminalOutputWindow.ChunkBytes, window.PendingBytes, "未来序号不得释放额度");

        window.Reset();                                 // epoch++
        int epoch = window.Epoch;
        Harness.Equal(1, epoch, "Reset 必须递增 epoch");
        Harness.Equal(0, window.PendingBytes, "Reset 必须清空在途");
        window.Acknowledge(first);                      // 旧代 ACK
        Harness.Equal(0, window.PendingBytes, "旧代 ACK 必须被忽略（不抛、不改状态）");

        long second = window.NextSequence();
        Harness.Check(second >> TerminalOutputWindow.SequenceBits == epoch, "新序号必须带新 epoch 高位");
        Harness.Equal(1L, second & ((1L << TerminalOutputWindow.SequenceBits) - 1), "新序号计数从 1 开始");
    }

    private static void ByteLimitBeforeChunkLimit()
    {
        // 块数上限放到 64，字节上限 48KB：验证"字节边界先触发"。
        var window = new TerminalOutputWindow(maxChunks: 64, maxBytes: 48 * 1024);
        Task first = window.Posted(window.NextSequence(), TerminalOutputWindow.ChunkBytes);
        Task second = window.Posted(window.NextSequence(), TerminalOutputWindow.ChunkBytes);
        Harness.Check(first.IsCompleted, "第 1 块完成（bytes 24KB <= 24KB）");
        Harness.Check(!second.IsCompleted, "第 2 块阻塞（bytes 48KB > 24KB 余量）");
    }

    private static void CloseReleasesWaiter()
    {
        var window = new TerminalOutputWindow();
        Task[] rooms = new Task[5];
        for (int index = 0; index < 5; index++) rooms[index] = window.Posted(window.NextSequence(), TerminalOutputWindow.ChunkBytes);
        Harness.Check(!rooms[4].IsCompleted, "关闭前第 5 块仍阻塞");
        window.Close();
        Harness.Check(rooms[4].IsCompleted, "Close 必须释放等待者（否则 SSH 读线程永久卡住）");
    }

    private static void SequenceIsMonotonic()
    {
        var window = new TerminalOutputWindow();
        long previous = window.NextSequence();
        for (int index = 0; index < 1000; index++)
        {
            long next = window.NextSequence();
            Harness.Check(next == previous + 1, "同 epoch 内序号必须严格 +1");
            previous = next;
        }
    }
}
