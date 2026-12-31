# Changelog

All important changes to KvmLink. Downloads are on the [releases page](https://github.com/MMamdouh996/KvmLink/releases).

## 1.1.2 (2027-01-01)

- **Added:** the list of accepted masters on a slave takes host names as well as IP addresses. A name is looked up for every new connection, so the PC stays allowed when its address changes.
- **Added:** MIT license.
- **Documentation:** host names, limiting who may connect, updating, and this changelog.
- Works together with 1.1.1.

## 1.1.1 (2027-01-01)

First public release.

- **Added:** "Made By LordMido, Using Claude" in the settings window, the tray menu and the file details.

## 1.1.0 (2027-01-01)

- **Added:** mouse mirroring next to keyboard mirroring, each with its own hotkey and switch.
- **Added:** one hotkey that locks all PCs.
- **Added:** *Hold this key to cross an edge*, against switching by accident.

## 1.0.0 (2026-12-31)

- **Added:** shared clipboard for text, images, files and folders; macros; automatic search for PCs; drag-and-drop layout; slaves next to other slaves.
- **Added:** mouse movement over UDP, with automatic fallback to TCP.
- **Added:** portable version in one file.
- **Fixed:** slaves were disconnected after about 8 seconds of continuous input.
- **Changed:** moved from .NET 8 to .NET 10.
