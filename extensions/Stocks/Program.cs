namespace FlowNote.Stocks;

/// <summary>独立行情进程入口。标准输入只接收自选代码，标准输出只返回一行 JSON。</summary>
internal static class Program
{
    /// <summary>执行一次行情查询，完成后进程退出。</summary>
    public static Task Main() => Quotes.Run();
}
