using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlowNote.Crypto;

internal static class Program
{
    private sealed record Ticker(string instId, string last, string open24h, string ts);
    private sealed record Response(string code, Ticker[] data);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>把币种简称和常见交易对写法统一为 OKX 现货代码，去重并保持输入顺序。</summary>
    internal static string[] ParseSymbols(string input)
    {
        var pairs = new List<string>();
        foreach (var token in input.ToUpperInvariant().Split([' ', ',', '，', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Regex.IsMatch(token, @"\A[A-Z0-9]{1,15}([/-]USDT)?\z"))
                throw new FormatException("请填写币种或 USDT 交易对，例如 BTC ETH-USDT。");
            var symbol = token.Replace('/', '-');
            if (symbol.EndsWith("-USDT", StringComparison.Ordinal)) symbol = symbol[..^5];
            else if (symbol.Length > 4 && symbol.EndsWith("USDT", StringComparison.Ordinal)) symbol = symbol[..^4];
            var pair = symbol + "-USDT";
            if (!pairs.Contains(pair)) pairs.Add(pair);
        }
        if (pairs.Count is < 1 or > 30) throw new FormatException("请填写 1 至 30 个自选币种。");
        return pairs.ToArray();
    }

    /// <summary>只显示有正价格和有效时间的报价，缺少开盘价时隐藏涨跌，避免误报持平。</summary>
    private static string[] Row(string pair, Ticker? ticker)
    {
        var row = new[] { pair.Replace('-', '/'), "—", "—", "—", "暂无行情" };
        if (ticker == null || !decimal.TryParse(ticker.last, NumberStyles.Float, Invariant, out var price) ||
            price <= 0 || !long.TryParse(ticker.ts, out var ms) || ms is <= 0 or > 253402300799999) return row;

        const string amountFormat = "0.############################";
        row[1] = price.ToString(amountFormat, Invariant);
        row[4] = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("MM-dd HH:mm:ss", Invariant);
        if (decimal.TryParse(ticker.open24h, NumberStyles.Float, Invariant, out var open) && open > 0)
        {
            var delta = price - open;
            row[2] = (delta > 0 ? "+" : "") + delta.ToString(amountFormat, Invariant);
            row[3] = (delta / open * 100).ToString("+0.00;-0.00;0.00", Invariant) + "%";
        }
        return row;
    }

    /// <summary>按自选顺序匹配公开快照，仅部分币种缺失时保留其他有效行。</summary>
    internal static string[][] ParseRows(string[] pairs, string json)
    {
        var snapshot = JsonSerializer.Deserialize<Response>(json);
        if (snapshot is not { code: "0", data.Length: > 0 })
            throw new FormatException("OKX 暂未返回现货行情，请稍后刷新。");
        var rows = pairs.Select(pair => Row(pair, snapshot.data.FirstOrDefault(item => item?.instId == pair))).ToArray();
        if (rows.All(row => row[1] == "—")) throw new FormatException("未匹配到 USDT 现货行情，请检查自选币种。");
        return rows;
    }

    /// <summary>一次刷新仅请求一份公开快照，在本地筛选自选，并在宿主超时前退出。</summary>
    private static async Task Main()
    {
        try
        {
            var pairs = ParseSymbols(Console.ReadLine() ?? "");
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(7), MaxResponseContentBufferSize = 2 * 1024 * 1024
            };
            var json = await client.GetStringAsync("https://www.okx.com/api/v5/market/tickers?instType=SPOT");
            Console.WriteLine(JsonSerializer.Serialize(new { Rows = ParseRows(pairs, json) }));
        }
        catch (FormatException ex) { Console.WriteLine(JsonSerializer.Serialize(new { Error = ex.Message })); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or OverflowException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Error = "OKX 行情暂不可用，请稍后刷新。" }));
        }
    }
}
