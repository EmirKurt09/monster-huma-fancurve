using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.ServiceProcess;
using System.Threading;

// Custom fan curve for the Monster Huma H5 V4.2 (ITE IT5570 embedded controller).
//
// The controller firmware runs its own fan table and cannot be reconfigured, but it keeps the fan duty
// in the chip's PWM register and only nudges that register by 8 every 3 seconds towards its own target.
// This program holds the register at the duty its own curve asks for. If it stops for any reason, the
// firmware walks the fan back to its stock behaviour by itself within seconds.
public sealed class Config
{
    public double[] Temps = { 50, 60, 70, 80, 88, 95 };
    public double[] Rpms = { 900, 1800, 2800, 4000, 5300, 6800 };
    public double SmoothSeconds = 6;
    public double Hysteresis = 4;
    public double UpRpmPerSecond = 150;
    public double DownRpmPerSecond = 80;

    public const string DefaultText =
        "# FanCurve - fan eğrisi ayarları (Monster Huma H5 V4.2)\r\n" +
        "# Dosyayı kaydedince servis birkaç saniye içinde yeni ayarı kendisi okur, yeniden başlatma gerekmez.\r\n" +
        "#\r\n" +
        "# point <CPU sıcaklığı °C> <fan devri RPM>   -> noktalar arası doğrusal geçiş yapılır\r\n" +
        "# İlk noktanın altında ilk devir, son noktanın üstünde son devir kullanılır.\r\n" +
        "# 0 RPM = fan kapalı. Fan 700 RPM altında dönemez; en yüksek devir 6800 RPM.\r\n" +
        "# Güvenlik: ayar ne olursa olsun 92 °C'de en az 5900 RPM, 97 °C'de tam devir uygulanır.\r\n" +
        "point 50 900\r\n" +
        "point 60 1800\r\n" +
        "point 70 2800\r\n" +
        "point 80 4000\r\n" +
        "point 88 5300\r\n" +
        "point 95 6800\r\n" +
        "\r\n" +
        "# Sıcaklık kaç saniyelik ortalamayla yumuşatılsın (anlık sıçramalara tepki vermemek için)\r\n" +
        "smoothing_seconds 6\r\n" +
        "# Fan yavaşlamadan önce sıcaklık kaç derece düşmeli\r\n" +
        "hysteresis_c 4\r\n" +
        "# Fan saniyede en fazla kaç RPM hızlansın / yavaşlasın\r\n" +
        "ramp_up_rpm_per_second 150\r\n" +
        "ramp_down_rpm_per_second 80\r\n";

