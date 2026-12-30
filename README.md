# G-Helper Linux — Personal Build for ASUS TUF Gaming F17 (FX706HF)

Personal, debloated Linux fork of G-Helper tailored specifically for **ASUS TUF Gaming F17 (`FX706HF` — Intel i5-11400H + NVIDIA RTX 2050)** on Ubuntu (GNOME Wayland). Built for Windows G-Helper feature parity, quiet raw-PWM cooling, automatic **0W `D3cold`** dGPU idle/eco switching, **`PC8` (`~0.86 W`)** CPU idle efficiency, low-drain S3 sleep, and long battery life.

> **Full Step-by-Step Guide (Fresh Ubuntu / Distro Switch / Recovery):** See [`docs/FX706HF_LINUX_SETUP.md`](docs/FX706HF_LINUX_SETUP.md) for every command, what it does, how to verify it, how to revert it, and troubleshooting.

---

## Key Customizations

### 1. Windows `FX706 Safe Edition` Raw-PWM Fan Engine & `fx706_fan` 2.0
- **Ported raw-PWM fan controller** (`src/Fan/ManualFanPolicy.cs`, `src/Fan/ManualFanService.cs`, `src/Fan/FanSensorControl.cs`, `src/Fan/EcFanChannel.cs`):
  - **Table 5 (`FX706 Safe raw-PWM`):** Piecewise `0–50% -> 20..150` mapping with the hardware-matched `0x14` floor, continuous fractional EMA, and 1-step hex micro-stepping (`0x36 -> 0x38 -> ...`) with independent CPU/GPU fan control.
  - **Bearing Stall Guard:** Triggers BIOS Auto failsafe if `PWM >= 80` reads `0 RPM` for 20 seconds.
  - **Thermal Failsafes:** Instant handoff to BIOS Auto at `88°C` CPU / `83°C` GPU limits.
  - **Aligned RPM Graph & Sliders:** Real-RPM Y-axis sync with `Ramp up`, `Ramp down`, and `Fan shift` (`50%` neutral trim).
  - **Low-Wakeup Idle Polling** (`src/Fan/ManualFanService.cs`): Dynamic `3s` idle poll (`1s` active) with `6s` keepalive (2.5x margin inside the `15s` watchdog).
- **Test coverage:** Unit tests in `tests/GHelper.Linux.Tests/ManualFanTests.cs`.
- **Custom `fx706_fan` DKMS kernel module v2.0** (`fx706hf-linux/dkms-fx706-fan/fx706_fan.c`):
  - Hardened EC fan controller (`0x25C/0x25D`) with raw `0–255` PWM pass-through via hwmon, watchdog auto-restore to BIOS control on hang/crash, and clean BIOS handoff on suspend, reboot, or exit.

### 2. Intel RAPL Power Limits & Per-Mode CPU Frequency Cap (i5-11400H)
- Direct `powercap` (`intel-rapl:0`) fallback in `src/Platform/Linux/IntelRapl.cs` with a `1.5s` firmware-override guard and mode-aware burst window (`tau`: Silent `8s`, Balanced `10s`, Turbo `28s`).
- **CPU Freq Cap** (`src/Platform/Linux/CpuFreqCap.cs`) in **Fans + Power -> CPU** (saved per mode & auto-restored on boot/resume):
  - **Low (`2.7 GHz`):** Base clock (`no_turbo=1`), silent & cool
  - **Mid (`3.4 GHz`):** Controlled turbo (`no_turbo=0`, `scaling_max_freq=3400000`)
  - **High (`4.5 GHz`):** Full boost (`no_turbo=0`, `scaling_max_freq=4500000`)
- Configured 3-mode profiles:
  - **Silent (Battery / Cool):** `15W` PL1 / `25W` PL2, Low (`2.7 GHz`)
  - **Balanced (Daily AC):** `20W` PL1 / `35W` PL2, Low (`2.7 GHz`)
  - **Turbo (Gaming / Heavy Load):** `45W` PL1 / `65W` PL2, Mid/High (`3.4–4.5 GHz`)

