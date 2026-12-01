using System.Net;
using allstarr.Services.Admin;

namespace allstarr.Middleware;

/// <summary>
/// What a browser sees when the dashboard refuses its address: who was refused and the lines that allow it.
/// The page says nothing about the installation; the visitor learns only their own address.
/// </summary>
public static class AdminAccessRefusalPage
{
    public static string Render(IPAddress remote, IReadOnlyCollection<IPNetwork> containerNetworks)
    {
        var address = WebUtility.HtmlEncode(remote.ToString());
        var subnet = AdminNetworkBindingPolicy.SuggestTrustedSubnet(remote, containerNetworks);
        var throughDocker = containerNetworks.Any(network => network.Contains(remote));
        var steps = subnet == null
            ? "<p>This address is on the public internet. Do not open the dashboard to it. Reach Allstarr over your " +
              "home network or a VPN instead.</p>"
            : "<h2>To allow it</h2><ol><li>Open the <code>.env</code> file beside your compose file. " +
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
            "main{max-width:40rem;margin:0 auto}h1{font-size:1.5rem;line-height:1.25}h2{font-size:1.125rem}" +
            "pre,code{font-family:ui-monospace,monospace;font-size:.9375rem}" +
            "pre{padding:.75rem 1rem;border-radius:.5rem;background:#e8e2f0;overflow-x:auto}li{margin:.5rem 0}" +
            "@media (prefers-color-scheme:dark){body{background:#141218;color:#e6e0e9}pre{background:#2b2930}}" +
            "</style></head><body><main><h1>The Allstarr dashboard is not open to this computer</h1>" +
            $"<p>Your request came from <code>{address}</code>. The dashboard answers only the computers it has been " +
            "told to trust. Music apps are not affected.</p>" + steps + "</main></body></html>";
    }
}
