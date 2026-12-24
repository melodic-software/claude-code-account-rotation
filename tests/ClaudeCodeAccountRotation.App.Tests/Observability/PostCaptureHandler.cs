using System.Net;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

internal sealed class PostCaptureHandler(Action<Uri, string> onPost) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        onPost(request.RequestUri!, body);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}
