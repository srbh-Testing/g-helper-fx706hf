namespace GHelper.Linux.Fan;

/// <summary>Temperature knobs: smoothing window (fan_hysteresis),
/// own vs hotter sensor (fan_shift), fixed CPU/GPU mix (fan_avg, -1 = off).</summary>
public readonly record struct FanBlend(int Window, int Shift, int Avg, int RampUp = 3, int RampDown = 3);

/// <summary>One tick: duty percent per fan (null = nothing to send), or
/// GiveBack when the fans must go back to the BIOS.</summary>
public readonly record struct FanStep(int[]? Duty, bool GiveBack);

/// <summary>
/// FX706HF-calibrated smooth EC fan controller (linear PWM down to real motor floor):
///  1. 3-sample median spike filter (rejects 1s Intel turbo bursts with zero steady lag)
///  2. Asymmetric EMA smoothing (fast thermal attack, calm decay)
///  3. Asymmetric temp deadband (+0.8 C / -1.5 C) + 3.75s cooldown hold timer
///  4. Hardware-matched zero-RPM floor (CPU 12% / GPU 8%) + 2.0 C Schmitt trigger
///  5. Smooth ramp from 0 -> minSpin -> target (+2%/tick normal, +4%/tick large jump, -1%/tick down)
///  6. Immediate 100% thermal safety override at 92 C (clears below 85 C)
/// </summary>
public sealed class ManualFanPolicy
{
    public const int OverheatOn = 92;
    public const int OverheatOff = 85;

    private const int MaxTempFailures = 3;
    private const double TempRiseDeadbandC = 0.8;
    private const int CooldownHoldTicks = 3;        // 3 * 1000ms = 3s hold before stepping down
    private const double ZeroRpmHysteresisC = 2.0;  // 2 C below turn-on so idle actually turns off
    private const int DutyDeadbandPct = 1;
    private const int MaxRampUpPerTick = 3;         // responsive spin-up at 1s tick
    private const int FastRampUpPerTick = 5;        // fast ramp when gap > 15%
    private const int FastRampThresholdPct = 15;
    private const int MaxRampDownPerTick = 2;       // smooth spin-down without feeling stuck

    // Calibrated on FX706HF pwm sweep: CPU spins cleanly at ~31/255 (12%), GPU at ~20/255 (8%)
    private const int MinSpinCpuPct = 12;
    private const int MinSpinGpuPct = 8;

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
        int rampUp = Math.Clamp(blend.RampUp, 1, 5);
        int rampDown = Math.Clamp(blend.RampDown, 1, 5);

        double alphaUp = rampUp switch
        {
            1 => 0.65,
            2 => 0.45,
            4 => 0.20,
            5 => 0.12,
            _ => Math.Clamp(2.2 / (window + 2.0), 0.25, 0.55)
        };
        double riseDeadband = rampUp switch
        {
            1 => 0.3,
            2 => 0.5,
            4 => 1.2,
            5 => 1.8,
            _ => TempRiseDeadbandC
        };
        int maxRampUp = rampUp switch
        {
            1 => 6,
            2 => 4,
            4 => 2,
            5 => 1,
            _ => MaxRampUpPerTick
        };
        int fastRampUp = rampUp switch
        {
            1 => 10,
            2 => 7,
            4 => 4,
            5 => 2,
            _ => FastRampUpPerTick
        };

        double alphaDown = rampDown switch
        {
            1 => 0.45,
            2 => 0.30,
            4 => 0.12,
            5 => 0.07,
            _ => Math.Clamp(1.4 / (window + 2.0), 0.15, 0.35)
        };
        int holdReset = rampDown switch
        {
            1 => 1,
            2 => 2,
            4 => 5,
            5 => 8,
            _ => CooldownHoldTicks
        };
        int maxRampDown = rampDown switch
        {
            1 => 5,
            2 => 3,
            4 => 1,
            5 => 1,
            _ => MaxRampDownPerTick
        };

        // Stage 1 + 2 + 3: Median3 -> Asymmetric EMA -> Deadband + Cooldown Hold
        double medCpu = PushAndMedian3(_rawCpu, cpu);
        _emaCpu = Smooth(_emaCpu, medCpu, alphaUp, alphaDown);
        _effCpu = UpdateEffective(_effCpu, _emaCpu, ref _cpuHold, riseDeadband, holdReset);

        if (gpu > 0)
        {
            double medGpu = PushAndMedian3(_rawGpu, gpu);
            _emaGpu = Smooth(_emaGpu, medGpu, alphaUp, alphaDown);
            _effGpu = UpdateEffective(_effGpu, _emaGpu, ref _gpuHold, riseDeadband, holdReset);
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
            int minSpin = Math.Clamp(Helpers.AppConfig.Get($"fan_min_spin_{fan}", fan == 1 ? MinSpinGpuPct : MinSpinCpuPct), 5, 25);
            int target = (int)Math.Clamp(Math.Round(InterpolateLinear(fanCurve, src)), 0, 100);
            int prev = _lastDuty[fan];

            int next;
            if (prev < 0)
            {
                // Initial tick: stay off below motor spin threshold; otherwise match curve immediately
                next = target >= minSpin ? target : 0;
            }
            else if (prev == 0)
            {
                // Starting from OFF: never jump straight to high RPM — begin gently at minSpin
                next = target >= minSpin ? minSpin : 0;
            }
            else
            {
                // Already spinning: apply 2 C zero-RPM hysteresis before shutting down
                if (target < minSpin)
                {
                    double hystTarget = InterpolateLinear(fanCurve, src + ZeroRpmHysteresisC);
                    target = hystTarget >= minSpin ? minSpin : 0;
                }

                if (target == 0)
                {
                    // Smooth ramp down to minSpin, then turn off cleanly
                    next = prev <= minSpin ? 0 : Math.Max(minSpin, prev - maxRampDown);
                }
                else if (Math.Abs(target - prev) < DutyDeadbandPct)
                {
                    next = prev;
                }
                else if (target > prev)
                {
                    int stepUp = (target - prev) > FastRampThresholdPct ? fastRampUp : maxRampUp;
                    next = Math.Min(target, prev + stepUp);
                }
                else
                {
                    next = Math.Max(target, prev - maxRampDown);
                }
            }

            duty[fan] = next;
            _lastDuty[fan] = next;
        }

        return new(duty, false);
    }

    private static double InterpolateLinear(byte[] curve, double temp)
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
            if (temp <= t1)
            {
                int s0 = curve[n + i];
                int s1 = curve[n + i + 1];
                if (t1 <= t0)
                    return s1;
                return s0 + (s1 - s0) * (temp - t0) / (t1 - t0);
            }
        }
        return curve[2 * n - 1];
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

    private static double UpdateEffective(double eff, double ema, ref int holdTicks, double riseDeadbandC, int holdResetTicks)
    {
        if (eff <= 0)
        {
            holdTicks = holdResetTicks;
            return ema;
        }

        if (ema >= eff + riseDeadbandC)
        {
            holdTicks = holdResetTicks;
            return ema;
        }

        if (ema < eff)
        {
            if (holdTicks > 0)
            {
                holdTicks--;
                return eff;
            }
            return ema;
        }

        return eff;
    }
}
