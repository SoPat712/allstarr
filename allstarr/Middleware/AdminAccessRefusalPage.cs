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
        return StandalonePage.Render("Allstarr dashboard is not open to this computer",
            "The Allstarr dashboard is not open to this computer",
            $"<p>Your request came from <code>{address}</code>. The dashboard answers only the computers it has been " +
            "told to trust. Music apps are not affected.</p>" + steps);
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
