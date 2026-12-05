using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace Noren.Services;

/// <summary>
/// DataProtection の鍵の束 (フォームの改ざん防止・OIDC の state などを守る鍵) を包む証明書 (docs/saas.md の「PR 9」)。
/// DATAPROTECTION_CERT_PATH (PEM の証明書) と DATAPROTECTION_KEY_PATH (PEM の RSA の秘密鍵)。
/// 替えたあとの古いものは DATAPROTECTION_OLD_CERTS (; 区切り。1 つが証明書と秘密鍵を 1 つにした PEM) で、読むだけに使う。
/// saas では要り、single は任意 (無ければ今のまま包まない)
/// </summary>
public sealed record KeyRingCerts(X509Certificate2 Current, IReadOnlyList<X509Certificate2> Old)
{
    public static KeyRingCerts? From(Func<string, string?> env, bool required)
    {
        var cert = env("DATAPROTECTION_CERT_PATH");
        var key = env("DATAPROTECTION_KEY_PATH");
        var old = env("DATAPROTECTION_OLD_CERTS");
        if (cert is null && key is null)
        {
            if (required) throw new InvalidOperationException("NOREN_MODE=saas には DATAPROTECTION_CERT_PATH と DATAPROTECTION_KEY_PATH が要ります (鍵の束を包む証明書)");
            if (old is not null) throw new InvalidOperationException("DATAPROTECTION_OLD_CERTS は DATAPROTECTION_CERT_PATH と DATAPROTECTION_KEY_PATH と一緒に使います");
            return null;
        }
        if (cert is null || key is null) throw new InvalidOperationException("DATAPROTECTION_CERT_PATH と DATAPROTECTION_KEY_PATH は両方入れます");
        var olds = (old ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => Load(p, null)).ToList();
        return new(Load(cert, key), olds);
    }

    /// <summary>PEM の証明書と秘密鍵。keyPath が null なら証明書のファイルから秘密鍵も読む。RSA だけ (鍵の束は XML の暗号で包むため)</summary>
    static X509Certificate2 Load(string certPath, string? keyPath)
    {
        X509Certificate2 c;
        try
        {
            c = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        }
        catch (Exception e) when (e is CryptographicException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"DataProtection の証明書と秘密鍵を読めません ({certPath}): {e.Message}", e);
        }
        if (c.GetRSAPrivateKey() is null) throw new InvalidOperationException($"DataProtection の証明書は RSA の秘密鍵と組にします ({certPath})");
        return c;
    }
}

public static class KeyRing
{
    /// <summary>
    /// 鍵の束を dir に置く。証明書があれば新しい鍵はそれで包み、古い証明書は読むだけに使う。
    /// 前から包まずに置いてある鍵もそのまま読める
    /// </summary>
    public static IDataProtectionBuilder AddNorenDataProtection(this IServiceCollection services, string dir, KeyRingCerts? certs)
    {
        var builder = services.AddDataProtection()
            .SetApplicationName("noren")
            .PersistKeysToFileSystem(new DirectoryInfo(dir));
        if (certs is null) return builder;
        builder.ProtectKeysWithCertificate(certs.Current);
        if (certs.Old.Count > 0) builder.UnprotectKeysWithAnyCertificate([.. certs.Old]);
        return builder;
    }
}
