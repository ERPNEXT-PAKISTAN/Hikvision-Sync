using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace HikvisionSync.Core;

public sealed record HikvisionCertificateInfo(string Subject, string Issuer, DateTime NotBeforeUtc,
    DateTime NotAfterUtc, string Sha256Fingerprint);

public static class HikvisionCertificateTrust
{
    public static async Task<HikvisionCertificateInfo> ReadHttpsCertificateAsync(
        string deviceHost, CancellationToken cancellationToken)
    {
        var uri = Uri.TryCreate(deviceHost, UriKind.Absolute, out var absolute) &&
                  absolute.Scheme is "http" or "https"
            ? absolute
            : new Uri($"https://{deviceHost.Trim().TrimEnd('/')}");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(uri.Host, uri.IsDefaultPort ? 443 : uri.Port, cancellationToken);
        X509Certificate2? captured = null;
        using (var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                   (_, certificate, _, _) =>
                   {
                       if (certificate is not null) captured = new X509Certificate2(certificate);
                       // This connection only reads the certificate. No HTTP request or credentials are sent.
                       return certificate is not null;
                   }))
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, cancellationToken);
        }
        using (captured ?? throw new AuthenticationException("The device did not present an HTTPS certificate."))
        {
            return new HikvisionCertificateInfo(captured.Subject, captured.Issuer,
                captured.NotBefore.ToUniversalTime(), captured.NotAfter.ToUniversalTime(),
                ComputeSha256Fingerprint(captured));
        }
    }

    public static string ComputeSha256Fingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    public static bool FingerprintMatches(X509Certificate certificate, string? configuredFingerprint)
    {
        if (string.IsNullOrWhiteSpace(configuredFingerprint)) return false;
        var expected = new string(configuredFingerprint.Where(Uri.IsHexDigit).ToArray());
        if (expected.Length != 64) return false;
        var actual = ComputeSha256Fingerprint(certificate);
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual));
    }

    public static bool IsValidForDevicePin(X509Certificate? certificate, X509Chain? chain,
        SslPolicyErrors errors, string? configuredFingerprint, DateTime utcNow)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null || chain is null || !FingerprintMatches(certificate, configuredFingerprint)) return false;
        using var certificate2 = new X509Certificate2(certificate);
        if (utcNow < certificate2.NotBefore.ToUniversalTime() || utcNow > certificate2.NotAfter.ToUniversalTime()) return false;
        var allowedErrors = SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors;
        if ((errors & ~allowedErrors) != 0) return false;
        return chain.ChainStatus.All(status => status.Status is X509ChainStatusFlags.NoError or
            X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain);
    }
}
