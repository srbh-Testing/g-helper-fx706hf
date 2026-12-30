# ASUS TUF Gaming F17 (FX706HF) — Complete Linux Setup & Recovery Guide

Step-by-step setup guide for reproducing the quiet raw-PWM fan engine, automatic **0W `D3cold`** RTX 2050 suspend, and **`PC8` (~0.86 W)** CPU idle efficiency on a fresh Ubuntu install or another Linux distribution.

Tested on: **ASUS TUF Gaming F17 `FX706HF`** (`i5-11400H` + `RTX 2050`, BIOS `FX706HF.312`, Ubuntu kernel `7.0.0-30-generic`, GNOME Wayland).

---

## Verified Idle Results (Before vs. After)

| Metric | Before Tuning | After Tuning |
| --- | --- | --- |
| CPU Package Power (idle) | `7.53 W` | `0.86 W` |
| Deepest Package C-State (screen on) | `PC3` (`PC6–C10 = 0`) | `PC8` (`PC6 / PC7 / PC8` active) |
| RTX 2050 Runtime State (idle) | `active` (`~2.11–2.16 W`) | `suspended` (`D3cold`, `0 W`) |
| `nvidia-powerd` (Dynamic Boost) | `active` | `active` (kept intact for gaming) |
| CPU Package Temp & Fans (silent) | `46–47 °C` (`~1767 / 954 RPM`) | `42 °C` (`1322 / 803 RPM`, 5s post-boot) |

---

## What Survives a Distro Reset vs. What Needs Re-Applying

- **Saved permanently in GitHub:** All G-Helper C# fixes (Windows FX706 Safe raw-PWM fan engine, `fx706` probe/watchdog fixes, NVIDIA RTD3 polling pause fix), `fx706_fan` DKMS source, and `fx706hf-linux/power-tuning/` config backups.
- **Must be re-applied on a fresh OS / distro:** Kernel module install (`dkms`), compiled binary (`/usr/local/bin/ghelper` and `/usr/local/lib/ghelper/gpu-helper`), `/etc/*` configs (udev, modprobe, tmpfiles, sysctl, zram), GRUB flags, and `~/.config/autostart/ghelper.desktop`.

---

## Prerequisites

Install the `.NET 10 SDK` first, then install build, DKMS, and eBPF dependencies (`clang` and `libbpf-dev` let `gpu-helper` compile with the embedded eBPF filter, `filter=1`).

- **Ubuntu / Debian:**
```bash
sudo apt-get update
sudo apt-get install -y build-essential dkms linux-headers-$(uname -r) clang libbpf-dev libbpf1 thermald intel-media-va-driver-non-free
```
- **Other distros (equivalent packages):**
  - **Fedora:** `kernel-devel`, `dkms`, `gcc`, `make`, `clang`, `libbpf-devel` (plus `nvidia-powerd` / `akmod-nvidia` from RPM Fusion; `prime-select` is Ubuntu-specific).
  - **Arch:** `base-devel`, `dkms`, `linux-headers`, `clang`, `libbpf` (use `envycontrol` or NVIDIA RTD3 modprobe rules instead of `prime-select`; `update-initramfs -u` becomes `mkinitcpio -P`, and `update-grub` becomes `grub-mkconfig -o /boot/grub/grub.cfg`).

Clone the repository:

```bash
mkdir -p ~/src && cd ~/src
git clone https://github.com/srbh-Testing/g-helper-fx706hf.git
cd g-helper-fx706hf
```

---

## Step 1: Install the `fx706_fan` DKMS Kernel Module (`2.0`)

```bash
sudo cp -r fx706hf-linux/dkms-fx706-fan /usr/src/fx706-fan-2.0
sudo dkms add -m fx706-fan -v 2.0
sudo dkms build -m fx706-fan -v 2.0
sudo dkms install -m fx706-fan -v 2.0
sudo modprobe fx706_fan allow_write=1
```

