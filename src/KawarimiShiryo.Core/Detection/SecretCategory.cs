namespace KawarimiShiryo.Core.Detection;

/// <summary>機密の種類。ダミーの形式はこの種類で決まる。</summary>
public static class SecretCategory
{
    public const string Person = "person";
    public const string Company = "company";
    public const string Product = "product";
    public const string Place = "place";
    public const string Term = "term";
    public const string Project = "project";
    public const string Phone = "phone";
    public const string Email = "email";
    public const string Postal = "postal";
    public const string Address = "address";
    public const string Ipv4 = "ip";
    public const string Ipv6 = "ipv6";
    public const string Mac = "mac";
    public const string Url = "url";
    public const string Host = "host";
    public const string UserPath = "user-path";
    public const string DomainAccount = "domain-account";
    public const string Account = "account";
    public const string Password = "password";
    public const string Secret = "secret";
    public const string PrivateKey = "private-key";
    public const string Card = "card";
    public const string MyNumber = "mynumber";
    public const string Serial = "serial";
    public const string Model = "model";
    public const string Ssid = "ssid";
    public const string Other = "other";

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        [Person] = "人名",
        [Company] = "会社名",
        [Product] = "製品名",
        [Place] = "拠点名",
        [Term] = "社内用語",
        [Project] = "案件コード",
        [Phone] = "電話番号",
        [Email] = "メールアドレス",
        [Postal] = "郵便番号",
        [Address] = "住所",
        [Ipv4] = "IP アドレス",
        [Ipv6] = "IPv6 アドレス",
        [Mac] = "MAC アドレス",
        [Url] = "URL",
        [Host] = "ホスト名",
        [UserPath] = "ユーザーパス",
        [DomainAccount] = "ドメインアカウント",
        [Account] = "アカウント名",
        [Password] = "パスワード",
        [Secret] = "鍵・トークン",
        [PrivateKey] = "秘密鍵",
        [Card] = "カード番号",
        [MyNumber] = "マイナンバー",
        [Serial] = "シリアル番号",
        [Model] = "型番・機器名",
        [Ssid] = "SSID",
        [Other] = "その他",
    };

    public static IReadOnlyCollection<string> All => Names.Keys;

    /// <summary>辞書に登録するときに選べる種類。</summary>
    public static IReadOnlyList<string> DictionaryChoices { get; } =
        [Company, Person, Product, Place, Project, Term, Account, Host, Other];

    public static bool IsKnown(string id) => Names.ContainsKey(id);

    public static string DisplayName(string id) => Names.TryGetValue(id, out var name) ? name : id;
}
