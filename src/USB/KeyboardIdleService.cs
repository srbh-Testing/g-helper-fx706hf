using System.Diagnostics;
using System.Text.RegularExpressions;
using GHelper.Linux.Helpers;

namespace GHelper.Linux.USB;

/// <summary>
/// Windows G-Helper-style keyboard backlight inactivity timeout for GNOME Wayland.
/// Queries org.gnome.Mutter.IdleMonitor with adaptive polling (low overhead while lit,
/// quick wake when dimmed) and respects separate Battery / AC timeouts.
/// </summary>
public static class KeyboardIdleService
{
    public const string KeyTimeoutBat = "kb_timeout_bat";
    public const string KeyTimeoutAc = "kb_timeout_ac";

    private const string LedPath = "/sys/class/leds/asus::kbd_backlight/brightness";

    private static CancellationTokenSource? _cts;
    private static AutoResetEvent? _wakeSignal;
    private static bool _dimmedByIdle;
    private static int _savedBrightness = 1;
    private static bool _useGdbusFallback;

    public static void Start()
    {
        Stop();
        if (!File.Exists(LedPath))
            return;

        _cts = new CancellationTokenSource();
        _wakeSignal = new AutoResetEvent(false);
        var ct = _cts.Token;

        _ = Task.Run(() => Loop(ct), ct);
        Logger.WriteLine("KeyboardIdleService: started");
    }

    public static void Stop()
    {
        try
        {
            _cts?.Cancel();
            _wakeSignal?.Set();
            _cts?.Dispose();
            _wakeSignal?.Dispose();
        }
        catch { }
        _cts = null;
        _wakeSignal = null;
    }

    public static void NotifySettingsChanged()
    {
        try { _wakeSignal?.Set(); } catch { }
    }

    public static void OnResumed()
    {
        _dimmedByIdle = false;
        NotifySettingsChanged();
    }

    private static void Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int waitMs = 2000;
            try
            {
                bool keepOn = AppConfig.Is("kb_keep_on");
                bool onAc = App.Power?.IsOnAcPower() ?? true;
                int timeoutSec = onAc
                    ? AppConfig.Get(KeyTimeoutAc, 60)
                    : AppConfig.Get(KeyTimeoutBat, 30);

                // If auto-off is disabled (0) or Keep Backlight On is enabled, restore if we dimmed it
                if (keepOn || timeoutSec <= 0)
                {
                    if (_dimmedByIdle)
                        RestoreBrightness("timeout disabled");
                    waitMs = 3000;
                }
                else
                {
                    long idleMs = GetIdleTimeMs();
                    if (idleMs < 0)
                    {
                        waitMs = 5000;
                    }
                    else
                    {
                        long timeoutMs = timeoutSec * 1000L;

                        if (!_dimmedByIdle)
                        {
                            int cur = ReadSysfsBrightness();
                            if (cur <= 0)
                            {
                                // User manually set brightness to 0; never auto-turn on
                                waitMs = 2000;
                            }
                            else if (idleMs >= timeoutMs)
                            {
                                _savedBrightness = cur;
                                _dimmedByIdle = true;
                                App.Wmi?.SetKeyboardBrightness(0);
                                Logger.WriteLine($"KeyboardIdleService: auto-off after {timeoutSec}s idle (saved level={_savedBrightness})");
                                waitMs = 300;
                            }
                            else
                            {
                                long rem = timeoutMs - idleMs;
                                waitMs = (int)Math.Clamp(rem, 400, 3000);
                            }
                        }
                        else
                        {
                            int cur = ReadSysfsBrightness();
                            if (cur > 0)
                            {
                                // User manually raised backlight via Fn key or UI
                                _dimmedByIdle = false;
                                waitMs = 1500;
                            }
                            else if (idleMs < timeoutMs)
                            {
                                RestoreBrightness("user active");
                                waitMs = 1000;
                            }
                            else
                            {
                                // Stay responsive while dimmed (~300ms wake)
                                waitMs = 300;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"KeyboardIdleService tick error: {ex.Message}");
                waitMs = 3000;
            }

            try
            {
                _wakeSignal?.WaitOne(waitMs);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private static void RestoreBrightness(string reason)
    {
        _dimmedByIdle = false;
        int level = _savedBrightness > 0 ? _savedBrightness : Math.Max(1, Aura.ConfiguredBrightness());
        App.Wmi?.SetKeyboardBrightness(level);
        Logger.WriteLine($"KeyboardIdleService: restored brightness={level} ({reason})");
    }

    private static int ReadSysfsBrightness()
    {
        try
        {
            if (int.TryParse(File.ReadAllText(LedPath).Trim(), out int val))
                return val;
        }
        catch { }
        return -1;
    }

    private static long GetIdleTimeMs()
    {
        if (!_useGdbusFallback)
        {
            long val = QueryCommand("busctl",
                "--user call org.gnome.Mutter.IdleMonitor /org/gnome/Mutter/IdleMonitor/Core org.gnome.Mutter.IdleMonitor GetIdletime");
            if (val >= 0)
                return val;
            _useGdbusFallback = true;
        }

        return QueryCommand("gdbus",
            "call --session --dest org.gnome.Mutter.IdleMonitor --object-path /org/gnome/Mutter/IdleMonitor/Core --method org.gnome.Mutter.IdleMonitor.GetIdletime");
    }

    private static long QueryCommand(string exe, string args)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };
            proc.Start();
            string output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return -1;
            }
            if (proc.ExitCode != 0)
                return -1;

            var m = Regex.Match(output, @"(\d+)(?!.*\d)");
            if (m.Success && long.TryParse(m.Groups[1].Value, out long ms))
                return ms;
        }
        catch { }
        return -1;
    }
}
