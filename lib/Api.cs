using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

sealed class Api(string reports, string token)
{
    public const string Host = "dumpe.report";
    public const string Origin = "https://" + Host;

    public void Register(CoreWebView2 webView)
    {
        // Virtual-host folder mappings bypass WebResourceRequested on the mapped hostname.
        // Serve the report here as well so existing reports can keep their same-origin /api URLs.
        webView.AddWebResourceRequestedFilter(Origin + "/*",
            CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        webView.WebResourceRequested += (_, args) =>
        {
            var request = args.Request;
            if (!Uri.TryCreate(request.Uri, UriKind.Absolute, out var uri) || !IsReportOrigin(uri)) return;
            if (uri.AbsolutePath == "/latest.html")
            {
                args.Response = ReportResponse(webView.Environment);
                return;
            }
            if (!uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            {
                args.Response = webView.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                return;
            }

            int status;
            string reason;
            object result;
            if (!request.Headers.Contains("X-Token") || request.Headers.GetHeader("X-Token") != token)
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
                result = uri.AbsolutePath switch
                {
                    "/api/ping" => new { ok = true },
                    "/api/status" => new { ok = true, scanning = IsScanning(), generated = Generated() },
                    _ => new { ok = false, error = "Not in this version yet." }
                };
            }

            args.Response = webView.Environment.CreateWebResourceResponse(
                new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result)), status, reason,
                "Content-Type: application/json\r\nCache-Control: no-store");
        };
    }

    public static bool IsReportOrigin(Uri uri) => uri.Scheme == "https" && uri.Host == Host && uri.IsDefaultPort;

    CoreWebView2WebResourceResponse ReportResponse(CoreWebView2Environment environment)
    {
        try
        {
            var report = new MemoryStream(File.ReadAllBytes(Path.Combine(reports, "latest.html")));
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

    bool IsScanning()
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(Path.Combine(reports, "scan.lock")).Trim(), out int pid) || pid <= 0)
                return false;
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.StartsWith("powershell", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    string Generated()
    {
        try
        {
            foreach (string line in File.ReadLines(Path.Combine(reports, "status.txt")))
                if (line.StartsWith("generated=", StringComparison.OrdinalIgnoreCase)) return line[10..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "";
    }
}
