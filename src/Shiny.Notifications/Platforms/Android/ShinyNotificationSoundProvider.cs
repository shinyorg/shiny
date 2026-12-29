using System;
using System.IO;
using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;

namespace Shiny.Notifications;


/// <summary>
/// Serves the custom channel sounds Shiny copied into its own folder, read-only, as content:// URIs. The system plays a
/// channel's sound itself, and it can't read an app's private files - a file:// URI leaving the app is rejected on
/// Android 7+ - so <see cref="ChannelManager"/> copies a sound file here and grants the system UI read access to it.
/// Not exported: only callers granted a URI can read it.
/// </summary>
[ContentProvider(
    new[] { AuthorityPlaceholder },
    Name = "com.shiny.notifications.ShinyNotificationSoundProvider",
    Exported = false,
    GrantUriPermissions = true
)]
public class ShinyNotificationSoundProvider : ContentProvider
{
    const string AuthorityPlaceholder = "${applicationId}" + AuthoritySuffix;
    internal const string AuthoritySuffix = ".shiny.notifications.sounds";
    internal const string DirectoryName = "shiny-notification-sounds";


    internal static string GetAuthority(Context context) => context.PackageName + AuthoritySuffix;
    internal static string GetDirectory(Context context) => Path.Combine(context.FilesDir!.AbsolutePath, DirectoryName);


    /// <summary>
    /// The content:// URI of a sound file in Shiny's sound folder
    /// </summary>
    internal static Android.Net.Uri GetUri(Context context, string fileName) => new Android.Net.Uri.Builder()
        .Scheme(ContentResolver.SchemeContent)!
        .Authority(GetAuthority(context))!
        .AppendPath(fileName)!
        .Build()!;


    public override bool OnCreate() => true;


    string? GetFile(Android.Net.Uri uri)
    {
        var name = uri.LastPathSegment;
        if (String.IsNullOrWhiteSpace(name) || this.Context == null)
            return null;

        // only a bare file name in Shiny's own folder - never a path out of it
        var safe = Path.GetFileName(name);
        if (safe != name)
            return null;

        var path = Path.Combine(GetDirectory(this.Context), safe);
        return File.Exists(path) ? path : null;
    }


    public override ParcelFileDescriptor? OpenFile(Android.Net.Uri uri, string mode)
    {
        if (mode != "r")
            throw new Java.Lang.SecurityException("Shiny notification sounds are read-only");

        var path = this.GetFile(uri) ?? throw new Java.IO.FileNotFoundException(uri.ToString());
        var file = new Java.IO.File(path);
        return ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly);
    }


    public override string? GetType(Android.Net.Uri uri) => Path.GetExtension(uri.LastPathSegment ?? String.Empty).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg",
        ".ogg" or ".oga" => "audio/ogg",
        ".wav" => "audio/wav",
        ".m4a" or ".aac" => "audio/mp4",
        ".flac" => "audio/flac",
        ".mid" or ".midi" => "audio/midi",
        _ => "application/octet-stream"
    };


    public override ICursor? Query(Android.Net.Uri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder)
    {
        var path = this.GetFile(uri);
        if (path == null)
            return null;

        // what a ringtone/sound consumer asks a content provider for (the title shown in sound pickers)
        var cursor = new MatrixCursor([IOpenableColumns.DisplayName, IOpenableColumns.Size]);
        cursor.AddRow(new Java.Lang.Object[] { new Java.Lang.String(Path.GetFileName(path)), Java.Lang.Long.ValueOf(new FileInfo(path).Length) });
        return cursor;
    }


    public override Android.Net.Uri? Insert(Android.Net.Uri uri, ContentValues? values)
        => throw new Java.Lang.UnsupportedOperationException("Shiny notification sounds are read-only");

    public override int Update(Android.Net.Uri uri, ContentValues? values, string? selection, string[]? selectionArgs)
        => throw new Java.Lang.UnsupportedOperationException("Shiny notification sounds are read-only");

    public override int Delete(Android.Net.Uri uri, string? selection, string[]? selectionArgs)
        => throw new Java.Lang.UnsupportedOperationException("Shiny notification sounds are read-only");
}
