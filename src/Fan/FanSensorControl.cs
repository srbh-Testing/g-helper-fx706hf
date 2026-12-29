using GHelper.Linux.Helpers;
using GHelper.Linux.Platform;

namespace GHelper.Linux.Fan;

/// <summary>
/// Fan sensor reading, RPM formatting, calibration, and model-specific defaults.
/// All values are in actual RPM. The Linux asus-wmi driver reports actual RPM
/// via fan*_input (the kernel multiplies the EC's RPM/100 value by 100).
/// </summary>
public class FanSensorControl
{
    // All constants in actual RPM
    public const int DefaultFanMin = 1800;
    public const int DefaultFanMax = 5800;
    public const int XgmFanMax = 7200;
    public const int InadequateMax = 10400;
    public const int FanCount = 3; // CPU, GPU, Mid

    private const string KeyFanMax = "fan_max";
    private const string KeyFanRpm = "fan_rpm";
    private const string KeyFanLutPrefix = "fan_rpm_lut_";
    private const string KeyFanMinSpinPrefix = "fan_min_spin_";

    // Calibration state
    private static int[] _measuredMax = new int[FanCount];
    private static int _sameCount;
    private static System.Timers.Timer? _calibrationTimer;
    private static Action? _onCalibrationComplete;

    // Cached values
    private static readonly object _lutLock = new();
    private static int[]? _fanMax;
    private static int[]? _fanMin;
    private static (int Pct, int Rpm)[][]? _fanLuts;

    /// <summary>Fired whenever fan calibration (max RPM / LUT / min-spin) updates.</summary>
    public static event Action? CalibrationUpdated;

    public static void NotifyCalibrationUpdated() => CalibrationUpdated?.Invoke();

    /// <summary>Whether to display fan speed as RPM instead of percentage.</summary>
    public static bool FanRpm
    {
        get => AppConfig.IsNotFalse(KeyFanRpm);
        set => AppConfig.Set(KeyFanRpm, value ? 1 : 0);
    }

    /// <summary>Load max fan speeds from config or model defaults. Call once at startup.</summary>
    public static void InitFanMax()
    {
        _fanMax = null;
        _fanMin = null;

        var saved = AppConfig.GetString(KeyFanMax);
        if (!string.IsNullOrEmpty(saved))
        {
            try
            {
                var parts = saved.Split(',');
                if (parts.Length >= FanCount)
                {
                    _fanMax = new int[FanCount];
                    for (int i = 0; i < FanCount; i++)
                        _fanMax[i] = int.Parse(parts[i]);
                    return;
                }
            }
            catch { }
        }

        _fanMax = GetDefaultMax();
    }

