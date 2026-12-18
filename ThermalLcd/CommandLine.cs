using ThermalLcd.Device;
using ThermalLcd.Lighting;
using ThermalLcd.Sensors;

namespace ThermalLcd;

/// <summary>
/// Command-line modes that run instead of the app:
/// <c>--install-startup</c> (start with Windows as admin; run elevated) and diagnostics that print to the console:
/// <c>--probe</c> / <c>--test</c> (screen handshake / test pattern), <c>--sensors</c>, <c>--render-templates dir [town]</c>,
/// <c>--bench [seconds] [fps] [quality]</c>, <c>--effects-test</c>, <c>--lighting-state</c>, <c>--kraken</c>.
/// </summary>
internal static class CommandLine
{
    /// <summary>The exit code if <paramref name="args"/> asked for one of these modes, otherwise null (start the app).</summary>
    public static int? Run(string[] args) => args.FirstOrDefault() switch
    {
        "--install-startup" => UI.MainForm.InstallStartupFromCommandLine(),
        "--probe" => ProbeAsync(sendTest: false).GetAwaiter().GetResult(),
        "--test" => ProbeAsync(sendTest: true).GetAwaiter().GetResult(),
        "--sensors" => ListSensors(),
        "--render-templates" when args.Length > 1 => RenderTemplates(args[1], args.Length > 2 ? args[2] : ""),
        "--bench" => Bench(args),
        "--effects-test" => EffectsTest(),
        "--lighting-state" => LightingState(),
        "--kraken" => KrakenProbe(),
        _ => null,
    };

    /// <summary>Handshake with the LCD and, with --test, show a test pattern for 5 seconds.</summary>
    private static async Task<int> ProbeAsync(bool sendTest)
    {
        try
        {
            using var dev = await LcdDevice.OpenAsync(CancellationToken.None);
            Console.WriteLine($"path   : {dev.DevicePath}");
            Console.WriteLine($"type   : 0x{dev.ScreenType:X2} ({dev.ScreenType})  sub-mode: 0x{dev.SubMode:X2}");
            Console.WriteLine($"size   : {(dev.ResolutionKnown ? $"{dev.NativeSize.Width}x{dev.NativeSize.Height}" : "unknown type")}");
            Console.WriteLine($"serial : {dev.Serial}");
            Console.WriteLine($"reply  : {Convert.ToHexString(dev.LastReply)}");
            if (!sendTest) return 0;

            var size = dev.ResolutionKnown ? dev.NativeSize : new Size(480, 480);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int frames = 0;
            while (sw.Elapsed < TimeSpan.FromSeconds(5))
            {
                using var bmp = new Bitmap(size.Width, size.Height);
                using (var g = Graphics.FromImage(bmp))
                {
                    using var bg = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(Point.Empty, size), Color.MidnightBlue, Color.DarkOrange, 45f);
                    g.FillRectangle(bg, new Rectangle(Point.Empty, size));
                    using var font = new Font("Segoe UI", size.Height / 12f, FontStyle.Bold);
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.DrawString($"Rigglow\n{size.Width}x{size.Height}\nframe {frames}", font, Brushes.White, 20, 20);
                }
                await dev.SendJpegAsync(Rendering.JpegEncoder.Encode(bmp, 85), size.Width, size.Height, CancellationToken.None);
                frames++;
            }
            Console.WriteLine($"sent   : {frames} frames in {sw.Elapsed.TotalSeconds:F1}s ({frames / sw.Elapsed.TotalSeconds:F1} fps)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("error  : " + ex.Message);
            return 1;
        }
    }

