using System.Drawing.Imaging;
using ThermalLcd.Sensors;

namespace ThermalLcd.Lighting;

/// <summary>
/// Things the lighting reacts to besides sensors: the colours on the screen, the album cover, the beat of the music
/// and the weather. All cheap to read from the lighting loop.
/// </summary>
public static class ColorSources
{
    // ---------- screen ----------

    private static long _lastScreenSample;
    private static volatile Color[] _screen = [];

    /// <summary>Main colours of the main screen's picture (most prominent first). Empty until a frame has been drawn.</summary>
    public static Color[] ScreenPalette => _screen;

    /// <summary>Wanted only while some zone uses Screen match (set by the lighting engine).</summary>
    public static volatile bool ScreenWanted;

    /// <summary>Called by the main screen's engine with every frame it draws; samples a few times a second.</summary>
    public static void OfferScreenFrame(Bitmap frame)
    {
        if (!ScreenWanted) return;
        long now = Environment.TickCount64;
        if (now - _lastScreenSample < 250) return;
        _lastScreenSample = now;
        try { _screen = Palette(frame, 4); } catch { /* frame in use: next time */ }
    }

    // ---------- album art ----------

    private static Bitmap? _artSeen;
    private static Color[] _art = [];

    /// <summary>Main colours of the current track's cover (empty when nothing is playing or the player gives no art).</summary>
    public static Color[] AlbumPalette()
    {
        MediaService.Start();
        Color[] result = _art;
        MediaService.WithArt(art =>
        {
            if (ReferenceEquals(art, _artSeen)) return;
            _artSeen = art;
            _art = art == null ? [] : Palette(art, 4);
            result = _art;
        });
        return MediaService.Current == null ? [] : result;
    }

    /// <summary>
    /// The few colours that stand out in a picture: pixels grouped by hue (weighted by how vivid they are),
    /// then brightened so they read well on LEDs (which wash out dull colours).
    /// </summary>
    public static Color[] Palette(Bitmap source, int count)
    {
        const int size = 32;
        using var small = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g.DrawImage(source, new Rectangle(0, 0, size, size));
        }

        const int buckets = 18;
        var weight = new float[buckets];
        var r = new float[buckets];
        var gr = new float[buckets];
        var b = new float[buckets];
        float greyWeight = 0, gr0 = 0, gg0 = 0, gb0 = 0;

        var data = small.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var px = new byte[data.Stride * size];
        try { System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, px.Length); }
        finally { small.UnlockBits(data); }
        {
            {
                for (int y = 0; y < size; y++)
                {
                    int row = y * data.Stride;
                    for (int x = 0; x < size; x++)
                    {
                        byte pb = px[row + x * 4], pg = px[row + x * 4 + 1], pr = px[row + x * 4 + 2];
                        var c = Color.FromArgb(pr, pg, pb);
                        float max = Math.Max(pr, Math.Max(pg, pb)) / 255f, min = Math.Min(pr, Math.Min(pg, pb)) / 255f;
                        float sat = max == 0 ? 0 : (max - min) / max;
                        if (max < 0.12f) continue; // black
                        if (sat < 0.22f)
                        {
                            greyWeight += max; gr0 += pr * max; gg0 += pg * max; gb0 += pb * max;
                            continue;
                        }
                        int k = (int)(c.GetHue() / 360f * buckets) % buckets;
                        float w = sat * sat * max;
                        weight[k] += w; r[k] += pr * w; gr[k] += pg * w; b[k] += pb * w;
                    }
                }
            }
        }

        var picks = Enumerable.Range(0, buckets).Where(k => weight[k] > 0.4f).OrderByDescending(k => weight[k]).Take(count)
            .Select(k => Vivid(Color.FromArgb((int)(r[k] / weight[k]), (int)(gr[k] / weight[k]), (int)(b[k] / weight[k]))))
            .ToList();
        if (picks.Count == 0 && greyWeight > 0)
            picks.Add(Color.FromArgb((int)(gr0 / greyWeight), (int)(gg0 / greyWeight), (int)(gb0 / greyWeight)));
        return [.. picks];
    }

    private static Color Vivid(Color c)
    {
        float h = c.GetHue();
        float max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255f, min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255f;
        float s = max == 0 ? 0 : (max - min) / max;
        return Effects.FromHsv(h, Math.Max(s, 0.65f), 1);
    }

    // ---------- beat ----------

    private static float _bassAvg, _bassVar;
    private static long _lastBeat;
    private static long _lastUpdate;

    /// <summary>Counts up on every beat (kick / bass hit). Zones compare it with the last value they saw.</summary>
    public static int BeatCount { get; private set; }

    /// <summary>0..1 bass level right now.</summary>
    public static float Bass { get; private set; }

    /// <summary>Called once per lighting frame while some zone uses Beat.</summary>
    public static void UpdateBeat(float sensitivityDb)
    {
        long now = Environment.TickCount64;
        if (now - _lastUpdate < 10) return;
        _lastUpdate = now;
        var bands = AudioService.Spectrum(6, 35, 160, sensitivityDb);
        float bass = bands.Average();
        Bass = bass;
        // Beat = the bass jumps well above its recent average (and not right after the previous one).
        float diff = bass - _bassAvg;
        bool beat = bass > 0.2f && diff > Math.Max(0.07f, MathF.Sqrt(_bassVar) * 1.4f) && now - _lastBeat > 230;
        _bassAvg += (bass - _bassAvg) * 0.08f;
        _bassVar += (diff * diff - _bassVar) * 0.08f;
        if (beat)
        {
            _lastBeat = now;
            BeatCount++;
        }
    }

    // ---------- weather ----------

    public enum Sky { Unknown, ClearDay, ClearNight, Cloudy, Fog, Rain, Snow, Storm }

    public static Sky CurrentSky()
    {
        var w = WeatherService.Current;
        if (w == null) return Sky.Unknown;
        return w.Code switch
        {
            0 or 1 => w.IsDay ? Sky.ClearDay : Sky.ClearNight,
            2 or 3 => Sky.Cloudy,
            45 or 48 => Sky.Fog,
            >= 51 and <= 67 or >= 80 and <= 82 => Sky.Rain,
            >= 71 and <= 77 or 85 or 86 => Sky.Snow,
            >= 95 => Sky.Storm,
            _ => Sky.Cloudy,
        };
    }
}
