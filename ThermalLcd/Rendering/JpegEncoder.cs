using System.Drawing.Imaging;

namespace ThermalLcd.Rendering;

public static class JpegEncoder
{
    /// <summary>The screen firmware rejects frames this large or larger (TRCC lowers quality until under it).</summary>
    public const int MaxBytes = 450_000;

    private static readonly ImageCodecInfo Codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public static byte[] Encode(Bitmap bmp, int quality)
    {
        for (int q = Math.Clamp(quality, 20, 100); ; q -= 5)
        {
            using var ms = new MemoryStream();
            using var p = new EncoderParameters(1);
            p.Param[0] = new EncoderParameter(Encoder.Quality, (long)q);
            bmp.Save(ms, Codec, p);
            if (ms.Length < MaxBytes || q <= 20) return ms.ToArray();
        }
    }
}
