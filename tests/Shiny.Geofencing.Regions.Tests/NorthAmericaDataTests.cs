using Microsoft.Extensions.DependencyInjection;
using Shiny.DocumentDb;
using Shiny.Locations;
using Shiny.Locations.NorthAmerica;
using Xunit;

namespace Shiny.Geofencing.Regions.Tests;

public class NorthAmericaDataTests : IDisposable
{
    readonly SqliteFixture db = new(opts => opts.MapNorthAmericaData());


    DocumentStore Store => this.db.Store;


    public void Dispose() => this.db.Dispose();


    [Fact]
    public void DataSets_Have_Expected_Counts()
    {
        // 50 states + DC = 51 US regions; 13 Canadian provinces/territories.
        Assert.Equal(51, NorthAmericaData.Regions.Count(r => r.CountryCode == NorthAmericaData.UnitedStates));
        Assert.Equal(13, NorthAmericaData.Regions.Count(r => r.CountryCode == NorthAmericaData.Canada));
        Assert.All(NorthAmericaData.Cities, c => Assert.False(string.IsNullOrWhiteSpace(c.Name)));
        Assert.NotEmpty(NorthAmericaData.Cities);
    }

    [Fact]
    public void Ids_Are_Unique()
    {
        var regionIds = NorthAmericaData.Regions.Select(r => r.Id).ToArray();
        Assert.Equal(regionIds.Length, regionIds.Distinct().Count());

        var cityIds = NorthAmericaData.Cities.Select(c => c.Id).ToArray();
        Assert.Equal(cityIds.Length, cityIds.Distinct().Count());
    }

    [Fact]
    public void Boundaries_Are_Closed_Rings()
    {
        foreach (var region in NorthAmericaData.Regions)
        {
            var ring = Assert.IsType<GeoPolygon>(region.Boundary).ExteriorRing;
            Assert.True(ring.Count >= 4, $"{region.Id} ring too short");
            Assert.Equal(ring[0], ring[^1]); // closed
        }
    }

    public static TheoryData<string> RegionIds()
    {
        var data = new TheoryData<string>();
        foreach (var region in NorthAmericaData.Regions)
            data.Add(region.Id);
        return data;
    }


    [Theory]
    [MemberData(nameof(RegionIds))]
    public void Boundary_Does_Not_Cross_Itself(string regionId)
    {
        var ring = Ring(regionId);
        var edges = ring.Count - 1;
        for (var i = 0; i < edges; i++)
        {
            for (var j = i + 2; j < edges; j++)
            {
                var adjacent = i == 0 && j == edges - 1;
                Assert.False(!adjacent && Cross(ring[i], ring[i + 1], ring[j], ring[j + 1]), $"{regionId}: edge {i} crosses edge {j}");
            }
        }
    }


    [Theory]
    [InlineData("US-AK", 58.3019, -134.4197)]  // Juneau, in the panhandle
    [InlineData("US-AK", 61.2181, -149.9003)]  // Anchorage
    [InlineData("US-HI", 19.8207, -155.4681)]  // Mauna Kea
    [InlineData("CA-BC", 49.8880, -119.4960)]  // Kelowna - Alberta's border follows the Rockies, not -120
    [InlineData("CA-BC", 50.2671, -119.2720)]  // Vernon
    [InlineData("CA-BC", 49.4991, -119.5900)]  // Penticton
    [InlineData("CA-AB", 51.0447, -114.0719)]  // Calgary
    [InlineData("US-TN", 36.1627, -86.7816)]   // Nashville
    [InlineData("US-TN", 35.8456, -86.3900)]   // Murfreesboro
    [InlineData("US-TN", 35.9606, -83.9207)]   // Knoxville
    [InlineData("US-TN", 36.5298, -87.3595)]   // Clarksville
    [InlineData("US-MS", 32.2988, -90.1848)]   // Jackson
    [InlineData("US-MO", 38.6270, -90.1994)]   // St. Louis, on the Mississippi
    [InlineData("US-ND", 46.8772, -96.7898)]   // Fargo, on the Red River
    [InlineData("US-VA", 38.8048, -77.0469)]   // Alexandria, on the Potomac
    [InlineData("US-TX", 31.7619, -106.4850)]  // El Paso
    [InlineData("US-KS", 38.9822, -94.6708)]   // Overland Park
    [InlineData("US-OH", 39.1031, -84.5120)]   // Cincinnati, on the Ohio
    [InlineData("CA-QC", 45.4765, -75.7013)]   // Gatineau, across the Ottawa River from Ottawa
    [InlineData("CA-ON", 45.4215, -75.6972)]   // Ottawa
    [InlineData("CA-NL", 47.5615, -52.7126)]   // St. John's, on the island of Newfoundland
    public void Point_Is_In_This_Region_Only(string regionId, double latitude, double longitude)
    {
        var hits = NorthAmericaData.Regions
            .Where(r => Contains(Ring(r.Id), latitude, longitude))
            .Select(r => r.Id)
            .ToList();

        Assert.Equal([regionId], hits);
    }


    [Theory]
    [InlineData(31.6904, -106.4245)]  // Ciudad Juarez, across the Rio Grande from El Paso
    [InlineData(32.5149, -117.0382)]  // Tijuana
    [InlineData(27.4763, -99.5164)]   // Nuevo Laredo
    public void Mexico_Is_In_No_Region(double latitude, double longitude)
        => Assert.DoesNotContain(NorthAmericaData.Regions, r => Contains(Ring(r.Id), latitude, longitude));


    // a region holds one polygon - Hawaii's is the island of Hawaii, so Oahu's cities are in no region
    static readonly string[] OutsideTheirRegion = ["US-HI-honolulu"];