    static double Num(string s)
    {
        return double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    // Throws FormatException with a readable message when the file is not usable.
    public static Config Parse(string[] lines)
    {
        Config c = new Config();
        List<KeyValuePair<double, double>> pts = new List<KeyValuePair<double, double>>();
        foreach (string rawLine in lines)
        {
            string line = rawLine;
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line.Substring(0, hash);
            string[] p = line.Split(new[] { ' ', '\t', '=', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            string key = p[0].ToLowerInvariant();
            try
            {
                if (key == "point" && p.Length == 3) pts.Add(new KeyValuePair<double, double>(Num(p[1]), Num(p[2])));
                else if (key == "smoothing_seconds" && p.Length == 2) c.SmoothSeconds = Num(p[1]);
                else if (key == "hysteresis_c" && p.Length == 2) c.Hysteresis = Num(p[1]);
                else if (key == "ramp_up_rpm_per_second" && p.Length == 2) c.UpRpmPerSecond = Num(p[1]);
                else if (key == "ramp_down_rpm_per_second" && p.Length == 2) c.DownRpmPerSecond = Num(p[1]);
                else throw new FormatException("unknown line");
            }
            catch (Exception)
            {
                throw new FormatException("cannot read line: " + rawLine.Trim());
            }
        }
        if (pts.Count < 2) throw new FormatException("at least two 'point' lines are required");
        pts.Sort(delegate(KeyValuePair<double, double> a, KeyValuePair<double, double> b) { return a.Key.CompareTo(b.Key); });
        c.Temps = new double[pts.Count];
        c.Rpms = new double[pts.Count];
        for (int i = 0; i < pts.Count; i++)
        {
            if (i > 0 && pts[i].Key <= pts[i - 1].Key) throw new FormatException("two points share the same temperature");
            if (pts[i].Key < 0 || pts[i].Key > 110) throw new FormatException("temperature out of range: " + pts[i].Key);
            if (pts[i].Value < 0 || pts[i].Value > 7000) throw new FormatException("rpm out of range: " + pts[i].Value);
            c.Temps[i] = pts[i].Key;
            c.Rpms[i] = pts[i].Value;
        }
        if (c.SmoothSeconds < 0 || c.SmoothSeconds > 60) throw new FormatException("smoothing_seconds must be 0..60");
        if (c.Hysteresis < 0 || c.Hysteresis > 20) throw new FormatException("hysteresis_c must be 0..20");
        if (c.UpRpmPerSecond < 10 || c.DownRpmPerSecond < 10) throw new FormatException("ramp rates must be at least 10");
        return c;
    }

    public double RpmAt(double temp)
    {
        if (temp <= Temps[0]) return Rpms[0];
        for (int i = 1; i < Temps.Length; i++)
        {
            if (temp <= Temps[i])
                return Rpms[i - 1] + (Rpms[i] - Rpms[i - 1]) * (temp - Temps[i - 1]) / (Temps[i] - Temps[i - 1]);
        }
        return Rpms[Rpms.Length - 1];
    }
}

public static class FanCurve
{
    const int CHIP_ID = 0x5570;       // ITE IT5570
    const int DCR = 0x1809;           // PWM channel 7 duty register, 0..255, drives the fan
    const int RPM_HI = 0x0476;        // fan speed measured by the firmware, big-endian word
    const int MIN_RPM = 700;          // below this the fan stalls
    const int KICK_DUTY = 50;         // start-up duty for a stopped fan
    const double KICK_SECONDS = 1.5;
    const int HOT_C = 92, HOT_RPM = 5900, CRITICAL_C = 97;

    // Measured on this machine: PWM duty -> fan speed.
    static readonly double[] CalDuty = { 0, 26, 32, 38, 45, 55, 70, 90, 120, 160, 200, 255 };
    static readonly double[] CalRpm = { 0, 516, 990, 1418, 1784, 2230, 2782, 3411, 4236, 5133, 5950, 6802 };

    static string exeDir, dataDir, cfgPath, logPath, statusPath;
    static Config cfg = new Config();
    static DateTime cfgStamp = DateTime.MinValue;
    static string lastLogged = "";

    static int DutyFromRpm(double rpm)
    {
        if (rpm <= 0) return 0;
        if (rpm < MIN_RPM) rpm = MIN_RPM;
        if (rpm >= CalRpm[CalRpm.Length - 1]) return 255;
        for (int i = 1; i < CalRpm.Length; i++)
        {
            if (rpm <= CalRpm[i])
            {
                double d = CalDuty[i - 1] + (CalDuty[i] - CalDuty[i - 1]) * (rpm - CalRpm[i - 1]) / (CalRpm[i] - CalRpm[i - 1]);
                return (int)Math.Round(d);
            }
        }
        return 255;
    }

    static double RpmFromDuty(int duty)
    {
        if (duty <= 0) return 0;
        if (duty >= 255) return CalRpm[CalRpm.Length - 1];
        for (int i = 1; i < CalDuty.Length; i++)
        {
            if (duty <= CalDuty[i])
                return CalRpm[i - 1] + (CalRpm[i] - CalRpm[i - 1]) * (duty - CalDuty[i - 1]) / (CalDuty[i] - CalDuty[i - 1]);
        }
        return CalRpm[CalRpm.Length - 1];
    }

    static void Log(string msg)
    {
        try
        {
            FileInfo fi = new FileInfo(logPath);
            if (fi.Exists && fi.Length > 512 * 1024) File.Delete(logPath);
            File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n");
        }
        catch (Exception) { }
    }

    // Repeated identical errors are written once.
    static void LogOnce(string msg)
    {
        if (msg == lastLogged) return;
        lastLogged = msg;
        Log(msg);
    }

    static void LoadConfig()
    {
        try
        {
            if (!File.Exists(cfgPath)) File.WriteAllText(cfgPath, Config.DefaultText, new System.Text.UTF8Encoding(true));
            DateTime stamp = File.GetLastWriteTimeUtc(cfgPath);
            if (stamp == cfgStamp) return;
            cfgStamp = stamp;
            cfg = Config.Parse(File.ReadAllLines(cfgPath));
            Log("configuration loaded: " + cfg.Temps.Length + " points");
        }
        catch (FormatException ex)
        {
            // Keep the configuration that was in effect; a typo must not change the fan behaviour.
            Log("configuration rejected (" + ex.Message + "), keeping the previous curve");
        }
        catch (IOException) { cfgStamp = DateTime.MinValue; }
        catch (UnauthorizedAccessException ex) { LogOnce("configuration not readable: " + ex.Message); }
    }

    static void EnsureDriver()
    {
        try
        {
            using (ServiceController sc = new ServiceController("PawnIO"))
            {
                if (sc.Status != ServiceControllerStatus.Running)
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                    Log("PawnIO driver started");
                }
            }
        }
        catch (Exception ex) { LogOnce("PawnIO driver check failed: " + ex.Message); }
    }

    static void Session()
    {
        EnsureDriver();
        string dll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO\\PawnIOLib.dll");
        PawnModule.Init(dll);
        using (I2ec sio = new I2ec(Path.Combine(exeDir, "LpcIO.bin"), 1))
        using (Msr msr = new Msr(Path.Combine(exeDir, "IntelMSR.bin")))
        {
            int id = (sio.SioIn(0x20) << 8) | sio.SioIn(0x21);
            if (id != CHIP_ID) throw new InvalidOperationException("unexpected controller chip id 0x" + id.ToString("X4") + ", fan left to the firmware");
            int tjMax = msr.TjMax();
            if (tjMax < 80 || tjMax > 115) throw new InvalidOperationException("implausible TjMax " + tjMax);

            Stopwatch clock = Stopwatch.StartNew();
            double last = 0;
            double smooth = msr.PackageTemp(tjMax);
            double hold = smooth;
            int start = sio.Read(DCR);
            double rpm = RpmFromDuty(start < 0 ? 45 : start);
            int outDuty = start < 0 ? 45 : start;
            double kickUntil = -1, nextStatus = 0;
            int raw = (int)smooth, corrections = 0;
            double target = rpm;
            Log("running: chip IT5570, TjMax " + tjMax + " C, fan duty was " + start);
            lastLogged = "";

            for (long tick = 0; ; tick++)
            {
                double now = clock.Elapsed.TotalSeconds;
                if (tick % 5 == 0)
                {
                    LoadConfig();
                    raw = msr.PackageTemp(tjMax);
                    if (raw < 0 || raw > 120) throw new InvalidOperationException("implausible temperature " + raw);
                    double dt = now - last;
                    last = now;
                    if (dt <= 0 || dt > 10) { smooth = raw; hold = raw; dt = 0.5; } // first pass, or back from sleep
                    double alpha = cfg.SmoothSeconds <= 0 ? 1 : 1 - Math.Exp(-dt / cfg.SmoothSeconds);
                    smooth += (raw - smooth) * alpha;

                    // Temperature may rise freely, but has to fall by the hysteresis before the fan slows down.
                    if (smooth > hold) hold = smooth;
                    else if (smooth < hold - cfg.Hysteresis) hold = smooth + cfg.Hysteresis;

                    target = cfg.RpmAt(hold);
                    if (target > 0 && target < MIN_RPM) target = MIN_RPM;
                    if (target > rpm) rpm = Math.Min(target, rpm + cfg.UpRpmPerSecond * dt);
                    else rpm = Math.Max(target, rpm - cfg.DownRpmPerSecond * dt);
                    if (rpm > 0 && rpm < MIN_RPM) rpm = target <= 0 ? 0 : MIN_RPM;

                    // Limits that no configuration can lower; they act on the unsmoothed reading, without ramp.
                    if (raw >= CRITICAL_C) rpm = CalRpm[CalRpm.Length - 1];
                    else if (raw >= HOT_C && rpm < HOT_RPM) rpm = HOT_RPM;

                    int want = DutyFromRpm(rpm);
                    if (outDuty == 0 && want > 0) kickUntil = now + KICK_SECONDS;
                    if (now < kickUntil && want > 0 && want < KICK_DUTY) want = KICK_DUTY;
                    outDuty = want;
                }

                int cur = sio.Read(DCR);
                if (cur >= 0 && cur != outDuty)
                {
                    if (sio.Write(DCR, outDuty)) corrections++;
                }

                if (now >= nextStatus)
                {
                    nextStatus = now + 2;
                    int hi = sio.Read(RPM_HI), lo = sio.Read(RPM_HI + 1);
                    string s = string.Format(CultureInfo.InvariantCulture,
                        "{0:yyyy-MM-dd HH:mm:ss}  cpu={1}C  smoothed={2:F1}C  target={3:F0}rpm  duty={4}/255  fan={5}rpm  corrections={6}\r\n",
                        DateTime.Now, raw, smooth, target, outDuty, (hi < 0 || lo < 0) ? -1 : ((hi << 8) | lo), corrections);
                    try { File.WriteAllText(statusPath, s); } catch (Exception) { }
                }
                Thread.Sleep(100);
            }
        }
    }

    static int Main()
    {
        exeDir = AppDomain.CurrentDomain.BaseDirectory;
        dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanCurve");
        cfgPath = Path.Combine(dataDir, "fancurve.cfg");
        logPath = Path.Combine(dataDir, "fancurve.log");
        statusPath = Path.Combine(dataDir, "status.txt");
        try { Directory.CreateDirectory(dataDir); } catch (Exception) { }

        bool created;
        using (Mutex single = new Mutex(true, "Global\\FanCurveDaemon", out created))
        {
            if (!created) return 2;
            Log("starting");
            while (true)
            {
                try { Session(); }
                catch (Exception ex) { LogOnce("stopped controlling the fan (firmware takes over): " + ex.Message); }
                Thread.Sleep(5000);
            }
        }
    }
}
