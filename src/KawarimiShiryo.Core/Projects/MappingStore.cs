using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KawarimiShiryo.Core.Catalog;

namespace KawarimiShiryo.Core.Projects;

public interface IDataProtector
{
    string Name { get; }

    byte[] Protect(byte[] data);

    byte[] Unprotect(byte[] data);
}

/// <summary>Windows の DPAPI（現在のユーザーだけが復号できる）。</summary>
public sealed class DpapiProtector : IDataProtector
{
    // 改名前の名前のままにしておく（変えると既存の案件の対応表を復号できなくなる）
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SecretMasker.mapping.v1");

    public string Name => "DPAPI（現在のユーザー）";

    public byte[] Protect(byte[] data)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("マッピングの暗号化には Windows が必要です。");
        }

        return ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    }

    public byte[] Unprotect(byte[] data)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("マッピングの復号には Windows が必要です。");
        }

        return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
    }
}

/// <summary>
/// マッピングを暗号化して利用者のプロファイル配下に保存する。出力フォルダには置かない。
/// </summary>
public sealed class MappingStore(IDataProtector protector)
{
    private static readonly byte[] Magic = "SMMAP1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public MappingTable Load(string path)
    {
        if (!File.Exists(path))
        {
            return new MappingTable();
        }

        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < Magic.Length || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException("マッピングファイルの形式が正しくありません。");
        }

        var plain = protector.Unprotect(bytes[Magic.Length..]);
        MappingTable table;
        try
        {
            table = JsonSerializer.Deserialize<MappingTable>(plain, Json) ?? new MappingTable();
        }
        finally
        {
            // 復号した元の値をメモリに残さない
            CryptographicOperations.ZeroMemory(plain);
        }

        table.Entries = new Dictionary<string, MappingEntry>(table.Entries, StringComparer.Ordinal);
        table.Counters = new Dictionary<string, int>(table.Counters, StringComparer.OrdinalIgnoreCase);
        return table;
    }

    public void Save(string path, MappingTable table)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(table, Json);
        var cipher = protector.Protect(plain);
        CryptographicOperations.ZeroMemory(plain);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(Magic);
            fs.Write(cipher);
        }

        File.Move(temp, path, overwrite: true);
    }
}
