using System.Net;
using System.Net.Http.Headers;

namespace Hermes.Portal;

public sealed partial class NousPortal
{
    private sealed class InferenceHandler(NousPortal portal, HttpMessageHandler transport, Session? pinned = null) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _transport = new(transport, disposeHandler: pinned == null);
        private int _used;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string models = InferenceBaseUrl + "/models";
            const string chat = InferenceBaseUrl + "/chat/completions";
            var url = request.RequestUri?.AbsoluteUri;
            if (!(request.Method == HttpMethod.Get && url == models && request.Content == null ||
                request.Method == HttpMethod.Post && url == chat && request.Content != null) ||
                request.Headers.Host != null || request.Headers.Contains("Authorization") ||
                request.Headers.Contains("x-api-key") || request.Headers.Contains("x-nous-refresh-token"))
                throw new PortalException("invalid_endpoint", "Use the Nous inference model list or chat endpoint without another key.");

            if (pinned != null && (request.Method != HttpMethod.Post || Interlocked.Exchange(ref _used, 1) != 0))
                throw new PortalException("invalid_endpoint", "A side question allows one chat request.");
            var session = pinned ?? portal.ActiveSession();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime, cancellationToken);
            var token = linked.Token;
            var body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            var grant = await portal.ResolveAsync(session, false, null, token).ConfigureAwait(false);
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                // Keep the bearer off the public request, the returned response and
                // all default headers. Forward only the fields needed for inference.
                using var outbound = new HttpRequestMessage(request.Method, body == null ? models : chat);
                if (body != null)
                {
                    outbound.Content = new ByteArrayContent(body);
                    outbound.Content.Headers.ContentType = new("application/json");
                    if (request.Headers.Accept.Any(h => h.MediaType == "text/event-stream"))
                        outbound.Headers.Accept.Add(new("text/event-stream"));
                }
                outbound.Headers.Accept.Add(new("application/json"));
                outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.Access);
                HttpResponseMessage response;
                try
                {
                    response = await _transport.SendAsync(outbound, token).ConfigureAwait(false);
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }
                catch (Exception)
                {
                    throw new HttpRequestException("Could not reach the Nous inference service.");
                }
                finally { outbound.Headers.Authorization = null; }
                response.RequestMessage = request;
                if (token.IsCancellationRequested)
                {
                    response.Dispose();
                    token.ThrowIfCancellationRequested();
                }
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    response.Dispose();
                    throw new PortalException("unexpected_redirect", "Nous inference returned an unexpected redirect.");
                }
                if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
                response.Dispose();
                if (pinned != null)
                    throw new PortalException("authorization_failed", "The side question was rejected and was not retried.");
                if (attempt != 0) portal.Reject(session, grant);
                // One explicit authentication rejection may be retried. Never repeat
                // a successful stream, a timeout or a disconnected model request.
                grant = await portal.ResolveAsync(session, true, grant, token).ConfigureAwait(false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _transport.Dispose();
            base.Dispose(disposing);
        }
    }
}
