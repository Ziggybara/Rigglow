namespace ThermalLcd.Lighting;

/// <summary>What an effect remembers between frames (one per zone, or per fan when a header has several).</summary>
internal sealed class EffectState
{
    public float[] A = [];        // per-LED: level, heat, twinkle…
    public float[] B = [];        // per-LED: colour mix
    public float Level;           // music / beat level
    public int Beat = -1;         // last beat count seen
    public int ColorIndex;
    public float Kick, ColorMix, HueShift; // beat: pulse that decays, colour position gliding between colours
    public double LastT = -1;
    public Color[] Smoothed = [];
    public readonly List<(float Center, float Start, float Mix)> Ripples = [];
    public readonly List<(float Pos, float Speed)> Drops = []; // matrix rain
    public readonly Random Rng = new();

    public void Size(int n)
    {
        if (A.Length == n) return;
        A = new float[n];
        B = new float[n];
        Smoothed = new Color[n];
    }
}

/// <summary>The effects: each fills one strip of LEDs for time t (seconds).</summary>
internal static class Effects
{
    private static readonly Color Unlit = Color.Black;

    /// <summary>
    /// Colours for a zone: split over its fans when it has several (each fan runs the effect on its own ring).
    /// <paramref name="preview"/>: for the editor — sensors sweep and the music/beat is made up.
    /// </summary>
    public static Color[] RenderZone(ZoneLighting r, int n, float t, Func<int, EffectState> state, bool preview = false)
    {
        int fans = Math.Clamp(r.Fans, 1, Math.Max(1, n));
        if (fans <= 1) return Render(r, n, t, state(0), preview);

        var all = new Color[n];
        int per = n / fans;
        for (int f = 0; f < fans; f++)
        {
            var ring = Render(r, per, t, state(f), preview);
            Array.Copy(ring, 0, all, f * per, per);
        }
        return all; // LEDs left over after whole fans stay dark
    }

