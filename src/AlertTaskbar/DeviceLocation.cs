using Windows.Devices.Geolocation;

namespace AlertTaskbar;

/// <param name="message">取得できなかった理由。そのまま利用者に見せる。</param>
internal sealed class LocationUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="AccuracyMeters">位置の誤差の目安。Wi-Fi のない PC では数km以上になることがある。</param>
internal sealed record DevicePosition(double Latitude, double Longitude, double AccuracyMeters);

/// <summary>Windows の位置情報サービスから現在地を取得する。</summary>
internal static class DeviceLocation
{
    public static async Task<DevicePosition> GetAsync()
    {
        GeolocationAccessStatus access;
        try
        {
            access = await Geolocator.RequestAccessAsync();
            if (access == GeolocationAccessStatus.Allowed)
            {
                var locator = new Geolocator { DesiredAccuracyInMeters = 500 };
                var position = await locator.GetGeopositionAsync(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(20));
                var point = position.Coordinate.Point.Position;
                return new DevicePosition(point.Latitude, point.Longitude, position.Coordinate.Accuracy);
            }
        }
        catch (Exception e)
        {
            // WinRT 側の失敗 (タイムアウト、機能なし、無効化など) は例外の型が一定しないのでまとめて扱う
            throw new LocationUnavailableException("現在地を取得できませんでした。都道府県と市区町村を選んでください。", e);
        }

        throw new LocationUnavailableException(
            "位置情報の利用が許可されていません。Windows の「設定」→「プライバシーとセキュリティ」→「位置情報」で" +
            "位置情報サービスとデスクトップアプリへの許可をオンにするか、都道府県と市区町村を選んでください。");
    }
}
