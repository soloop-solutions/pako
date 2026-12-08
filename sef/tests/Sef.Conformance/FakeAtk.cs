using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Sef.Conformance;

public sealed class MutableClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public DateTime UtcNow => Now.UtcDateTime;

    public override DateTimeOffset GetUtcNow() => Now;

    public static MutableClock StartingNow() => new(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero));
}

public sealed class FakeAtk : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, int> _callsByDetails = new();
    private readonly ConcurrentQueue<string> _order = new();
    private int _calls;

    public int Calls => _calls;

    public IReadOnlyList<string> SentDetails => _order.ToList();

    public TimeSpan Delay { get; set; }

    public Func<int, HttpResponseMessage> Respond { get; set; } = Accept;

    public Func<string, int, HttpResponseMessage>? RespondFor { get; set; }

    public Func<string, Task>? OnSend { get; set; }

    public int CallsFor(string details) => _callsByDetails.GetValueOrDefault(details);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        var details = JsonDocument.Parse(body).RootElement.GetProperty("details").GetString()!;
        _callsByDetails.AddOrUpdate(details, 1, (_, n) => n + 1);
        _order.Enqueue(details);
        var n = Interlocked.Increment(ref _calls);
        var hook = OnSend;
        if (hook is not null) await hook(details);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
        return RespondFor is { } respondFor ? respondFor(details, n) : Respond(n);
    }

    public static HttpResponseMessage Accept(int n) => Json(HttpStatusCode.OK, "{\"message\":\"ok\",\"transaction_id\":" + (5000 + n) + "}");

    public static HttpResponseMessage Reject(string error) => Json(HttpStatusCode.BadRequest, "{\"error\":\"" + error + "\"}");

    public static HttpResponseMessage Status(int status, string body = "{\"error\":\"refused\"}") => Json((HttpStatusCode)status, body);

    public static HttpResponseMessage Unavailable() => Json(HttpStatusCode.ServiceUnavailable, "{\"error\":\"down\"}");

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
