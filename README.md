# G-Helper Linux — Personal Build for ASUS TUF Gaming F17 (FX706HF)

Personal, debloated Linux fork of G-Helper tailored specifically for **ASUS TUF Gaming F17 (`FX706HF` — Intel i5-11400H + NVIDIA RTX 2050)** on Ubuntu (GNOME Wayland). Built for Windows G-Helper feature parity, quiet linear cooling, 0W dGPU idle/eco switching (with zero hardware risk), low-drain S3 sleep, and long battery life.

---

## Key Customizations

### 1. Smooth Linear Fan Controller & 1-Click Calibration
- **10-point custom curves** with Windows-style **RPM** Y-axis, drag tooltips (`°C, RPM (%)`), and live RPM status readouts.
- **Calibrated low-RPM smooth ramping** (`src/Fan/ManualFanPolicy.cs`):
  - Removed the artificial 20% (`51/255`) PWM floor clamp — maps linearly down to hardware-verified min-spin thresholds (CPU ~`12%` / ~670 RPM, GPU ~`8%` / ~550 RPM) with `2°C` zero-RPM hysteresis.
  - 3-sample median filter (rejects 1-second Intel turbo spikes), asymmetric EMA smoothing, deadband, cooldown hold timer, and smooth slew-rate limiter.
  - Hard thermal safety override: instant **100%** fan speed at `92°C` (clears below `85°C`).
- **1-Click Fan Calibration** (`Calibrate` button in **Fans + Power**):
  - Automatically sweeps low PWM (`6% → 22%`) to detect each fan's exact min-spin duty% (`fan_min_spin_0` / `fan_min_spin_1`) and measures real 100% max RPM, saving both to `~/.config/ghelper/config.json`.
- **Custom `fx706_fan` DKMS kernel module** (`fx706hf-linux/dkms-fx706-fan/fx706_fan.c`):
  - Raw `0–255` PWM pass-through via hwmon, **15-second watchdog** (auto-restores BIOS control if userspace crashes/hangs), and clean BIOS handoff on suspend, reboot, or exit.

### 2. Intel RAPL Power Limits & Per-Mode CPU Frequency Cap (i5-11400H)
- Direct `powercap` (`intel-rapl:0`) fallback in `src/Platform/Linux/IntelRapl.cs` with a `1.5s` firmware-override guard.
- **CPU Freq Cap** (`src/Platform/Linux/CpuFreqCap.cs`) in **Fans + Power → CPU** (saved per mode & auto-restored on boot/resume):
  - **Low (`2.7 GHz`):** Base clock (`no_turbo=1`), silent & cool
  - **Mid (`3.4 GHz`):** Controlled turbo (`no_turbo=0`, `scaling_max_freq=3400000`)
  - **High (`4.5 GHz`):** Full boost (`no_turbo=0`, `scaling_max_freq=4500000`)
- Configured 3-mode profiles:
  - **Silent (Battery / Cool):** `15W` PL1 / `25W` PL2, Low (`2.7 GHz`)
  - **Balanced (Daily AC):** `20W` PL1 / `35W` PL2, Low (`2.7 GHz`)
  - **Turbo (Gaming / Heavy Load):** `45W` PL1 / `65W` PL2, Mid/High (`3.4–4.5 GHz`)

### 3. Live dGPU Switching & 0W `D3cold` (eBPF + NVIDIA RTD3)
- **Software-only live switching (0% hardware risk):** Uses G-Helper's **eBPF LSM** backend (`gpu_backend=ebpf`) + **Optimized** mode (`gpu_bpf_optimized=1`) instead of risky live PCIe hot-unplug / `dgpu_disable` writes.
- **Battery (Eco):** Automatically attaches the eBPF filter live (`attached=1`) without rebooting, blocking background apps from touching `/dev/nvidia*` so the RTX 2050 drops to **`D3cold` (0W)** in ~9 seconds.
- **AC (Standard):** Unlocks the RTX 2050 for on-demand PRIME render offload while keeping NVIDIA fine-grained RTD3 (`NVreg_DynamicPowerManagement=0x02`) and GTK4 `GSK_RENDERER=ngl` isolation enabled.