    /// <summary>Returns default max fan speeds (actual RPM) for known models.</summary>
    public static int[] GetDefaultMax()
    {
        if (AppConfig.ContainsModel("GA401I"))
            return [7800, 7600, DefaultFanMax];
        if (AppConfig.ContainsModel("GA401"))
            return [7100, 7300, DefaultFanMax];
        if (AppConfig.ContainsModel("GA402"))
            return [5500, 5600, DefaultFanMax];
        if (AppConfig.ContainsModel("G513Q"))
            return [6900, 6900, DefaultFanMax];
        if (AppConfig.ContainsModel("G513R"))
            return [5800, 6000, DefaultFanMax];
        if (AppConfig.ContainsModel("GA503"))
            return [6400, 6400, DefaultFanMax];
        if (AppConfig.ContainsModel("GU603"))
            return [6200, 6400, DefaultFanMax];
        if (AppConfig.ContainsModel("FA507R"))
            return [6300, 5700, DefaultFanMax];
        if (AppConfig.ContainsModel("FA507X"))
            return [6300, 6800, DefaultFanMax];
        if (AppConfig.ContainsModel("FX607J"))
            return [7400, 7200, DefaultFanMax];
        if (AppConfig.ContainsModel("GX650"))
            return [6200, 6200, DefaultFanMax];
        if (AppConfig.ContainsModel("G732"))
            return [6100, 6000, DefaultFanMax];
        if (AppConfig.ContainsModel("G713"))
            return [5600, 6000, DefaultFanMax];
        if (AppConfig.ContainsModel("Z301"))
            return [7200, 6400, DefaultFanMax];
        if (AppConfig.ContainsModel("GV601"))
            return [7800, 5900, 8500];
        if (AppConfig.ContainsModel("GA403"))
            return [6800, 6800, 8000];
        if (AppConfig.ContainsModel("GU605"))
            return [6200, 6200, 9200];
        if (AppConfig.ContainsModel("G614"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G634"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G814"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G834"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G614J"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G615"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G635"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G815"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("G835"))
            return [5700, 5100, 4300];
        if (AppConfig.ContainsModel("HN7306"))
            return [7200, DefaultFanMax, DefaultFanMax];

        return [DefaultFanMax, DefaultFanMax, DefaultFanMax];
    }

    /// <summary>Returns default min fan speeds (actual RPM) for known models.</summary>
    public static int[] GetDefaultMin()
    {
        if (AppConfig.ContainsModel("GA403"))
            return [2200, 2200, DefaultFanMin];
        if (AppConfig.ContainsModel("GU605"))
            return [2200, 2200, DefaultFanMin];
        if (AppConfig.ContainsModel("HN7306"))
            return [2200, DefaultFanMin, DefaultFanMin];

        return [DefaultFanMin, DefaultFanMin, DefaultFanMin];
    }

    /// <summary>Get the max fan speed (actual RPM) for a fan index (0=CPU, 1=GPU, 2=Mid, 3=XGM).</summary>
    public static int GetFanMax(int fan)
    {
        if (fan == 3)
            return XgmFanMax;

        if (_fanMax == null)
            InitFanMax();
        int val = _fanMax![Math.Clamp(fan, 0, FanCount - 1)];

        if (val < DefaultFanMin || val > InadequateMax)
        {
            val = GetDefaultMax()[Math.Clamp(fan, 0, FanCount - 1)];
            _fanMax[fan] = val;
        }

        return val;
    }

    /// <summary>Get the min fan speed (actual RPM) for a fan index.</summary>
    public static int GetFanMin(int fan)
    {
        if (fan == 3)
            return DefaultFanMin;

        if (_fanMin == null)
            _fanMin = GetDefaultMin();
        return _fanMin[Math.Clamp(fan, 0, FanCount - 1)];
    }

    /// <summary>Save a calibrated max fan speed value (actual RPM).</summary>
    public static void SetFanMax(int fan, int value)
    {
        if (_fanMax == null)
            InitFanMax();
        if (fan >= 0 && fan < FanCount)
        {
            _fanMax![fan] = value;
            AppConfig.Set(KeyFanMax, string.Join(",", _fanMax));
        }
    }

    private static (int Pct, int Rpm)[]? GetFanLut(int fan)
    {
        if (fan < 0 || fan >= FanCount)
            return null;

        lock (_lutLock)
        {
            if (_fanLuts == null)
            {
                _fanLuts = new (int Pct, int Rpm)[FanCount][];
                for (int i = 0; i < FanCount; i++)
                    _fanLuts[i] = ParseLut(AppConfig.GetString($"{KeyFanLutPrefix}{i}"));
            }
            var lut = _fanLuts[fan];
            return lut != null && lut.Length >= 2 ? lut : null;
        }
    }

    private static (int Pct, int Rpm)[] ParseLut(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var map = new SortedDictionary<int, int>();
        foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int sep = entry.IndexOf(':');
            if (sep <= 0)
                continue;
            if (int.TryParse(entry.AsSpan(0, sep), out int pct)
                && int.TryParse(entry.AsSpan(sep + 1), out int rpm)
                && pct >= 0 && pct <= 100 && rpm >= 0 && rpm < InadequateMax)
            {
                map[pct] = rpm;
            }
        }

        if (map.Count < 2)
            return [];

        var list = new List<(int Pct, int Rpm)>(map.Count);
        int lastRpm = 0;
        foreach (var kv in map)
        {
            int rpm = kv.Key == 0 ? 0 : Math.Max(kv.Value, lastRpm);
            list.Add((kv.Key, rpm));
            lastRpm = rpm;
        }
        return list[^1].Rpm >= 1000 ? list.ToArray() : [];
    }

    /// <summary>Save a calibrated PWM% -> Real RPM lookup table for a fan.</summary>
    public static void SetFanLut(int fan, IReadOnlyList<(int Pct, int Rpm)> points)
    {
        if (fan < 0 || fan >= FanCount || points.Count < 2)
            return;

        var map = new SortedDictionary<int, int> { [0] = 0 };
        foreach (var (pct, rpm) in points)
        {
            if (pct > 0 && pct <= 100 && rpm >= 0 && rpm < InadequateMax)
                map[pct] = rpm;
        }

        var clean = new List<(int Pct, int Rpm)>(map.Count);
        int lastRpm = 0;
        foreach (var kv in map)
        {
            int rpm = kv.Key == 0 ? 0 : Math.Max(kv.Value, lastRpm);
            clean.Add((kv.Key, rpm));
            lastRpm = rpm;
        }
        if (clean.Count < 2 || clean[^1].Rpm < 1000)
            return;

        string serialized = string.Join(",", clean.Select(p => $"{p.Pct}:{p.Rpm}"));
        AppConfig.Set($"{KeyFanLutPrefix}{fan}", serialized);

        lock (_lutLock)
        {
            _fanLuts ??= new (int Pct, int Rpm)[FanCount][];
            _fanLuts[fan] = clean.ToArray();
        }
    }

    public static bool HasFanLut(int fan) => GetFanLut(fan) != null;

    /// <summary>Calibrated minimum spinning PWM% for a fan, or 0 if uncalibrated.</summary>
    public static int GetFanMinSpinPct(int fan)
    {
        if (fan < 0 || fan >= FanCount)
            return 0;

        int saved = AppConfig.Get($"{KeyFanMinSpinPrefix}{fan}", 0);
        if (saved > 0)
            return Math.Clamp(saved, 5, 25);

        var lut = GetFanLut(fan);
        if (lut != null)
        {
            foreach (var p in lut)
            {
                if (p.Pct > 0 && p.Rpm > 0)
                    return p.Pct;
            }
        }
        return 0;
    }

    /// <summary>Snap a PWM% out of the impossible 0..minSpin motor dead-zone.</summary>
    public static int SnapDutyToReal(int fan, int pct)
    {
        pct = Math.Clamp(pct, 0, 100);
        int minSpin = GetFanMinSpinPct(fan);
        if (minSpin <= 0 || pct == 0 || pct >= minSpin)
            return pct;
        return pct * 2 >= minSpin ? minSpin : 0;
    }

    /// <summary>Snap any dead-zone points in a 16/20-byte curve to real achievable speeds.</summary>
    public static byte[] SnapCurveDeadZone(int fan, byte[] curve)
    {
        int n = curve.Length / 2;
        if (n <= 0)
            return curve;
        var data = (byte[])curve.Clone();
        for (int i = 0; i < n; i++)
        {
            int snapped = SnapDutyToReal(fan, data[n + i]);
            if (i > 0 && snapped < data[n + i - 1])
                snapped = data[n + i - 1];
            data[n + i] = (byte)snapped;
        }
        return data;
    }

    /// <summary>Convert PWM% to real hardware RPM (calibrated LUT if present, else linear max).</summary>
    public static int PercentToRpm(int fan, int pct)
    {
        if (pct <= 0)
            return 0;
        pct = Math.Clamp(pct, 0, 100);

        var lut = GetFanLut(fan);
        if (lut != null)
        {
            int firstIdx = -1;
            for (int i = 0; i < lut.Length; i++)
            {
                if (lut[i].Pct > 0 && lut[i].Rpm > 0)
                {
                    firstIdx = i;
                    break;
                }
            }
            if (firstIdx >= 0)
            {
                if (pct < lut[firstIdx].Pct)
                    return 0;
                if (pct >= lut[^1].Pct)
                    return (int)Math.Round(lut[^1].Rpm / 50.0) * 50;

                for (int i = firstIdx; i < lut.Length - 1; i++)
                {
                    var (p0, r0) = lut[i];
                    var (p1, r1) = lut[i + 1];
                    if (pct <= p1)
                    {
                        double raw = p1 <= p0 ? r1 : r0 + (r1 - r0) * (pct - p0) / (double)(p1 - p0);
                        return (int)Math.Round(raw / 50.0) * 50;
                    }
                }
            }
        }

        int max = GetFanMax(fan);
        return (int)Math.Round(pct * max / 100.0 / 100.0) * 100;
    }

    /// <summary>Convert a target real RPM on the graph to exact calibrated PWM%.</summary>
    public static int RpmToPercent(int fan, int targetRpm)
    {
        if (targetRpm <= 0)
            return 0;

        var lut = GetFanLut(fan);
        if (lut != null)
        {
            int firstIdx = -1;
            for (int i = 0; i < lut.Length; i++)
            {
                if (lut[i].Pct > 0 && lut[i].Rpm > 0)
                {
                    firstIdx = i;
                    break;
                }
            }
            if (firstIdx >= 0)
            {
                var (minPct, minRpm) = lut[firstIdx];
                var (maxPct, maxRpm) = lut[^1];
                if (targetRpm * 2 < minRpm)
                    return 0;
                if (targetRpm <= minRpm)
                    return minPct;
                if (targetRpm >= maxRpm)
                    return maxPct;

                for (int i = firstIdx; i < lut.Length - 1; i++)
                {
                    var (p0, r0) = lut[i];
                    var (p1, r1) = lut[i + 1];
                    if (targetRpm <= r1)
                    {
                        double pct = r1 <= r0 ? p1 : p0 + (p1 - p0) * (targetRpm - r0) / (double)(r1 - r0);
                        return Math.Clamp((int)Math.Round(pct), minPct, 100);
                    }
                }
                return 100;
            }
        }

        int max = GetFanMax(fan);
        int lin = Math.Clamp((int)Math.Round(targetRpm * 100.0 / max), 0, 100);
        return SnapDutyToReal(fan, lin);
    }

    /// <summary>
    /// Format an actual RPM reading as a display string.
    /// Shows RPM directly or as a percentage of the known max.
    /// Auto-updates the stored max if reading exceeds it.
    /// </summary>
    /// <param name="fan">Fan index (0=CPU, 1=GPU, 2=Mid, 3=XGM).</param>
    /// <param name="rpm">Actual fan speed in RPM from GetFanRpm().</param>
    public static string FormatFan(int fan, int rpm)
    {
        if (rpm <= 0)
            return "0";

        int max = GetFanMax(fan);

        // Auto-update max if exceeded
        if (rpm > max && rpm < InadequateMax && fan < FanCount)
        {
            SetFanMax(fan, rpm);
            max = rpm;
        }

        if (FanRpm)
        {
            return $"{rpm}RPM";
        }
        else
        {
            int percent = Math.Clamp((int)Math.Round(100.0 * rpm / max), 0, 100);
            return $"{percent}%";
        }
    }

    /// <summary>Start fan calibration: poll RPM until values stabilize.</summary>
    public static void StartCalibration(IHardwareControl wmi, Action? onComplete = null)
    {
        _onCalibrationComplete = onComplete;
        _sameCount = 0;
        _measuredMax = new int[FanCount];

        _calibrationTimer?.Stop();
        _calibrationTimer?.Dispose();
        _calibrationTimer = new System.Timers.Timer(1000) { AutoReset = true };
        _calibrationTimer.Elapsed += (_, _) => CalibrationTick(wmi);
        _calibrationTimer.Start();

        Logger.WriteLine("FanSensorControl: calibration started");
    }

    private static void CalibrationTick(IHardwareControl wmi)
    {
        bool changed = false;

        for (int i = 0; i < FanCount; i++)
        {
            int rpm = wmi.GetFanRpm(i);
            if (rpm > _measuredMax[i])
            {
                _measuredMax[i] = rpm;
                changed = true;
            }
        }

        if (changed)
            _sameCount = 0;
        else
            _sameCount++;

        if (_sameCount >= 15)
            FinishCalibration();
    }

    private static void FinishCalibration()
    {
        _calibrationTimer?.Stop();
        _calibrationTimer = null;

        for (int i = 0; i < FanCount; i++)
        {
            int val = _measuredMax[i];
            if (val >= 3000 && val < InadequateMax)
            {
                SetFanMax(i, val);
                Logger.WriteLine($"FanSensorControl: calibrated fan[{i}] max = {val} RPM");
            }
        }

        _onCalibrationComplete?.Invoke();
        _onCalibrationComplete = null;
        Logger.WriteLine("FanSensorControl: calibration finished");
    }
}
