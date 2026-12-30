using ClipIt.Groups;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipIt;

// The profile artwork has a solid background. Use its silhouette as a transparent
// foreground so the square behind it can take the member's chosen color.
public sealed class ProfileImage : IValueConverter
{
    private static readonly Dictionary<string, BitmapSource> Images = Profiles.Characters.ToDictionary(
        name => name, LoadSilhouette);

    private static BitmapSource LoadSilhouette(string name)
    {
        var source = new BitmapImage();
        source.BeginInit();
        source.UriSource = new Uri($"pack://application:,,,/ClipIt;component/Assets/Profiles/{name}.png");
        source.DecodePixelWidth = 96;
        source.EndInit();
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        int background = Math.Max(pixels[0], Math.Max(pixels[1], pixels[2]));
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int brightness = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
            pixels[i] = 52;
            pixels[i + 1] = 31;
            pixels[i + 2] = 21;
            pixels[i + 3] = (byte)Math.Clamp(255 * (background - brightness) / Math.Max(1, background - 52), 0, 255);
        }
        var image = BitmapSource.Create(bitmap.PixelWidth, bitmap.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        image.Freeze();
        return image;
    }

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string name ? Images.GetValueOrDefault(name) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