**What each command does:**
- `cp -r ... /usr/src/fx706-fan-2.0` — Places the EC fan controller source where DKMS expects it so future kernel updates auto-rebuild the module.
- `dkms add / build / install` — Registers, compiles, and installs `fx706_fan.ko` for the running kernel.
- `modprobe fx706_fan allow_write=1` — Loads the module immediately with raw `0–255` PWM write access enabled (guarded by the built-in watchdog that restores BIOS control if userspace stalls).

**Verify:**
```bash
dkms status | grep fx706
grep -l "^fx706_fan$" /sys/class/hwmon/hwmon*/name
```
Expected: `fx706-fan/2.0, <kernel>, x86_64: installed` and a matching `/sys/class/hwmon/hwmon*/name` path.

**Revert:**
```bash
sudo modprobe -r fx706_fan
sudo dkms remove -m fx706-fan -v 2.0 --all
sudo rm -rf /usr/src/fx706-fan-2.0
```

---

## Step 2: Build & Install G-Helper + `gpu-helper`

```bash
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"

dotnet test tests/GHelper.Linux.Tests/
./build.sh
sudo install -m 0755 dist/ghelper /usr/local/bin/ghelper

sudo mkdir -p /usr/local/lib/ghelper
sudo /usr/local/bin/ghelper --install-gpu-helper /usr/local/lib/ghelper

# Stop lingering .NET build server so it doesn't keep burning CPU at idle
dotnet build-server shutdown 2>/dev/null || pkill -f VBCSCompiler 2>/dev/null || true
```

**What each command does:**
- `dotnet test ...` — Runs the unit test suite (including `ManualFanTests.cs` for the FX706 Safe raw-PWM engine, stall guard, and failsafes).
- `./build.sh` — Builds the Native AOT `ghelper` binary plus `gpu-helper` (with `ec-fanctl` and eBPF filter support).
- `install -m 0755 dist/ghelper /usr/local/bin/ghelper` — Installs the system-wide executable. *(If installing directly from a publish output without `dist/ghelper`, use `src/bin/Release/net10.0/linux-x64/publish/ghelper`.)*
- `--install-gpu-helper /usr/local/lib/ghelper` — Extracts the privileged helper binary (`ec-fanctl`, `nvml-temp`, `bpf-caps`).
- `dotnet build-server shutdown` — Shuts down `VBCSCompiler`, which can otherwise linger at ~40% CPU after building and skew idle power/temp readings.

**Verify:**
```bash
ls -l /usr/local/bin/ghelper /usr/local/lib/ghelper/gpu-helper
sudo /usr/local/lib/ghelper/gpu-helper ec-fanctl probe 2>/dev/null || true
```

**Revert:**
```bash
pkill -x ghelper 2>/dev/null || true
sudo rm -f /usr/local/bin/ghelper
sudo rm -rf /usr/local/lib/ghelper
```

---

## Step 3: Apply Power Tuning, NVIDIA RTD3 (`0W`), and `PC8` Runtime PM Rules

```bash
# Copy backed-up system configs
sudo cp fx706hf-linux/power-tuning/fx706hf-power.conf /etc/tmpfiles.d/
sudo cp fx706hf-linux/power-tuning/fx706hf-nvidia-rtd3.conf /etc/modprobe.d/
sudo cp fx706hf-linux/power-tuning/fx706hf-powersave.conf /etc/modprobe.d/
sudo cp fx706hf-linux/power-tuning/99-fx706hf-power.conf /etc/sysctl.d/
sudo cp fx706hf-linux/power-tuning/80-fx706hf-nvidia-pm.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/81-fx706-power.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/82-fx706-epp.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/85-fx706hf-powersave.rules /etc/udev/rules.d/
sudo cp fx706hf-linux/power-tuning/zram-generator.conf /etc/systemd/

# Ubuntu PRIME on-demand, mask nvidia-persistenced, isolate GTK4 renderer from dGPU
sudo prime-select on-demand
sudo systemctl mask nvidia-persistenced
grep -q "^GSK_RENDERER=" /etc/environment || echo "GSK_RENDERER=ngl" | sudo tee -a /etc/environment

# Apply configs & rebuild initramfs (use `mkinitcpio -P` on Arch)
sudo systemd-tmpfiles --create /etc/tmpfiles.d/fx706hf-power.conf
sudo sysctl --system
sudo udevadm control --reload-rules
sudo update-initramfs -u
```

