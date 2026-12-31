namespace GHelper.Linux.Fan;

/// <summary>Temperature knobs: Window (kept for config compat),
/// Fan Shift PWM trim (0-100, 50 = neutral), fixed CPU/GPU mix (fan_avg, -1 = off),
/// and Ramp Up / Ramp Down hysteresis levels (1-5, 3 = Medium).</summary>
public readonly record struct FanBlend(int Window, int Shift, int Avg, int RampUp = 3, int RampDown = 3);

/// <summary>One tick: raw 0-255 PWM duty per fan (null = nothing to send), or
/// GiveBack/Failsafe when control must return to BIOS auto.</summary>
public readonly record struct FanStep(int[]? Duty, bool GiveBack, bool Failsafe = false, string? Reason = null);

/// <summary>
/// 1:1 port of Windows FX706 Safe Edition (SafeExperimentalFan.cs):
///  1. Continuous fractional EMA with _hystAlpha = { 1.0, 0.50, 0.25, 0.14, 0.08 }
///  2. Independent CPU & GPU tracking (dGPU sleep falls back to CPU temp)
///  3. Piecewise raw 0-255 PWM curve (0-50% -> 20..150, 50-100% -> 150..255, floor 0x14)
///  4. Fan Shift as PWM trim: (fanShift - 50) * 0.5 (-25..+25 PWM, 50 = neutral)
///  5. Thermal safety floors: >=75 C -> min 0x80 (128), >=82 C -> min 0xBF (191)
///  6. BIOS Auto failsafe: CPU >=88 C or GPU >=83 C (recovers <=80 C and <=75 C),
///     or 3 consecutive invalid CPU temp reads (<=0 or >115 C)
/// </summary>
public sealed class ManualFanPolicy
{
    public const int CpuFailsafeC = 88;
    public const int GpuFailsafeC = 83;
    public const int CpuRecoverC = 80;
    public const int GpuRecoverC = 75;
    public const int OverheatOn = CpuFailsafeC;
    public const int OverheatOff = CpuRecoverC;
    public const int MinSpinPwm255 = 0x14; // 20/255 (~7.8%)
    public const int BoardWarmC = 64;      // SEN2 VRM/heatpipe gentle floor
    public const int BoardHotC = 72;       // SEN2 VRM/heatpipe high floor
    public const int BoardWarmPwm = 0x58;  // 88/255 (~35%)
    public const int BoardHotPwm = 0x90;   // 144/255 (~56%)

    private const int MaxTempFailures = 3;
    private static readonly double[] HystAlpha = [1.0, 0.50, 0.25, 0.14, 0.08];

    private double _smoothCpu = -1;
    private double _smoothGpu = -1;
    private int _badReadCount;

    public bool Overheat { get; private set; }
    public bool FailsafeTripped { get; private set; }
    public bool SensorErrorTripped { get; private set; }

    public void ResetSmoothing(int cpu = -1, int gpu = -1)
    {
        _smoothCpu = cpu > 0 ? cpu : -1;
        _smoothGpu = gpu > 0 ? gpu : (cpu > 0 ? cpu : -1);
    }