    [Fact]
    public void Every_City_Is_In_Its_Own_Region_Only()
    {
        var wrong = NorthAmericaData.Cities
            .Where(c => !OutsideTheirRegion.Contains(c.Id))
            .Select(c => (
                City: c.Id,
                Hits: NorthAmericaData.Regions
                    .Where(r => Contains(Ring(r.Id), c.Location.Latitude, c.Location.Longitude))
                    .Select(r => r.Id)
                    .ToList(),
                Expected: $"{c.CountryCode}-{c.RegionCode}"
            ))
            .Where(x => x.Hits.Count != 1 || x.Hits[0] != x.Expected)
            .Select(x => $"{x.City} -> [{String.Join(", ", x.Hits)}]")
            .ToList();

        Assert.Empty(wrong);
    }


    static IReadOnlyList<GeoPoint> Ring(string regionId)
        => Assert.IsType<GeoPolygon>(NorthAmericaData.Regions.Single(r => r.Id == regionId).Boundary).ExteriorRing;


    static bool Contains(IReadOnlyList<GeoPoint> ring, double latitude, double longitude)
    {
        var inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var straddles = (ring[i].Latitude > latitude) != (ring[j].Latitude > latitude);
            if (straddles)
            {
                var crossLon = (ring[j].Longitude - ring[i].Longitude) * (latitude - ring[i].Latitude) / (ring[j].Latitude - ring[i].Latitude) + ring[i].Longitude;
                if (longitude < crossLon)
                    inside = !inside;
            }
        }
        return inside;
    }

    static bool Cross(GeoPoint a, GeoPoint b, GeoPoint c, GeoPoint d)
    {
        static int Side(GeoPoint p, GeoPoint q, GeoPoint r)
            => Math.Sign((q.Longitude - p.Longitude) * (r.Latitude - p.Latitude) - (q.Latitude - p.Latitude) * (r.Longitude - p.Longitude));

        return Side(c, d, a) * Side(c, d, b) < 0 && Side(a, b, c) * Side(a, b, d) < 0;
    }

    [Fact]
    public void City_Location_Preserves_Lat_Lon_Axis_Order()
    {
        var denver = NorthAmericaData.Cities.Single(c => c.Id == "US-CO-denver");
        Assert.Equal(39.7392, denver.Location.Latitude, 3);
        Assert.Equal(-104.9903, denver.Location.Longitude, 3);
    }

    [Fact]
    public async Task Seeder_Populates_Store()
    {
        var ct = CancellationToken.None;
        await new NorthAmericaSeeder().SeedAsync(this.Store, ct);

        Assert.Equal(NorthAmericaData.Regions.Count, await this.Store.Count<GeoRegion>(cancellationToken: ct));
        Assert.Equal(NorthAmericaData.Cities.Count, await this.Store.Count<GeoCity>(cancellationToken: ct));
    }

    [Fact]
    public async Task Seeder_Is_Idempotent()
    {
        var ct = CancellationToken.None;
        var seeder = new NorthAmericaSeeder();
        await seeder.SeedAsync(this.Store, ct);
        await seeder.SeedAsync(this.Store, ct);

        Assert.Equal(NorthAmericaData.Regions.Count, await this.Store.Count<GeoRegion>(cancellationToken: ct));
    }

    [Fact]
    public async Task Point_Falls_Inside_Its_Region()
    {
        var ct = CancellationToken.None;
        await new NorthAmericaSeeder().SeedAsync(this.Store, ct);

        // Denver sits well inside Colorado's rectangular boundary.
        Geometry denver = new GeoPoint(39.7392, -104.9903);
        var hits = await this.Store.GeoIntersects<GeoRegion>(denver, ct: ct);

        Assert.Contains(hits, h => h.Document.Id == "US-CO");
        Assert.DoesNotContain(hits, h => h.Document.Id == "US-WY"); // neighbouring state, not a match
    }

    [Theory]
    [InlineData(38.6270, -90.1994, "US-MO")]  // St. Louis
    [InlineData(49.8880, -119.4960, "CA-BC")] // Kelowna
    [InlineData(36.1627, -86.7816, "US-TN")]  // Nashville
    public async Task Store_Resolves_Border_City_To_Its_Region(double latitude, double longitude, string regionId)
    {
        var ct = CancellationToken.None;
        await new NorthAmericaSeeder().SeedAsync(this.Store, ct);

        Geometry point = new GeoPoint(latitude, longitude);
        var hits = await this.Store.GeoIntersects<GeoRegion>(point, ct: ct);

        Assert.Equal([regionId], hits.Select(h => h.Document.Id));
    }

    [Fact]
    public async Task Nearby_Cities_Found_By_Distance()
    {
        var ct = CancellationToken.None;
        await new NorthAmericaSeeder().SeedAsync(this.Store, ct);

        Geometry origin = new GeoPoint(40.7128, -74.0060); // New York City
        var hits = await this.Store.GeoWithinDistance<GeoCity>(origin, 50_000, orderByDistanceFrom: origin, ct: ct);

        Assert.NotEmpty(hits);
        Assert.Equal("US-NY-new-york", hits[0].Document.Id); // closest to the origin
    }


    [Fact]
    public async Task AddNorthAmericaSeeder_Seeds_From_A_Shiny_Startup_Task()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IDocumentStore>(this.Store)
            .AddNorthAmericaSeeder()
            .BuildServiceProvider();

        // MAUI never runs IHostedService - the Shiny host runs startup tasks instead
        var task = Assert.Single(services.GetServices<Shiny.IShinyStartupTask>());
        task.Start();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var count = 0;
        while (count < NorthAmericaData.Regions.Count && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            count = await this.Store.Count<GeoRegion>();
        }
        Assert.Equal(NorthAmericaData.Regions.Count, count);
    }
}
