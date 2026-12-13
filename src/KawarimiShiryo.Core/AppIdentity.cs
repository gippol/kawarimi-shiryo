namespace KawarimiShiryo.Core;

/// <summary>アプリの名前と、利用者ごとのデータを置くフォルダの名前。</summary>
public static class AppIdentity
{
    public const string Name = "kawarimi-shiryo";

    /// <summary>%LOCALAPPDATA% の下のフォルダ名。</summary>
    public const string DataFolderName = "kawarimi-shiryo";

    /// <summary>改名前（SecretMasker）のフォルダ名。初回起動時に新しいフォルダへ移す。</summary>
    public const string LegacyDataFolderName = "SecretMasker";

    public static string LocalAppDataRoot => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string DefaultDataDirectory => Path.Combine(LocalAppDataRoot, DataFolderName);
}
