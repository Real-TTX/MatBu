using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// The certificate the receiver shows. Proxmox does not check who issued it but compares its fingerprint, which stands in the settings of the storage: it must
/// stay the same for years, over updates and restarts. RSA 2048, because every version of the Proxmox clients can handle it.
/// </summary>
public static class ProxmoxCertificate
{
    private const int Years = 20;

    public static X509Certificate2 Create(DateTimeOffset now)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=MatBu", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("matbu");
        request.CertificateExtensions.Add(names.Build());
        // A Proxmox host whose clock is a little behind must accept it as well.
        using var certificate = request.CreateSelfSigned(now.AddDays(-2), now.AddYears(Years));
        return WithUsableKey(certificate);
    }

    /// <summary>Certificate and private key as PEM in one file only MatBu can read; written completely or not at all.</summary>
    public static void Save(X509Certificate2 certificate, string path)
    {
        using var key = certificate.GetRSAPrivateKey() ?? throw new InvalidOperationException("The certificate has no private key.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var partial = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var file = new FileStream(partial, options))
            {
                file.Write(System.Text.Encoding.ASCII.GetBytes(certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem() + "\n"));
                file.Flush(flushToDisk: true);
            }
            File.Move(partial, path, overwrite: true);
            // Lost, it would be made again with another fingerprint, and Proxmox would refuse it.
            Repository.PosixFile.FlushFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);
        }
        finally { File.Delete(partial); }
    }

    public static X509Certificate2 Load(string path)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPemFile(path);
            return WithUsableKey(certificate);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            // A new one would have another fingerprint and cut off every Proxmox host without a word.
            throw new InvalidDataException($"Das Zertifikat des Proxmox-Empfängers in '{path}' ist beschädigt. Bitte die Datei aus einer Sicherung zurückholen. Wird sie gelöscht, legt MatBu ein neues an und der Fingerabdruck muss in jedem Proxmox-Storage neu eingetragen werden.", ex);
        }
    }

    /// <summary>The certificate of this file; when there is none yet, a new one is made and stored there.</summary>
    public static X509Certificate2 LoadOrCreate(string path, DateTimeOffset now)
    {
        if (File.Exists(path)) return Load(path);
        var certificate = Create(now);
        Save(certificate, path);
        return certificate;
    }

    /// <summary>SHA-256 as Proxmox writes it: "aa:bb:…".</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        string.Join(':', SHA256.HashData(certificate.RawData).Select(value => value.ToString("x2")));

    public static bool IsFingerprint(string text) => text.Split(':') is { Length: 32 } parts && parts.All(part => part.Length == 2 && part.All(char.IsAsciiHexDigitLower));

    /// <summary>Windows cannot use a key for TLS that exists only in memory of the certificate object; a detour over PKCS#12 helps on every system.</summary>
    private static X509Certificate2 WithUsableKey(X509Certificate2 certificate) =>
        X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
}
