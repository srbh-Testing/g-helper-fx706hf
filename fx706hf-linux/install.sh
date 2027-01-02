#!/usr/bin/env bash
set -euo pipefail

if [[ $EUID -eq 0 ]]; then
    echo "Run as your normal user (not root); sudo will be prompted when needed." >&2
    exit 1
fi

TUNING_ONLY=0
NO_BUILD=0
for arg in "$@"; do
    case "$arg" in
        --tuning-only) TUNING_ONLY=1 ;;
        --no-build)    NO_BUILD=1 ;;
        -h|--help)
            echo "Usage: $0 [--tuning-only] [--no-build]"
            echo "  --tuning-only  Install DKMS + /etc power tuning only (skip G-Helper build/install)"
            echo "  --no-build     Install existing dist/ghelper without rebuilding"
            exit 0 ;;
        *) echo "Unknown option: $arg" >&2; exit 1 ;;
    esac
done

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
FX_DIR="$REPO_DIR/fx706hf-linux"
TUNING_DIR="$FX_DIR/power-tuning"
DKMS_SRC="$FX_DIR/dkms-fx706-fan"
DKMS_VER="$(grep -m1 '^PACKAGE_VERSION=' "$DKMS_SRC/dkms.conf" | cut -d= -f2 | tr -d '"')"

echo "=== [1/4] Dependencies ==="
if [[ $TUNING_ONLY -eq 0 ]] && command -v apt-get >/dev/null 2>&1; then
    sudo apt-get update -qq
    sudo apt-get install -y build-essential dkms "linux-headers-$(uname -r)" \
        clang libbpf-dev libbpf1 thermald intel-media-va-driver-non-free \
        systemd-zram-generator
else
    echo "Skipping apt install (--tuning-only or non-Debian distro)."
fi

echo "=== [2/4] fx706_fan DKMS v${DKMS_VER} ==="
sudo mkdir -p "/usr/src/fx706-fan-${DKMS_VER}"
sudo cp "$DKMS_SRC/fx706_fan.c" "$DKMS_SRC/Makefile" "$DKMS_SRC/dkms.conf" "/usr/src/fx706-fan-${DKMS_VER}/"
if ! dkms status "fx706-fan/${DKMS_VER}" 2>/dev/null | grep -q "fx706-fan"; then
    sudo dkms add -m fx706-fan -v "${DKMS_VER}"
fi
sudo dkms build -m fx706-fan -v "${DKMS_VER}"
sudo dkms install -m fx706-fan -v "${DKMS_VER}" --force
echo "fx706_fan" | sudo tee /etc/modules-load.d/fx706_fan.conf >/dev/null
echo "options fx706_fan allow_write=1" | sudo tee /etc/modprobe.d/fx706_fan.conf >/dev/null
sudo modprobe fx706_fan allow_write=1 || true

echo "=== [3/4] Power, EPP, RTD3, RAPL & zram Configs ==="
for f in 80-fx706hf-nvidia-pm.rules 81-fx706-power.rules 82-fx706-epp.rules 85-fx706hf-powersave.rules; do
    [[ -f "$TUNING_DIR/$f" ]] && sudo install -m 0644 "$TUNING_DIR/$f" "/etc/udev/rules.d/$f"
done
for f in fx706hf-nvidia-rtd3.conf fx706hf-powersave.conf; do
    [[ -f "$TUNING_DIR/$f" ]] && sudo install -m 0644 "$TUNING_DIR/$f" "/etc/modprobe.d/$f"
done
[[ -f "$TUNING_DIR/fx706hf-power.conf" ]] && sudo install -m 0644 "$TUNING_DIR/fx706hf-power.conf" /etc/tmpfiles.d/fx706hf-power.conf
[[ -f "$FX_DIR/tmpfiles/99-fx706-power.conf" ]] && sudo install -m 0644 "$FX_DIR/tmpfiles/99-fx706-power.conf" /etc/tmpfiles.d/99-fx706-power.conf
[[ -f "$TUNING_DIR/99-fx706hf-power.conf" ]] && sudo install -m 0644 "$TUNING_DIR/99-fx706hf-power.conf" /etc/sysctl.d/99-fx706hf-power.conf
[[ -f "$TUNING_DIR/zram-generator.conf" ]] && sudo install -m 0644 "$TUNING_DIR/zram-generator.conf" /etc/systemd/zram-generator.conf

sudo udevadm control --reload-rules
sudo udevadm trigger --subsystem-match=pci --subsystem-match=power_supply || true
sudo systemd-tmpfiles --create /etc/tmpfiles.d/fx706hf-power.conf /etc/tmpfiles.d/99-fx706-power.conf || true
sudo sysctl --system >/dev/null 2>&1 || true

sudo systemctl enable --now thermald 2>/dev/null || true
if systemctl list-unit-files nvidia-powerd.service >/dev/null 2>&1; then
    sudo systemctl enable --now nvidia-powerd 2>/dev/null || true
fi
for svc in nvidia-suspend.service nvidia-resume.service nvidia-hibernate.service; do
    if systemctl list-unit-files "$svc" >/dev/null 2>&1; then
        sudo systemctl enable "$svc" 2>/dev/null || true
    fi
done
if systemctl list-unit-files nvidia-persistenced.service >/dev/null 2>&1; then
    sudo systemctl disable --now nvidia-persistenced 2>/dev/null || true
    sudo systemctl mask nvidia-persistenced 2>/dev/null || true
fi

echo "=== [4/4] G-Helper Build & Autostart ==="
if [[ $TUNING_ONLY -eq 0 ]]; then
    export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
    export PATH="$DOTNET_ROOT:$PATH"
    if [[ $NO_BUILD -eq 0 ]]; then
        (cd "$REPO_DIR" && ./build.sh)
        dotnet build-server shutdown 2>/dev/null || true
    fi
    pkill -x ghelper 2>/dev/null || true
    sleep 1
    sudo install -m 0755 "$REPO_DIR/dist/ghelper" /usr/local/bin/ghelper

    mkdir -p "$HOME/.config/autostart"
    if [[ ! -f "$HOME/.config/autostart/ghelper.desktop" ]]; then
        cat > "$HOME/.config/autostart/ghelper.desktop" << 'DESK'
[Desktop Entry]
Type=Application
Name=G-Helper
Exec=/usr/local/bin/ghelper --tray
X-GNOME-Autostart-enabled=true
DESK
    fi
    nohup /usr/local/bin/ghelper --tray >/dev/null 2>&1 &
fi

echo ""
echo "=== Done! Optional Fresh-Install Checks ==="
echo "1. On a fresh install, rebuild initramfs once so NVIDIA RTD3 + S0ix load early:"
echo "   sudo update-initramfs -u && sudo reboot"
if ! grep -Eq "^GSK_RENDERER=(gl|ngl)$" /etc/environment 2>/dev/null; then
    echo "2. Recommended on GNOME Wayland (prevents GTK4 apps waking dGPU):"
    echo "   echo 'GSK_RENDERER=gl' | sudo tee -a /etc/environment"
fi
echo "3. Optional SSD write-reduction (/etc/fstab): add noatime,commit=15 on ext4 mounts"
echo "   and noatime on ntfs3 mounts (syncs with vm.dirty_writeback_centisecs=1500)."
