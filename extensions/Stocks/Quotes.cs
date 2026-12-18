using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlowNote.Stocks;

public static class Quotes
{
    /// <summary>仅接受沪深市场代码，限制单次请求量，不允许输入拼接其他地址。</summary>
    public static string[] ParseSymbols(string input)
    {
        var symbols = input.ToLowerInvariant().Split([' ', ',', '，', '\t'], StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        if (symbols.Length is < 1 or > 30 || symbols.Any(s => !Regex.IsMatch(s, @"\A(sh|sz)[0-9]{6}\z")))
            throw new FormatException("请填写 1 至 30 个沪深代码，例如 sh000001 sz399001");
        return symbols;
    }

    /// <summary>按市场与代码匹配报价；缺失、异常或无时间的报价不得显示为零涨跌。</summary>
    public static string[] ParseRow(string symbol, string response)
    {
        var fields = response.Split('~');
        if (!response.StartsWith($"v_{symbol}=\"", StringComparison.Ordinal) || fields.Length < 33 ||
            fields[2] != symbol[2..] || string.IsNullOrWhiteSpace(fields[1]) ||
            !DateTime.TryParseExact(fields[30], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ||
            !decimal.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var price) || price <= 0 ||
            !decimal.TryParse(fields[31], NumberStyles.Float, CultureInfo.InvariantCulture, out var change) ||
            !decimal.TryParse(fields[32], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
            return [symbol.ToUpperInvariant(), "—", "—", "—", "暂无行情"];
        return [fields[1] + "\n" + symbol.ToUpperInvariant(), price.ToString("0.00##", CultureInfo.InvariantCulture),
            change.ToString("+0.00##;-0.00##;0.00", CultureInfo.InvariantCulture),
            percent.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%", time.ToString("MM-dd HH:mm:ss")];
    }

    /// <summary>每次读取一份自选列表并返回单批行情，网络异常转换为扩展结果。</summary>
    public static async Task Run()
    {
        try
        {
            var symbols = ParseSymbols(Console.ReadLine() ?? "");
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { Timeout = TimeSpan.FromSeconds(7), MaxResponseContentBufferSize = 256 * 1024 };
            var data = await client.GetByteArrayAsync("https://qt.gtimg.cn/q=" + string.Join(",", symbols));
            var lines = Encoding.GetEncoding(936).GetString(data).Split('\n', StringSplitOptions.TrimEntries);
            var rows = symbols.Select(s => ParseRow(s, lines.FirstOrDefault(l => l.StartsWith($"v_{s}=", StringComparison.Ordinal)) ?? "")).ToArray();
            if (rows.All(row => row[1] == "—")) throw new FormatException("暂无有效行情，请检查代码或稍后再试");
            Console.WriteLine(JsonSerializer.Serialize(new { Rows = rows }));
        }
        catch (FormatException ex) { Console.WriteLine(JsonSerializer.Serialize(new { Error = ex.Message })); }
        catch (Exception) { Console.WriteLine(JsonSerializer.Serialize(new { Error = "行情服务暂不可用，请检查网络或稍后刷新" })); }
    }
}
