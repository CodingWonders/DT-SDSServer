using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Sds.Core.Networking;

/// <summary>
/// Finds the HTTPS certificate of the server (API) and the Web Console. The certificate is
/// identified by its thumbprint, stored in the application settings (appsettings.json) by
/// New-SdsCertificate.ps1. This file is also compiled into Sds.Web (linked source), so it only
/// depends on the base class library.
/// </summary>
public static class SdsCertificate
{
    /// <summary>
    /// Subject New-SdsCertificate.ps1 gives the certificate. Only used when no thumbprint is
    /// stored yet (a certificate created by an older version of the script).
    /// </summary>
    public const string DefaultSubject = "SDS Server HTTPS";

    /// <summary>
    /// Thumbprint as stored: hex digits only, upper case. Spaces, colons and the invisible
    /// characters the Windows certificate dialog adds when it is copied from there are removed.
    /// </summary>
    public static string? NormalizeThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }

        var hex = new string(thumbprint.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        return hex.Length == 0 ? null : hex;
    }

    /// <summary>
    /// The certificate with the given <paramref name="thumbprint"/>, when it is valid now, is
    /// meant for servers and this process can open its private key, looked up in
    /// LocalMachine\My, then CurrentUser\My. Without a thumbprint: the newest such certificate
    /// with subject CN=<see cref="DefaultSubject"/>. Null when there is none.
    /// </summary>
    public static (X509Certificate2 Certificate, StoreLocation Location)? Find(string? thumbprint)
    {
        thumbprint = NormalizeThumbprint(thumbprint);
        var now = DateTime.Now;
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            using var store = new X509Store(StoreName.My, location);
            try
            {
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            }
            catch (CryptographicException)
            {
                continue;
            }

            var matches = thumbprint is null
                ? store.Certificates.Find(X509FindType.FindBySubjectDistinguishedName, $"CN={DefaultSubject}", validOnly: false)
                : store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            var candidates = matches
                .Where(c => c.NotBefore <= now && now <= c.NotAfter && IsForServers(c))
                .OrderByDescending(c => c.NotAfter);

            foreach (var certificate in candidates)
            {
                if (CanUsePrivateKey(certificate))
                {
                    return (certificate, location);
                }
            }
        }

        return null;
    }

    /// <summary>No EKU extension means any use; otherwise Server Authentication must be listed.</summary>
    private static bool IsForServers(X509Certificate2 certificate)
    {
        var eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        return eku is null || eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1");
    }

    /// <summary>
    /// A LocalMachine key is only readable by administrators and the accounts it was granted
    /// to; a certificate whose key this process cannot open would fail every TLS handshake.
    /// </summary>
    private static bool CanUsePrivateKey(X509Certificate2 certificate)
    {
        try
        {
            using var key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
            return key is not null;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
