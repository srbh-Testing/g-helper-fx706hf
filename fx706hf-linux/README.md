# ASUS TUF Gaming F17 (FX706HF) Linux Customizations

## G-Helper Fork Changes
- **Intel RAPL PL1/PL2 (`src/Platform/Linux/IntelRapl.cs`)**: Direct `powercap` fallback with 1.5s firmware-override guard.
- **10-Point Stabilized Fan Engine (`src/Fan/ManualFanPolicy.cs`, `ManualFanMath.cs`, `FanCurveChart.cs`)**: Median-3 spike filter, asymmetric EMA, 3.75s cooldown hold, 4°C zero-RPM Schmitt trigger, smooth slew-rate limiting, 92°C hard safety override, and Windows-style RPM Y-axis/tooltips/status.
- **Exact EC Fan RPM Readout (`src/Platform/Linux/Asus/LinuxAsusWmi.cs`)**: Prefers `fx706_fan` hwmon (`fan*_input`) over 100-RPM quantized `asus-nb-wmi` readings while keeping curve fallback on `asus`.
- **Battery Charge Limit (`60/65/75/80/100%`)**: Bypassed 60/80 TUF clamp for FX706 with 5% slider steps.
- **Background Tray Autostart**: Login autostart launches with `--tray`; manual launch opens GUI normally.
- **Debloated Build**: English-only I18n (37 unused locales removed), Donate & Audio panels hidden, G-Helper self-update disabled while BIOS/Driver updates remain active.
- **Bundled Helpers**: `vendor/gpu-helper/ec_ops.c` patched for `fx706_fan`; DKMS module, tmpfiles, and power-tuning configs backed up under `fx706hf-linux/`.

## System Power, dGPU & Storage Tuning (`fx706hf-linux/power-tuning/`)
- **RTX 2050 RTD3 (`D3cold`) + S0ix Suspend (`fx706hf-nvidia-rtd3.conf`, `80-fx706hf-nvidia-pm.rules`)**: Fine-grained `D3cold` (`0x02`, 200 MB VRAM threshold) with `NVreg_EnableS0ixPowerManagement=1` for clean `s2idle` suspend/resume, and `bind`-only udev PCI PM rules (no boot delay).
- **CPU, EPP & Battery Tuning (`81-fx706-power.rules`, `82-fx706-epp.rules`, `85-fx706hf-powersave.rules`, `fx706hf-powersave.conf`)**: Automatic AC/battery EPP switching, Wi-Fi/audio powersave, and `thermald`.
- **Memory & Disk Writeback (`99-fx706hf-power.conf`, `zram-generator.conf`)**: `vm.dirty_writeback_centisecs=1500` (15s batching), `vm.dirty_expire_centisecs=3000`, `vm.swappiness=10`, and ZRAM swap (`PRIO 100`).
- **GNOME Wayland GTK4 Renderer**: Set `GSK_RENDERER=gl` in `/etc/environment` (GTK 4.22+ renamed `ngl` to `gl`) so GTK4 apps do not wake the dGPU via Vulkan.
- **Optional `/etc/fstab` SSD Tuning**: Add `noatime,commit=15` to `ext4` mounts (`/` and loop images) to match the 15s writeback interval, and `noatime` to `ntfs3` mounts; keep weekly `fstrim.timer` enabled.

## Quick Install
```bash
./fx706hf-linux/install.sh
```
Flags: `--tuning-only` (DKMS + `/etc` configs only) or `--no-build` (install existing `dist/ghelper`).
