# G-Helper Linux — Personal Build for ASUS TUF Gaming F17 (FX706HF)

Personal, debloated Linux fork of G-Helper tailored specifically for **ASUS TUF Gaming F17 (`FX706HF` — Intel + RTX 2050)** on Ubuntu (GNOME Wayland). Built for Windows G-Helper feature parity, quiet cooling, low-drain S3 sleep, and long battery life.

---

## Key Customizations

### 1. Stabilized 10-Point Fan Controller & RPM UI
- **10-point custom curves** with Windows-style **RPM** Y-axis, drag tooltips (`°C, RPM (%)`), and live RPM status readouts.
- **4-stage mathematical stabilization** (`src/Fan/ManualFanPolicy.cs`):
  - 3-sample median filter (rejects 1-second Intel turbo spikes with zero steady-state lag)
  - Asymmetric EMA smoothing + `+0.8°C / -1.5°C` temperature deadband + `3.75s` cooldown hold timer
  - `4°C` zero-RPM Schmitt trigger + smooth slew-rate limiter (`+6%/tick` up, `-2%/tick` down)
  - Hard thermal safety override: instant **100%** fan speed at `92°C` (clears below `85°C`)
- Patched bundled `gpu-helper` (`vendor/gpu-helper/ec_ops.c`) to work with the custom `fx706_fan` DKMS kernel driver.

### 2. Intel RAPL Power Limits (PL1 / PL2)
- Direct `powercap` (`intel-rapl:0`) fallback in `src/Platform/Linux/IntelRapl.cs` with a `1.5s` firmware-override guard.
- Configured 3-mode profiles:
  - **Silent (Battery / Cool):** `15W` PL1 / `25W` PL2, CPU Boost OFF
  - **Balanced (Daily AC):** `20W` PL1 / `35W` PL2, CPU Boost OFF
  - **Turbo (Gaming / Heavy Load):** `45W` PL1 / `65W` PL2, CPU Boost ON

### 3. Battery Charge Limit Unlocked
- Excluded `FX706` from the TUF 60%/80% clamp in `src/Helpers/AppConfig.cs`.
- Exact **`60% / 65% / 75% / 80% / 100%`** thresholds with 5% slider steps.

### 4. Keyboard Backlight Auto-Off (GNOME Wayland)
- Windows-style inactivity timeout (`src/USB/KeyboardIdleService.cs`) using `org.gnome.Mutter.IdleMonitor`.
- Separate **Auto-off (Battery)** (`30 sec` default) and **Auto-off (Plugged in)** (`1 min` default) dropdowns under **Extra → Lighting**.
- Instant wake on keyboard/touchpad/mouse input; respects manual `0` (off) and **Keep backlight on**.

### 5. S3 `deep` Sleep & Resume Auto-Restore
- `OnSystemResumed()` automatically re-applies **Intel RAPL PL1/PL2**, **`no_turbo`**, **manual fan service (`ec-fanctl`)**, **battery limit**, and **keyboard backlight** after waking from S3 sleep.

### 6. Clean & Debloated Build (~53 MB Native AOT)
- **English-only I18n:** Removed 37 unused language and hover-help files.
- **Background Autostart:** Login autostart runs silently with `--tray`; opening from App Manager launches the GUI normally.
- **Minimal UI:** Donate, Audio panel, and G-Helper self-update hidden (ASUS BIOS/Driver update checks kept active); manual display refresh rate (`screen_auto=0`).

---

## Repository Extras (`fx706hf-linux/`)

System-level configs backed up in this repo for quick recovery after a fresh Ubuntu install:

- `fx706hf-linux/dkms-fx706-fan/` — Custom `fx706_fan` DKMS kernel module source for EC fan control.
- `fx706hf-linux/power-tuning/` — `tmpfiles` rules (non-root RAPL & `no_turbo` write access), `snd_hda_intel` audio power-save, `sysctl` (`nmi_watchdog=0`, `laptop_mode=5`), `udev` rules (RTX 2050 RTD3 runtime PM + SATA ALPM), and `zram` (`zstd`) config.

---

## Build & Install (Fresh Ubuntu Setup)

### 1. Build Native AOT Binary
Requires `.NET 10 SDK` and standard C build tools (`gcc`, `make`, `dkms`):

```bash
git clone [https://github.com/srbh-Testing/g-helper-fx706hf.git](https://github.com/srbh-Testing/g-helper-fx706hf.git)
cd g-helper-fx706hf
./build.sh
sudo install -m 0755 dist/ghelper /usr/local/bin/ghelper
2. Restore FX706HF System Tuning & S3 Deep Sleep
# Power, RAPL permissions, NVIDIA RTD3 & Zram configs
sudo cp fx706hf-linux/power-tuning/fx706hf-power.conf /etc/tmpfiles.d/
sudo cp fx706hf-linux/power-tuning/fx706hf-powersave.conf /etc/modprobe.d/
sudo cp fx706hf-linux/power-tuning/99-fx706hf-power.conf /etc/sysctl.d/
sudo cp fx706hf-linux/power-tuning/85-fx706hf-powersave.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/zram-generator.conf /etc/systemd/

sudo systemd-tmpfiles --create /etc/tmpfiles.d/fx706hf-power.conf
sudo sysctl --system
sudo udevadm control --reload-rules
Add mem_sleep_default=deep to GRUB_CMDLINE_LINUX_DEFAULT in /etc/default/grub, then run:
sudo update-grub
3. Launch
# Background tray mode (used by autostart)
ghelper --tray

# Open UI directly
ghelper
Credits

Personal fork based on g-helper-linux and inspired by seerge/g-helper.
