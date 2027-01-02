using System.Globalization;
using System.Net;

namespace allstarr.Providers.Extensions;

internal sealed partial class ExtensionSignedSessionClient
{
    private static readonly TimeSpan LongestRefusal = TimeSpan.FromHours(1);
    // A song refused for a few seconds is one too many at the same moment. The next may get through sooner, so only a
    // longer wait keeps songs from being asked for.
    private static readonly TimeSpan LongestBusyWait = TimeSpan.FromSeconds(15);
    // A real refusal is a short message about a handful of routes, and an extension picks its own routes.
    private const int MaximumRefusals = 64;
    private const int MaximumRefusalLength = 16 * 1024;
    private readonly object _refusalGate = new();
    private readonly Dictionary<(string Session, string Route), (DateTimeOffset Until, SignedResponse Answer)> _refusals = [];

    // The service allows each sign-in so many requests at a time, looking things up and playing counted apart. Every
    // request before the time it names is refused as well, so those are answered here with the same refusal.
    private SignedResponse? Refused(SessionRecord record, string method, Uri target)
    {
        if (record.SessionId is not { } session) return null;
        lock (_refusalGate)
        {
            var key = (session, RefusalRoute(method, target).Route);
            if (!_refusals.TryGetValue(key, out var refusal)) return null;
            var left = refusal.Until - _timeProvider.GetUtcNow();
            if (left <= TimeSpan.Zero)
            {
                _refusals.Remove(key);
                return null;
            }
            var seconds = (int)Math.Ceiling(left.TotalSeconds);
            var headers = new Dictionary<string, object>(refusal.Answer.Response.Headers, StringComparer.OrdinalIgnoreCase)
            { ["Retry-After"] = seconds.ToString(CultureInfo.InvariantCulture) };
            ExtensionInvocationBudget.Current?.RecordRefusal(left);
            return new(target, refusal.Answer.Response with { Headers = headers, RetryAfterSeconds = seconds });
        }
    }

    private void NoteAnswer(SessionRecord record, string method, SignedResponse answer, ErrorContract contract)
    {
        var budget = ExtensionInvocationBudget.Current;
        if (answer.StatusCode != HttpStatusCode.TooManyRequests)
        {
            budget?.RecordAnswer();
            return;
        }
        var stated = Math.Max(answer.Response.RetryAfterSeconds, contract.RetryAfterSeconds);
        if (stated <= 0) return;
        var wait = stated >= LongestRefusal.TotalSeconds ? LongestRefusal : TimeSpan.FromSeconds(stated);
        budget?.RecordRefusal(wait);
        var (route, plays) = RefusalRoute(method, answer.Target);
        if (record.SessionId is not { } session || plays && wait <= LongestBusyWait) return;
        if (answer.Response.Body.Length > MaximumRefusalLength) answer = answer with { Response = answer.Response with { Body = "" } };
        var now = _timeProvider.GetUtcNow();
        lock (_refusalGate)
        {
            foreach (var ended in _refusals.Where(item => item.Value.Until <= now).Select(item => item.Key).ToArray()) _refusals.Remove(ended);
            if (_refusals.Count >= MaximumRefusals) _refusals.Remove(_refusals.MinBy(item => item.Value.Until).Key);
            _refusals[(session, route)] = (now + wait, answer);
        }
        if (wait > LongestBusyWait)
            _logSink?.Invoke("information", "session.paused",
                $"The service asked for a pause: for={(plays ? "playing" : "looking up")}; seconds={(int)wait.TotalSeconds}.");
    }

    // "/dl/<service>" and "/tickets" are for playing; anything else looks something up, by service.
    private (string Route, bool Plays) RefusalRoute(string method, Uri target)
    {
        var root = _config.BaseUrl.AbsolutePath.TrimEnd('/') + "/";
        var path = target.AbsolutePath;
        var parts = (path.StartsWith(root, StringComparison.Ordinal) ? path[root.Length..] : path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var route = string.Join('/', parts.Take(parts is ["dl", ..] ? 2 : 1));
        return ($"{method.Trim().ToUpperInvariant()} {target.Authority}/{route}", parts is ["dl" or "tickets", ..]);
    }
}
