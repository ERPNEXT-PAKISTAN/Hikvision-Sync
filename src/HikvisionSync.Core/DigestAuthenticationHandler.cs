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
        => await SendDigestAsync(request, cancellationToken, staleRetries: 0);

    private async Task<HttpResponseMessage> SendDigestAsync(
        HttpRequestMessage request, CancellationToken cancellationToken, int staleRetries)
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
        var qopOptions = parameters.TryGetValue("qop", out var qopValue)
            ? qopValue.Trim('"').Split(',').Select(x => x.Trim()).ToArray() : [];
        if (qopOptions.Length > 0 && !qopOptions.Contains("auth", StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Device Digest challenge does not support the required auth quality of protection.");
        var qop = qopOptions.Length == 0 ? "" : "auth";
        if (!parameters.TryGetValue("realm", out var realmValue) ||
            !parameters.TryGetValue("nonce", out var nonceValue))
            throw new InvalidOperationException("Device returned an incomplete HTTP Digest challenge.");
        var realm = realmValue.Trim('"');
        var nonce = nonceValue.Trim('"');

        var algorithm = parameters.TryGetValue("algorithm", out var algorithmValue)
            ? algorithmValue.Trim('"') : "MD5";
        var supportedAlgorithm = new[] { "MD5", "MD5-sess", "SHA-256", "SHA-256-sess" }
            .FirstOrDefault(candidate => candidate.Equals(algorithm, StringComparison.OrdinalIgnoreCase));
        if (supportedAlgorithm is null)
            throw new InvalidOperationException($"Device advertised unsupported HTTP Digest algorithm '{algorithm}'.");
        algorithm = supportedAlgorithm;
        var ha1 = Hash($"{_username}:{realm}:{_password}", algorithm);
        if (algorithm.EndsWith("-sess", StringComparison.OrdinalIgnoreCase))
            ha1 = Hash($"{ha1}:{nonce}:{cnonce}", algorithm);
        var ha2 = Hash($"{request.Method}:{uri.PathAndQuery}", algorithm);
        var responseHash = string.IsNullOrEmpty(qop)
            ? Hash($"{ha1}:{nonce}:{ha2}", algorithm)
            : Hash($"{ha1}:{nonce}:{nc}:{cnonce}:{qop}:{ha2}", algorithm);

        var header = $"Digest username=\"{_username}\", realm=\"{realm}\", nonce=\"{nonce}\", " +
                     $"uri=\"{uri.PathAndQuery}\", response=\"{responseHash}\", algorithm={algorithm}";
        if (!string.IsNullOrEmpty(qop))
            header += $", qop={qop}, nc={nc}, cnonce=\"{cnonce}\"";
        if (parameters.TryGetValue("opaque", out var opaque))
            header += $", opaque={opaque}";

        var retry = await CloneRequestAsync(request);
        retry.Headers.TryAddWithoutValidation("Authorization", header);
        first.Dispose();
        var authenticatedResponse = await base.SendAsync(retry, cancellationToken);
        if (authenticatedResponse.StatusCode == HttpStatusCode.Unauthorized && staleRetries == 0 &&
            authenticatedResponse.Headers.WwwAuthenticate.FirstOrDefault(x =>
                x.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase))?.Parameter is { } staleChallenge &&
            ParseChallenge(staleChallenge).TryGetValue("stale", out var stale) &&
            stale.Trim('"').Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            authenticatedResponse.Dispose();
            return await SendDigestAsync(request, cancellationToken, staleRetries + 1);
        }
        return authenticatedResponse;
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
        var pairs = new List<string>();
        var start = 0;
        var quoted = false;
        for (var index = 0; index < challenge.Length; index++)
        {
            if (challenge[index] == '"' && (index == 0 || challenge[index - 1] != '\\')) quoted = !quoted;
            if (challenge[index] == ',' && !quoted)
            {
                pairs.Add(challenge[start..index]);
                start = index + 1;
            }
        }
        pairs.Add(challenge[start..]);
        foreach (var pair in pairs)
        {
            var separator = pair.IndexOf('=');
            if (separator > 0)
                result[pair[..separator].Trim()] = pair[(separator + 1)..].Trim();
        }
        return result;
    }

    private static string Hash(string input, string algorithm)
    {
        var inputBytes = Encoding.UTF8.GetBytes(input);
        var bytes = algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase)
            ? System.Security.Cryptography.SHA256.HashData(inputBytes)
            : MD5.HashData(inputBytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
