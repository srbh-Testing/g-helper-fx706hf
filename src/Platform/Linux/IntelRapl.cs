using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using GHelper.Linux.Helpers;

namespace GHelper.Linux.Platform.Linux;

/// <summary>
/// Intel RAPL fallback for laptops without ASUS WMI ppt_pl1_spl / ppt_pl2_sppt
/// (e.g. ASUS TUF FX706HF). Writes microwatts to powercap sysfs and re-verifies
/// once after 1.5s to defeat EC/BIOS resets following thermal profile switches.
/// </summary>
public static class IntelRapl
{
    private const string Pl1Path = "/sys/class/powercap/intel-rapl/intel-rapl:0/constraint_0_power_limit_uw";
    private const string Pl2Path = "/sys/class/powercap/intel-rapl/intel-rapl:0/constraint_1_power_limit_uw";

    private static readonly ConcurrentDictionary<string, int> _gen = new();

    private static string? PathFor(string attribute) => attribute switch
    {
        "ppt_pl1_spl" or "ppt_pl1_spl_cl" => Pl1Path,
        "ppt_pl2_sppt" or "ppt_pl2_sppt_cl" => Pl2Path,
        _ => null,
    };

    public static bool CanSetPpt(string attribute)
        => PathFor(attribute) is { } p && File.Exists(p);

    public static int GetPpt(string attribute)
    {
        var path = PathFor(attribute);
        if (path == null || !File.Exists(path))
            return -1;
        try
        {
            if (long.TryParse(File.ReadAllText(path).Trim(), out long uw) && uw > 0)
                return (int)Math.Round(uw / 1_000_000.0);
        }
        catch { }
        return -1;
    }

    public static bool TrySetPpt(string attribute, int watts)
    {
        var path = PathFor(attribute);
        if (path == null || !File.Exists(path))
            return false;

        int clamped = Math.Clamp(watts, 10, 120);
        long uw = clamped * 1_000_000L;
        if (!WriteUw(path, uw))
            return false;

        int token = _gen.AddOrUpdate(attribute, 1, (_, v) => v + 1);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500);
                if (_gen.TryGetValue(attribute, out int cur) && cur == token && GetPpt(attribute) != clamped)
                {
                    if (WriteUw(path, uw))
                        Logger.WriteLine($"IntelRapl: re-applied {attribute}={clamped}W after firmware override");
                }
            }
            catch { }
        });

        Logger.WriteLine($"IntelRapl: {attribute} = {clamped}W ({uw} uW)");
        return true;
    }

    private static bool WriteUw(string path, long uw)
    {
        try
        {
            File.WriteAllText(path, uw.ToString());
            return true;
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"IntelRapl: write {path} failed: {ex.Message}");
            return false;
        }
    }
}
