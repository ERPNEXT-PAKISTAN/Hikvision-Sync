using System.Globalization;
using System.Text.Json;

namespace HikvisionSync.Core;

public sealed record GeolocationCoordinates(decimal Latitude, decimal Longitude, string Source);

public sealed class GeolocationService
{
    private readonly HttpClient _httpClient;

    public GeolocationService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<GeolocationCoordinates> ResolveAsync(
        decimal? fallbackLatitude,
        decimal? fallbackLongitude,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(
                "https://ipinfo.io/json",
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("loc", out var loc))
                {
                    var parts = loc.GetString()?.Split(',');
                    if (parts?.Length == 2 &&
                        decimal.TryParse(parts[0], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var latitude) &&
                        decimal.TryParse(parts[1], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var longitude))
                        return new GeolocationCoordinates(latitude, longitude, "ipinfo.io");
                }
            }
        }
        catch
        {
        }

        if (fallbackLatitude.HasValue && fallbackLongitude.HasValue)
            return new GeolocationCoordinates(
                fallbackLatitude.Value,
                fallbackLongitude.Value,
                "configured fallback");

        return new GeolocationCoordinates(
            31.312872m,
            74.2220218m,
            "default fallback");
    }
}