### 4. Battery Charge Limit Unlocked
- Excluded `FX706` from the TUF 60%/80% clamp in `src/Helpers/AppConfig.cs`.
- Exact **`60% / 65% / 75% / 80% / 100%`** thresholds with 5% slider steps.

### 5. Keyboard Backlight Auto-Off (GNOME Wayland)
- Windows-style inactivity timeout (`src/USB/KeyboardIdleService.cs`) using `org.gnome.Mutter.IdleMonitor`.
- Separate **Auto-off (Battery)** (`30 sec` default) and **Auto-off (Plugged in)** (`1 min` default) dropdowns under **Extra → Lighting**.
- Instant wake on keyboard/touchpad/mouse input; respects manual `0` (off) and **Keep backlight on**.

### 6. S3 `deep` Sleep & Resume Auto-Restore
- `OnSystemResumed()` automatically re-applies **Intel RAPL PL1/PL2**, **CPU Frequency Cap / `no_turbo`**, **manual fan service (`ec-fanctl`)**, **battery limit**, and **keyboard backlight** after waking from S3 sleep.

### 7. Clean & Debloated Build (~53 MB Native AOT)
- **English-only I18n:** Removed 37 unused language and hover-help files.
- **Background Autostart:** Login autostart runs silently with `--tray`; opening from App Manager launches the GUI normally.
- **Minimal UI:** Donate, Audio panel, and G-Helper self-update hidden (ASUS BIOS/Driver update checks kept active); manual display refresh rate (`screen_auto=0`).

---

## Repository Extras (`fx706hf-linux/`)

System-level configs backed up in this repo for quick recovery after a fresh Ubuntu install:

- `fx706hf-linux/dkms-fx706-fan/` — Custom `fx706_fan` DKMS kernel module source for EC fan control.
- `fx706hf-linux/power-tuning/fx706hf-power.conf` — `tmpfiles.d` rules (non-root RAPL, `no_turbo`, `max_perf_pct`, and `scaling_max_freq` write access).
- `fx706hf-linux/power-tuning/fx706hf-nvidia-rtd3.conf` — NVIDIA RTX 2050 fine-grained RTD3 (`NVreg_DynamicPowerManagement=0x02`) modprobe config.
- `fx706hf-linux/power-tuning/80-fx706hf-nvidia-pm.rules` — `udev` runtime PM (`power/control=auto`) rules for RTX 2050 GPU + HDMI audio.
- `fx706hf-linux/power-tuning/fx706hf-powersave.conf` — `snd_hda_intel` audio power-save modprobe config.
- `fx706hf-linux/power-tuning/99-fx706hf-power.conf` — `sysctl` power tuning (`nmi_watchdog=0`, `laptop_mode=5`).
- `fx706hf-linux/power-tuning/85-fx706hf-powersave.rules` — `udev` SATA ALPM / power-save rules.
- `fx706hf-linux/power-tuning/zram-generator.conf` — `zram` (`zstd`) swap config.

---

## Fresh Ubuntu Setup Guide

### 1. Install Build & eBPF Dependencies
Requires `.NET 10 SDK` plus C/DKMS/eBPF build tools (`clang` + `libbpf-dev` are required so `gpu-helper` compiles with the embedded eBPF filter `filter=1`):

