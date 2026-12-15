using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Noren.Services;

namespace Noren.Tests;

/// <summary>DataProtection の鍵の束を証明書で包む (docs/saas.md の「PR 9」)</summary>
[TestClass]
public class KeyRingTests
{
    sealed class Temp : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));

        public Temp() => Directory.CreateDirectory(Dir);

        /// <summary>自己署名の証明書を PEM で書き、(証明書, 秘密鍵, 2 つを 1 つにしたもの) のパスを返す</summary>
        public (string Cert, string Key, string Both) Cert(string name, bool ecdsa = false)
        {
            X509Certificate2 cert;
            string key;
            if (ecdsa)
            {
                using var ec = ECDsa.Create();
                cert = new CertificateRequest($"CN={name}", ec, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
                key = ec.ExportPkcs8PrivateKeyPem();
            }
            else
            {
                using var rsa = RSA.Create(2048);
                cert = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
                key = rsa.ExportPkcs8PrivateKeyPem();
            }
            var paths = (Path.Combine(Dir, name + ".crt"), Path.Combine(Dir, name + ".key"), Path.Combine(Dir, name + ".pem"));
            File.WriteAllText(paths.Item1, cert.ExportCertificatePem());
            File.WriteAllText(paths.Item2, key);
            File.WriteAllText(paths.Item3, cert.ExportCertificatePem() + "\n" + key);
            return paths;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Dir, recursive: true);
            }
            catch (IOException)
            {
                // 一時フォルダなので、消せなくても困らない
            }
        }
    }

    static KeyRingCerts? From(bool required, params (string, string)[] vars)
    {
        var map = vars.ToDictionary(v => v.Item1, v => v.Item2);
        return KeyRingCerts.From(n => map.GetValueOrDefault(n), required);
    }

    static IDataProtector Protector(string keys, KeyRingCerts? certs)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNorenDataProtection(keys, certs);
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
    }

    [TestMethod]
    public void 証明書で包んだ鍵の束に平文の鍵が無く_古い証明書を入れれば替えたあとも読める()
    {
        using var t = new Temp();
        var a = t.Cert("a");
        var b = t.Cert("b");
        var keys = Path.Combine(t.Dir, "keys");
        var secret = Protector(keys, From(false, ("DATAPROTECTION_CERT_PATH", a.Cert), ("DATAPROTECTION_KEY_PATH", a.Key))).Protect("値");

        var xml = string.Concat(Directory.GetFiles(keys, "*.xml").Select(File.ReadAllText));
        Assert.Contains("EncryptedData", xml);
        Assert.DoesNotContain("<value>", xml);

        var rotated = From(false, ("DATAPROTECTION_CERT_PATH", b.Cert), ("DATAPROTECTION_KEY_PATH", b.Key), ("DATAPROTECTION_OLD_CERTS", a.Both));
        Assert.AreEqual("値", Protector(keys, rotated).Unprotect(secret));
        var withoutOld = From(false, ("DATAPROTECTION_CERT_PATH", b.Cert), ("DATAPROTECTION_KEY_PATH", b.Key));
        Assert.Throws<CryptographicException>(() => Protector(keys, withoutOld).Unprotect(secret));
    }

    [TestMethod]
    public void 包まずに置いてある鍵も証明書を入れたあと読める()
    {
        using var t = new Temp();
        var a = t.Cert("a");
        var keys = Path.Combine(t.Dir, "keys");
        var secret = Protector(keys, null).Protect("値");
        Assert.AreEqual("値", Protector(keys, From(false, ("DATAPROTECTION_CERT_PATH", a.Cert), ("DATAPROTECTION_KEY_PATH", a.Key))).Unprotect(secret));
    }

    [TestMethod]
    public void 設定の誤りでは起動しない()
    {
        using var t = new Temp();
        var a = t.Cert("a");
        var b = t.Cert("b");
        var ec = t.Cert("ec", ecdsa: true);
        Assert.IsNull(From(false));
        Assert.Throws<InvalidOperationException>(() => From(true));
        Assert.Throws<InvalidOperationException>(() => From(false, ("DATAPROTECTION_CERT_PATH", a.Cert)));
        Assert.Throws<InvalidOperationException>(() => From(false, ("DATAPROTECTION_KEY_PATH", a.Key)));
        Assert.Throws<InvalidOperationException>(() => From(false, ("DATAPROTECTION_OLD_CERTS", a.Both)));
        Assert.Throws<InvalidOperationException>(() => From(false, ("DATAPROTECTION_CERT_PATH", a.Cert), ("DATAPROTECTION_KEY_PATH", b.Key)));
        Assert.Throws<InvalidOperationException>(() => From(false, ("DATAPROTECTION_CERT_PATH", ec.Cert), ("DATAPROTECTION_KEY_PATH", ec.Key)));
        Assert.Throws<InvalidOperationException>(() => From(false, ("DATAPROTECTION_CERT_PATH", a.Cert), ("DATAPROTECTION_KEY_PATH", Path.Combine(t.Dir, "none.key"))));
        // 古いものは秘密鍵も 1 つの PEM に要る
        Assert.Throws<InvalidOperationException>(() => From(false, ("DATAPROTECTION_CERT_PATH", a.Cert), ("DATAPROTECTION_KEY_PATH", a.Key), ("DATAPROTECTION_OLD_CERTS", b.Cert)));
        Assert.AreEqual(1, From(true, ("DATAPROTECTION_CERT_PATH", a.Cert), ("DATAPROTECTION_KEY_PATH", a.Key), ("DATAPROTECTION_OLD_CERTS", $"{b.Both}; "))!.Old.Count);
    }
}
