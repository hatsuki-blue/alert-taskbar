namespace AlertTaskbar.Core;

public readonly record struct GeoPoint(double Lat, double Lon);

public static class Geo
{
    private const double EarthRadiusKm = 6371;

    public static double DistanceKm(GeoPoint a, GeoPoint b)
    {
        double dLat = Radians(b.Lat - a.Lat), dLon = Radians(b.Lon - a.Lon);
        var h = Math.Pow(Math.Sin(dLat / 2), 2) +
                Math.Cos(Radians(a.Lat)) * Math.Cos(Radians(b.Lat)) * Math.Pow(Math.Sin(dLon / 2), 2);
        return 2 * EarthRadiusKm * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    /// <summary>ある地点から指定した方角 (北=0度、東=90度) と距離にある地点。</summary>
    public static GeoPoint Destination(GeoPoint from, double bearingDegrees, double distanceKm)
    {
        double angle = distanceKm / EarthRadiusKm, bearing = Radians(bearingDegrees), lat = Radians(from.Lat);
        var lat2 = Math.Asin(Math.Sin(lat) * Math.Cos(angle) + Math.Cos(lat) * Math.Sin(angle) * Math.Cos(bearing));
        var dLon = Math.Atan2(Math.Sin(bearing) * Math.Sin(angle) * Math.Cos(lat), Math.Cos(angle) - Math.Sin(lat) * Math.Sin(lat2));
        return new GeoPoint(lat2 * 180 / Math.PI, from.Lon + dLon * 180 / Math.PI);
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180;
}
