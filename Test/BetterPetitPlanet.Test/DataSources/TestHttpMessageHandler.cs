using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.Test.DataSources;

internal sealed class TestHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
    private int _inFlight;
    private int _maxConcurrent;

    public ConcurrentQueue<RecordedHttpRequest> Requests { get; } = new();
    public int MaxConcurrentRequests => Volatile.Read(ref _maxConcurrent);

    public TestHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : this((req, _) => Task.FromResult(responder(req)))
    {
    }

    public TestHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder ?? throw new ArgumentNullException(nameof(responder));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int current = Interlocked.Increment(ref _inFlight);
        UpdateMaxConcurrent(current);

        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
            {
                headers[h.Key] = string.Join(", ", h.Value);
            }

            Requests.Enqueue(new RecordedHttpRequest(
                request.Method,
                request.RequestUri?.ToString() ?? string.Empty,
                headers));

            return await _responder(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    public static HttpResponseMessage HtmlResponse(string html, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };
    }

    private void UpdateMaxConcurrent(int current)
    {
        int snapshot;
        while (current > (snapshot = Volatile.Read(ref _maxConcurrent)))
        {
            if (Interlocked.CompareExchange(ref _maxConcurrent, current, snapshot) == snapshot)
            {
                break;
            }
        }
    }
}

internal sealed record RecordedHttpRequest(
    HttpMethod Method,
    string Url,
    IReadOnlyDictionary<string, string> Headers);