**Why each key file matters:**

| File | Destination | What It Does |
| --- | --- | --- |
| `fx706hf-nvidia-rtd3.conf` | `/etc/modprobe.d/` | Sets `NVreg_DynamicPowerManagement=0x02` and `NVreg_DynamicPowerManagementVideoMemoryThreshold=200` so the RTX 2050 enters `D3cold` (`0 W`) at idle. |
| `80-fx706hf-nvidia-pm.rules` | `/etc/udev/rules.d/` | Sets `power/control=auto` for the RTX 2050 GPU and its HDMI audio function (`0000:01:00.0` / `0000:01:00.1`). |
| `81-fx706-power.rules` | `/etc/udev/rules.d/` | Sets `power/control=auto` on `add|bind` for the 6 devices below so Tiger Lake-H reaches **Package C6/C7/C8 (`~0.86 W`)** instead of staying stuck at `PC3`. |
| `82-fx706-epp.rules` | `/etc/udev/rules.d/` | Auto-switches Intel HWP EPP to `balance_power` on AC and `power` on Battery (prevents micro-spikes without hurting real load). |
| `fx706hf-power.conf` | `/etc/tmpfiles.d/` | Grants non-root write access for Intel RAPL PL1/PL2, burst window `tau` (`constraint_0_time_window_us`), `no_turbo`, `max_perf_pct`, and `scaling_max_freq`. |
| `fx706hf-powersave.conf` | `/etc/modprobe.d/` | Enables `snd_hda_intel` audio power-save (`power_save=1`). |
| `99-fx706hf-power.conf` | `/etc/sysctl.d/` | Applies `nmi_watchdog=0` and `laptop_mode=5`. |
| `85-fx706hf-powersave.rules` | `/etc/udev/rules.d/` | Applies SATA ALPM / power-save rules. |
| `zram-generator.conf` | `/etc/systemd/` | Enables `zstd` compressed `zram` swap. |

**Devices covered by `81-fx706-power.rules` (`ACTION=="add|bind"`):**

Using `add|bind` ensures `power/control=auto` persists even after the kernel binds the device driver during boot.

- `0000:2f:00.0` — Realtek RTL8111/8168/8211/8411 Gigabit Ethernet
- `0000:2e:00.0` — MediaTek MT7921 802.11ax Wi-Fi (`Filogic 330`)
- `0000:02:00.0` — WD SN560/SN740/SN770/SN5000 NVMe SSD
- `0000:00:08.0` — Intel GNA Scoring Accelerator
- `0000:00:0a.0` — Intel Tigerlake Telemetry Aggregator
- `0000:00:14.2` — Intel Tiger Lake-H Shared SRAM

**Notes:**
- **`nvidia-powerd` stays enabled/active:** It preserves NVIDIA Dynamic Boost during gaming and does **not** prevent `D3cold` on this setup.
- **No `pcie_aspm.policy=powersave` or `pcie_aspm=force` needed:** BIOS `FX706HF.312` ignores `pcie_aspm.policy=powersave` (leaving `[default]`), yet `PC8` and `0.86 W` idle are achieved cleanly via `81-fx706-power.rules` and the G-Helper RTD3 polling fix.
- **`nvidia-persistenced` is masked:** It keeps the NVIDIA device open continuously and blocks `D3cold`.
- **`GSK_RENDERER=ngl`:** Prevents GTK4 apps from initializing GPU contexts on the RTX 2050.

