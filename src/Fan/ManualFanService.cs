using GHelper.Linux.Helpers;
using GHelper.Linux.I18n;
using GHelper.Linux.Platform.Linux;

namespace GHelper.Linux.Fan;

/// <summary>
/// Experimental manual fan control, port of the Windows g-helper experimental
/// build. A 1 s loop feeds CPU/GPU temps to <see cref="ManualFanPolicy"/> and
/// sends the duties through <see cref="EcFanChannel"/> (gpu-helper ec-fanctl
/// as root, the same EC path MyASUS fan test uses). Runs only while
/// "fan_manual" is on and the active mode has auto_apply_fans. Fans go back
/// to the BIOS on stop, app exit, helper death or when CPU temp is lost.
/// </summary>
public static class ManualFanService
{
    public const string ConfigKey = "fan_manual";

    private const int TickMs = 1000;
    private const int MaxHelperErrors = 5;
    private const int TempCpuDevId = 0x00120094;
    private const int TempGpuDevId = 0x00120097;

    private static readonly object _lock = new();
    private static readonly int[] RecoveryBackoffMs = [4000, 8000, 15000, 30000, 60000];
    private static System.Timers.Timer? _timer;
    private static bool _busy;
    private static bool _unsupported; // confirmed unsupported after repeated failures
    private static bool _everOpened;
    private static int _openFailures;
    private static int _recoveryAttempts;
    private static int _healthyTicks;
    private static CancellationTokenSource? _recoveryCts;
    private static EcFanChannel? _channel;
    private static ManualFanPolicy _policy = new();
    private static int _fans;
    private static int _errors;

    public static bool Enabled => AppConfig.Is(ConfigKey);
    public static bool Running { get; private set; }
    public static bool IsCalibrating { get; private set; }

    /// <summary>Fans window text: duties while running, the reason when it
    /// could not start, "" when stopped.</summary>
    public static event Action<string>? StatusChanged;

    /// <summary>Match the follower to config. Called on every mode apply and
    /// on user toggles. interactive allows a pkexec prompt; mode changes only
    /// try sudo -n so no dialog pops at boot.</summary>
    public static void Sync(bool interactive = false)
    {
        lock (_lock)
        {
            if (interactive)
            {
                _unsupported = false;
                _openFailures = 0;
                _recoveryAttempts = 0;
            }
            if (!Enabled || !AppConfig.IsMode("auto_apply_fans"))
            {
                Stop();
                return;
            }
            if (_unsupported)
                return;
            if (!Start(interactive) && interactive)
                AppConfig.Set(ConfigKey, 0);
        }
    }

    // caller holds _lock
    private static bool Start(bool interactive)
    {
        if (Running)
            return true;
        if (App.Wmi is not LinuxAsusWmi wmi)
            return Fail(unsupported: true);

        var channel = EcFanChannel.Open(interactive, wmi.GetFanRpm(0), out bool authFailed);
        if (channel == null)
        {
            if (authFailed)
                return Fail(unsupported: false);
            if (!interactive && (_everOpened || ++_openFailures < 3))
            {
                ScheduleRecoveryLocked("helper open failed transiently");
                return false;
            }
            return Fail(unsupported: true);
        }

        CancelRecoveryLocked();
        _everOpened = true;
        _openFailures = 0;
        _healthyTicks = 0;
        _channel = channel;
        _fans = channel.Probe.Fans;
        _policy = new ManualFanPolicy();
        _errors = 0;
        _timer = new System.Timers.Timer(TickMs);
        _timer.Elapsed += (_, _) => Tick();
        _timer.Start();
        Running = true;
        Logger.WriteLine($"ManualFan: started, {_fans} fans, {channel.Probe.Link} link, table {channel.Probe.Version}");
        return true;
    }

    private static bool Fail(bool unsupported)
    {
        _unsupported = unsupported;
        Status(Labels.Get(unsupported ? "manual_fan_unsupported" : "sysfiles_auth_cancelled"));
        return false;
    }

    /// <summary>Stop and hand the fans back to the BIOS.</summary>
    public static void Stop()
    {
        lock (_lock)
        {
            CancelRecoveryLocked();
            _recoveryAttempts = 0;
            StopInternalLocked(asyncDispose: false);
        }
    }

    private static void CancelRecoveryLocked()
    {
        try { _recoveryCts?.Cancel(); } catch { }
        try { _recoveryCts?.Dispose(); } catch { }
        _recoveryCts = null;
    }

    private static void StopInternalLocked(bool asyncDispose)
    {
        if (!Running)
            return;
        Running = false;
        _timer?.Stop();
        _timer?.Dispose();
        _timer = null;
        var oldChannel = _channel;
        _channel = null;
        Status("");
        if (oldChannel != null)
        {
            if (asyncDispose)
                _ = Task.Run(() => { try { oldChannel.Dispose(); } catch { } });
            else
                oldChannel.Dispose();
        }
        Logger.WriteLine("ManualFan: stopped");
    }

