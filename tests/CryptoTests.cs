using FlowNote.Crypto;
using Xunit;

public sealed class CryptoTests
{
    /// <summary>不同交易对写法应合并，缺失和无开盘价时不显示虚假的零涨跌。</summary>
    [Fact]
    public void ParsesWatchlistAndPartialSnapshot()
    {
        var pairs = Program.ParseSymbols("btc BTC-USDT ETH/USDT solusdt btcusdt");
        Assert.Equal(new[] { "BTC-USDT", "ETH-USDT", "SOL-USDT" }, pairs);
        var rows = Program.ParseRows(pairs, """
            {"code":"0","data":[
                {"instId":"SOL-USDT","last":"0.00000123","open24h":"0","ts":"1700000000000"},
                {"instId":"BTC-USDT","last":"105.00","open24h":"100","ts":"1700000000000"}]}
            """);
        Assert.Equal("+5", rows[0][2]);
        Assert.Equal("+5.00%", rows[0][3]);
        Assert.Equal("暂无行情", rows[1][4]);
        Assert.Equal("0.00000123", rows[2][1]);
        Assert.Equal("—", rows[2][3]);
    }

    /// <summary>拒绝非 USDT 交易对、超长列表及服务异常响应。</summary>
    [Fact]
    public void RejectsUnsupportedInputAndFailedSnapshot()
    {
        Assert.Throws<FormatException>(() => Program.ParseSymbols("BTC/EUR"));
        Assert.Throws<FormatException>(() => Program.ParseSymbols(string.Join(" ", Enumerable.Range(1, 31))));
        Assert.Throws<FormatException>(() => Program.ParseRows(["BTC-USDT"], """{"code":"500","data":[]}"""));
    }
}
