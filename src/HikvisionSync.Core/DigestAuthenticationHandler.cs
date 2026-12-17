using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace HikvisionSync.Core;

public sealed class DigestAuthenticationHandler : HttpClientHandler
{
    private readonly string _username;
    private readonly string _password;

    public DigestAuthenticationHandler(string username, string password)
    {
        _username = username;
        _password = password;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var first = await base.SendAsync(request, cancellationToken);
        if (first.StatusCode != HttpStatusCode.Unauthorized ||
            !first.Headers.WwwAuthenticate.Any(x => x.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase)))
            return first;

        var challengeHeader = first.Headers.WwwAuthenticate
            .First(x => x.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase));
        var challenge = challengeHeader.Parameter ?? "";
        if (string.IsNullOrWhiteSpace(challenge))
            challenge = first.Headers.GetValues("WWW-Authenticate")
                .FirstOrDefault()?
                .Split(' ', 2).ElementAtOrDefault(1) ?? "";
        var parameters = ParseChallenge(challenge);
        var uri = request.RequestUri!;
        var nc = "00000001";
        var cnonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var qop = parameters.TryGetValue("qop", out var qopValue) ? qopValue.Trim('"').Split(',')[0] : "";
        if (!parameters.TryGetValue("realm", out var realmValue) ||
            !parameters.TryGetValue("nonce", out var nonceValue))
            throw new InvalidOperationException("Device returned an incomplete HTTP Digest challenge.");
        var realm = realmValue.Trim('"');
        var nonce = nonceValue.Trim('"');

        var ha1 = Md5Hex($"{_username}:{realm}:{_password}");
        var ha2 = Md5Hex($"{request.Method}:{uri.PathAndQuery}");
        var responseHash = string.IsNullOrEmpty(qop)
            ? Md5Hex($"{ha1}:{nonce}:{ha2}")
            : Md5Hex($"{ha1}:{nonce}:{nc}:{cnonce}:{qop}:{ha2}");

        var header = $"Digest username=\"{_username}\", realm=\"{realm}\", nonce=\"{nonce}\", " +
                     $"uri=\"{uri.PathAndQuery}\", response=\"{responseHash}\"";
        if (!string.IsNullOrEmpty(qop))
            header += $", qop={qop}, nc={nc}, cnonce=\"{cnonce}\"";
        if (parameters.TryGetValue("opaque", out var opaque))
            header += $", opaque={opaque}";

        var retry = await CloneRequestAsync(request);
        retry.Headers.TryAddWithoutValidation("Authorization", header);
        first.Dispose();
        return await base.SendAsync(retry, cancellationToken);
    }

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var header in request.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (request.Content is not null)
        {
            var bytes = await request.Content.ReadAsByteArrayAsync();
            clone.Content = new ByteArrayContent(bytes);
            foreach (var header in request.Content.Headers)
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return clone;
    }

    private static Dictionary<string, string> ParseChallenge(string challenge)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in challenge.Split(','))
        {
            var separator = pair.IndexOf('=');
            if (separator > 0)
                result[pair[..separator].Trim()] = pair[(separator + 1)..].Trim();
        }
        return result;
    }

    private static string Md5Hex(string input)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
