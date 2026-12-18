using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FlowNote;

public record SourceFile(string Path, string Hash)
{
    /// <summary>绑定原件时记录字节指纹，未知编码拒绝有损解码。</summary>
    public static async Task<(SourceFile Source, string Text)> Open(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        var encoding = Detect(bytes);
        return (new(System.IO.Path.GetFullPath(path), Convert.ToHexString(SHA256.HashData(bytes))),
            encoding.GetString(bytes.AsSpan(encoding.Preamble.Length)));
    }

    /// <summary>优先匹配长字节序标记，无标记时仅接受严格 UTF-8。</summary>
    private static Encoding Detect(byte[] data)
    {
        Encoding[] encodings = [new UTF32Encoding(false,true,true), new UTF32Encoding(true,true,true),
            new UnicodeEncoding(false,true,true), new UnicodeEncoding(true,true,true), new UTF8Encoding(true,true)];
        return encodings.FirstOrDefault(e => data.AsSpan().StartsWith(e.Preamble)) ?? new UTF8Encoding(false,true);
    }

    /// <summary>仅显式保存时写回，外部修改、删除或占用都不强制覆盖。</summary>
    public SourceFile Write(string text)
    {
        var temp = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var original = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (Convert.ToHexString(SHA256.HashData(original)) != Hash)
                throw new IOException("原文件已在外部修改，未覆盖。请导出到其他位置。");
            original.Position = 0;
            var bytes = new byte[original.Length];
            original.ReadExactly(bytes);
            var encoding = Detect(bytes);
            var previous = encoding.GetString(bytes.AsSpan(encoding.Preamble.Length));
            // WPF 输入换行默认使用 CRLF，单一换行格式的文件沿用原格式。
            if (previous.Contains('\n') && !previous.Contains('\r')) text = text.ReplaceLineEndings("\n");
            else if (previous.Contains('\r') && !previous.Contains('\n')) text = text.ReplaceLineEndings("\r");
            File.WriteAllText(temp, text, encoding);
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(temp)));
            if (hash != Hash)
            {
                using var check = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (Convert.ToHexString(SHA256.HashData(check)) != Hash)
                    throw new IOException("保存期间原文件已变化，未覆盖。");
                File.Replace(temp, Path, null);
            }
            return this with { Hash = hash };
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
