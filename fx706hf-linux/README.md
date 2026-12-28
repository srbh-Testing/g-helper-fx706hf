# ASUS TUF Gaming F17 (FX706HF) Linux Customizations

- **Intel RAPL PL1/PL2 (`src/Platform/Linux/IntelRapl.cs`)**: Direct `powercap` fallback with 1.5s firmware-override guard.
- **10-Point Stabilized Fan Engine (`src/Fan/ManualFanPolicy.cs`, `ManualFanMath.cs`, `FanCurveChart.cs`)**: Median-3 spike filter, asymmetric EMA, 3.75s cooldown hold, 4°C zero-RPM Schmitt trigger, smooth slew-rate limiting, 92°C hard safety override, and Windows-style RPM Y-axis/tooltips/status.
- **Battery Charge Limit (`60/65/75/80/100%`)**: Bypassed 60/80 TUF clamp for FX706 with 5% slider steps.
- **Background Tray Autostart**: Login autostart launches with `--tray`; manual launch opens GUI normally.
- **Debloated Build**: English-only I18n (37 unused locales removed), Donate & Audio panels hidden, G-Helper self-update disabled while BIOS/Driver updates remain active.
- **Bundled Helpers**: `vendor/gpu-helper/ec_ops.c` patched for `fx706_fan`; DKMS module & tmpfiles backed up under `fx706hf-linux/`.