    public static Color[] Render(ZoneLighting r, int n, float t, EffectState s, bool preview = false)
    {
        s.Size(n);
        var c = new Color[n];
        float speed = Math.Clamp(r.Speed, 1, 100) / 100f;
        float dt = s.LastT < 0 ? 0.033f : (float)Math.Clamp(t - s.LastT, 0, 0.2);
        s.LastT = t;

        switch (r.Effect)
        {
            case LightEffect.Off:
                Array.Fill(c, Unlit);
                break;
            case LightEffect.Static:
                Array.Fill(c, r.Color);
                break;
            case LightEffect.Gradient:
                for (int i = 0; i < n; i++) c[i] = Lerp(r.Color, r.Color2, n == 1 ? 0 : i / (float)(n - 1));
                break;
            case LightEffect.Breathing:
            {
                float hz = 0.1f + speed * 0.9f;
                float k = 0.08f + 0.92f * (0.5f - 0.5f * MathF.Cos(2 * MathF.PI * hz * t));
                Array.Fill(c, Scale(r.Color, k));
                break;
            }
            case LightEffect.ColorCycle:
                Array.Fill(c, Hue(t * (5 + speed * 115)));
                break;
            case LightEffect.Rainbow:
                for (int i = 0; i < n; i++) c[i] = Hue(i * 360f / Math.Max(n, 1) - t * (10 + speed * 350));
                break;
            case LightEffect.Comet:
                Comet(c, r.Color, r.Color2, t * (0.15f + speed * 1.6f), Math.Max(3, n / 3f));
                break;
            case LightEffect.Fire:
                Fire(c, s, dt, speed);
                break;
            case LightEffect.Starfield:
                Starfield(c, s, dt, speed, r.Color, r.Color2);
                break;
            case LightEffect.Ripple:
                Ripple(c, s, t, speed, r.Color, r.Color2);
                break;
            case LightEffect.Matrix:
                Matrix(c, s, dt, speed);
                break;
            case LightEffect.Sensor:
            {
                float f;
                if (preview) f = 0.5f - 0.5f * MathF.Cos(t * 0.9f);
                else
                {
                    var reading = r.SensorId.Length > 0 ? Sensors.SensorService.Instance.TryGet(r.SensorId) : Sensors.SensorService.Instance.FindAuto("cpu-temp");
                    float v = reading?.Value ?? r.Low;
                    f = r.High == r.Low ? 0 : Math.Clamp((v - r.Low) / (r.High - r.Low), 0, 1);
                }
                // Glide to new readings (sensors update once a second) instead of stepping.
                if (s.Beat < 0) { s.Level = f; s.Beat = 0; }
                s.Level += (f - s.Level) * Math.Min(1, dt * 2.5f);
                f = s.Level;
                var col = HsvLerp(r.Color, r.Color2, f);
                if (!r.AsBar) Array.Fill(c, col);
                else
                {
                    float lit = f * n;
                    for (int i = 0; i < n; i++) c[i] = Scale(col, Math.Clamp(lit - i, 0, 1));
                }
                break;
            }
            case LightEffect.Music:
            {
                var bands = preview ? FakeSpectrum(8, t) : Sensors.AudioService.Spectrum(8, 30, 4000, r.Sensitivity);
                // Loudness, mostly bass, with a quick (not instant) rise and a smooth fade set by Fade (Speed),
                // never dropping below a glow: pulses with the music instead of strobing.
                float level = Math.Clamp(bands.Take(3).Average() * 0.7f + bands.Average() * 0.5f, 0, 1);
                // Swell up over ~100 ms and ease back down (half-life set by Speed), never below a glow.
                float halfLife = 0.15f + 0.5f * (1 - speed);
                s.Level = level > s.Level
                    ? s.Level + (level - s.Level) * Math.Min(1, dt * 10)
                    : level + (s.Level - level) * MathF.Pow(0.5f, dt / halfLife);
                float shown = Math.Clamp(s.Level, 0, 1);
                Array.Fill(c, Scale(Lerp(r.Color, r.Color2, shown), 0.3f + 0.7f * shown));
                break;
            }
            case LightEffect.Spectrum:
            {
                var bands = preview ? FakeSpectrum(n, t) : Sensors.AudioService.Spectrum(n, 40, 12000, r.Sensitivity);
                // Each LED rises quickly but not instantly, falls back with a half-life set by Speed (per second,
                // not per frame), is softened with its neighbours, and keeps a low glow: bars that move, not flicker.
                float halfLife = 0.12f + 0.4f * (1 - speed);
                float fall = MathF.Pow(0.5f, dt / halfLife), rise = Math.Min(1, dt * 14);
                for (int i = 0; i < n; i++)
                {
                    float left = bands[Math.Max(0, i - 1)], right = bands[Math.Min(n - 1, i + 1)];
                    float want = MathF.Pow(bands[i] * 0.6f + (left + right) * 0.2f, 1.2f);
                    s.A[i] = want > s.A[i] ? s.A[i] + (want - s.A[i]) * rise : want + (s.A[i] - want) * fall;
                    float v = Math.Clamp(s.A[i], 0, 1);
                    c[i] = Scale(Lerp(r.Color, r.Color2, v), 0.12f + 0.88f * v);
                }
                break;
            }
            case LightEffect.Beat:
            {
                int beat = preview ? (int)(t / 0.48f) : ColorSources.BeatCount;
                if (beat != s.Beat)
                {
                    if (s.Beat >= 0) { s.Kick = 1; s.ColorIndex++; }
                    s.Beat = beat;
                }
                // Each kick swells up (~80 ms) and fades over roughly a beat (half-life set by Speed); the bass keeps
                // a glow between kicks and it never drops below 40%: the lights breathe with the beat instead of strobing.
                float halfLife = 0.15f + 0.45f * (1 - speed);
                s.Kick *= MathF.Pow(0.5f, dt / halfLife);
                float target = Math.Max(s.Kick, preview ? 0 : ColorSources.Bass * 0.5f);
                s.Level += (target - s.Level) * Math.Min(1, dt * (target > s.Level ? 12 : 8));
                // The colour moves on once per bar (4 beats) and blends over about a second.
                int bar = s.ColorIndex / 4;
                s.ColorMix += ((bar % 2) - s.ColorMix) * Math.Min(1, dt * 2.5f);
                s.HueShift += (bar * 47 - s.HueShift) * Math.Min(1, dt * 2.5f);
                var col = r.Color.ToArgb() == r.Color2.ToArgb()
                    ? Hue(s.HueShift + r.Color.GetHue())
                    : Lerp(r.Color, r.Color2, s.ColorMix);
                Array.Fill(c, Scale(col, 0.4f + 0.6f * Math.Clamp(s.Level, 0, 1)));
                break;
            }
            case LightEffect.ScreenMatch:
                Palette(c, s, preview ? PreviewPalette(t) : ColorSources.ScreenPalette, r.Color, 1 - MathF.Exp(-dt * 4));
                break;
            case LightEffect.AlbumArt:
                // Slow cross-fade (~1.5 s) to the new cover's colours.
                Palette(c, s, preview ? PreviewPalette(t + 3) : ColorSources.AlbumPalette(), r.Color, 1 - MathF.Exp(-dt * 2));
                break;
            case LightEffect.Weather:
                Weather(c, s, t, dt, preview ? (ColorSources.Sky)(1 + (int)(t / 3) % 7) : ColorSources.CurrentSky(), r.Color);
                break;
            default:
                if (r.Effect >= LightEffect.KrakenSpectrum) KrakenLookalike(c, r, s, t, dt);
                break;
        }
        return c;
    }

