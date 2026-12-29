using GHelper.Linux.Helpers;

namespace GHelper.Linux.Platform.Linux;

/// <summary>
/// Per-mode CPU Frequency Cap (Low 2.7 GHz / Mid 3.4 GHz / High 4.5 GHz) for i5-11400H.
/// Writes intel_pstate/no_turbo + cpu*/cpufreq/scaling_max_freq cleanly.
/// </summary>
public static class CpuFreqCap
{
    public const string ConfigKey = "cpu_freq_cap";
    public const int LowMhz = 2700;
    public const int MidMhz = 3400;
    public const int HighMhz = 4500;

    private const string NoTurboPath = "/sys/devices/system/cpu/intel_pstate/no_turbo";
    private const string MaxPerfPath = "/sys/devices/system/cpu/intel_pstate/max_perf_pct";
    private const string CpuBaseDir = "/sys/devices/system/cpu";

    public static int GetConfiguredMhz()
    {
        int saved = AppConfig.GetMode(ConfigKey);
        if (saved == LowMhz || saved == MidMhz || saved == HighMhz)
            return saved;

        int autoBoost = AppConfig.GetMode("auto_boost");
        if (autoBoost == 0)
            return LowMhz;
        if (autoBoost == 1)
            return HighMhz;

        return (App.Power?.GetCpuBoost() ?? false) ? HighMhz : LowMhz;
    }

    public static void ApplyForCurrentMode()
    {
        Apply(GetConfiguredMhz());
    }

    public static void Apply(int mhz)
    {
        try
        {
            bool allowTurbo = mhz > LowMhz;

            // Keep max_perf_pct at 100 so scaling_max_freq is the single source of truth
            bool maxPerfChanged = TryWrite(MaxPerfPath, "100");
            bool turboChanged = TryWrite(NoTurboPath, allowTurbo ? "0" : "1");

            if (allowTurbo && turboChanged)
                Thread.Sleep(50); // let intel_pstate refresh cpuinfo_max_freq to 4500000 kHz

            long targetKhz = mhz * 1000L;
            int updated = 0;

            foreach (string cpuDir in Directory.EnumerateDirectories(CpuBaseDir, "cpu*"))
            {
                string name = Path.GetFileName(cpuDir);
                if (name.Length < 4 || !char.IsDigit(name[3]))
                    continue;

                string maxPath = Path.Combine(cpuDir, "cpufreq", "scaling_max_freq");
                string hwMaxPath = Path.Combine(cpuDir, "cpufreq", "cpuinfo_max_freq");
                string hwMinPath = Path.Combine(cpuDir, "cpufreq", "cpuinfo_min_freq");
                if (!File.Exists(maxPath))
                    continue;

                long hwMax = ReadLong(hwMaxPath, 4500000);
                long hwMin = ReadLong(hwMinPath, 800000);
                long khz = mhz >= HighMhz ? hwMax : Math.Clamp(targetKhz, hwMin, hwMax);

                if (TryWrite(maxPath, khz.ToString()))
                    updated++;
            }

            if (maxPerfChanged || turboChanged || updated > 0)
                Logger.WriteLine($"CpuFreqCap: applied {mhz} MHz (turbo={(allowTurbo ? "on" : "off")}, cpus={updated})");
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"CpuFreqCap: apply failed: {ex.Message}");
        }
    }

    private static bool TryWrite(string path, string val)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            if (File.ReadAllText(path).Trim() == val)
                return false;
            File.WriteAllText(path, val);
            return true;
        }
        catch { }
        return false;
    }

    private static long ReadLong(string path, long fallback)
    {
        try
        {
            if (File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out long v))
                return v;
        }
        catch { }
        return fallback;
    }
}
