using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Shiny.Notifications;


/// <summary>
/// Copies or downloads <see cref="Notification.ImageUri"/> into a file Shiny owns. Every platform needs a local file:
/// iOS/macOS move the attachment into their own store, Android decodes it when the notification is shown (possibly
/// from an alarm long after Send), and Windows toasts can't load remote images for unpackaged apps.
/// </summary>
static class NotificationImages
{
    // iOS's own limit for an image attachment
    public const long MaxBytes = 10 * 1024 * 1024;
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };


    public const string ResourceScheme = "resource://";


    /// <summary>
    /// Stores the notification's image - <see cref="Notification.ImageUri"/>, or <see cref="Notification.ImageData"/> when
    /// there is no URI - as <paramref name="directory"/>/<paramref name="name"/>.ext. Deletes any earlier image under that
    /// name when the notification has none. <paramref name="loadResource"/> turns a resource:// name into image bytes
    /// (null when the platform has no such resource). Returns the path, or null (logged) when there is no usable image.
    /// </summary>
    public static Task<string?> TryStore(Notification notification, string directory, string name, ILogger logger, Func<string, byte[]?>? loadResource = null)
    {
        if (!notification.ImageUri.IsEmpty())
        {
            if (!notification.ImageUri!.StartsWith(ResourceScheme, StringComparison.OrdinalIgnoreCase))
                return TryStore(notification.ImageUri!, directory, name, logger);

            var resource = notification.ImageUri!.Substring(ResourceScheme.Length).Trim('/');
            byte[]? bytes = null;
            try
            {
                bytes = loadResource?.Invoke(resource);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Notification image resource '{Resource}' could not be loaded", resource);
            }
            if (bytes == null)
            {
                logger.LogWarning("Notification image resource '{Resource}' was not found - sending without it", resource);
                Delete(directory, name);
                return Task.FromResult<string?>(null);
            }
            return Task.FromResult(TryStore(bytes, directory, name, logger));
        }

        if (notification.ImageData is { Length: > 0 } data)
            return Task.FromResult(TryStore(data, directory, name, logger));

        Delete(directory, name);
        return Task.FromResult<string?>(null);
    }


    /// <summary>
    /// Writes image bytes as <paramref name="directory"/>/<paramref name="name"/>.ext, the extension sniffed from the bytes.
    /// Null (logged) when they are empty, too large or not a recognizable image.
    /// </summary>
    public static string? TryStore(byte[] bytes, string directory, string name, ILogger logger)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Delete(directory, name);

            if (bytes.Length == 0 || bytes.Length > MaxBytes)
            {
                logger.LogWarning("Notification image data is empty or larger than {MaxBytes} bytes - sending without it", MaxBytes);
                return null;
            }
            var ext = SniffExtension(bytes);
            if (ext == null)
            {
                logger.LogWarning("Notification image data is not a recognizable image type - sending without it");
                return null;
            }
            var path = Path.Combine(directory, name + ext);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Notification image data could not be stored - sending without it");
            return null;
        }
    }


    internal static string? SniffExtension(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            return ".jpg";

        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            return ".png";

        if (b.Length >= 4 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'8')
            return ".gif";

        if (b.Length >= 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P')
            return ".webp";

        if (b.Length >= 12 && b[4] == (byte)'f' && b[5] == (byte)'t' && b[6] == (byte)'y' && b[7] == (byte)'p')
        {
            var brand = System.Text.Encoding.ASCII.GetString(b.Slice(8, 4));
            return brand switch
            {
                "heic" or "heix" or "heim" or "heis" => ".heic",
                "mif1" or "msf1" => ".heif",
                _ => null
            };
        }

        if (b.Length >= 2 && b[0] == (byte)'B' && b[1] == (byte)'M')
            return ".bmp";

        return null;
    }


    /// <summary>
    /// Stores the image as <paramref name="directory"/>/<paramref name="name"/>.ext and returns its path, or null (logged)
    /// when it can't be read - the notification is still sent, without the image.
    /// </summary>
    public static async Task<string?> TryStore(string imageUri, string directory, string name, ILogger logger)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Delete(directory, name);

            if (Uri.TryCreate(imageUri, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                return await Download(uri, directory, name, logger).ConfigureAwait(false);

            var local = uri?.IsFile == true ? uri.LocalPath : imageUri;
            if (!File.Exists(local))
            {
                logger.LogWarning("Notification image '{ImageUri}' does not exist - sending without it", imageUri);
                return null;
            }
            if (new FileInfo(local).Length > MaxBytes)
            {
                logger.LogWarning("Notification image '{ImageUri}' is larger than {MaxBytes} bytes - sending without it", imageUri, MaxBytes);
                return null;
            }

            // a copy, because iOS moves the attachment file it is given
            var path = Path.Combine(directory, name + Path.GetExtension(local).ToLowerInvariant());
            File.Copy(local, path, true);
            return path;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Notification image '{ImageUri}' could not be stored - sending without it", imageUri);
            return null;
        }
    }


    /// <summary>
    /// The stored image for <paramref name="name"/>, if there is one
    /// </summary>
    public static string? Find(string directory, string name)
    {
        if (!Directory.Exists(directory))
            return null;

        foreach (var file in Directory.EnumerateFiles(directory, name + ".*"))
            return file;

        return null;
    }


    public static void Delete(string directory, string name)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory, name + ".*"))
                    File.Delete(file);
            }
        }
        catch
        {
            // a leftover image file is harmless and is replaced the next time the id is used
        }
    }


    /// <summary>
    /// Deletes every stored image whose name isn't in <paramref name="keep"/> (images of notifications that are neither
    /// pending nor still on screen).
    /// </summary>
    public static void DeleteExcept(string directory, IEnumerable<string> keep)
    {
        try
        {
            if (!Directory.Exists(directory))
                return;

            var names = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
            var stale = Directory
                .EnumerateFiles(directory)
                .Where(x => !names.Contains(Path.GetFileNameWithoutExtension(x)))
                .ToList();

            foreach (var file in stale)
                File.Delete(file);
        }
        catch
        {
            // tried again the next time
        }
    }


    static async Task<string?> Download(Uri uri, string directory, string name, ILogger logger)
    {
        using var response = await http
            .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Notification image '{ImageUri}' returned HTTP {Status} - sending without it", uri, (int)response.StatusCode);
            return null;
        }
        if (response.Content.Headers.ContentLength > MaxBytes)
        {
            logger.LogWarning("Notification image '{ImageUri}' is larger than {MaxBytes} bytes - sending without it", uri, MaxBytes);
            return null;
        }

        // the platforms pick the image type from the file extension
        var ext = GetExtension(response.Content.Headers.ContentType?.MediaType) ?? Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (String.IsNullOrEmpty(ext))
        {
            logger.LogWarning("Notification image '{ImageUri}' has no recognizable image type - sending without it", uri);
            return null;
        }

        var path = Path.Combine(directory, name + ext);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
        {
            logger.LogWarning("Notification image '{ImageUri}' is empty or larger than {MaxBytes} bytes - sending without it", uri, MaxBytes);
            return null;
        }
        await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
        return path;
    }


    static string? GetExtension(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" or "image/pjpeg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        "image/heic" => ".heic",
        "image/heif" => ".heif",
        "image/webp" => ".webp",
        "image/bmp" => ".bmp",
        _ => null
    };
}
