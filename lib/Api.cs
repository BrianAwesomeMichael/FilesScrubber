using System.Text.Json;
using Microsoft.Web.WebView2.Core;

sealed class Api(string root, string reports, string token, ReportActions actions)
{
    static string? art;
    public const string Host = "dumpe.report";
    public const string Origin = "https://" + Host;

    public void Register(CoreWebView2 webView)
    {
        // Virtual-host folder mappings bypass WebResourceRequested on the mapped hostname.
        // Serve the report here as well so existing reports can keep their same-origin /api URLs.
        webView.AddWebResourceRequestedFilter(Origin + "/*",
            CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        webView.WebResourceRequested += async (_, args) =>
        {
            var request = args.Request;
            if (!Uri.TryCreate(request.Uri, UriKind.Absolute, out var uri) || !IsReportOrigin(uri)) return;
            var environment = webView.Environment;
            if (uri.AbsolutePath == "/latest.html")
            {
                args.Response = ReportResponse(environment);
                return;
            }
            if (!uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            {
                args.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                return;
            }

            using var deferral = args.GetDeferral();
            int status;
            string reason;
            object result;
            if (!request.Headers.Contains("X-Token") || request.Headers.GetHeader("X-Token") != token ||
                (request.Headers.Contains("Origin") && request.Headers.GetHeader("Origin") != Origin))
            {
                (status, reason) = (403, "Forbidden");
                result = new { ok = false, error = "Forbidden" };
            }
            else if (request.Method != "POST")
            {
                (status, reason) = (405, "Method Not Allowed");
                result = new { ok = false, error = "Use POST." };
            }
            else
            {
                (status, reason) = (200, "OK");
                try
                {
                    // WebView2 request and response objects belong to the UI thread.
                    string body = "";
                    if (request.Content is { } content)
                    {
                        using var reader = new StreamReader(content);
                        body = reader.ReadToEnd();
                    }
                    result = await Task.Run(() => actions.Invoke(uri.AbsolutePath[5..], body));
                }
                catch (Exception ex)
                {
                    result = new { ok = false, error = ex.Message };
                }
            }

            args.Response = environment.CreateWebResourceResponse(
                new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result)), status, reason,
                "Content-Type: application/json\r\nCache-Control: no-store");
        };
    }

    public static bool IsReportOrigin(Uri uri) => uri.Scheme == "https" && uri.Host == Host && uri.IsDefaultPort;

    CoreWebView2WebResourceResponse ReportResponse(CoreWebView2Environment environment)
    {
        try
        {
            var report = new MemoryStream(BuildReport() ?? File.ReadAllBytes(Path.Combine(reports, "latest.html")));
            return environment.CreateWebResourceResponse(report, 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = new MemoryStream("Couldn't open the report."u8.ToArray());
            return environment.CreateWebResourceResponse(message, 404, "Not Found",
                "Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store");
        }
    }

    // The installed page plus the last scan's data, as FilesScrubber.ps1 writes latest.html, so an update shows
    // its new page right away instead of after the next scan. Null falls back to the saved latest.html.
    // Mirrors the page-building lines in FilesScrubber.ps1 (art from lib\dumpe, data at /*__DATA__*/null): change both
    // together. The art is read once per run of the app.
    byte[]? BuildReport()
    {
        try
        {
            string template = File.ReadAllText(Path.Combine(root, "lib", "report.html"));
            string data = File.ReadAllText(Path.Combine(reports, "latest.json")).Trim();
            if (data.Length == 0 || !template.Contains("/*__DATA__*/null")) return null;
            // A scan may be writing latest.json right now: a half-written file falls back to the saved page.
            using (JsonDocument.Parse(data)) { }
            art ??= ArtJson();
            return System.Text.Encoding.UTF8.GetBytes(template.Replace("/*__ART__*/{}", art)
                .Replace("/*__DATA__*/null", data.Replace("</", @"<\/")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    string ArtJson()
    {
        var items = new Dictionary<string, string>();
        var folder = new DirectoryInfo(Path.Combine(root, "lib", "dumpe"));
        if (!folder.Exists) return "{}";
        foreach (var file in folder.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            string? mime = file.Extension.ToLowerInvariant() switch
            {
                ".webp" => "image/webp", ".png" => "image/png", ".woff2" => "font/woff2", _ => null
            };
            if (mime is null) continue;
            string name = file.Extension.Equals(".woff2", StringComparison.OrdinalIgnoreCase)
                ? "font" : Path.GetFileNameWithoutExtension(file.Name);
            items[name] = $"data:{mime};base64," + Convert.ToBase64String(File.ReadAllBytes(file.FullName));
        }
        return JsonSerializer.Serialize(items);
    }
}