### 3. Automatic 0W `D3cold` dGPU Suspend & eBPF Switching (NVIDIA RTD3 Fix)
- **Software-only live switching (no risky live PCIe hot-unplug):** Uses G-Helper's **eBPF LSM** backend (`gpu_backend=ebpf`) + **Optimized** mode (`gpu_bpf_optimized=1`).
- **Passive EC `SEN3` GPU Sensor** (`src/Platform/Linux/Asus/LinuxAsusWmi.cs`): Reads `/sys/class/thermal/thermal_zone*` (`SEN3`) in ~0.05 ms with zero NVML subprocess spawns and zero RTD3 interference (reports `0°C` in `D3cold`, tracks `nvidia-smi` within 0–1°C under load).
- **NVML RTD3 Polling Fix** (`src/Gpu/NVidia/LinuxNvidiaGpuControl.cs`): Fixed `ShouldSkipDgpuPoll()` to stop bypassing the idle pause when `runtime_usage` exists on Ubuntu (`MinPollMs = 15s`, `PollPauseMs = 25s`), so the RTX 2050 drops back to **`suspended` (`D3cold`, `0 W`)** automatically after gaming/CUDA — even with `ghelper` and `nvidia-powerd` running.
- **Battery (Eco):** Attaches the eBPF filter live (`attached=1`) without rebooting to block background `/dev/nvidia*` wakes.
- **AC (Standard):** Enables on-demand PRIME render offload while keeping fine-grained RTD3 (`NVreg_DynamicPowerManagement=0x02`) and GTK4 `GSK_RENDERER=ngl` isolation active.

### 4. `PC8` (`~0.86 W`) Idle Power & Spike Tuning (`81-fx706-power.rules` + `82-fx706-epp.rules`)
- Enabling PCI Runtime PM (`power/control=auto` on `ACTION=="add|bind"`) across Ethernet (`2f:00.0`), Wi-Fi (`2e:00.0`), NVMe (`02:00.0`), GNA (`00:08.0`), Telemetry (`00:0a.0`), and Shared SRAM (`00:14.2`) unlocks **Package C6 / C7 / C8** on Tiger Lake-H, dropping clean idle CPU package power from **`7.53 W` (`PC3`) to `0.86 W` (`PC8`)** and cooling idle temps to **`~40–42°C`** at silent fan speeds (`~1322 / 803 RPM`).

### 5. Battery Charge Limit Unlocked
- Excluded `FX706` from the TUF 60%/80% clamp in `src/Helpers/AppConfig.cs`.
- Exact **`60% / 65% / 75% / 80% / 100%`** thresholds with 5% slider steps.

### 6. Keyboard Backlight Auto-Off (GNOME Wayland)
- Windows-style inactivity timeout (`src/USB/KeyboardIdleService.cs`) using `org.gnome.Mutter.IdleMonitor`.
- Separate **Auto-off (Battery)** (`30 sec` default) and **Auto-off (Plugged in)** (`1 min` default) dropdowns under **Extra -> Lighting**.
- Instant wake on keyboard/touchpad/mouse input; respects manual `0` (off) and **Keep backlight on**.

### 7. S3 `deep` Sleep & Resume Auto-Restore
- `OnSystemResumed()` automatically re-applies **Intel RAPL PL1/PL2**, **CPU Frequency Cap / `no_turbo`**, **manual fan service (`ec-fanctl`)**, **battery limit**, and **keyboard backlight** after waking from S3 sleep.

### 8. Clean & Debloated Build (~53 MB Native AOT)
- **English-only I18n:** Removed 37 unused language and hover-help files.
- **Background Autostart:** Login autostart runs silently with `--tray`; opening from App Manager launches the GUI normally.
- **Minimal UI:** Donate, Audio panel, and G-Helper self-update hidden (ASUS BIOS/Driver update checks kept active); manual display refresh rate (`screen_auto=0`).

---

## Repository Extras (`fx706hf-linux/`)

System-level configs backed up in this repo for quick recovery after a fresh install or distro switch:

- `fx706hf-linux/dkms-fx706-fan/` — Custom `fx706_fan` **v2.0** DKMS kernel module source for EC fan control.
- `fx706hf-linux/power-tuning/81-fx706-power.rules` — `udev` `add|bind` PCI Runtime PM (`auto`) rules unlocking **Package C6/C7/C8 (`~0.86 W`)**.
- `fx706hf-linux/power-tuning/82-fx706-epp.rules` — `udev` AC/Battery CPU EPP switcher (`balance_power` on AC, `power` on Battery) to eliminate micro-spikes.
- `fx706hf-linux/power-tuning/80-fx706hf-nvidia-pm.rules` — `udev` runtime PM (`power/control=auto`) rules for RTX 2050 GPU + HDMI audio.
- `fx706hf-linux/power-tuning/fx706hf-nvidia-rtd3.conf` — NVIDIA RTX 2050 fine-grained RTD3 (`NVreg_DynamicPowerManagement=0x02`) modprobe config.
- `fx706hf-linux/power-tuning/fx706hf-power.conf` — `tmpfiles.d` rules (non-root RAPL, `no_turbo`, `max_perf_pct`, and `scaling_max_freq` write access).
- `fx706hf-linux/power-tuning/fx706hf-powersave.conf` — `snd_hda_intel` audio power-save modprobe config.
- `fx706hf-linux/power-tuning/99-fx706hf-power.conf` — `sysctl` power tuning (`nmi_watchdog=0`, `laptop_mode=5`).
- `fx706hf-linux/power-tuning/85-fx706hf-powersave.rules` — `udev` SATA ALPM / power-save rules.
- `fx706hf-linux/power-tuning/zram-generator.conf` — `zram` (`zstd`) swap config.

