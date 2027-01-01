<div align="center">

<img src="docs/banner-en.svg" width="100%" alt="Nakat">

### Installs and reinstalls Windows and writes bootable USB drives

<a href="../../releases"><img src="docs/download-en.svg" height="48" alt="Download for Windows"></a>

[Русский](README.md) · [Changelog](CHANGELOG.md) · [Playbooks](docs/playbooks.md)

<img src="docs/flash-en.png" width="820" alt="Program window: writing a bootable USB drive">

</div>

## Three modes

| | What it does |
| --- | --- |
| **Bootable USB drive** | Writes a Windows or Linux ISO or an `.img` and compares every block. An `install.wim` over 4 GB is split while writing, without temporary files. |
| **Another disk** | Unpacks Windows to the selected disk from your running system. No USB drive, no restart. |
| **This computer** | Reinstalls Windows over the current one. Old files stay in `Windows.old`, and if something fails the previous system comes back by itself. |

## Straight to the desktop

Enter the user name, password, keyboard layouts, time zone and computer name in advance. Windows skips its first-start questions and signs in by itself once.

Optional extras:

- **Windows 11 requirement bypass** for USB drives: TPM, Secure Boot, memory, processor, storage. The program checks this computer and tells you what is missing. Nothing helps a processor without SSE4.2 and POPCNT.
- **Light Windows**: no news, Clipchamp, Teams, Copilot, widgets or ads, and minimal telemetry. Defender, updates and the Microsoft Store stay. [Exactly what changes](docs/light-windows.md).
- **AME playbook** after the first sign-in: [FSOS-X](https://fsosx.com) with one click, ReviOS or any other `.apbx` file. You see every playbook option in advance. [How it works](docs/playbooks.md).
- **GDID removal** with [deGDID](https://github.com/yegors/deGDID). It breaks Microsoft account sign-in, the Store, Xbox and OneDrive, so it is off by default.

<div align="center">
<img src="docs/playbook-en.png" width="820" alt="FSOS-X playbook options in the program window">

You see the FSOS-X options before Windows is installed.
</div>

## How fast

<img src="docs/speed-en.svg" width="100%" alt="Unpacking Windows 11 Home to the same disk: Nakat 2 min 10 s, DISM 6 min 26 s">

A 9 GB Windows 11 image is written in 37 seconds, and checking it takes another 16. Measured on virtual disks, 4 cores, Windows 11 26H2. A real USB drive is limited by its own speed.

One thread reads the image strictly in order while every core decompresses, verifies and creates files. The ISO is neither mounted nor copied.

## Running it

Download `Nakat.exe` and open it. You need 64-bit Windows 10 or 11 and administrator rights, because Windows does not allow disk access without them. The first start takes up to 20 seconds, later ones 2–3.

The file is not signed yet, so SmartScreen may warn you. The SHA-256 checksum is on the release page.

> [!WARNING]
> This program erases disks. Before reinstalling, copy important files to another device and make a bootable USB drive.

## What is tested and what is not

<!-- CHECKS -->
Tested on virtual disks with Windows 11 26H2 (build 26300.9457):

- The unpacked Windows matched DISM's result: 185,544 objects, comparing contents, dates, attributes, permissions and hard links.
- The USB drive boots in UEFI and in older BIOS, and Microsoft's installer sees every edition on it. A real Linux image was written byte for byte.
- Reinstalling in place keeps the old Windows. With a damaged ISO, and with a power loss in the middle of a rollback, the previous system came back without losses. The full path inside WinPE was run with a reduced image.
- If the disk disconnects while being written, the program stops and explains what to do.
- First start in VirtualBox: Windows asked nothing and signed in to the desktop by itself, and the light setup removed its list of apps. With internet connected, Windows downloads updates first and may bring Copilot back.
- FSOS-X 13.0 was applied completely and without errors, and deGDID ran after it. The saved password is gone from the setup files.
- The USB drive and the in-place reinstall pass the playbook to the new Windows unchanged.

Not tested yet:

- writing to a real USB drive and installing to a real disk;
- playbooks other than FSOS-X: only reading them was checked;
- the upgrade that keeps programs, beyond opening Microsoft's installer;
- the refusal to reinstall on a BitLocker-encrypted disk.
<!-- /CHECKS -->

## What it does not do

- It does not activate Windows. If the edition is the same, the computer's digital license usually works.
- It does not reinstall Windows when the system disk is encrypted with BitLocker. Turn encryption off first.
- It does not let you erase the disk Windows is running from or the disk that holds the ISO.
- It does not choose the disk for you when you install from a USB drive.
- It does not distribute Windows images. Get the ISO [from Microsoft](https://www.microsoft.com/software-download/windows11).

## Building

Requires .NET SDK 11.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The result is in `dist`. Code layout and adding a language: [CONTRIBUTING.md](CONTRIBUTING.md).

## License

Nakat's code is under [MIT](LICENSE). It includes wimlib (LGPL 2.1 or later) and deGDID (MIT), see [THIRD-PARTY.md](THIRD-PARTY.md). Windows and Microsoft are trademarks of Microsoft; this project is not affiliated with it.
