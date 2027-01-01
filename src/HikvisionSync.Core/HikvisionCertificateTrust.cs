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
        => GetDevicePinRejectionReason(certificate, chain, errors, configuredFingerprint, utcNow) is null;

    public static string? GetDevicePinRejectionReason(X509Certificate? certificate, X509Chain? chain,
        SslPolicyErrors errors, string? configuredFingerprint, DateTime utcNow)
    {
        if (errors == SslPolicyErrors.None) return null;
        if (certificate is null) return "the device did not provide a certificate";
        if (string.IsNullOrWhiteSpace(configuredFingerprint))
            return "no HTTPS certificate fingerprint is trusted for this device; use Read + Trust HTTPS Certificate";
        if (!FingerprintMatches(certificate, configuredFingerprint))
            return $"certificate fingerprint does not match the saved pin (received {ComputeSha256Fingerprint(certificate)})";
        using var certificate2 = new X509Certificate2(certificate);
        if (utcNow < certificate2.NotBefore.ToUniversalTime() || utcNow > certificate2.NotAfter.ToUniversalTime())
            return "the pinned certificate is outside its validity dates";
        var allowedErrors = SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors;
        if ((errors & ~allowedErrors) != 0) return $"TLS reported unsupported certificate errors: {errors}";
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) && chain is null)
            return "Windows did not provide the certificate chain for validation";
        var rejectedStatuses = X509ChainStatusFlags.Revoked | X509ChainStatusFlags.NotTimeValid |
                               X509ChainStatusFlags.NotSignatureValid | X509ChainStatusFlags.NotValidForUsage |
                               X509ChainStatusFlags.InvalidBasicConstraints | X509ChainStatusFlags.HasWeakSignature |
                               X509ChainStatusFlags.ExplicitDistrust;
        var badStatus = chain?.ChainStatus.Where(status => (status.Status & rejectedStatuses) != 0)
            .Select(status => (X509ChainStatus?)status).FirstOrDefault();
        if (badStatus.HasValue)
            return $"certificate chain has a hard validation failure: {badStatus.Value.Status} ({badStatus.Value.StatusInformation.Trim()})";
        return null;
    }
}