    public FanStep Next(int cpu, int gpu, int fans, FanBlend blend, Func<int, byte[]> curve, int boardTemp = -1, Func<int, int>? minSpinPwm = null)
    {
        if (cpu <= 0 || cpu > 115)
        {
            _badReadCount++;
            if (_badReadCount >= MaxTempFailures && !SensorErrorTripped)
            {
                SensorErrorTripped = true;
                FailsafeTripped = true;
                Overheat = false;
                return new(null, true, true, "Sensor Error -> BIOS Auto");
            }
            return new(null, false, SensorErrorTripped, SensorErrorTripped ? "Sensor Error -> BIOS Auto" : null);
        }
        _badReadCount = 0;
        if (SensorErrorTripped)
        {
            SensorErrorTripped = false;
            FailsafeTripped = false;
            ResetSmoothing(cpu, gpu);
        }

        int safeGpu = gpu > 0 && gpu <= 115 ? gpu : 0;

        if (cpu >= CpuFailsafeC || safeGpu >= GpuFailsafeC)
        {
            FailsafeTripped = true;
            Overheat = true;
            return new(null, true, true, $"FAILSAFE BIOS AUTO (CPU {cpu}°C | GPU {safeGpu}°C)");
        }

        if (FailsafeTripped)
        {
            if (cpu <= CpuRecoverC && (safeGpu == 0 || safeGpu <= GpuRecoverC))
            {
                FailsafeTripped = false;
                Overheat = false;
                ResetSmoothing(cpu, safeGpu);
            }
            else
            {
                return new(null, false, true, $"FAILSAFE BIOS AUTO (CPU {cpu}°C | GPU {safeGpu}°C)");
            }
        }

        int hystUp = Math.Clamp(blend.RampUp > 0 ? blend.RampUp : 3, 1, 5);
        int hystDown = Math.Clamp(blend.RampDown > 0 ? blend.RampDown : 3, 1, 5);
        double aUp = HystAlpha[hystUp - 1];
        double aDown = HystAlpha[hystDown - 1];

        int effGpuTemp = safeGpu > 0 ? safeGpu : cpu;
        _smoothCpu = _smoothCpu < 0 ? cpu : _smoothCpu + (cpu - _smoothCpu) * (cpu >= _smoothCpu ? aUp : aDown);
        _smoothGpu = _smoothGpu < 0 ? effGpuTemp : _smoothGpu + (effGpuTemp - _smoothGpu) * (effGpuTemp >= _smoothGpu ? aUp : aDown);

        double cpuSrc = _smoothCpu;
        double gpuSrc = _smoothGpu;
        if (blend.Avg >= 0 && safeGpu > 0)
            cpuSrc = gpuSrc = ManualFanMath.ApplyAvg(_smoothCpu, _smoothGpu, blend.Avg);

        int fanShift = Math.Clamp(blend.Shift, 0, 100);
        int boardFloor = BoardFloorPwm(boardTemp);
        var duty255 = new int[fans];
        for (int fan = 0; fan < fans; fan++)
        {
            byte[] fanCurve = curve(fan);
            double src = fan == 1 ? gpuSrc : cpuSrc;
            int rawTemp = fan == 1 ? effGpuTemp : cpu;
            double rawPct = InterpolateCurve(fanCurve, src);
            int duty = CurveToDuty255(rawPct, rawTemp, fanShift, minSpinPwm?.Invoke(fan) ?? MinSpinPwm255);
            duty255[fan] = boardFloor > 0 ? Math.Max(duty, boardFloor) : duty;
        }

        return new(duty255, false, false, null);
    }

    public static int BoardFloorPwm(int boardTemp)
    {
        if (boardTemp < BoardWarmC || boardTemp > 115)
            return 0;
        return boardTemp >= BoardHotC ? BoardHotPwm : BoardWarmPwm;
    }

    public static int CurveToDuty255(double rawPct, int rawTemp, int fanShift, int minSpinPwm = MinSpinPwm255)
    {
        if (rawTemp >= 82)
            return Math.Clamp(Math.Max((int)Math.Round(rawPct * 2.55), 0xBF), 0xBF, 0xFF);
        if (rawTemp >= 75)
            return Math.Clamp(Math.Max((int)Math.Round(rawPct * 2.55), 0x80), 0x80, 0xFF);

        if (rawPct <= 0.05)
            return 0x00;

        double baseDuty = rawPct <= 50.0
            ? 20.0 + (rawPct / 50.0) * (150.0 - 20.0)
            : 150.0 + ((rawPct - 50.0) / 50.0) * (255.0 - 150.0);
        double shiftDelta = (Math.Clamp(fanShift, 0, 100) - 50) * 0.5;
        int floor = Math.Max(MinSpinPwm255, minSpinPwm);
        return Math.Clamp((int)Math.Round(baseDuty + shiftDelta), floor, 0xFF);
    }

    public static double InterpolateCurve(byte[] curve, double temp)
    {
        int n = curve.Length / 2;
        if (n <= 0)
            return 0;
        if (temp <= curve[0])
            return curve[n];
        if (temp >= curve[n - 1])
            return curve[2 * n - 1];

        for (int i = 0; i < n - 1; i++)
        {
            int t0 = curve[i];
            int t1 = curve[i + 1];
            int s0 = curve[n + i];
            int s1 = curve[n + i + 1];
            if (temp >= t0 && temp <= t1)
            {
                if (t1 == t0)
                    return s1;
                double ratio = (temp - t0) / (double)(t1 - t0);
                return s0 + ratio * (s1 - s0);
            }
        }
        return curve[2 * n - 1];
    }
}
