using System.Net.Http;
using Microsoft.Extensions.Http;

namespace HikvisionSync.Windows;

internal sealed class HttpClientFactoryStub : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}