**Verify (immediate apply without rebooting):**
```bash
for dev in 0000:2f:00.0 0000:2e:00.0 0000:02:00.0 0000:00:08.0 0000:00:0a.0 0000:00:14.2; do
    f="/sys/bus/pci/devices/$dev/power/control"
    [ -f "$f" ] && echo auto | sudo tee "$f" >/dev/null
    echo "$dev: control=$(cat "$f" 2>/dev/null) status=$(cat "/sys/bus/pci/devices/$dev/power/runtime_status" 2>/dev/null)"
done
```
Expected: All 6 devices show `control=auto` (and `0000:00:08.0` / `0000:00:14.2` typically show `suspended`).

**Revert:**
```bash
sudo rm -f /etc/udev/rules.d/81-fx706-power.rules /etc/udev/rules.d/82-fx706-epp.rules /etc/udev/rules.d/80-fx706hf-nvidia-pm.rules \
           /etc/udev/rules.d/85-fx706hf-powersave.rules /etc/modprobe.d/fx706hf-nvidia-rtd3.conf \
           /etc/modprobe.d/fx706hf-powersave.conf /etc/tmpfiles.d/fx706hf-power.conf \
           /etc/sysctl.d/99-fx706hf-power.conf /etc/systemd/zram-generator.conf
sudo systemctl unmask nvidia-persistenced
sudo udevadm control --reload-rules
sudo update-initramfs -u
```

---

## Step 4: Enable S3 `deep` Sleep & `bpf` LSM in GRUB

Check your current LSM list first so AppArmor/Landlock stay intact:

```bash
cat /sys/kernel/security/lsm
```

Back up `/etc/default/grub`, then append `mem_sleep_default=deep` and `lsm=<existing_list>,bpf` to `GRUB_CMDLINE_LINUX_DEFAULT` (for example: `lsm=lockdown,capability,landlock,yama,apparmor,ima,evm,bpf`):

```bash
sudo cp --update=none /etc/default/grub /etc/default/grub.bak
# Edit /etc/default/grub with your preferred editor (nano/vim), then rebuild GRUB:
sudo update-grub
sudo reboot
```

**What this does:**
- `mem_sleep_default=deep` — Selects true S3 suspend-to-RAM instead of higher-drain `s2idle`.
- `lsm=...,bpf` — Enables the kernel eBPF LSM backend so G-Helper can live-toggle **Eco** / **Optimized** GPU blocking without rebooting or risky PCIe hot-unplugging.

**Revert:**
```bash
sudo cp /etc/default/grub.bak /etc/default/grub && sudo update-grub
```

---

## Step 5: Autostart (`--tray`) & First-Run G-Helper Configuration

Create the GNOME/XDG login autostart entry so G-Helper starts silently in the tray:

```bash
mkdir -p ~/.config/autostart
cat << 'EOF' > ~/.config/autostart/ghelper.desktop
[Desktop Entry]
Type=Application
Name=G-Helper
Comment=ASUS Laptop Control (Linux)
Exec=/usr/local/bin/ghelper --tray
Icon=ghelper
Terminal=false
Categories=System;HardwareSettings;
StartupNotify=false
X-GNOME-Autostart-enabled=true
EOF
```

*(What it does: runs `ghelper --tray` on login without popping up the window; launching G-Helper from your app menu opens the UI normally.)*