    private static void ScheduleRecoveryLocked(string reason)
    {
        StopInternalLocked(asyncDispose: true);
        if (!Enabled || !AppConfig.IsMode("auto_apply_fans"))
            return;
        if (_recoveryAttempts >= RecoveryBackoffMs.Length)
        {
            Logger.WriteLine($"ManualFan: {reason}, giving up after {_recoveryAttempts} retries (fans handed to BIOS)");
            return;
        }

        int delayMs = RecoveryBackoffMs[_recoveryAttempts++];
        CancelRecoveryLocked();
        var cts = new CancellationTokenSource();
        _recoveryCts = cts;
        var token = cts.Token;
        Logger.WriteLine($"ManualFan: {reason}, retrying in {delayMs / 1000}s (attempt {_recoveryAttempts}/{RecoveryBackoffMs.Length})");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token);
                if (!token.IsCancellationRequested)
                    Sync(interactive: false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.WriteLine($"ManualFan: recovery error: {ex.Message}");
            }
        });
    }

    private static void Status(string text) => StatusChanged?.Invoke(text);

    private static void Tick()
    {
        if (_busy || !Running || IsCalibrating)
            return;
        _busy = true;
        try
        {
            // hold the lock so Stop cannot release the EC mid-write
            lock (_lock)
            {
                if (Running)
                    TickCore();
            }
        }
        catch (Exception e)
        {
            Logger.WriteLine($"ManualFan: tick error: {e.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private static void TickCore()
    {
        var channel = _channel;
        if (App.Wmi is not LinuxAsusWmi wmi || channel == null)
            return;

        bool wasHot = _policy.Overheat;
        int hystUp = AppConfig.GetMode("hysteresis_up");
        int hystDown = AppConfig.GetMode("hysteresis_down");
        var blend = new FanBlend(
            AppConfig.Get("fan_hysteresis", 6),
            AppConfig.Get("fan_shift", 50),
            AppConfig.Get("fan_avg", -1),
            hystUp > 0 ? hystUp : 3,
            hystDown > 0 ? hystDown : 3);
        var step = _policy.Next(wmi.DeviceGet(TempCpuDevId), wmi.DeviceGet(TempGpuDevId), _fans, blend, Curve);
        if (_policy.Overheat != wasHot)
            Logger.WriteLine($"ManualFan: overheat {(_policy.Overheat ? "on, full speed" : "off")}");

        if (step.GiveBack)
        {
            // no CPU temp = flying blind, give the fans back and retry shortly
            ScheduleRecoveryLocked("CPU temp unavailable");
            return;
        }
        if (step.Duty == null)
            return;

        if (!channel.Set(step.Duty.Select(d => (d <= 0 ? 0 : Math.Clamp((int)Math.Round(d * 255.0 / 100.0), 0, 255))).ToArray()))
        {
            if (!channel.Alive || ++_errors >= MaxHelperErrors)
                ScheduleRecoveryLocked("EC not answering");
            return;
        }
        _errors = 0;
        if (++_healthyTicks >= 10)
            _recoveryAttempts = 0;
        Status(string.Join("   ", step.Duty.Select((d, fan) =>
        {
            string name = fan == 0 ? "CPU" : fan == 1 ? "GPU" : "Mid";
            if (FanSensorControl.FanRpm)
            {
                int rpm = wmi.GetFanRpm(fan);
                int dispRpm = rpm > 0 ? rpm : FanSensorControl.PercentToRpm(fan, d);
                return $"{name} {dispRpm} RPM ({d}%)";
            }
            return $"{name} {d}%";
        })));
    }

    /// <summary>
    /// Auto-calibrate FX706HF fans: sweeps low PWM to detect exact min-spin duty%
    /// for each fan, then measures real 100% max RPM and saves both to config.json.
    /// </summary>
    public static bool CalibrateAsync(Action? onComplete = null)
    {
        bool wasRunning;
        lock (_lock)
        {
            if (IsCalibrating)
                return false;
            IsCalibrating = true;
            wasRunning = Running;
            if (wasRunning)
                _timer?.Stop();
        }

        _ = Task.Run(() => RunCalibration(wasRunning, onComplete));
        return true;
    }

    private static void RunCalibration(bool wasRunning, Action? onComplete)
    {
        EcFanChannel? tempChannel = null;
        try
        {
            if (App.Wmi is not LinuxAsusWmi wmi)
            {
                Status("Calibration failed: WMI unavailable");
                return;
            }

            EcFanChannel? channel;
            lock (_lock)
            {
                channel = wasRunning ? _channel : null;
            }

            if (channel == null)
            {
                tempChannel = EcFanChannel.Open(true, wmi.GetFanRpm(0), out _);
                channel = tempChannel;
            }

            if (channel == null)
            {
                Status("Calibration failed: EC access denied");
                return;
            }

            int totalFans = Math.Max(1, channel.Probe.Fans);
            int tracked = Math.Min(totalFans, 2);

            bool SendAll(int pct)
            {
                int pwm = pct <= 0 ? 0 : Math.Clamp((int)Math.Round(pct * 255.0 / 100.0), 0, 255);
                var arr = new int[totalFans];
                Array.Fill(arr, pwm);
                return channel.Set(arr);
            }

            // Phase 1: Stop fans to 0 RPM (3s)
            Status("Calibrating: stopping fans...");
            for (int i = 0; i < 3; i++)
            {
                SendAll(0);
                Thread.Sleep(1000);
            }

            // Phase 2: Find exact min-spin duty% (6% -> 22% step 2%)
            int[] minSpin = new int[tracked];
            for (int pct = 6; pct <= 22; pct += 2)
            {
                SendAll(pct);
                Status($"Calibrating min RPM ({pct}%)...");
                Thread.Sleep(2200);

                bool allFound = true;
                for (int f = 0; f < tracked; f++)
                {
                    if (minSpin[f] == 0)
                    {
                        int rpm = wmi.GetFanRpm(f);
                        if (rpm >= 300)
                        {
                            minSpin[f] = pct;
                            Logger.WriteLine($"ManualFan calibrate: fan[{f}] min spin = {pct}% ({rpm} RPM)");
                        }
                        else
                        {
                            allFound = false;
                        }
                    }
                }
                if (allFound)
                    break;
            }

            for (int f = 0; f < tracked; f++)
            {
                if (minSpin[f] == 0)
                    minSpin[f] = f == 1 ? 8 : 12;
                AppConfig.Set($"fan_min_spin_{f}", minSpin[f]);
            }

            // Phase 3: Multi-point PWM -> Real RPM LUT sweep (stabilize 3s per checkpoint)
            var lutPoints = new List<(int Pct, int Rpm)>[tracked];
            for (int f = 0; f < tracked; f++)
                lutPoints[f] = [(0, 0)];

            var checkpoints = new SortedSet<int>();
            for (int f = 0; f < tracked; f++)
                checkpoints.Add(minSpin[f]);
            int lowestMin = minSpin.Min();
            foreach (int cp in new[] { 20, 35, 50, 65, 80 })
            {
                if (cp > lowestMin)
                    checkpoints.Add(cp);
            }

            foreach (int cp in checkpoints)
            {
                Status($"Calibrating curve ({cp}%)...");
                for (int s = 0; s < 3; s++)
                {
                    SendAll(cp);
                    Thread.Sleep(1000);
                }

                int r0 = wmi.GetFanRpm(0);
                int r1 = tracked > 1 ? wmi.GetFanRpm(1) : 0;
                for (int f = 0; f < tracked; f++)
                {
                    if (cp < minSpin[f])
                        continue;
                    int rpm = f == 0 ? r0 : r1;
                    if (rpm >= 300 && rpm < FanSensorControl.InadequateMax)
                    {
                        lutPoints[f].Add((cp, rpm));
                        Logger.WriteLine($"ManualFan calibrate: fan[{f}] {cp}% = {rpm} RPM");
                    }
                }
                string gpuStr = tracked > 1 ? $" / GPU {r1}" : "";
                Status($"Calibrating ({cp}%): CPU {r0}{gpuStr} RPM");
            }

            // Phase 4: Measure real max RPM at 100% (6s)
            int[] maxRpm = new int[tracked];
            for (int s = 1; s <= 6; s++)
            {
                SendAll(100);
                Thread.Sleep(1000);
                for (int f = 0; f < tracked; f++)
                {
                    int rpm = wmi.GetFanRpm(f);
                    if (rpm > maxRpm[f])
                        maxRpm[f] = rpm;
                }
                string gpuStr = tracked > 1 ? $" / GPU {maxRpm[1]}" : "";
                Status($"Calibrating max ({s}/6s): CPU {maxRpm[0]}{gpuStr} RPM");
            }

            for (int f = 0; f < tracked; f++)
            {
                if (maxRpm[f] >= 3000 && maxRpm[f] < 10000)
                {
                    FanSensorControl.SetFanMax(f, maxRpm[f]);
                    lutPoints[f].Add((100, maxRpm[f]));
                    FanSensorControl.SetFanLut(f, lutPoints[f]);
                    Logger.WriteLine($"ManualFan calibrate: fan[{f}] max = {maxRpm[f]} RPM ({lutPoints[f].Count} LUT pts)");
                }
            }

            FanSensorControl.NotifyCalibrationUpdated();

            string minSummary = tracked > 1 ? $"{minSpin[0]}%/{minSpin[1]}%" : $"{minSpin[0]}%";
            string maxSummary = tracked > 1 ? $"{maxRpm[0]}/{maxRpm[1]}" : $"{maxRpm[0]}";
            Status($"Calibrated! Min {minSummary} | Max {maxSummary} RPM");
            Thread.Sleep(2500);
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"ManualFan calibration error: {ex.Message}");
            Status($"Calibration error: {ex.Message}");
        }
        finally
        {
            lock (_lock)
            {
                tempChannel?.Dispose();
                IsCalibrating = false;
                if (wasRunning && Running)
                {
                    _policy = new ManualFanPolicy();
                    _timer?.Start();
                }
            }
            onComplete?.Invoke();
        }
    }

    private static byte[] Curve(int fan)
    {
        byte[] curve = AppConfig.GetFanConfig(fan);
        return ManualFanMath.IsValidLength(curve.Length) ? curve : AppConfig.GetDefaultCurve(fan);
    }
}
