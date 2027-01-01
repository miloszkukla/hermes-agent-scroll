using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Hermes.Portal;

public sealed partial class NousPortal
{
    /// <summary>Read the current sign-in's role-filtered balance. No login, scope change or retry.</summary>
    public Task<PortalBillingOverview> GetBillingOverviewAsync(CancellationToken cancellationToken = default) =>
        ReadBillingAsync(false, static (body, current) => new PortalBillingOverview(body, current), cancellationToken);

    /// <summary>Read the current plan separately, on explicit request.</summary>
    public Task<PortalBillingPlan> GetBillingPlanAsync(CancellationToken cancellationToken = default) =>
        ReadBillingAsync(true, static (body, current) => new PortalBillingPlan(body, current), cancellationToken);

    private async Task<T> ReadBillingAsync<T>(bool plan, Func<JsonElement, Func<bool>, T> project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = ActiveSession();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, session.Lifetime, limit.Token);
        Task<(HttpStatusCode Status, JsonElement Body)> pending;
        Func<bool> current;
        lock (_gate)
        {
            CheckCurrent(session);
            if (session.Current is not { } grant || grant.ExpiresAt <= _clock.GetUtcNow() || session.Rotation != null)
                throw new PortalException("billing_unavailable", "A current Nous Portal sign-in is required to read billing.");
            current = BillingCheck(this, grant);
            linked.Token.ThrowIfCancellationRequested();
            pending = FetchBillingAsync(plan, grant.Access, linked.Token);
        }

        (HttpStatusCode status, JsonElement body) reply;
        try { reply = await pending.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            session.Lifetime.ThrowIfCancellationRequested();
            throw PortalException.Unavailable();
        }
        token.ThrowIfCancellationRequested();
        if (!current()) throw new OperationCanceledException("The Nous sign-in changed.");
        if (limit.IsCancellationRequested) throw PortalException.Unavailable();
        if (reply.status == HttpStatusCode.Unauthorized)
            throw new PortalException("billing_unauthorized", "Nous Portal declined this billing read. Sign in again to check.");
        if (reply.status == HttpStatusCode.Forbidden)
            throw new PortalException("billing_forbidden", "Nous Portal does not allow this billing read with the current access.");
        if (reply.status != HttpStatusCode.OK || reply.body.ValueKind != JsonValueKind.Object ||
            Field(reply.body, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new PortalException("billing_unavailable", "Nous Portal billing is unavailable. Try again later.", retryable: true);
        T result;
        try { result = project(reply.body, current); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            throw new PortalException("billing_unavailable", "Nous Portal returned an unreadable billing response.");
        }
        token.ThrowIfCancellationRequested();
        if (!current()) throw new OperationCanceledException("The Nous sign-in changed.");
        return result;
    }

    // A displayed snapshot should neither keep the login alive nor survive its replacement.
    private static Func<bool> BillingCheck(NousPortal portal, Grant grant)
    {
        var owner = new WeakReference<NousPortal>(portal);
        var expected = new WeakReference<Grant>(grant);
        return () =>
        {
            if (!owner.TryGetTarget(out var active) || !expected.TryGetTarget(out var original)) return false;
            lock (active._gate)
                return active._session?.Current == original && original.ExpiresAt > active._clock.GetUtcNow();
        };
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> FetchBillingAsync(bool plan, string access, CancellationToken token)
    {
        const int maxBytes = 65536;
        const string endpoint = PortalUrl + "/api/billing/";
        using var request = new HttpRequestMessage(HttpMethod.Get, plan ? endpoint + "subscription" : endpoint + "state");
        try
        {
            request.Headers.Accept.Add(new("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var response = await _portal.SendAsync(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK) return (response.StatusCode, default);
            if (response.Content.Headers.ContentLength > maxBytes) return default;
            await response.Content.LoadIntoBufferAsync(maxBytes, token).ConfigureAwait(false);
            var data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (data.Length > maxBytes) return default;
            return (response.StatusCode, JsonSerializer.Deserialize<JsonElement>(data, Json));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never project remote errors, request URIs or credential-bearing transport exceptions.
            return default;
        }
        finally { request.Headers.Authorization = null; }
    }
}
