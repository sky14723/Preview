using System.Globalization;
using Windows.Graphics.Imaging;

namespace Preview.Viewer;

/// <summary>Camera and photo details (EXIF, XMP, GPS) read through Windows' metadata system.</summary>
public sealed class ImageMetadata
{
    public List<(string Label, string Value)> Items { get; } = [];

    public double? Latitude { get; private set; }

    public double? Longitude { get; private set; }

    private static readonly string[] Keys =
    [
        "System.Photo.DateTaken", "System.Photo.CameraManufacturer", "System.Photo.CameraModel", "System.Photo.LensModel",
        "System.Photo.ExposureTime", "System.Photo.FNumber", "System.Photo.ISOSpeed", "System.Photo.FocalLength",
        "System.Photo.FocalLengthInFilm", "System.Photo.ExposureBias", "System.Photo.Flash", "System.Photo.WhiteBalance",
        "System.Photo.MeteringMode", "System.Photo.ExposureProgram", "System.ApplicationName", "System.Image.ColorSpace",
        "System.Image.HorizontalResolution", "System.Image.BitDepth", "System.Author", "System.Copyright", "System.Title",
        "System.Comment", "System.GPS.Latitude", "System.GPS.LatitudeRef", "System.GPS.Longitude", "System.GPS.LongitudeRef",
        "System.GPS.Altitude",
    ];

    public static async Task<ImageMetadata> ReadAsync(BitmapDecoder decoder)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        try
        {
            var all = await decoder.BitmapProperties.GetPropertiesAsync(Keys);
            foreach (var kv in all) if (kv.Value?.Value is { } v) values[kv.Key] = v;
        }
        catch (Exception)
        {
            // Some formats reject a key they don't know; ask one by one instead.
            foreach (var key in Keys)
            {
                try
                {
                    var one = await decoder.BitmapProperties.GetPropertiesAsync([key]);
                    if (one.TryGetValue(key, out var tv) && tv?.Value is { } v) values[key] = v;
                }
                catch (Exception)
                {
                }
            }
        }

        return Build(values);
    }

    private static ImageMetadata Build(Dictionary<string, object> v)
    {
        var m = new ImageMetadata();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) m.Items.Add((label, value.Trim().TrimEnd('\0')));
        }

        string? Str(string key) => v.TryGetValue(key, out var o) ? o switch
        {
            string s => s,
            string[] arr => string.Join(", ", arr),
            _ => Convert.ToString(o, CultureInfo.CurrentCulture),
        } : null;

        double? Num(string key)
        {
            if (!v.TryGetValue(key, out var o)) return null;
            try
            {
                return Convert.ToDouble(o, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        if (v.TryGetValue("System.Photo.DateTaken", out var dt))
        {
            Add("찍은 날짜", dt switch
            {
                DateTimeOffset d => d.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss"),
                _ => dt.ToString(),
            });
        }

        string? make = Str("System.Photo.CameraManufacturer"), model = Str("System.Photo.CameraModel");
        if (make is not null && model is not null && model.StartsWith(make.Split(' ')[0], StringComparison.OrdinalIgnoreCase)) make = null;
        Add("카메라", string.Join(' ', new[] { make, model }.Where(s => !string.IsNullOrWhiteSpace(s))));
        Add("렌즈", Str("System.Photo.LensModel"));

        if (Num("System.Photo.ExposureTime") is { } exp && exp > 0)
        {
            Add("셔터 속도", exp >= 1 ? $"{exp:0.#}초" : $"1/{Math.Round(1 / exp):0}초");
        }

        if (Num("System.Photo.FNumber") is { } f && f > 0) Add("조리개", $"f/{f:0.#}");
        if (Num("System.Photo.ISOSpeed") is { } iso && iso > 0) Add("ISO", $"{iso:0}");
        if (Num("System.Photo.FocalLength") is { } fl && fl > 0)
        {
            string text = $"{fl:0.#}mm";
            if (Num("System.Photo.FocalLengthInFilm") is { } f35 && f35 > 0 && Math.Abs(f35 - fl) > 0.5) text += $" (35mm 환산 {f35:0}mm)";
            Add("초점 거리", text);
        }

        if (Num("System.Photo.ExposureBias") is { } ev && Math.Abs(ev) > 0.01) Add("노출 보정", $"{ev:+0.0;-0.0} EV");
        if (Num("System.Photo.ExposureProgram") is { } ep)
        {
            Add("촬영 모드", ((int)ep) switch { 1 => "수동", 2 => "프로그램", 3 => "조리개 우선", 4 => "셔터 우선", 5 => "크리에이티브", 6 => "액션", 7 => "인물", 8 => "풍경", _ => null });
        }

        if (Num("System.Photo.MeteringMode") is { } mm)
        {
            Add("측광", ((int)mm) switch { 1 => "평균", 2 => "중앙 중점", 3 => "스팟", 4 => "멀티 스팟", 5 => "평가(패턴)", 6 => "부분", _ => null });
        }

        if (Num("System.Photo.Flash") is { } flash) Add("플래시", ((int)flash & 1) == 1 ? "터짐" : "안 터짐");
        if (Num("System.Photo.WhiteBalance") is { } wb) Add("화이트 밸런스", wb == 0 ? "자동" : "수동");
        if (Num("System.Image.ColorSpace") is { } cs) Add("색 공간", cs == 1 ? "sRGB" : cs == 2 ? "Adobe RGB" : "보정 안 됨");
        if (Num("System.Image.BitDepth") is { } bd && bd > 0) Add("비트 깊이", $"{bd:0}비트");
        if (Num("System.Image.HorizontalResolution") is { } dpi && dpi > 0) Add("해상도", $"{dpi:0} DPI");
        Add("프로그램", Str("System.ApplicationName"));
        Add("제목", Str("System.Title"));
        Add("만든 이", Str("System.Author"));
        Add("저작권", Str("System.Copyright"));
        Add("설명", Str("System.Comment"));

        if (Dms(v, "System.GPS.Latitude") is { } lat && Dms(v, "System.GPS.Longitude") is { } lon)
        {
            if (Str("System.GPS.LatitudeRef")?.StartsWith('S') == true) lat = -lat;
            if (Str("System.GPS.LongitudeRef")?.StartsWith('W') == true) lon = -lon;
            m.Latitude = lat;
            m.Longitude = lon;
            Add("위치", $"{lat:0.000000}, {lon:0.000000}");
            if (Num("System.GPS.Altitude") is { } alt) Add("고도", $"{alt:0.#}m");
        }

        return m;
    }

    /// <summary>GPS degrees/minutes/seconds (three numbers) as decimal degrees.</summary>
    private static double? Dms(Dictionary<string, object> v, string key)
    {
        if (!v.TryGetValue(key, out var o)) return null;
        double[]? parts = o switch
        {
            double[] d => d,
            float[] f => [.. f.Select(x => (double)x)],
            double d => [d],
            _ => null,
        };
        if (parts is null || parts.Length == 0) return null;
        double deg = parts[0] + (parts.Length > 1 ? parts[1] / 60 : 0) + (parts.Length > 2 ? parts[2] / 3600 : 0);
        return deg == 0 ? null : deg;
    }
}
