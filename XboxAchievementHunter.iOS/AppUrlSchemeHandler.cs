using Foundation;
using WebKit;

namespace XboxAchievementHunter.iOS;

/// <summary>
/// Serves extracted local UI assets over the custom "xah-app://localhost/..." origin
/// so WKWebView gets persistent localStorage, clean fetch() for locale JSON files,
/// and reliable MIME types without file:// CORS restrictions.
/// </summary>
public sealed class AppUrlSchemeHandler : NSObject, IWKUrlSchemeHandler
{
    public const string Scheme = "xah-app";
    public const string StartUrl = "xah-app://localhost/index.html";

    private readonly string _uiAssetsDir;

    public AppUrlSchemeHandler(string uiAssetsDir)
    {
        _uiAssetsDir = Path.GetFullPath(uiAssetsDir);
    }

    public void StartUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
    {
        try
        {
            var nsUrl = urlSchemeTask.Request.Url;
            if (nsUrl == null)
            {
                urlSchemeTask.DidFailWithError(new NSError(NSError.CocoaErrorDomain, 404));
                return;
            }

            var rawPath = (nsUrl.Path ?? "/index.html").TrimStart('/');
            if (string.IsNullOrWhiteSpace(rawPath))
                rawPath = "index.html";

            var decoded = Uri.UnescapeDataString(rawPath).Replace('\\', '/');
            var fullPath = Path.GetFullPath(Path.Combine(_uiAssetsDir, decoded));

            // Guard against path traversal outside _uiAssetsDir
            if (!fullPath.StartsWith(_uiAssetsDir, StringComparison.Ordinal) || !File.Exists(fullPath))
            {
                using var notFoundHeaders = NSDictionary.FromObjectsAndKeys(
                    new NSObject[] { new NSString("text/plain; charset=utf-8"), new NSString("0") },
                    new NSObject[] { new NSString("Content-Type"), new NSString("Content-Length") });
                using var resp404 = new NSHttpUrlResponse(nsUrl, 404, "HTTP/1.1", notFoundHeaders);
                using var emptyData = NSData.FromArray(Array.Empty<byte>());
                urlSchemeTask.DidReceiveResponse(resp404);
                urlSchemeTask.DidReceiveData(emptyData);
                urlSchemeTask.DidFinish();
                return;
            }

            byte[] bytes = File.ReadAllBytes(fullPath);
            string mimeType = GetMimeType(fullPath);
            using var headers = NSDictionary.FromObjectsAndKeys(
                new NSObject[] { new NSString(mimeType), new NSString(bytes.Length.ToString()), new NSString("no-cache") },
                new NSObject[] { new NSString("Content-Type"), new NSString("Content-Length"), new NSString("Cache-Control") });

            using var response = new NSHttpUrlResponse(nsUrl, 200, "HTTP/1.1", headers);
            using var bodyData = NSData.FromArray(bytes);
            urlSchemeTask.DidReceiveResponse(response);
            urlSchemeTask.DidReceiveData(bodyData);
            urlSchemeTask.DidFinish();
        }
        catch (Exception ex)
        {
            var errInfo = NSDictionary.FromObjectAndKey(
                new NSString(ex.Message),
                NSError.LocalizedDescriptionKey);
            urlSchemeTask.DidFailWithError(new NSError(NSError.CocoaErrorDomain, 500, errInfo));
        }
    }

    public void StopUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
    {
        // Synchronous local file reads complete immediately inside StartUrlSchemeTask.
    }

    private static string GetMimeType(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "application/javascript; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".woff2" => "font/woff2",
            _ => "application/octet-stream"
        };
    }
}