Then open G-Helper once and configure:
1. **Updates / Extra -> System:** Click **Install / Repair system files** (installs `gpu-block-helper.sh`, `ghelper-gpu-boot.sh`, `90-ghelper.rules`, and sudoers policy such as `/etc/sudoers.d/zz-ghelper-gpu`).
2. **Extra -> GPU Backend:** Select **eBPF** and enable **Optimized** mode.
3. **Main Window:** Select **GPU Mode -> Optimized** (AC = `Standard`, Battery = `Eco` live without reboot) and keep panel refresh rate at **60 Hz** for quietest idle.
4. **Fans + Power:** Confirm **Fan shift** is **`50%`** (neutral trim) for the Windows `FX706 Safe` piecewise raw-PWM curve (`table 5`, `0–50% -> 20..150`), drag curve points to your preferred quiet RPM, and click **Apply**. Pick your per-mode **CPU Freq Cap** (`Low 2.7` / `Mid 3.4` / `High 4.5`).

---

## Passive EC GPU Sensor (`SEN3`), Low-Wakeup Polling & RAPL `tau`

- **Passive GPU Temp (`SEN3`):** `LinuxAsusWmi.GetGpuTemp()` reads the BIOS/EC `SEN3` thermal zone (`thermal_zone4`) first (~0.05 ms sysfs read, zero NVML spawns, zero dGPU wakeups). It reads `0 °C` in `D3cold` and tracks `nvidia-smi` within 0–1 °C under load.
- **Idle Fan Polling:** `ManualFanService` dynamically scales its timer to `3s` idle / `1s` active with a `6s` keepalive (safely inside `fx706_fan`'s `15s` watchdog).
- **Mode-Aware RAPL `tau`:** `IntelRapl.cs` tightens `constraint_0_time_window_us` to **`8s`** (Silent), **`10s`** (Balanced), and **`28s`** (Turbo) instead of the 32s default, preventing micro-bursts from heat-soaking the cooler. *(Note: `tcc_offset_degree_celsius` is BIOS-locked at `5` / `95 °C` on BIOS 312.)*

---

## How Automatic dGPU Sleep Works (After Gaming or CUDA)

1. When a game, CUDA job, or `__NV_PRIME_RENDER_OFFLOAD=1 __GLX_VENDOR_LIBRARY_NAME=nvidia <cmd>` starts, the RTX 2050 wakes to `active` (`D0`).
2. Once the app exits (`util=0`), the patched `ShouldSkipDgpuPoll()` in `src/Gpu/NVidia/LinuxNvidiaGpuControl.cs` polls for `15s` (`MinPollMs`) and then pauses `nvml-temp` polling for `25s` (`PollPauseMs`).
3. Unlike upstream G-Helper (which skipped the pause whenever `runtime_usage` existed — resetting NVIDIA's RTD3 cooldown every 3 seconds on Ubuntu), the pause gives the NVIDIA driver enough quiet time to drop the card back into **`suspended` (`D3cold`, `0 W`)**.
4. Once suspended, G-Helper checks only passive sysfs `power/runtime_status` and does **not** wake the card again until real GPU workload runs.

> **Important:** If an app or browser tab explicitly stays attached to `/dev/nvidia0` / PRIME offload, the dGPU stays `active` until that process exits; it then suspends automatically within roughly 30–40 seconds.

---

## Post-Reboot Verification Script (Non-Waking)

Wait 30–40 seconds after login with heavy browser tabs closed, then run this script. **Do not run `nvidia-smi` or `lspci -vv -s 01:00.0` beforehand**, because those commands wake the RTX 2050.

```bash
echo "=== 1. dGPU, LSM, ASPM & nvidia-powerd ==="
echo "dGPU: $(cat /sys/bus/pci/devices/0000:01:00.0/power/runtime_status) ($(cat /sys/bus/pci/devices/0000:01:00.0/power_state))"
echo "ASPM: $(cat /sys/module/pcie_aspm/parameters/policy)"
echo "LSM:  $(cat /sys/kernel/security/lsm)"
echo "nvidia-powerd: $(systemctl is-active nvidia-powerd 2>/dev/null)"
sudo /usr/local/lib/ghelper/gpu-helper bpf-caps 2>/dev/null || true

echo -e "\n=== 2. Package C-States & i915 DC States ==="
sudo cat /sys/kernel/debug/pmc_core/package_cstate_show
sudo grep -E "DC3|DC5|DC6" /sys/kernel/debug/dri/0000:00:02.0/i915_dmc_info 2>/dev/null || true

echo -e "\n=== 3. 5s Idle CPU Power, Temp & Fan PWM/RPM ==="
e1=$(sudo cat /sys/class/powercap/intel-rapl:0/energy_uj)
sleep 5
e2=$(sudo cat /sys/class/powercap/intel-rapl:0/energy_uj)
awk -v a="$e1" -v b="$e2" 'BEGIN { printf "CPU Pkg Power: %.2f W\n", (b - a) / 5000000.0 }'
for h in /sys/class/hwmon/hwmon*; do
    n=$(cat "$h/name" 2>/dev/null)
    [ "$n" = "coretemp" ] && echo "CPU Pkg Temp: $(( $(cat "$h/temp1_input") / 1000 )) C"
    [ "$n" = "fx706_fan" ] && grep -H . "$h"/pwm1 "$h"/pwm2 "$h"/pwm1_enable "$h"/pwm2_enable "$h"/fan1_input "$h"/fan2_input
done

echo -e "\n=== 4. CPU Freq Cap ==="
echo "no_turbo=$(cat /sys/devices/system/cpu/intel_pstate/no_turbo) max=$(cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_max_freq) kHz epp=$(cat /sys/devices/system/cpu/cpu0/cpufreq/energy_performance_preference) tau=$(awk -v u="$(cat /sys/class/powercap/intel-rapl:0/constraint_0_time_window_us)" 'BEGIN{printf "%.1fs", u/1000000}')"
```

**Expected healthy idle output:**
- `dGPU: suspended (D3cold)`
- `LSM` includes `bpf`, and `bpf-caps` reports `filter=1`
- `Package C6`, `C7`, and `C8` are non-zero (with `PC8` accumulating most of the idle time)
- `CPU Pkg Power: ~0.8–2.0 W` (measured `0.86 W` at clean idle)
- `pwm1_enable:1` and `pwm2_enable:1` with `fx706_fan` active
- `CPU Pkg Temp: ~40–42 °C` once the heatpipe settles

---

## Troubleshooting

- **Idle temp stuck at `46–48 °C` right after building G-Helper:** Check `pgrep -af VBCSCompiler` and run `dotnet build-server shutdown`; the leftover .NET compiler server often burns ~40% CPU.
- **Check real-time CPU usage (not lifetime average):** `ps` shows cumulative average; use `top -b -n 2 -d 2 -o %CPU | awk '/^top -/{c++} c==2' | head -n 16`.
- **dGPU stays `active`:** Run `sudo fuser -v /dev/nvidia*` to see which process holds a handle. Avoid polling `nvidia-smi` during idle tests. If `ghelper` itself wakes it, verify the `ShouldSkipDgpuPoll()` patch in `src/Gpu/NVidia/LinuxNvidiaGpuControl.cs` is compiled into `/usr/local/bin/ghelper`.
- **`Package C6–C10` stay `0` on another kernel or FX706 variant:** Run `lspci` and confirm the BDF addresses in `/etc/udev/rules.d/81-fx706-power.rules` match your machine's Ethernet, Wi-Fi, NVMe, GNA, Telemetry, and Shared SRAM devices.
- **`PC9 / PC10` and `DC5 -> DC6` stay `0`:** Expected on Tiger Lake-H when the eDP laptop screen is powered on; `PC8` is the normal screen-on floor.
- **`ASPM` still shows `[default]`:** Expected on BIOS `FX706HF.312` — do not force `pcie_aspm=force`, as `PC8` and `0.86 W` already work without it.
- **Read-only permission warning when testing `power/control`:** `[ -w /sys/bus/pci/.../power/control ]` fails as a non-root user; test with `[ -f "$f" ] && echo auto | sudo tee "$f"`.
