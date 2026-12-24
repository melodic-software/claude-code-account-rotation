using System.Net;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

internal sealed class RecordingHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _responses = new(responses.Select(static r => (Func<HttpResponseMessage>)(() => r)));

    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string?> Bodies { get; } = [];

    public void Enqueue(HttpResponseMessage response) => _responses.Enqueue(() => response);

    public void EnqueueJson(HttpStatusCode status, string body) => _responses.Enqueue(() => Json(status, body));

    public TaskCompletionSource? RequestReceived { get; set; }

    public Task? Hold { get; set; }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
        RequestReceived?.TrySetResult();
        if (Hold is Task hold)
        {
            await hold.WaitAsync(cancellationToken);
        }

        return _responses.Count > 0
            ? _responses.Dequeue()()
            : throw new InvalidOperationException("The adapter sent " + (Requests.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) + " requests but the script held fewer responses.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (HttpRequestMessage request in Requests)
            {
                request.Dispose();
            }
        }

        base.Dispose(disposing);
    }
}
