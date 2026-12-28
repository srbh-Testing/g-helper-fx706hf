namespace GHelper.Linux.Fan;

/// <summary>Temperature knobs: smoothing window (fan_hysteresis),
/// own vs hotter sensor (fan_shift), fixed CPU/GPU mix (fan_avg, -1 = off).</summary>
public readonly record struct FanBlend(int Window, int Shift, int Avg);

/// <summary>One tick: duty percent per fan (null = nothing to send), or
/// GiveBack when the fans must go back to the BIOS.</summary>
public readonly record struct FanStep(int[]? Duty, bool GiveBack);

/// <summary>
/// Mathematically stabilized EC fan controller (Windows BIOS/G-Helper behavior):
///  1. 3-sample median spike filter (rejects 1s Intel turbo bursts with zero steady lag)
///  2. Asymmetric EMA smoothing (fast thermal attack, calm decay)
///  3. Asymmetric temp deadband (+0.8 C / -1.5 C) + 3.75s cooldown hold timer
///  4. 4 C zero-RPM Schmitt trigger + slew-rate limiter (+6% up / -2% down) + 2% duty deadband
///  5. Immediate 100% thermal safety override at 92 C (clears below 85 C)
/// </summary>
public sealed class ManualFanPolicy
{
    public const int OverheatOn = 92;
    public const int OverheatOff = 85;

    private const int MaxTempFailures = 3;
    private const double TempRiseDeadbandC = 0.8;
    private const double TempFallDeadbandC = 1.5;
    private const int CooldownHoldTicks = 5;        // 5 * 750ms = 3.75s hold before stepping down
    private const double ZeroRpmHysteresisC = 4.0;
    private const int DutyDeadbandPct = 2;
    private const int MaxRampUpPerTick = 6;         // ~8%/sec smooth spin-up
    private const int MaxRampDownPerTick = 2;       // ~2.7%/sec calm spin-down

    private readonly Queue<int> _rawCpu = new(3);
    private readonly Queue<int> _rawGpu = new(3);
    private double _emaCpu = -1;
    private double _emaGpu = -1;
    private double _effCpu = -1;
    private double _effGpu = -1;
    private int _cpuHold;
    private int _gpuHold;
    private int[]? _lastDuty;
    private int _tempFailures;

    public bool Overheat { get; private set; }

    public FanStep Next(int cpu, int gpu, int fans, FanBlend blend, Func<int, byte[]> curve)
    {
        if (cpu <= 0)
            return new(null, ++_tempFailures >= MaxTempFailures);
        _tempFailures = 0;

        int hottest = Math.Max(cpu, gpu);
        Overheat = hottest >= OverheatOn || (Overheat && hottest >= OverheatOff);

        int window = Math.Clamp(blend.Window, 1, 30);
        double alphaUp = Math.Clamp(2.2 / (window + 2.0), 0.25, 0.55);
        double alphaDown = Math.Clamp(0.75 / (window + 1.5), 0.07, 0.16);

        // Stage 1 + 2 + 3: Median3 -> Asymmetric EMA -> Deadband + Cooldown Hold
        double medCpu = PushAndMedian3(_rawCpu, cpu);
        _emaCpu = Smooth(_emaCpu, medCpu, alphaUp, alphaDown);
        _effCpu = UpdateEffective(_effCpu, _emaCpu, ref _cpuHold);

        if (gpu > 0)
        {
            double medGpu = PushAndMedian3(_rawGpu, gpu);
            _emaGpu = Smooth(_emaGpu, medGpu, alphaUp, alphaDown);
            _effGpu = UpdateEffective(_effGpu, _emaGpu, ref _gpuHold);
        }
        else
        {
            _rawGpu.Clear();
            _emaGpu = -1;
            _effGpu = -1;
            _gpuHold = 0;
        }

        bool gpuOk = _effGpu > 0;
        double cpuSrc, gpuSrc;
        if (blend.Avg >= 0 && gpuOk)
        {
            cpuSrc = gpuSrc = ManualFanMath.ApplyAvg(_effCpu, _effGpu, blend.Avg);
        }
        else if (gpuOk)
        {
            cpuSrc = ManualFanMath.ApplyShift(_effCpu, _effGpu, blend.Shift);
            gpuSrc = ManualFanMath.ApplyShift(_effGpu, _effCpu, blend.Shift);
        }
        else
        {
            cpuSrc = gpuSrc = _effCpu;
        }

        if (_lastDuty == null || _lastDuty.Length != fans)
        {
            _lastDuty = new int[fans];
            Array.Fill(_lastDuty, -1);
        }

        var duty = new int[fans];
        for (int fan = 0; fan < fans; fan++)
        {
            if (Overheat)
            {
                duty[fan] = 100;
                _lastDuty[fan] = 100;
                continue;
            }

            byte[] fanCurve = curve(fan);
            double src = fan == 1 ? gpuSrc : cpuSrc;
            int target = ManualFanMath.ClampDuty(ManualFanMath.Interpolate(fanCurve, src));
            int prev = _lastDuty[fan];

            // Zero-RPM Schmitt trigger: stay at 20% until 4 C below turn-on threshold
            if (target == 0 && prev > 0)
            {
                if (ManualFanMath.Interpolate(fanCurve, src + ZeroRpmHysteresisC) > 0)
                    target = 20;
            }

            // Duty deadband + asymmetric slew-rate limiter
            int next;
            if (prev < 0 || target == 0 || prev == 0)
                next = target;
            else if (Math.Abs(target - prev) < DutyDeadbandPct)
                next = prev;
            else if (target > prev)
                next = Math.Min(target, prev + MaxRampUpPerTick);
            else
                next = Math.Max(target, prev - MaxRampDownPerTick);

            duty[fan] = next;
            _lastDuty[fan] = next;
        }

        return new(duty, false);
    }

    private static double PushAndMedian3(Queue<int> q, int raw)
    {
        q.Enqueue(raw);
        while (q.Count > 3)
            q.Dequeue();

        if (q.Count == 1)
            return raw;
        if (q.Count == 2)
        {
            int sum = 0;
            foreach (int v in q)
                sum += v;
            return sum / 2.0;
        }

        int a = 0, b = 0, c = 0, idx = 0;
        foreach (int v in q)
        {
            if (idx == 0) a = v;
            else if (idx == 1) b = v;
            else c = v;
            idx++;
        }
        return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
    }

    private static double Smooth(double current, double sample, double alphaUp, double alphaDown)
    {
        if (current <= 0)
            return sample;
        double alpha = sample >= current ? alphaUp : alphaDown;
        return current + alpha * (sample - current);
    }

    private static double UpdateEffective(double eff, double ema, ref int holdTicks)
    {
        if (eff <= 0)
        {
            holdTicks = CooldownHoldTicks;
            return ema;
        }

        if (ema >= eff + TempRiseDeadbandC)
        {
            holdTicks = CooldownHoldTicks;
            return ema;
        }

        if (ema <= eff - TempFallDeadbandC)
        {
            if (holdTicks > 0)
            {
                holdTicks--;
                return eff;
            }
            return ema;
        }

        if (ema < eff && holdTicks > 0)
            holdTicks--;
        return eff;
    }
}
