using System.Diagnostics;
using System.Text.Json;
using Windows.Services.Store;
using Shiny.AppStore.Infrastructure;

namespace Shiny.AppStore;


/// <summary>
/// The Microsoft Store - the DisplayCatalog API for the published version and StoreContext for the
/// in-app rate-and-review prompt. Needs <see cref="AppStoreOptions.WindowsProductId"/>.
/// </summary>
public class WindowsAppStore(IPlatform platform, AppStoreOptions options) : IAppStore
{
    readonly HttpClient http = new();
    StoreContext? storeContext;


    public async Task<AppStoreResult?> GetCurrent(CancellationToken cancellationToken = default)
    {
        // The package family name is not the Store ProductId.
        // The DisplayCatalog API takes the ProductId, so it must be configured explicitly.
        if (string.IsNullOrWhiteSpace(options.WindowsProductId))
            return null;

        var url = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={Uri.EscapeDataString(options.WindowsProductId)}&market={Uri.EscapeDataString(options.CountryCode.ToUpperInvariant())}&languages=en-US";
        using var response = await this.http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("Products", out var products) || products.GetArrayLength() == 0)
            return null;

        var product = products[0];
        Version? storeVersion = null;
        DateTimeOffset? releasedAt = null;
        string? releaseNotes = null;

        if (product.TryGetProperty("DisplaySkuAvailabilities", out var skus) && skus.ValueKind == JsonValueKind.Array)
        {
            // A product can have multiple SKUs (free/paid/trial). Take the highest version across all
            // packages — that's the one the user would receive when updating.
            foreach (var sku in skus.EnumerateArray())
            {
                if (!sku.TryGetProperty("Sku", out var skuObj))
                    continue;

                if (skuObj.TryGetProperty("Properties", out var props)
                    && props.TryGetProperty("Packages", out var packages)
                    && packages.ValueKind == JsonValueKind.Array)
                {
                    foreach (var package in packages.EnumerateArray())
                    {
                        if (package.TryGetProperty("Version", out var verEl) && StoreVersion.TryParseMsix(verEl.GetString(), out var v))
                        {
                            if (storeVersion == null || v > storeVersion)
                                storeVersion = v;
                        }
                    }
                }

                if (sku.TryGetProperty("LocalizedProperties", out var locals)
                    && locals.ValueKind == JsonValueKind.Array
                    && locals.GetArrayLength() > 0)
                {
                    var local = locals[0];
                    // DisplayCatalog doesn't expose release notes directly; ProductDescription is the closest equivalent.
                    if (releaseNotes == null && local.TryGetProperty("ProductDescription", out var pdesc))
                        releaseNotes = pdesc.GetString();
                }
            }
        }

        if (storeVersion == null)
            return null;

        if (product.TryGetProperty("LastModifiedDate", out var mod) && mod.TryGetDateTimeOffset(out var dto))
            releasedAt = dto;

        var current = platform.AppVersion;
        return new AppStoreResult(
            storeVersion,
            current,
            storeVersion > current,
            $"ms-windows-store://pdp/?ProductId={options.WindowsProductId}",
            releaseNotes,
            releasedAt
        );
    }

    public Task<bool> OpenStore()
    {
        if (String.IsNullOrWhiteSpace(options.WindowsProductId))
            return Task.FromResult(false);

        return Open($"ms-windows-store://pdp/?ProductId={options.WindowsProductId}");
    }


    public Task<bool> OpenReviewPage()
    {
        if (String.IsNullOrWhiteSpace(options.WindowsProductId))
            return Task.FromResult(false);

        return Open($"ms-windows-store://review/?ProductId={options.WindowsProductId}");
    }


    public async Task<bool> RequestReview()
    {
        try
        {
            var result = await this.GetStoreContext().RequestRateAndReviewAppAsync();
            return result.Status == StoreRateAndReviewStatus.Succeeded;
        }
        catch (Exception)
        {
            return false;
        }
    }


    StoreContext GetStoreContext()
    {
        if (this.storeContext != null)
            return this.storeContext;

        var context = StoreContext.GetDefault();

        // a desktop (WinUI / unpackaged) app has no CoreWindow - StoreContext UI fails with "invalid window handle"
        // unless it is parented to the app's window first, which may only be done once per context
        var hwnd = Process.GetCurrentProcess().MainWindowHandle;
        if (hwnd != IntPtr.Zero)
        {
            WinRT.Interop.InitializeWithWindow.Initialize(context, hwnd);
            this.storeContext = context;
        }
        return context;
    }


    static async Task<bool> Open(string uri)
    {
        try
        {
            return await Windows.System.Launcher.LaunchUriAsync(new Uri(uri));
        }
        catch (Exception)
        {
            return false;
        }
    }
}
