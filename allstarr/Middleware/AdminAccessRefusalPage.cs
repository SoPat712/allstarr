using System.Globalization;
using System.Net;
using allstarr.Services.Admin;

namespace allstarr.Middleware;

/// <summary>
/// What a browser sees when the dashboard refuses its address: who was refused and the ways to be let in.
/// The page says nothing about the installation; the visitor learns only their own address.
/// </summary>
public static class AdminAccessRefusalPage
{
    /// <summary>The path both forms post to, relative to the page so a dashboard prefix is kept.</summary>
    public const string FormPath = "dashboard-access";
    public const string StepField = "step";
    public const string WriteStep = "write";
    public const string CodeField = "code";

    /// <param name="CodeTimeLeft">How long the unused code in the log still works; null when none is waiting.</param>
    /// <param name="CodeRefused">The code just entered did not work.</param>
    public readonly record struct AccessCodeOffer(TimeSpan? CodeTimeLeft, bool CodeRefused = false);

    public static string Render(
        IPAddress remote,
        IReadOnlyCollection<IPNetwork> containerNetworks,
        AccessCodeOffer? accessCode = null)
    {
        var address = WebUtility.HtmlEncode(remote.ToString());
        var subnet = AdminNetworkBindingPolicy.SuggestTrustedSubnet(remote, containerNetworks);
        var throughDocker = containerNetworks.Any(network => network.Contains(remote));
        var steps = subnet == null
            ? "<p>This address is on the public internet. Do not open the dashboard to it. Reach Allstarr over your " +
              "home network or a VPN instead.</p>"
            : (accessCode is { } offer ? AccessCodeSteps(offer) : "") +
              $"<h2>{(accessCode == null ? "To allow it" : "Or allow a whole network")}</h2>" +
              "<ol><li>Open the <code>.env</code> file beside your compose file. " +
              "In Portainer or Unraid, open the container's variables instead.</li>" +
              "<li>Set these two lines. If <code>ADMIN_TRUSTED_SUBNETS</code> already lists a network, add this one " +
              $"after a comma.<pre>ADMIN_BIND_ANY_IP=true\nADMIN_TRUSTED_SUBNETS={WebUtility.HtmlEncode(subnet)}</pre></li>" +
              "<li>Restart Allstarr with <code>docker compose up -d</code>, then reload this page.</li></ol>" +
              (throughDocker
                  ? "<p>Allstarr sees this request coming from Docker's own network. That is the case when you browse " +
                    "on the computer that runs Docker. On Synology, Docker Desktop and rootless Docker it is the case " +
                    "for every computer, so allowing this network allows everyone who can reach port 5275.</p>"
                  : "") +
              "<p>List only networks you trust: every computer on them can reach the sign-in page.</p>";
        return "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><meta name=\"robots\" content=\"noindex\">" +
            "<title>Allstarr dashboard is not open to this computer</title><style>" +
            "body{margin:0;padding:2rem 1rem;background:#f7f5fa;color:#1d1b20;font:1rem/1.5 system-ui,sans-serif}" +
            "main{max-width:40rem;margin:0 auto}h1{font-size:1.5rem;line-height:1.25}h2{font-size:1.125rem;margin-top:2rem}" +
            "pre,code{font-family:ui-monospace,monospace;font-size:.9375rem}" +
            "pre{padding:.75rem 1rem;border-radius:.5rem;background:#e8e2f0;overflow-x:auto}li{margin:.5rem 0}" +
            ".command{white-space:pre-wrap;overflow-wrap:anywhere}" +
            "form{display:flex;flex-wrap:wrap;align-items:center;gap:.5rem;margin:.25rem 0}" +
            "label{flex-basis:100%;font-weight:600}" +
            "input,button{box-sizing:border-box;min-height:2.75rem;padding:.5rem 1rem;border-radius:.5rem;font:inherit}" +
            "input{flex:1 1 12rem;min-width:0;border:1px solid #79747e;background:#fff;color:inherit;" +
            "font-family:ui-monospace,monospace;text-transform:uppercase}" +
            "button{border:0;background:#65558f;color:#fff;font-weight:600;cursor:pointer}" +
            "input:focus-visible,button:focus-visible{outline:3px solid #65558f;outline-offset:2px}" +
            ".problem{padding:.75rem 1rem;border-radius:.5rem;background:#f9dedc;color:#410e0b}" +
            "@media (prefers-color-scheme:dark){body{background:#141218;color:#e6e0e9}pre{background:#2b2930}" +
            "input{border-color:#938f99;background:#211f26}button{background:#d0bcff;color:#381e72}" +
            "input:focus-visible,button:focus-visible{outline-color:#d0bcff}.problem{background:#8c1d18;color:#f9dedc}}" +
            "</style></head><body><main><h1>The Allstarr dashboard is not open to this computer</h1>" +
            $"<p>Your request came from <code>{address}</code>. The dashboard answers only the computers it has been " +
            "told to trust. Music apps are not affected.</p>" + steps + "</main></body></html>";
    }

    private static string AccessCodeSteps(AccessCodeOffer offer)
    {
        var codeMinutes = (int)DashboardAccess.CodeLifetime.TotalMinutes;
        var write = offer.CodeTimeLeft is { } left
            ? "An access code is waiting in Allstarr's log. It works once, for " +
              $"{Minutes(Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)))} more."
            : $"<form method=\"post\" action=\"{FormPath}\"><input type=\"hidden\" name=\"{StepField}\" value=\"{WriteStep}\">" +
              "<button>Write an access code to the log</button></form>" +
              $"The code works once, for {Minutes(codeMinutes)}.";
        return (offer.CodeRefused
                ? "<p class=\"problem\" role=\"alert\">That code did not work. A code works once, for " +
                  $"{Minutes(codeMinutes)}. Check it against the log, or write a new one once this one has run out.</p>"
                : "") +
            "<h2>Open it from this browser</h2><p>Anyone who can read Allstarr's log can let one browser in.</p>" +
            $"<ol><li>{write}</li>" +
            "<li>Read the code on the computer that runs Docker, in the folder with your compose file:" +
            $"<pre class=\"command\">docker compose logs --since {codeMinutes + 5}m allstarr | grep -o '\"AccessCode\":\"[^\"]*\"' | tail -n 1</pre>" +
            "In Portainer, Unraid or Synology, open the container's log and look for <code>AccessCode</code>.</li>" +
            $"<li><form method=\"post\" action=\"{FormPath}\"><label for=\"code\">Access code</label>" +
            $"<input id=\"code\" name=\"{CodeField}\" required maxlength=\"40\" autocomplete=\"off\" autocapitalize=\"characters\" " +
            "spellcheck=\"false\"><button>Open the dashboard</button></form></li></ol>" +
            $"<p>This browser then stays allowed for {(int)DashboardAccess.PassLifetime.TotalDays} days, and you sign in " +
            "as usual. Every other browser stays refused.</p>";
    }

    private static string Minutes(int count) =>
        count == 1 ? "1 minute" : count.ToString(CultureInfo.InvariantCulture) + " minutes";
}
