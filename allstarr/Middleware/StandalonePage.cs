using System.Net;

namespace allstarr.Middleware;

/// <summary>
/// The page a browser gets where the dashboard itself can't answer: one column in the dashboard's colors, light or dark,
/// with nothing to load. Callers encode what they put into <c>body</c>.
/// </summary>
public static class StandalonePage
{
    public static string Render(string title, string heading, string body) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
        "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><meta name=\"robots\" content=\"noindex\">" +
        $"<title>{WebUtility.HtmlEncode(title)}</title><style>{Style}</style></head>" +
        $"<body><main><h1>{WebUtility.HtmlEncode(heading)}</h1>{body}</main></body></html>";

    private const string Style =
        "body{margin:0;padding:2rem 1rem;background:#f7f5fa;color:#1d1b20;font:1rem/1.5 system-ui,sans-serif}" +
        "main{max-width:40rem;margin:0 auto}h1{font-size:1.5rem;line-height:1.25}h2{font-size:1.125rem;margin-top:2rem}" +
        "a{color:#65558f}pre,code{font-family:ui-monospace,monospace;font-size:.9375rem}" +
        "pre{padding:.75rem 1rem;border-radius:.5rem;background:#e8e2f0;overflow-x:auto}li{margin:.5rem 0}" +
        ".command{white-space:pre-wrap;overflow-wrap:anywhere}" +
        "form{display:flex;flex-wrap:wrap;align-items:center;gap:.5rem;margin:.25rem 0}" +
        "label{flex-basis:100%;font-weight:600}" +
        "input,button{box-sizing:border-box;min-height:2.75rem;padding:.5rem 1rem;border-radius:.5rem;font:inherit}" +
        "input{flex:1 1 12rem;min-width:0;border:1px solid #79747e;background:#fff;color:inherit;" +
        "font-family:ui-monospace,monospace;text-transform:uppercase}" +
        "button{border:0;background:#65558f;color:#fff;font-weight:600;cursor:pointer}" +
        "input:focus-visible,button:focus-visible,a:focus-visible{outline:3px solid #65558f;outline-offset:2px}" +
        ".problem{padding:.75rem 1rem;border-radius:.5rem;background:#f9dedc;color:#410e0b}" +
        "@media (prefers-color-scheme:dark){body{background:#141218;color:#e6e0e9}a{color:#d0bcff}pre{background:#2b2930}" +
        "input{border-color:#938f99;background:#211f26}button{background:#d0bcff;color:#381e72}" +
        "input:focus-visible,button:focus-visible,a:focus-visible{outline-color:#d0bcff}.problem{background:#8c1d18;color:#f9dedc}}";
}
