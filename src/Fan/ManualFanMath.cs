namespace GHelper.Linux.Fan;

/// <summary>Pure math for the manual fan follower (supports 8-pt / 16-byte and 10-pt / 20-byte curves).</summary>
public static class ManualFanMath
{
    public static bool IsValidLength(int len) => len == 16 || len == 20;

    /// <summary>Duty percent for temp from a 16-byte (8pt) or 20-byte (10pt) curve.
    /// Linear between points, flat outside.</summary>
    public static int Interpolate(byte[] curve, double temp)
    {
        if (curve == null || !IsValidLength(curve.Length))
            return -1;
        int n = curve.Length / 2;
        if (temp <= curve[0])
            return curve[n];
        if (temp >= curve[n - 1])
            return curve[2 * n - 1];
        for (int i = 1; i < n; i++)
        {
            if (temp > curve[i])
                continue;
            int t0 = curve[i - 1], t1 = curve[i];
            int p0 = curve[n + i - 1], p1 = curve[n + i];
            if (t1 == t0)
                return p1;
            return (int)Math.Round(p0 + (p1 - p0) * (temp - t0) / (t1 - t0));
        }
        return curve[2 * n - 1];
    }

    /// <summary>Resamples an existing 8-point (16-byte) curve smoothly into a 10-point (20-byte) curve.</summary>
    public static byte[] UpgradeTo10Points(byte[] curve)
    {
        if (curve.Length == 20)
            return (byte[])curve.Clone();
        if (curve.Length != 16)
            return curve;

        var res = new byte[20];
        int tMin = Math.Clamp((int)curve[0], 20, 85);
        int tMax = Math.Clamp((int)curve[7], tMin + 9, 100);

        for (int i = 0; i < 10; i++)
        {
            int t = (int)Math.Round(tMin + (tMax - tMin) * i / 9.0);
            if (i > 0 && t <= res[i - 1])
                t = Math.Min(100, res[i - 1] + 1);
            res[i] = (byte)t;
        }
        for (int i = 0; i < 10; i++)
        {
            int p = Math.Clamp(Interpolate(curve, res[i]), 0, 100);
            if (p > 0 && p < 20)
                p = 20;
            if (i > 0 && p < res[10 + i - 1])
                p = res[10 + i - 1];
            res[10 + i] = (byte)p;
        }
        return res;
    }

    public static double ApplyShift(double own, double other, int shift)
    {
        shift = Math.Clamp(shift, 0, 100);
        double max = Math.Max(own, other);
        return (own * (100 - shift) + max * shift) / 100.0;
    }

    public static double ApplyAvg(double cpu, double gpu, int avg)
    {
        avg = Math.Clamp(avg, 0, 100);
        return (cpu * (100 - avg) + gpu * avg) / 100.0;
    }

    /// <summary>Firmware parity: 0 stays off, otherwise 20-100 to prevent low-PWM stalling/pulsing.</summary>
    public static int ClampDuty(int pct)
    {
        if (pct <= 0)
            return 0;
        return Math.Clamp(pct, 20, 100);
    }

    public static int ToDuty255(int pct) => Math.Clamp(pct, 0, 100) * 255 / 100;

    public static double Average(Queue<int> window)
    {
        if (window.Count == 0)
            return -1;
        double sum = 0;
        foreach (int v in window)
            sum += v;
        return sum / window.Count;
    }
}
