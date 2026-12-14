using System.Text;
using System.Text.Encodings.Web;

namespace AgentSupport.Web;

/// <summary>
/// The service's own pages (the about page, the demo): plain HTML with one same-origin stylesheet and one same-origin
/// script, and a policy that allows nothing else, so an operator's strict edge policy holds too.
/// </summary>
internal static class Html
{
    /// <summary>Nothing inline and nothing from another host: one stylesheet, one script, images and form posts here.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self'; connect-src 'self'; " +
        "form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

    public static string H(string? text) => HtmlEncoder.Default.Encode(text ?? "");

    /// <summary>An href that is safe to print: absolute http(s) or mailto, or a path on this host. Anything else is null.</summary>
    public static string? SafeHref(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        // Browsers drop tab, CR and LF inside a URL, so "/\t/host" would read as "//host": no control character at all.
        if (url.Any(char.IsControl)) return null;
        // A path on this host. "//" and "/\" (which browsers read as "//") lead to another host, so any backslash is refused.
        if (url.StartsWith('/')) return url.StartsWith("//", StringComparison.Ordinal) || url.Contains('\\') ? null : url;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" or "mailto" ? u.AbsoluteUri : null;
    }

    /// <summary>A whole page: the head (title, description, extra meta), then the body as given.</summary>
    public static string Page(string title, string description, string body, string? extraHead = null, string bodyClass = "")
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("<meta name=\"color-scheme\" content=\"light dark\">\n")
            .Append("<title>").Append(H(title)).Append("</title>\n")
            .Append("<meta name=\"description\" content=\"").Append(H(description)).Append("\">\n")
            .Append(extraHead)
            .Append("<link rel=\"icon\" href=\"/assets/icon.svg\" type=\"image/svg+xml\">\n")
            .Append("<link rel=\"stylesheet\" href=\"/assets/site.css\">\n")
            .Append("<script src=\"/assets/site.js\" defer></script>\n")
            .Append("</head>\n<body")
            .Append(bodyClass.Length > 0 ? $" class=\"{H(bodyClass)}\"" : "")
            .Append(">\n").Append(body).Append("\n</body>\n</html>\n");
        return sb.ToString();
    }

    /// <summary>The theme switch: shown by the script (it does nothing without one); the page follows the visitor's setting either way.</summary>
    public const string ThemeSwitch =
        "<button type=\"button\" class=\"theme-switch\" data-theme-toggle hidden aria-label=\"Switch light or dark\">" +
        "<span aria-hidden=\"true\">◐</span><span class=\"label\"> Theme</span></button>";

    /// <summary>Writes a page with the headers every one of the service's pages carries.</summary>
    public static IResult Result(string html, int status = StatusCodes.Status200OK) => new HtmlResult(html, status, ContentSecurityPolicy);

    /// <summary>A page under <paramref name="policy"/> instead of the default (the console's, which may also post to the bucket).</summary>
    public static IResult Result(string html, int status, string policy) => new HtmlResult(html, status, policy);

    /// <summary>
    /// The default policy, letting the page also send to <paramref name="origin"/> (fetch and form posts) and show images
    /// from it: the console's browser upload goes straight to the attachment bucket, and an attached picture is shown
    /// from its signed address there. Null keeps the default.
    /// </summary>
    public static string PolicyAllowing(string? origin) => origin is null
        ? ContentSecurityPolicy
        : ContentSecurityPolicy.Replace("connect-src 'self';", $"connect-src 'self' {origin};", StringComparison.Ordinal)
            .Replace("img-src 'self';", $"img-src 'self' {origin};", StringComparison.Ordinal)
            .Replace("form-action 'self';", $"form-action 'self' {origin};", StringComparison.Ordinal);

    public static void ApplyHeaders(HttpResponse response) => ApplyHeaders(response, ContentSecurityPolicy);

    public static void ApplyHeaders(HttpResponse response, string policy)
    {
        response.Headers.ContentSecurityPolicy = policy;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private sealed class HtmlResult(string html, int status, string policy) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "text/html; charset=utf-8";
            ApplyHeaders(context.Response, policy);
            return context.Response.WriteAsync(html, context.RequestAborted);
        }
    }

    /// <summary>"3 hours ago", "2 days ago": the sample's times, relative to now.</summary>
    public static string Ago(double hours) => hours switch
    {
        < 1 => $"{Math.Max(1, (int)Math.Round(hours * 60))} min ago",
        < 2 => "1 hour ago",
        < 24 => $"{(int)hours} hours ago",
        < 48 => "yesterday",
        < 24 * 14 => $"{(int)(hours / 24)} days ago",
        _ => $"{(int)(hours / (24 * 7))} weeks ago",
    };
}
