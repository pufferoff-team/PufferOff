using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PufferOff.Core;

/// <summary>Let's Encrypt's root certificates, which Android only includes from 7.1.1 (X1) and 14 (X2).</summary>
public sealed record RootCert(string Name, string File, string AndroidHash, string Sha256)
{
    /// <summary>Fingerprints as published by Let's Encrypt. A file that does not match is never sent to a TV.</summary>
    public static readonly RootCert[] All =
    [
        new("ISRG Root X1", "isrgrootx1.pem", "6187b673", "96BCEC06264976F37460779ACF28C5A7CFE8A3C0AAE11A8FFCEE05C0BDDF08C6"),
        new("ISRG Root X2", "isrg-root-x2.pem", "8794b4e3", "69729B8E15A86EFC177A57AFB7171DFC64ADD28C2FCA8CF1507E34453CCB1470"),
    ];

    public byte[] Der()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("cert." + File) ?? throw new FileNotFoundException(File);
        using var r = new StreamReader(s);
        using var c = X509Certificate2.CreateFromPem(r.ReadToEnd());
        if (Convert.ToHexString(SHA256.HashData(c.RawData)) != Sha256) throw new CryptographicException(Name + " does not match its published fingerprint");
        return c.RawData;
    }

    /// <summary>True when text that came from a TV holds exactly this certificate.</summary>
    public bool IsIn(string text)
    {
        var a = text.IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal);
        if (a < 0) return false;
        try
        {
            using var c = X509Certificate2.CreateFromPem(text.AsSpan(a));
            return Convert.ToHexString(SHA256.HashData(c.RawData)) == Sha256;
        }
        catch (CryptographicException) { return false; }
    }
}