    // ---------- the Kraken's built-in effects ----------

    /// <summary>The five speeds the Kraken's built-in effects have (0 slowest … 4 fastest), from the 1-100 slider.</summary>
    public static int KrakenSpeedLevel(int speed) => Math.Clamp((Math.Clamp(speed, 1, 100) - 1) / 20, 0, 4);

    /// <summary>
    /// What a Kraken built-in effect looks like, drawn here: for the editor's previews, and for zones on other devices
    /// (the Kraken itself animates them on its own).
    /// </summary>
    private static void KrakenLookalike(Color[] c, ZoneLighting r, EffectState s, float t, float dt)
    {
        int n = c.Length;
        float level = KrakenSpeedLevel(r.Speed);           // 0..4
        float rate = 0.35f + level * 0.35f;                 // cycles a second, roughly
        float dir = r.Reverse ? -1 : 1;
        switch (r.Effect)
        {
            case LightEffect.KrakenSpectrum:
                Array.Fill(c, Hue(t * rate * 60));
                break;
            case LightEffect.KrakenRainbowFlow:
                for (int i = 0; i < n; i++) c[i] = Hue(i * 360f / Math.Max(n, 1) - dir * t * rate * 120);
                break;
            case LightEffect.KrakenSuperRainbow:
                for (int i = 0; i < n; i++) c[i] = Hue(i * 720f / Math.Max(n, 1) - dir * t * rate * 240);
                break;
            case LightEffect.KrakenRainbowPulse:
            {
                float k = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * t * rate * 0.5f);
                Array.Fill(c, Scale(Hue(MathF.Floor(t * rate * 0.5f) * 67), k));
                break;
            }
            case LightEffect.KrakenFading:
            {
                float k = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * t * rate * 0.3f);
                Array.Fill(c, Lerp(r.Color, r.Color2, k));
                break;
            }
            case LightEffect.KrakenBreathing:
            case LightEffect.KrakenPulse:
            {
                float phase = t * rate * 0.4f;
                bool second = ((int)phase & 1) == 1 && r.Color2 != r.Color;
                float k = r.Effect == LightEffect.KrakenPulse
                    ? MathF.Pow(1 - (phase % 1), 3)                       // quick flash, slow fade
                    : 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * phase);       // smooth in and out
                Array.Fill(c, Scale(second ? r.Color2 : r.Color, k));
                break;
            }
            case LightEffect.KrakenMarquee:
            {
                float shift = dir * t * rate * 6;
                for (int i = 0; i < n; i++) c[i] = (((int)MathF.Floor(i - shift) % 6 + 6) % 6) < 3 ? r.Color : Unlit;
                break;
            }
            case LightEffect.KrakenCoverMarquee:
            {
                float pos = t * rate * 0.5f;
                int lap = (int)pos;
                float fill = (pos - lap) * n;
                var now = (lap & 1) == 0 ? r.Color : r.Color2;
                var before = (lap & 1) == 0 ? r.Color2 : r.Color;
                for (int i = 0; i < n; i++)
                {
                    int at = r.Reverse ? n - 1 - i : i;
                    c[i] = at < fill ? now : before;
                }
                break;
            }
            case LightEffect.KrakenAlternating:
            {
                float shift = dir * t * rate * 2;
                int size = Math.Max(1, n / 8);
                for (int i = 0; i < n; i++) c[i] = (((int)MathF.Floor((i - shift) / size) % 2) + 2) % 2 == 0 ? r.Color : r.Color2;
                break;
            }
            case LightEffect.KrakenCandle:
            {
                s.Size(n);
                for (int i = 0; i < n; i++)
                {
                    float target = 0.55f + 0.45f * Noise(i * 13.7f + t * (2 + level));
                    s.A[i] += (target - s.A[i]) * Math.Min(1, dt * 10);
                    c[i] = Scale(r.Color, Math.Clamp(s.A[i], 0, 1));
                }
                break;
            }
            case LightEffect.KrakenStarryNight:
                Starfield(c, s, dt, 0.2f + level * 0.15f, r.Color, r.Color);
                break;
        }
    }

    // ---------- animated ----------

    /// <summary>A bright head running round the strip with a fading tail (Colour → Second colour).</summary>
    private static void Comet(Color[] c, Color head, Color tail, float laps, float length)
    {
        int n = c.Length;
        float pos = (laps - MathF.Floor(laps)) * n;
        for (int i = 0; i < n; i++)
        {
            float d = pos - i;
            if (d < 0) d += n;
            c[i] = d < length ? Scale(Lerp(head, tail, d / length), MathF.Pow(1 - d / length, 2)) : Unlit;
        }
    }

    /// <summary>Flickering flames: heat rises from the start of the strip and cools as it goes.</summary>
    private static void Fire(Color[] c, EffectState s, float dt, float speed)
    {
        // A flame from smooth noise (no random jumps): every LED flickers on its own, hotter at the start of the
        // strip, eased so it never snaps, and never colder than glowing embers.
        int n = c.Length;
        float time = (float)s.LastT, rate = 1.2f + speed * 3.5f;
        float ease = Math.Min(1, dt * 8);
        for (int i = 0; i < n; i++)
        {
            float flicker = 0.6f * Noise(time * rate + i * 0.9f) + 0.4f * Noise(time * rate * 2.3f + i * 2.1f + 50);
            float falloff = n == 1 ? 1 : 1 - 0.45f * i / (n - 1);
            float heat = 0.28f + 0.72f * flicker * falloff;
            s.A[i] = s.A[i] == 0 ? heat : s.A[i] + (heat - s.A[i]) * ease;
            c[i] = HeatColor(s.A[i]);
        }
    }

    /// <summary>Smooth 1-D value noise in 0..1.</summary>
    private static float Noise(float x)
    {
        int i = (int)MathF.Floor(x);
        float f = x - i, u = f * f * (3 - 2 * f);
        return Hash(i) + (Hash(i + 1) - Hash(i)) * u;
    }

    private static float Hash(int i)
    {
        uint h = (uint)i * 2654435761u;
        h ^= h >> 15; h *= 2246822519u; h ^= h >> 13;
        return (h & 0xFFFF) / 65535f;
    }

    private static Color HeatColor(float h)
    {
        h = Math.Clamp(h, 0, 1);
        return h < 0.4f ? Color.FromArgb((int)(h / 0.4f * 255), 0, 0)
             : h < 0.8f ? Color.FromArgb(255, (int)((h - 0.4f) / 0.4f * 150), 0)
             : Color.FromArgb(255, 150 + (int)((h - 0.8f) / 0.2f * 90), (int)((h - 0.8f) / 0.2f * 60));
    }

    /// <summary>LEDs light up at random and fade out, each somewhere between the two colours.</summary>
    private static void Starfield(Color[] c, EffectState s, float dt, float speed, Color a, Color b)
    {
        int n = c.Length;
        float spawn = n * (0.3f + speed * 2.5f) * dt / 4;
        // A[i] runs -1 → 0 while a star fades in (~0.15 s), then 1 → 0 while it fades out.
        for (int i = 0; i < n; i++)
            s.A[i] = s.A[i] < 0 ? (s.A[i] + dt * 7 >= 0 ? 1 : s.A[i] + dt * 7) : Math.Max(0, s.A[i] - dt * (0.6f + speed * 1.5f));
        while (spawn > 0)
        {
            if (s.Rng.NextSingle() < spawn)
            {
                int i = s.Rng.Next(n);
                if (s.A[i] < 0.2f && s.A[i] >= 0) { s.A[i] = -1 + s.A[i]; s.B[i] = s.Rng.NextSingle(); }
            }
            spawn -= 1;
        }
        for (int i = 0; i < n; i++)
        {
            float v = s.A[i] < 0 ? 1 + s.A[i] : s.A[i];
            c[i] = Scale(Lerp(a, b, s.B[i]), v * v);
        }
    }

    private static readonly Color MatrixGreen = Color.FromArgb(0, 255, 50), MatrixHead = Color.FromArgb(200, 255, 210);

    /// <summary>
    /// Digital rain: drops with near-white heads fall along the strip at their own speeds and leave green trails that
    /// fade away, while dim green specks flash on and off in between.
    /// </summary>
    private static void Matrix(Color[] c, EffectState s, float dt, float speed)
    {
        int n = c.Length;
        // A: trail left by drops (1 → 0). B: a faint flash (fades faster).
        float fade = dt * (1.0f + speed * 2.5f);
        for (int i = 0; i < n; i++)
        {
            s.A[i] = Math.Max(0, s.A[i] - fade);
            s.B[i] = Math.Max(0, s.B[i] - dt * 2.5f);
        }
        for (float k = (0.3f + speed * 2.2f) * Math.Max(1, n / 12f) * dt; k > 0; k--)
            if (s.Rng.NextSingle() < k) s.Drops.Add((-1, (3 + speed * 30) * (0.6f + 0.8f * s.Rng.NextSingle())));
        for (float k = n * dt * 0.5f; k > 0; k--)
            if (s.Rng.NextSingle() < k) s.B[s.Rng.Next(n)] = 0.15f + 0.25f * s.Rng.NextSingle();

        for (int i = 0; i < n; i++)
            c[i] = Scale(MatrixGreen, Math.Max(s.A[i] * s.A[i], s.B[i]));
        for (int d = s.Drops.Count - 1; d >= 0; d--)
        {
            var (pos, v) = s.Drops[d];
            float next = pos + v * dt;
            // Every LED the drop passed this frame lights up, so fast drops leave unbroken trails.
            for (int i = Math.Max(0, (int)MathF.Ceiling(pos)); i <= Math.Min(n - 1, (int)next); i++) s.A[i] = 1;
            if (next >= n) { s.Drops.RemoveAt(d); continue; }
            s.Drops[d] = (next, v);
            if (next >= 0) c[(int)next] = MatrixHead;
        }
    }

    /// <summary>Drops land at random spots and spread out both ways, fading.</summary>
    private static void Ripple(Color[] c, EffectState s, float t, float speed, Color a, Color b)
    {
        int n = c.Length;
        float interval = 1.6f - speed * 1.2f;
        if (s.Ripples.Count == 0 || t - s.Ripples[^1].Start > interval)
            s.Ripples.Add((s.Rng.NextSingle() * n, t, s.Rng.NextSingle()));
        float life = 1.8f, spread = n * (0.35f + speed * 0.4f);
        s.Ripples.RemoveAll(rp => t - rp.Start > life);
        var acc = new float[n * 3];
        foreach (var (center, start, mix) in s.Ripples)
        {
            float age = (t - start) / life, radius = age * spread, fade = (1 - age) * (1 - age);
            var col = Lerp(a, b, mix);
            for (int i = 0; i < n; i++)
            {
                float d = Math.Abs(Math.Abs(i - center) - radius);
                float k = MathF.Exp(-d * d / 2.5f) * fade;
                acc[i * 3] += col.R * k; acc[i * 3 + 1] += col.G * k; acc[i * 3 + 2] += col.B * k;
            }
        }
        for (int i = 0; i < n; i++)
            c[i] = Color.FromArgb(Math.Min(255, (int)acc[i * 3]), Math.Min(255, (int)acc[i * 3 + 1]), Math.Min(255, (int)acc[i * 3 + 2]));
    }

    // ---------- colours from elsewhere ----------

    /// <summary>Spread a palette along the strip as a smooth blend, easing from the old colours to new ones.</summary>
    private static void Palette(Color[] c, EffectState s, Color[] palette, Color fallback, float ease)
    {
        int n = c.Length;
        if (palette.Length == 0) palette = [fallback];
        for (int i = 0; i < n; i++)
        {
            Color target;
            if (palette.Length == 1) target = palette[0];
            else
            {
                float x = n == 1 ? 0 : i / (float)(n - 1) * (palette.Length - 1);
                int k = Math.Min((int)x, palette.Length - 2);
                target = Lerp(palette[k], palette[k + 1], x - k);
            }
            var old = s.Smoothed[i];
            s.Smoothed[i] = old.IsEmpty ? target : Lerp(old, target, ease);
            c[i] = s.Smoothed[i];
        }
    }

    private static Color[] PreviewPalette(float t)
    {
        float h = t * 12;
        return [FromHsv(h, 0.9f, 1), FromHsv(h + 70, 0.8f, 1), FromHsv(h + 160, 0.9f, 1)];
    }

    /// <summary>An ambient look for the weather outside.</summary>
    private static void Weather(Color[] c, EffectState s, float t, float dt, ColorSources.Sky sky, Color fallback)
    {
        int n = c.Length;
        switch (sky)
        {
            case ColorSources.Sky.ClearDay:
            {
                float k = 0.8f + 0.2f * MathF.Sin(t * 0.6f);
                for (int i = 0; i < n; i++) c[i] = Scale(Lerp(Color.FromArgb(255, 150, 20), Color.FromArgb(255, 210, 90), 0.5f + 0.5f * MathF.Sin(t * 0.4f + i * 0.3f)), k);
                break;
            }
            case ColorSources.Sky.ClearNight:
                Starfield(c, s, dt, 0.15f, Color.FromArgb(200, 210, 255), Color.FromArgb(120, 150, 255));
                for (int i = 0; i < n; i++) c[i] = Add(c[i], Color.FromArgb(0, 6, 30));
                break;
            case ColorSources.Sky.Cloudy:
                for (int i = 0; i < n; i++)
                    c[i] = Lerp(Color.FromArgb(70, 90, 130), Color.FromArgb(150, 165, 190), 0.5f + 0.5f * MathF.Sin(t * 0.35f + i * 0.5f));
                break;
            case ColorSources.Sky.Fog:
                for (int i = 0; i < n; i++) c[i] = Scale(Color.FromArgb(140, 150, 165), 0.45f + 0.1f * MathF.Sin(t * 0.3f + i * 0.2f));
                break;
            case ColorSources.Sky.Rain:
            {
                // Drops falling along the strip over a deep blue.
                for (int i = 0; i < n; i++) s.A[i] = Math.Max(0, s.A[i] - dt * 2.5f);
                for (int i = 0; i < n - 1; i++) if (s.A[i] > 0.9f) s.A[i + 1] = Math.Max(s.A[i + 1], 0.95f); // trickle on
                if (s.Rng.NextSingle() < dt * 4) s.A[0] = 1;
                if (s.Rng.NextSingle() < dt * 3) s.A[s.Rng.Next(n)] = 1;
                for (int i = 0; i < n; i++) c[i] = Lerp(Color.FromArgb(0, 20, 70), Color.FromArgb(120, 190, 255), s.A[i]);
                break;
            }
            case ColorSources.Sky.Snow:
                Starfield(c, s, dt, 0.35f, Color.White, Color.FromArgb(200, 225, 255));
                for (int i = 0; i < n; i++) c[i] = Add(c[i], Color.FromArgb(25, 30, 45));
                break;
            case ColorSources.Sky.Storm:
            {
                if (s.Level <= 0.01f && s.Rng.NextSingle() < dt * 0.35f) s.Level = 1;
                s.Level *= MathF.Pow(0.002f, dt);
                float flicker = s.Level > 0.3f && s.Rng.NextSingle() < 0.3f ? 0.4f : 1;
                for (int i = 0; i < n; i++) c[i] = Lerp(Color.FromArgb(20, 10, 60), Color.FromArgb(230, 230, 255), s.Level * flicker);
                break;
            }
            default:
                Array.Fill(c, fallback);
                break;
        }
    }

    // ---------- helpers ----------

    /// <summary>A made-up beat for previews: a kick twice a second, treble shimmering.</summary>
    private static float[] FakeSpectrum(int bands, float t)
    {
        var b = new float[bands];
        float beat = MathF.Pow(Math.Max(0, MathF.Cos(t * MathF.PI * 2.1f)), 6);
        for (int i = 0; i < bands; i++)
        {
            float x = bands == 1 ? 0 : i / (float)(bands - 1);
            b[i] = Math.Clamp(beat * (1 - x * 0.8f) + 0.35f * (0.5f + 0.5f * MathF.Sin(t * 7 + i * 1.7f)) * x, 0, 1);
        }
        return b;
    }

    private static Color Add(Color a, Color b) =>
        Color.FromArgb(Math.Min(255, a.R + b.R), Math.Min(255, a.G + b.G), Math.Min(255, a.B + b.B));

    public static Color Scale(Color c, float k)
    {
        k = Math.Clamp(k, 0, 1);
        return Color.FromArgb((int)(c.R * k + 0.5f), (int)(c.G * k + 0.5f), (int)(c.B * k + 0.5f));
    }

    public static Color Lerp(Color a, Color b, float f)
    {
        f = Math.Clamp(f, 0, 1);
        return Color.FromArgb((int)(a.R + (b.R - a.R) * f), (int)(a.G + (b.G - a.G) * f), (int)(a.B + (b.B - a.B) * f));
    }

    /// <summary>Full-saturation colour at hue degrees.</summary>
    public static Color Hue(float deg) => FromHsv(deg, 1, 1);

    /// <summary>Blend through the hues in between (blue → cyan → green → yellow → red), like a temperature scale.</summary>
    public static Color HsvLerp(Color a, Color b, float f)
    {
        float ha = a.GetHue(), hb = b.GetHue();
        float sa = Sat(a), sb = Sat(b), va = Math.Max(a.R, Math.Max(a.G, a.B)) / 255f, vb = Math.Max(b.R, Math.Max(b.G, b.B)) / 255f;
        if (sa < 0.05f) ha = hb;
        if (sb < 0.05f) hb = ha;
        // Go down the hue wheel (blue 214° → cyan → green → yellow → red 0°), the way temperature scales read,
        // rather than up through purple.
        if (hb > ha) hb -= 360;
        return FromHsv(ha + (hb - ha) * f, sa + (sb - sa) * f, va + (vb - va) * f);
    }

    private static float Sat(Color c)
    {
        int max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
        return max == 0 ? 0 : (max - min) / (float)max;
    }

    public static Color FromHsv(float h, float s, float v)
    {
        h = ((h % 360) + 360) % 360;
        float c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (float r, float g, float b) = h switch
        {
            < 60 => (c, x, 0f),
            < 120 => (x, c, 0f),
            < 180 => (0f, c, x),
            < 240 => (0f, x, c),
            < 300 => (x, 0f, c),
            _ => (c, 0f, x),
        };
        return Color.FromArgb(Math.Clamp((int)((r + m) * 255 + 0.5f), 0, 255), Math.Clamp((int)((g + m) * 255 + 0.5f), 0, 255), Math.Clamp((int)((b + m) * 255 + 0.5f), 0, 255));
    }
}