```bash
sudo apt-get update
sudo apt-get install -y build-essential dkms linux-headers-$(uname -r) clang libbpf-dev libbpf1
2. Install fx706_fan DKMS Kernel Module
git clone [https://github.com/srbh-Testing/g-helper-fx706hf.git](https://github.com/srbh-Testing/g-helper-fx706hf.git)
cd g-helper-fx706hf

sudo cp -r fx706hf-linux/dkms-fx706-fan /usr/src/fx706-fan-1.0
sudo dkms add -m fx706-fan -v 1.0
sudo dkms build -m fx706-fan -v 1.0
sudo dkms install -m fx706-fan -v 1.0
sudo modprobe fx706_fan allow_write=1
3. Build & Install G-Helper + gpu-helper (with eBPF Filter)
./build.sh
sudo install -m 0755 dist/ghelper /usr/local/bin/ghelper

# Extract the freshly built gpu-helper (includes eBPF filter + FX706HF ec-fanctl)
sudo mkdir -p /usr/local/lib/ghelper
sudo /usr/local/bin/ghelper --install-gpu-helper /usr/local/lib/ghelper
4. Restore System Power Tuning, CPU Cap Permissions & NVIDIA RTD3 (0W Idle)
# Copy backed-up system configs
sudo cp fx706hf-linux/power-tuning/fx706hf-power.conf /etc/tmpfiles.d/
sudo cp fx706hf-linux/power-tuning/fx706hf-nvidia-rtd3.conf /etc/modprobe.d/
sudo cp fx706hf-linux/power-tuning/fx706hf-powersave.conf /etc/modprobe.d/
sudo cp fx706hf-linux/power-tuning/99-fx706hf-power.conf /etc/sysctl.d/
sudo cp fx706hf-linux/power-tuning/80-fx706hf-nvidia-pm.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/85-fx706hf-powersave.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/zram-generator.conf /etc/systemd/

# Ensure PRIME on-demand, mask nvidia-persistenced, and prevent GTK4 apps from waking dGPU
sudo prime-select on-demand
sudo systemctl mask nvidia-persistenced
grep -q "^GSK_RENDERER=" /etc/environment || echo "GSK_RENDERER=ngl" | sudo tee -a /etc/environment

# Apply rules & rebuild initramfs
sudo systemd-tmpfiles --create /etc/tmpfiles.d/fx706hf-power.conf
sudo sysctl --system
sudo udevadm control --reload-rules
sudo update-initramfs -u
5. Enable S3 deep Sleep & Kernel bpf LSM in GRUB

Check your current LSM list first so AppArmor/Landlock stay intact:
cat /sys/kernel/security/lsm
Edit /etc/default/grub and append mem_sleep_default=deep and lsm=<existing_list>,bpf to GRUB_CMDLINE_LINUX_DEFAULT (for example: lsm=lockdown,capability,landlock,yama,apparmor,ima,evm,bpf), then update GRUB and reboot:
sudo update-grub
sudo reboot
6. First-Run G-Helper Configuration

    Launch G-Helper (ghelper --tray for background autostart, or ghelper to open the window).

    Open Updates (or Extra → System) and click Install / Repair system files so gpu-block-helper.sh, ghelper-gpu-boot.sh, and 90-ghelper.rules are installed.

    Open Extra → GPU Backend → select eBPF and check Enable Optimized mode.

    In the Main Window, select GPU Mode → Optimized (AC = Standard, Battery = Eco live without reboot).

    Open Fans + Power → click Calibrate once (~20s) to auto-save min-spin duty% and max RPM, and pick your preferred CPU Freq Cap (Low 2.7 / Mid 3.4 / High 4.5) per mode.
Usage & Quick Verification
Launch & PRIME GPU Offload
# Background tray mode (used by autostart)
ghelper --tray

# Open UI directly
ghelper

# Run a specific app/game on RTX 2050 while in Standard / AC mode
__NV_PRIME_RENDER_OFFLOAD=1 __GLX_VENDOR_LIBRARY_NAME=nvidia <command>
Verify All Subsystems
# 1. Kernel LSM (must include 'bpf') & eBPF filter status (filter=1; attached=1 on Battery/Eco)
cat /sys/kernel/security/lsm
sudo /usr/local/lib/ghelper/gpu-helper bpf-caps

# 2. RTX 2050 power state (D3cold = 0W)
cat /sys/bus/pci/devices/0000:01:00.0/power/runtime_status /sys/bus/pci/devices/0000:01:00.0/power_state

# 3. CPU Frequency Cap & Turbo state
echo "no_turbo=$(cat /sys/devices/system/cpu/intel_pstate/no_turbo) max=$(cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_max_freq) kHz"

# 4. Live Fan PWM & RPM (fx706_fan)
HW=$(grep -l "^fx706_fan$" /sys/class/hwmon/hwmon*/name | xargs dirname)
echo "PWM: $(cat$HW/pwm1)/$(cat$HW/pwm2) | RPM: $(cat$HW/fan1_input)/$(cat$HW/fan2_input)"
Credits

Personal fork based on g-helper-linux and inspired by seerge/g-helper.