---

## Quick Linux Setup

For full explanations of every command, verification checks, rollback commands, and distro-portability notes, follow **[`docs/FX706HF_LINUX_SETUP.md`](docs/FX706HF_LINUX_SETUP.md)**.

```bash
# 1. Build dependencies (Ubuntu/Debian)
sudo apt-get update
sudo apt-get install -y build-essential dkms linux-headers-$(uname -r) clang libbpf-dev libbpf1

# 2. Clone & install fx706_fan DKMS v2.0
git clone https://github.com/srbh-Testing/g-helper-fx706hf.git
cd g-helper-fx706hf
sudo cp -r fx706hf-linux/dkms-fx706-fan /usr/src/fx706-fan-2.0
sudo dkms add -m fx706-fan -v 2.0 && sudo dkms build -m fx706-fan -v 2.0 && sudo dkms install -m fx706-fan -v 2.0
sudo modprobe fx706_fan allow_write=1

# 3. Build, test & install G-Helper + gpu-helper
export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
dotnet test tests/GHelper.Linux.Tests/ && ./build.sh
sudo install -m 0755 dist/ghelper /usr/local/bin/ghelper
sudo mkdir -p /usr/local/lib/ghelper
sudo /usr/local/bin/ghelper --install-gpu-helper /usr/local/lib/ghelper
dotnet build-server shutdown 2>/dev/null || true

# 4. Copy power tuning, RTD3 & PC8 udev rules
sudo cp fx706hf-linux/power-tuning/fx706hf-power.conf /etc/tmpfiles.d/
sudo cp fx706hf-linux/power-tuning/fx706hf-nvidia-rtd3.conf /etc/modprobe.d/
sudo cp fx706hf-linux/power-tuning/fx706hf-powersave.conf /etc/modprobe.d/
sudo cp fx706hf-linux/power-tuning/99-fx706hf-power.conf /etc/sysctl.d/
sudo cp fx706hf-linux/power-tuning/80-fx706hf-nvidia-pm.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/81-fx706-power.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/82-fx706-epp.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/85-fx706hf-powersave.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/zram-generator.conf /etc/systemd/

sudo prime-select on-demand
sudo systemctl mask nvidia-persistenced
grep -q "^GSK_RENDERER=" /etc/environment || echo "GSK_RENDERER=ngl" | sudo tee -a /etc/environment
sudo systemd-tmpfiles --create /etc/tmpfiles.d/fx706hf-power.conf
sudo sysctl --system && sudo udevadm control --reload-rules && sudo update-initramfs -u
```

Then add `mem_sleep_default=deep` and `lsm=<existing>,bpf` to `/etc/default/grub`, run `sudo update-grub`, reboot, and configure autostart + first-run options per [`docs/FX706HF_LINUX_SETUP.md`](docs/FX706HF_LINUX_SETUP.md).

---

## Usage & Quick Check

```bash
# Background tray mode / GUI mode
ghelper --tray
ghelper

# Offload an app or game to the RTX 2050 in AC / Standard mode
__NV_PRIME_RENDER_OFFLOAD=1 __GLX_VENDOR_LIBRARY_NAME=nvidia <command>

# Passive idle verification (does NOT wake the dGPU)
cat /sys/bus/pci/devices/0000:01:00.0/power/runtime_status /sys/bus/pci/devices/0000:01:00.0/power_state
sudo cat /sys/kernel/debug/pmc_core/package_cstate_show
HW=$(grep -l "^fx706_fan$" /sys/class/hwmon/hwmon*/name | xargs dirname)
echo "PWM: $(cat "$HW/pwm1")/$(cat "$HW/pwm2") | RPM: $(cat "$HW/fan1_input")/$(cat "$HW/fan2_input")"
```

---

## Credits

Personal fork based on `g-helper-linux` and inspired by `seerge/g-helper`.