    /// <summary>Every sensor with its value, then what each automatic key picks.</summary>
    private static int ListSensors()
    {
        var svc = SensorService.Instance;
        using var ready = new ManualResetEventSlim();
        int polls = 0;
        svc.Updated += () => { if (++polls >= 3) ready.Set(); };
        svc.Start();
        ready.Wait(TimeSpan.FromSeconds(20));
        Console.WriteLine($"error: {svc.Error ?? "none"}");
        foreach (var r in svc.All.OrderBy(r => r.Hardware).ThenBy(r => r.Type).ThenBy(r => r.Name))
            Console.WriteLine($"{r.Hardware} | {r.HardwareType} | {r.Type} | {r.Name} = {r.Value?.ToString("0.###") ?? "null"}{r.Unit}   [{r.Id}]");
        Console.WriteLine("--- auto picks ---");
        foreach (var key in new[] { "cpu-temp", "cpu-load", "cpu-clock", "cpu-power", "gpu-temp", "gpu-load", "gpu-clock", "gpu-power", "gpu-mem", "ram-load", "ram-used", "net-down", "net-up", "disk-read", "disk-write", "fan" })
        {
            var r = svc.FindAuto(key);
            Console.WriteLine($"{key,-10} -> {(r == null ? "none" : $"{r.DisplayName} = {r.Value:0.###}{r.Unit}")}");
        }
        svc.Dispose();
        return 0;
    }

    /// <summary>Draw every template with live data into PNGs.</summary>
    private static int RenderTemplates(string dir, string weatherTown)
    {
        Directory.CreateDirectory(dir);
        PingService.Configure("1.1.1.1");
        WeatherService.Configure(weatherTown, false);
        MediaService.Start();
        var svc = SensorService.Instance;
        svc.Start();
        // A few seconds of history for the graphs; keep the audio capture awake for the visualizers meanwhile.
        for (int i = 0; i < 24; i++) { AudioService.Spectrum(1); Thread.Sleep(500); }
        using var renderer = new Rendering.FrameRenderer();
        var noVideos = new Dictionary<Layout.VideoElement, Bitmap>();
        foreach (var t in Layout.Templates.All)
        {
            var cfg = new Layout.LayoutConfig { Screen = new Layout.ScreenSettings { BackgroundColor = Color.FromArgb(16, 18, 28) } };
            foreach (var el in t.Create())
            {
                el.X += 30; el.Y += 30;
                if (el is Layout.ISensorElement se && se.AutoSensor != null) se.SensorId = svc.FindAuto(se.AutoSensor)?.Id ?? "";
                if (el is Layout.GraphElement { AutoSensor2: { } k2 } gr) gr.Sensor2Id = svc.FindAuto(k2)?.Id ?? "";
                cfg.Elements.Add(el);
            }
            using var bmp = renderer.Render(cfg, new Size(700, 260), null, noVideos, 1, out var boxes);
            var file = Path.Combine(dir, string.Concat(t.Name.Split(Path.GetInvalidFileNameChars())).Replace(' ', '_') + ".png");
            bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            Console.WriteLine($"{t.Name,-24} {boxes.Length} items drawn -> {file}");
        }
        svc.Dispose();
        return 0;
    }

    /// <summary>Run the saved layout against the screen for a while and print the timing of each stage.</summary>
    private static int Bench(string[] args)
    {
        int seconds = args.Length > 1 && int.TryParse(args[1], out var sec) ? sec : 12;
        var cfg = Layout.LayoutConfig.Load(Layout.LayoutConfig.DefaultPath);
        if (args.Length > 2 && int.TryParse(args[2], out var fps)) cfg.Screen.Fps = fps;
        if (args.Length > 3 && int.TryParse(args[3], out var q)) cfg.Screen.JpegQuality = q;
        Console.WriteLine($"fps target {cfg.Screen.Fps}, quality {cfg.Screen.JpegQuality}, rotation {cfg.Screen.Rotation}, " +
                          $"ffmpeg {Rendering.VideoSource.FindFfmpeg(cfg.Screen.FfmpegPath) ?? "MISSING"}");
        SensorService.Instance.Start();
        using var engine = new DisplayEngine(cfg);
        engine.InfoChanged += s => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");
        engine.DeviceStatusChanged += s => Console.WriteLine($"{DateTime.Now:HH:mm:ss} screen: {s}");
        engine.Start();
        Thread.Sleep(seconds * 1000);
        return 0;
    }

    /// <summary>Run every lighting effect for real (live sensors, audio, weather, album art), with and without fan rings.</summary>
    private static int EffectsTest()
    {
        SensorService.Instance.Start();
        int failures = 0;
        foreach (var effect in Enum.GetValues<LightEffect>())
            foreach (int fans in new[] { 1, 3 })
            {
                var rule = new ZoneLighting { Effect = effect, Fans = fans, Color = Color.Blue, Color2 = Color.Red };
                var states = new Dictionary<int, EffectState>();
                try
                {
                    int lit = 0;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int f = 0; f < 60; f++)
                    {
                        ColorSources.UpdateBeat(0);
                        var c = Effects.RenderZone(rule, 40, f / 30f, i => states.TryGetValue(i, out var s) ? s : states[i] = new EffectState());
                        if (c.Length != 40) throw new Exception($"got {c.Length} LEDs");
                        lit = c.Count(x => x.R + x.G + x.B > 0);
                    }
                    Console.WriteLine($"{effect,-12} fans {fans}: ok, {lit,2}/40 lit, {sw.Elapsed.TotalMilliseconds / 60:0.00} ms/frame");
                }
                catch (Exception ex) { failures++; Console.WriteLine($"{effect,-12} fans {fans}: FAILED {ex.GetType().Name}: {ex.Message}"); }
            }
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Read-only Kraken check: firmware, screen settings and a few status readings. Sends no curves or pictures.</summary>
    private static int KrakenProbe()
    {
        foreach (var pid in KrakenHid.Models.Keys)
            foreach (var path in HidNative.FindDevicePaths(KrakenHid.VendorId, pid))
            {
                // Access 0: query only, works while another program has it open.
                using var h = HidNative.CreateFile(path, 0, HidNative.FileShareRead | HidNative.FileShareWrite, IntPtr.Zero, HidNative.OpenExisting, 0, IntPtr.Zero);
                if (h.IsInvalid) { Console.WriteLine($"iface  : {path} (can't open)"); continue; }
                var c = HidNative.GetCaps(h);
                Console.WriteLine($"iface  : usage {c.UsagePage:X4}:{c.Usage:X4} in {c.InputReportByteLength} out {c.OutputReportByteLength} feat {c.FeatureReportByteLength}  {path}");
            }
        try
        {
            using var hid = KrakenHid.Open();
            Console.WriteLine($"found  : {hid.Name} (1E71:{hid.ProductId:X4}), screen {hid.LcdSize}x{hid.LcdSize}");
            using var t = new CancellationTokenSource(10000);
            hid.SendAsync([0x70, 0x02, 0x01, 0xB8, 0x01], t.Token).GetAwaiter().GetResult();
            hid.SendAsync([0x70, 0x01], t.Token).GetAwaiter().GetResult();
            var fw = hid.RequestAsync([0x10, 0x01], t.Token).GetAwaiter().GetResult();
            Console.WriteLine($"fw     : {fw[0x11]}.{fw[0x12]}.{fw[0x13]}");
            var lcd = hid.RequestAsync([0x30, 0x01], t.Token).GetAwaiter().GetResult();
            Console.WriteLine($"screen : brightness {lcd[0x18]}%, orientation {lcd[0x1A] * 90}°");
            try
            {
                var acc = hid.RequestAsync([0x20, 0x03], t.Token).GetAwaiter().GetResult();
                Console.WriteLine($"rgb    : {acc[14]} channels; accessory ids per channel (6 slots each):");
                for (int ch = 0; ch < Math.Min((int)acc[14], 4); ch++)
                    Console.WriteLine($"         channel {ch + 1}: {Convert.ToHexString(acc, 15 + ch * 6, 6)}");
                Console.WriteLine($"         raw: {Convert.ToHexString(acc, 0, 48)}");
            }
            catch (Exception ex) { Console.WriteLine("rgb    : " + ex.Message); }
            for (int i = 0; i < 3; i++)
            {
                var m = hid.RequestAsync([0x74, 0x01], t.Token).GetAwaiter().GetResult();
                Console.WriteLine($"status : liquid {m[15] + m[16] / 10f:0.0} °C, pump {m[18] << 8 | m[17]} rpm ({m[19]}%), fans {m[24] << 8 | m[23]} rpm ({m[25]}%)");
                Thread.Sleep(1000);
            }
            try { using var bulk = WinUsbPipe.Open(KrakenHid.VendorId, hid.ProductId, 0, 0x02); Console.WriteLine("data   : USB data interface opened OK"); }
            catch (Exception ex) { Console.WriteLine("data   : " + ex.Message); }
            return 0;
        }
        catch (Exception ex) { Console.WriteLine("error  : " + ex.Message); return 1; }
    }

    /// <summary>What the running OpenRGB server holds: each device's mode and the first colours of each zone. Read-only.</summary>
    private static int LightingState()
    {
        using var client = OpenRgbClient.ConnectAsync("127.0.0.1", 6742, CancellationToken.None).GetAwaiter().GetResult();
        foreach (var d in client.DevicesAsync(CancellationToken.None).GetAwaiter().GetResult())
        {
            Console.WriteLine($"#{d.Index} {d.Name}: mode {d.ActiveMode} ({(d.ActiveMode >= 0 && d.ActiveMode < d.Modes.Count ? d.Modes[d.ActiveMode] : "?")})");
            int at = 0;
            foreach (var z in d.Zones)
            {
                var cols = d.Colors.Skip(at).Take(z.LedsCount).Select(c => $"{c.R:X2}{c.G:X2}{c.B:X2}");
                int lit = d.Colors.Skip(at).Take(z.LedsCount).Count(c => c.R + c.G + c.B > 30);
                Console.WriteLine($"    {z.Name}: {z.LedsCount} LEDs (range {z.LedsMin}-{z.LedsMax}), {lit} lit  {string.Join(" ", cols.Take(8))}");
                at += z.LedsCount;
            }
        }
        return 0;
    }
}
