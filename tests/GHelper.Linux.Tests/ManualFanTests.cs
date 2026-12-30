// Manual fan follower math tests. Pure functions, no sandbox state.

using GHelper.Linux.Fan;
using GHelper.Linux.UI.Controls;

namespace GHelper.Linux.Tests;

public static class ManualFanTests
{
    // 40C->20%, 50C->40%, then flat 40% to the end
    private static byte[] Curve() => new byte[]
    {
        30, 40, 50, 60, 70, 80, 90, 100,
        10, 20, 40, 40, 40, 40, 40, 40,
    };

    public static void RunAll()
    {
        Console.WriteLine();
        Console.WriteLine("--- ManualFanMath ---");

        Harness.Scenario("Interpolate_BelowFirstPoint_UsesFirstPwm", _ =>
            Harness.AssertEqual(10, ManualFanMath.Interpolate(Curve(), 20), "duty at 20C"));

        Harness.Scenario("Interpolate_AboveLastPoint_UsesLastPwm", _ =>
            Harness.AssertEqual(40, ManualFanMath.Interpolate(Curve(), 120), "duty at 120C"));

        Harness.Scenario("Interpolate_ExactPoint", _ =>
            Harness.AssertEqual(20, ManualFanMath.Interpolate(Curve(), 40), "duty at 40C"));

        Harness.Scenario("Interpolate_Midpoint_IsLinear", _ =>
            Harness.AssertEqual(30, ManualFanMath.Interpolate(Curve(), 45), "duty at 45C"));

        Harness.Scenario("Interpolate_DuplicateTempPoints_NoDivByZero", _ =>
        {
            var c = new byte[] { 30, 40, 40, 60, 70, 80, 90, 100, 10, 20, 35, 40, 40, 40, 40, 40 };
            // exact hit resolves in the first segment
            Harness.AssertEqual(20, ManualFanMath.Interpolate(c, 40), "duty at duplicated 40C");
            // just past the duplicate uses the second segment
            Harness.AssertEqual(35, ManualFanMath.Interpolate(c, 41), "duty at 41C");
        });

        Harness.Scenario("Interpolate_WrongLength_ReturnsMinusOne", _ =>
            Harness.AssertEqual(-1, ManualFanMath.Interpolate(new byte[3], 50), "bad curve"));

        Harness.Scenario("ApplyShift_ZeroFollowsOwn", _ =>
            Harness.AssertEqual(50.0, ManualFanMath.ApplyShift(50, 80, 0), "shift 0"));

        Harness.Scenario("ApplyShift_HundredFollowsMax", _ =>
            Harness.AssertEqual(80.0, ManualFanMath.ApplyShift(50, 80, 100), "shift 100"));

        Harness.Scenario("ApplyShift_FiftyIsHalfway", _ =>
            Harness.AssertEqual(65.0, ManualFanMath.ApplyShift(50, 80, 50), "shift 50"));

        Harness.Scenario("ApplyShift_OwnHotterThanOther_NoChange", _ =>
            Harness.AssertEqual(80.0, ManualFanMath.ApplyShift(80, 50, 50), "own is max"));

        Harness.Scenario("ApplyAvg_Blend", _ =>
        {
            Harness.AssertEqual(40.0, ManualFanMath.ApplyAvg(40, 90, 0), "avg 0 = cpu");
            Harness.AssertEqual(90.0, ManualFanMath.ApplyAvg(40, 90, 100), "avg 100 = gpu");
            Harness.AssertEqual(65.0, ManualFanMath.ApplyAvg(40, 90, 50), "avg 50 = mid");
        });

        Harness.Scenario("ClampDuty_ZeroStaysOff", _ =>
            Harness.AssertEqual(0, ManualFanMath.ClampDuty(0), "off stays off"));

        Harness.Scenario("ClampDuty_FloorTwenty_CapHundred", _ =>
        {
            Harness.AssertEqual(20, ManualFanMath.ClampDuty(1), "1 -> 20");
            Harness.AssertEqual(20, ManualFanMath.ClampDuty(19), "19 -> 20");
            Harness.AssertEqual(55, ManualFanMath.ClampDuty(55), "55 passes");
            Harness.AssertEqual(100, ManualFanMath.ClampDuty(150), "150 -> 100");
        });

        Harness.Scenario("ToDuty255_Scale", _ =>
        {
            Harness.AssertEqual(0, ManualFanMath.ToDuty255(0), "0%");
            Harness.AssertEqual(127, ManualFanMath.ToDuty255(50), "50%");
            Harness.AssertEqual(255, ManualFanMath.ToDuty255(100), "100%");
        });

        // duty bytes of the MyASUS fan test (AsusSystemDiagnosis.exe)
        Harness.Scenario("ToDuty255_MatchesMyAsusFanTest", _ =>
        {
            Harness.AssertEqual(0x4C, ManualFanMath.ToDuty255(30), "30%");
            Harness.AssertEqual(0x59, ManualFanMath.ToDuty255(35), "35%");
            Harness.AssertEqual(0x99, ManualFanMath.ToDuty255(60), "60%");
            Harness.AssertEqual(0xFF, ManualFanMath.ToDuty255(100), "100%");
        });

        Harness.Scenario("Average_EmptyIsMinusOne", _ =>
            Harness.AssertEqual(-1.0, ManualFanMath.Average(new Queue<int>()), "empty window"));

        Harness.Scenario("Average_Rolling", _ =>
        {
            var q = new Queue<int>(new[] { 40, 50, 60 });
            Harness.AssertEqual(50.0, ManualFanMath.Average(q), "avg of 40,50,60");
        });

        Console.WriteLine();
        Console.WriteLine("--- ManualFanPolicy ---");

        var neutral = new FanBlend(1, 50, -1, RampUp: 3, RampDown: 3);

        Harness.Scenario("Policy_FanFollowsOwnSensorRaw255", _ =>
        {
            // 45C->30% (baseDuty 98), 50C->40% (baseDuty 124), shift=50 -> trim 0
            var step = new ManualFanPolicy().Next(45, 50, 2, neutral, _ => Curve());
            Harness.AssertEqual("98,124", string.Join(",", step.Duty!), "cpu 45C, gpu 50C");
        });

        Harness.Scenario("Policy_GpuAsleep_GpuFanFollowsCpu", _ =>
        {
            var step = new ManualFanPolicy().Next(45, 0, 2, neutral, _ => Curve());
            Harness.AssertEqual("98,98", string.Join(",", step.Duty!), "gpu temp 0");
        });

        Harness.Scenario("Policy_HysteresisEma_MediumAlpha", _ =>
        {
            var p = new ManualFanPolicy();
            // 40C->20%->72, then 50C with alpha=0.25 -> 42.5C->25%->85
            Harness.AssertEqual(72, p.Next(40, 0, 1, neutral, _ => Curve()).Duty![0], "seed 40C");
            Harness.AssertEqual(85, p.Next(50, 0, 1, neutral, _ => Curve()).Duty![0], "ema 42.5C");
        });

        Harness.Scenario("Policy_FanShift_IsPwmTrim", _ =>
        {
            Harness.AssertEqual(73, new ManualFanPolicy().Next(45, 50, 1, new FanBlend(1, 0, -1), _ => Curve()).Duty![0], "shift 0 -> -25");
            Harness.AssertEqual(98, new ManualFanPolicy().Next(45, 50, 1, neutral, _ => Curve()).Duty![0], "shift 50 -> 0");
            Harness.AssertEqual(123, new ManualFanPolicy().Next(45, 50, 1, new FanBlend(1, 100, -1), _ => Curve()).Duty![0], "shift 100 -> +25");
        });

        Harness.Scenario("Policy_PiecewiseFloor_AndThermalFloors", _ =>
        {
            Harness.AssertEqual(0, ManualFanPolicy.CurveToDuty255(0, 30, 50), "0 stays off");
            Harness.AssertEqual(0, ManualFanPolicy.CurveToDuty255(0.05, 30, 50), "0.05 stays off");
            Harness.AssertEqual(23, ManualFanPolicy.CurveToDuty255(1.0, 32, 50), "1% -> 23");
            Harness.AssertEqual(0x14, ManualFanPolicy.CurveToDuty255(1.0, 32, 0), "floor 0x14");
            Harness.AssertEqual(150, ManualFanPolicy.CurveToDuty255(50.0, 50, 50), "50% -> 150");
            Harness.AssertEqual(255, ManualFanPolicy.CurveToDuty255(100.0, 70, 50), "100% -> 255");
            Harness.AssertEqual(0x80, ManualFanPolicy.CurveToDuty255(40.0, 75, 50), "75C floor 0x80");
            Harness.AssertEqual(0xBF, ManualFanPolicy.CurveToDuty255(40.0, 82, 50), "82C floor 0xBF");
            Harness.AssertEqual(204, ManualFanPolicy.CurveToDuty255(80.0, 82, 50), "82C above floor");
        });

        Harness.Scenario("Policy_FailsafeBiosAuto_AndRecovery", _ =>
        {
            var p = new ManualFanPolicy();
            var hot = p.Next(88, 50, 1, neutral, _ => Curve());
            Harness.Assert(hot.GiveBack && hot.Failsafe && hot.Duty == null && p.Overheat, "CPU 88C failsafe");
            Harness.Assert(p.Next(81, 50, 1, neutral, _ => Curve()).Failsafe, "CPU 81C holds");
            Harness.Assert(p.Next(80, 76, 1, neutral, _ => Curve()).Failsafe, "GPU 76C holds");
            var rec = p.Next(80, 75, 1, neutral, _ => Curve());
            Harness.Assert(!rec.Failsafe && rec.Duty != null && !p.Overheat, "recovers at 80/75");
            var ghot = p.Next(60, 83, 1, neutral, _ => Curve());
            Harness.Assert(ghot.GiveBack && ghot.Failsafe, "GPU 83C failsafe");
        });

        Harness.Scenario("Policy_CpuTempLost_GiveBackOnThird", _ =>
        {
            var p = new ManualFanPolicy();
            var s1 = p.Next(0, 50, 1, neutral, _ => Curve());
            var s2 = p.Next(-1, 50, 1, neutral, _ => Curve());
            var s3 = p.Next(120, 50, 1, neutral, _ => Curve());
            Harness.Assert(s1.Duty == null && !s1.GiveBack && !s2.GiveBack, "two misses hold");
            Harness.Assert(s3.GiveBack && s3.Failsafe, "third miss gives back");
        });

        Harness.Scenario("FanCurve_MoveThroughFlatSection_PushesOnlyCrossedPoints", _ =>
        {
            var curve = Curve();
            var moved = FanCurveChart.MovePoint(curve, 3, 75, 60, false);
            Harness.AssertEqual("30,40,50,75,76,80,90,100,10,20,40,60,60,60,60,60",
                string.Join(",", moved), "move up and right");
            Harness.Assert(curve.SequenceEqual(Curve()), "preview changed the saved curve");
        });

        Harness.Scenario("FanCurve_MovePastEdges_LeavesRoomForOtherPoints", _ =>
        {
            var low = FanCurveChart.MovePoint(Curve(), 3, 0, -10, false);
            Harness.AssertEqual("20,21,22,23,70,80,90,100,0,0,0,0,40,40,40,40",
                string.Join(",", low), "lower left");
            var high = FanCurveChart.MovePoint(Curve(), 3, 120, 110, false);
            Harness.AssertEqual("30,40,50,96,97,98,99,100,10,20,40,100,100,100,100,100",
                string.Join(",", high), "upper right");
        });

        Harness.Scenario("FanCurve_MoveSpeedOnly_KeepsEqualTemperatures", _ =>
        {
            var c = new byte[] { 30, 40, 40, 60, 70, 80, 100, 100, 10, 20, 35, 40, 40, 40, 40, 40 };
            Harness.AssertEqual("30,40,40,60,70,80,100,100,10,20,38,40,40,40,40,40",
                string.Join(",", FanCurveChart.MovePoint(c, 2, 40, 38, false)), "third point");
            Harness.AssertEqual("30,40,40,60,70,80,100,100,10,20,35,40,40,40,50,50",
                string.Join(",", FanCurveChart.MovePoint(c, 6, 100, 50, false)), "point at the right edge");
        });

        Harness.Scenario("AsusCurve_PercentSurvivesKernelRounding", _ =>
        {
            for (int pct = 0; pct <= 100; pct++)
            {
                int pwm = Platform.Linux.LinuxAsusWmi.PercentToPwm(pct);
                Harness.AssertEqual(pct, 100 * pwm / 255, $"{pct}% to the firmware");
                Harness.AssertEqual(pct, Platform.Linux.LinuxAsusWmi.PwmToPercent(pwm), $"{pct}% read back");
                Harness.AssertEqual(pct, Platform.Linux.LinuxAsusWmi.PwmToPercent(255 * pct / 100), $"{pct}% firmware default");
            }
        });

        Console.WriteLine();
        Console.WriteLine("--- EcProbe ---");

        Harness.Scenario("Probe_Ok", _ =>
        {
            var p = EcProbe.Parse("probe ok lpc 18 2 3100 2900");
            Harness.Assert(p.Ok && p.Link == "lpc" && p.Version == 18 && p.Fans == 2 && p.Rpm0 == 3100, "fields");
            Harness.AssertEqual<string?>(null, p.Reject(3000), "tach within 15%");
            Harness.AssertEqual<string?>(null, p.Reject(0), "no hwmon tach");
        });

        Harness.Scenario("Probe_HidLinkThreeFans", _ =>
        {
            var p = EcProbe.Parse("probe ok hid 5 3 900 800 700");
            Harness.Assert(p.Ok && p.Link == "hid" && p.Version == 5 && p.Fans == 3 && p.Rpm0 == 900, "fields");
        });

        Harness.Scenario("Probe_TachMismatchRejected", _ =>
            Harness.AssertEqual<string?>("tach ec=3100 hwmon=5000",
                EcProbe.Parse("probe ok lpc 18 2 3100 2900").Reject(5000), "foreign EC"));

        Harness.Scenario("Probe_Fx706AcceptsLaggingHwmonTach", _ =>
            Harness.AssertEqual<string?>(null,
                EcProbe.Parse("probe ok fx706 5 2 156 156").Reject(700), "dedicated fx706 link"));

        Harness.Scenario("Probe_NoReason", _ =>
            Harness.AssertEqual<string?>("odm", EcProbe.Parse("probe no odm").Reject(3000), "reason"));

        Harness.Scenario("Probe_OldHelperRejected", _ =>
            Harness.AssertEqual<string?>("helper", EcProbe.Parse("probe 18 2 3100 2900").Reject(3000), "old reply"));
    }
}
