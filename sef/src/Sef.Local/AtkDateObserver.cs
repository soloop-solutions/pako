using Sef.Core.Signing;

namespace Sef.Local;

public sealed class AtkDateObserver(ClockGuard clock) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.Date is { } serverTime) clock.ObserveServerTime(serverTime);
        return response;
    }
}
