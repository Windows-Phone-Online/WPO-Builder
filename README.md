# WPO-Builder

Cross-platform .NET 11 CLI (`WPO-Build`) that builds bootloaders, initramfs images, device kernels, [LUMOS](https://github.com/Open-System-Query/lumos) images, and verified flashable `ext2` partitions on Windows, Linux, and macOS.

[![License: GPL-2.0-only](https://img.shields.io/badge/License-GPL--2.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/builder-pipeline.png" alt="WPO-Builder reproducible image build pipeline" width="100%" />
</p>

---

## Contents

1. [Overview](#1-overview)
2. [Subcommands](#2-subcommands)
3. [Common Options](#3-common-options)
4. [Build](#4-build)
5. [Companion Repositories](#5-companion-repositories)
6. [License](#6-license)

---

## 1. Overview

`WPO-Builder` provides a single C# build toolchain with no shell or Python build scripts:

- **Manifest-driven builds:** Reads `device.json` and `Variants/<id>/variant.json`, using local sibling checkouts or cloning pinned git revisions.
- **Firmware extraction:** Downloads verified upstream firmware over HTTPS and extracts device firmware directly from a user-supplied stock `.ffu` file without temporary disk images.
- **Portable guest builds:** Runs ARM cross-compilation inside a self-contained QEMU Linux guest using hardware virtualization when available (`WHPX`, `KVM`, or `HVF`).
- **Automated verification:** Validates bootloader relocations, partition resizing, and readback integrity on every generated image.

---

## 2. Subcommands

| Subcommand | Output | Description |
| --- | --- | --- |
| `extract-firmware` | `artifacts/firmware-*` | Fetches verified upstream firmware and extracts device firmware from a stock `.ffu`. |
| `bootloader` | `WPO-Bootloader.efi` | Compiles `WPO-Bootloader` with the device board header and verifies 0 relocations. |
| `initramfs` | `wpo-initramfs.cpio.gz` | Builds the static ARMv7 initramfs from `WPO-Linux-Core`. |
| `kernel` | `zImage`, `.dtb`, modules | Patches and builds the device Linux kernel, Device Trees, and modules. |
| `sync-apps` | Local MSBuild wiring | Resolves `LUMOS/apps.json` (`LUMOS-App-*` repos) for local builds. |
| `os` | `wpo-os.squashfs` | Cross-compiles `LUMOS` and its external app repositories into a SquashFS image. |
| `wpe` | `wpo-wpe.squashfs` | Builds the WPE WebKit 2.48 web engine SquashFS image. |
| `image` | `*-data.ext2` | Packs and readback-verifies the flashable `ext2` `Data` partition image. |
| `all` | Complete release set | Runs the entire device build pipeline end to end. |

---

## 3. Common Options

| Option | Used By | Purpose |
| --- | --- | --- |
| `--device <dir>` | `extract-firmware`, `bootloader`, `initramfs`, `kernel`, `image`, `all` | Path to a device BSP repository containing `device.json`. |
| `--variant <id>` | `bootloader`, `kernel`, `all` | Device variant directory under `Variants/` (for example `RM-940`). |
| `--ffu <file>` | `extract-firmware`, `all` | Path to a local stock `.ffu` image for firmware extraction. |
| `--os-repo <dir>` | `sync-apps`, `os`, `wpe` | Path to the `LUMOS` repository. |
| `--tag <tag>` | `bootloader`, `initramfs`, `kernel`, `os`, `wpe`, `all` | Release tag applied to output artifact directories and filenames. |
| `--force-remote` | `sync-apps`, `os`, `all` | Clones pinned remote repositories instead of using sibling checkouts. |

---

## 4. Build

**Prerequisites:** .NET 11 SDK and QEMU (`qemu-system-x86_64`) for ARM cross-compilation.

```sh
# Build WPO-Build
dotnet build WPO-Builder.slnx -c Release

# Full device build
dotnet run --project Source/WPO.Builder -c Release -- all \
  --device ../WPO-Device-Nokia-Lumia-1520 \
  --variant RM-940 \
  --ffu /path/to/stock.ffu \
  --tag <tag>

# Rebuild only the LUMOS image
dotnet run --project Source/WPO.Builder -c Release -- os \
  --os-repo ../LUMOS \
  --tag <tag>
```

---

## 5. Companion Repositories

- Operating system: [LUMOS](https://github.com/Open-System-Query/lumos)
- Host servicing and flashing tools: [WPO-Tools](https://github.com/Windows-Phone-Online/wpo-tools)
- Bootloader: [WPO-Bootloader](https://github.com/Windows-Phone-Online/wpo-bootloader)
- Shared Linux early userspace: [WPO-Linux-Core](https://github.com/Windows-Phone-Online/wpo-linux-core)
- Reference device BSP: [WPO-Device-Nokia-Lumia-1520](https://github.com/Windows-Phone-Online/wpo-device-nokia-lumia-1520)

---

## 6. License

GPL-2.0-only. See [LICENSE](LICENSE).
