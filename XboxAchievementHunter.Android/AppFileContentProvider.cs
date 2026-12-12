using Android.Content;
using Android.Database;
using Android.OS;

namespace XboxAchievementHunter.Android;

/// <summary>
/// Lightweight zero-dependency ContentProvider that shares exported reports / PNG recaps
/// from inside the app's sandbox without triggering FileUriExposedException on Android 7+.
/// </summary>
[ContentProvider(
    new[] { Authority },
    Name = "com.mymumu.xboxachievementhunter.AppFileContentProvider",
    Exported = false,
    GrantUriPermissions = true)]
public sealed class AppFileContentProvider : ContentProvider
{
    public const string Authority = "com.mymumu.xboxachievementhunter.fileprovider";

    private static string? _rootDir;

    public static void SetAllowedRoot(string rootDir)
    {
        _rootDir = Path.GetFullPath(rootDir);
    }

    public static global::Android.Net.Uri? BuildShareUri(string filePath)
    {
        if (string.IsNullOrWhiteSpace(_rootDir) || string.IsNullOrWhiteSpace(filePath))
            return null;

        var full = Path.GetFullPath(filePath);
        if (!full.StartsWith(_rootDir, StringComparison.Ordinal))
            return null;

        var rel = Path.GetRelativePath(_rootDir, full).Replace('\\', '/');
        var encoded = string.Join("/", rel.Split('/').Select(Uri.EscapeDataString));
        return global::Android.Net.Uri.Parse($"content://{Authority}/{encoded}");
    }

    public override bool OnCreate() => true;

    public override ParcelFileDescriptor? OpenFile(global::Android.Net.Uri uri, string mode)
    {
        var fullPath = ResolveSafePath(uri);
        if (fullPath == null || !File.Exists(fullPath))
            throw new Java.IO.FileNotFoundException(uri.ToString());

        return ParcelFileDescriptor.Open(new Java.IO.File(fullPath), ParcelFileMode.ReadOnly);
    }

    public override string? GetType(global::Android.Net.Uri uri)
    {
        var ext = Path.GetExtension(uri.Path ?? "").ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".csv" => "text/csv",
            ".md" => "text/markdown",
            ".json" => "application/json",
            _ => "application/octet-stream"
        };
    }

    public override ICursor? Query(
        global::Android.Net.Uri uri,
        string[]? projection,
        string? selection,
        string[]? selectionArgs,
        string? sortOrder)
    {
        var fullPath = ResolveSafePath(uri);
        if (fullPath == null || !File.Exists(fullPath)) return null;

        var fi = new FileInfo(fullPath);
        var cols = projection ?? new[] { "_display_name", "_size" };
        var cursor = new MatrixCursor(cols, 1);
        var row = new Java.Lang.Object[cols.Length];
        for (int i = 0; i < cols.Length; i++)
        {
            row[i] = cols[i] switch
            {
                "_display_name" => new Java.Lang.String(fi.Name),
                "_size" => new Java.Lang.Long(fi.Length),
                _ => new Java.Lang.String("")
            };
        }
        cursor.AddRow(row);
        return cursor;
    }

    public override global::Android.Net.Uri? Insert(global::Android.Net.Uri uri, ContentValues? values) => null;
    public override int Delete(global::Android.Net.Uri uri, string? selection, string[]? selectionArgs) => 0;
    public override int Update(global::Android.Net.Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;

    private static string? ResolveSafePath(global::Android.Net.Uri uri)
    {
        if (string.IsNullOrWhiteSpace(_rootDir)) return null;
        var raw = (uri.Path ?? "").TrimStart('/');
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var decoded = Uri.UnescapeDataString(raw).Replace('\\', '/');
        var full = Path.GetFullPath(Path.Combine(_rootDir, decoded));
        return full.StartsWith(_rootDir, StringComparison.Ordinal) ? full : null;
    }
}
