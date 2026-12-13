using System.Text;

namespace KawarimiShiryo.Core;

/// <summary>エラー表示。内側の例外まで含め、分かる場合は対処方法を添える。</summary>
public static class ErrorText
{
    public static string Describe(Exception ex)
    {
        var sb = new StringBuilder();
        var depth = 0;
        for (var e = ex; e is not null && depth < 5; e = e.InnerException, depth++)
        {
            if (depth > 0)
            {
                sb.Append(" ← ");
            }

            sb.Append(e.Message);
        }

        if (Hint(ex) is { } hint)
        {
            sb.Append("（対処: ").Append(hint).Append('）');
        }

        return sb.ToString();
    }

    private static string? Hint(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case UnauthorizedAccessException:
                    return "ファイルやフォルダのアクセス権を確認してください";
                case IOException io when io.Message.Contains("being used", StringComparison.OrdinalIgnoreCase)
                                         || io.Message.Contains("使用中", StringComparison.Ordinal):
                    return "ファイルを開いているアプリを閉じてから再実行してください";
                case PathTooLongException:
                    return "出力先を短いパスにしてください";
                case System.Security.Cryptography.CryptographicException:
                    return "マッピングは作成した Windows ユーザーでしか開けません";
            }
        }

        return null;
    }
}
