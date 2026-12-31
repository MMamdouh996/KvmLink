<div align="center">

<img src="docs/images/icon.png" width="96" alt="KvmLink icon">

# KvmLink

**One keyboard and mouse for all your Windows PCs.**

Move the cursor off the edge of one screen and it appears on the next PC.<br>
No cables, no KVM switch, no account. Just your own network.

[![Latest release](https://img.shields.io/github/v/release/MMamdouh996/KvmLink?label=release)](https://github.com/MMamdouh996/KvmLink/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/MMamdouh996/KvmLink/total)](https://github.com/MMamdouh996/KvmLink/releases)
![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-0078D4)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

### [⬇️ Download KvmLink.exe](https://github.com/MMamdouh996/KvmLink/releases/latest/download/KvmLink.exe)

One file. No installation. Double-click and go.

</div>

![Arranging the PCs in the settings window](docs/images/slaves.png)

## Features

| | |
|---|---|
| 🖱️ **Cross the screen edge** | Move between PCs as if they were one big desktop, or jump with a hotkey |
| 📋 **Shared clipboard** | Copy text, images, files and folders on one PC, paste on another |
| 🪞 **Mirror mode** | Send the keyboard, the mouse, or both to all PCs at once, each with its own switch |
| 🏠 **Ctrl+Alt+Del brings you home** | Keyboard and mouse return to your main PC, cursor on the middle screen |
| 🔒 **Lock all PCs** | One hotkey locks every connected PC |
| ⚡ **Macros** | Type text or press key sequences with a hotkey, on any PC |
| 🔍 **Finds your PCs** | Searches the network, then you drag each PC to where it stands on your desk |
| 🏷️ **Works with PC names** | Link PCs by host name, so nothing breaks when the router hands out new IP addresses |
| 🛡️ **Always encrypted** | AES-256-GCM with a secret that only your PCs know |

## Quick start

KvmLink calls your main PC the **master** and the PCs it controls the **slaves**.

1. **[Download KvmLink.exe](https://github.com/MMamdouh996/KvmLink/releases/latest/download/KvmLink.exe)** on every PC and double-click it. The settings window opens.
2. **On your main PC**, press **Copy** next to *Shared secret*.
3. **On each other PC**, choose *Slave*, enter the same secret and press **Save**. If Windows Firewall asks, allow *Private networks*.
4. **On your main PC**, open *Slaves* → **Find PCs**, drag them into place and press **Save**.

Now push the cursor over the edge of your screen.

> **"Windows protected your PC"?** The file is not digitally signed, so Windows may warn you the first time. Choose *More info* → *Run anyway*. The release page lists the SHA-256 checksum if you want to check the file.

Closing the window keeps KvmLink running next to the clock. Right-click its icon → *Exit KvmLink* to stop it. Settings are saved in `KvmLink-Data` next to the exe. That folder contains your secret, so do not share it.

## Hotkeys

| To do this | Press |
|---|---|
| Return to the main PC | `Ctrl+Alt+Home` or `Ctrl+Alt+Del` |
| Mirror the keyboard, on/off | `Ctrl+Alt+End` |
| Mirror the mouse, on/off | `Ctrl+Alt+PageDown` |
| Lock all PCs | `Ctrl+Alt+L` |
| Send a real Ctrl+Alt+Del to the other PC | `Ctrl+Alt+Insert` (installed version) |
| Jump to a certain PC | the hotkey you give it under *Slaves* |

All of them can be changed under *Settings → Switching*.

![Hotkeys and switching options](docs/images/switching.png)

## Good to know

* **Dragging is safe.** Nothing switches while you hold a mouse button.
* **Switching by accident?** Set *Hold this key to cross an edge*, and the edges only work while you hold Ctrl, Alt or Shift.
* **The clipboard is private.** It is only sent when you switch to another PC, and never if a password manager marked it as private. Files are sent up to 64 MB; you can change the limit.
* **Mirroring the mouse** puts every cursor on the same relative spot of its own desktop, so it works with different screen sizes. It ends by itself when you switch to another PC or lock the main one.
* **Icon colours:** blue = ready, green = in control, orange = mirroring, red = problem (hover for the reason), grey = not running.

### Macros

Text is typed as it is. Keys and pauses go in braces: `{Enter}` `{Tab}` `{Ctrl+C}` `{Win+R}` `{Wait 300}`. `{{}` and `{}}` type a brace. Example: `{Win+R}{Wait 300}notepad{Enter}`.

Macros are stored as plain text and every user of the PC can read them. Do not put passwords in them.

### Keys you can use in hotkeys

`Ctrl`, `Alt`, `Shift`, `Win` plus a key: `A`–`Z`, `0`–`9`, `F1`–`F24`, `Home`, `End`, `Insert`, `Delete`, `PageUp`, `PageDown`, `Left`, `Right`, `Up`, `Down`, `Space`, `Tab`, `Enter`, `Pause`, `ScrollLock`, `Num0`–`Num9`, or a hex virtual-key code such as `0xC0`.

![Macros, in dark mode](docs/images/macros-dark.png)

## PC names or IP addresses

Use names. KvmLink looks a name up again for every connection, so the link survives a changed IP address.

* **On the main PC:** *Find PCs* fills in names by itself. By hand, type the name under *Slaves* → *Host or IP*. To see a PC's name, run `hostname` in a Command Prompt on it.
* **On a slave (optional):** *When this PC is a slave* limits which main PCs may connect. Enter names or IP addresses, separated by commas, such as `MAIN-PC, 192.168.1.10`. Leave it empty to accept every PC that knows the secret.
* **Renamed a PC in Windows?** Change the name in KvmLink too.
* **Name not found?** Mark the network as *Private* on both PCs and try `ping LAPTOP` with your PC's name. If that does not find it either, use the IP address and reserve it in your router.

## Portable or installed?

| | Portable | Installed |
|---|:---:|:---:|
| Works without administrator rights | ✅ (the firewall question on a slave needs them once) | ❌ |
| Everything in the feature list | ✅ | ✅ |
| Controls the lock screen and administrator prompts | ❌ | ✅ |
| Sends Ctrl+Alt+Del to other PCs | ❌ | ✅ |
| Starts with Windows | ❌ | ✅ |

For the installed version, get `KvmLink-Installer.zip` from the [latest release](https://github.com/MMamdouh996/KvmLink/releases/latest) and follow the [installation steps](docs/TECHNICAL.md#install-as-a-service).

With the portable version, Windows blocks control of programs that run as administrator. Right-click the KvmLink icon → *Restart as administrator* on both PCs solves that.

## Updating

* **Portable:** exit KvmLink (right-click its icon), replace the exe with the new one, and start it. Keep the `KvmLink-Data` folder next to it: it holds your settings.
* **Installed:** run `install.ps1` from the new package as administrator. Your settings are kept.

The [changelog](CHANGELOG.md) lists what is new and which versions work together.

## If something does not work

Look at *Settings → Status* first, then at the logs (right-click the icon → *Open logs folder*).

| Status shows | Meaning |
|---|---|
| PC not reachable | Off, asleep, or its network is not marked Private |
| Shared secret mismatch | The secrets differ |
| refused the connection | The secrets differ, or the slave only accepts certain masters and this PC is not among them (the slave's log tells which) |
| No such host is known | The PC name is not found. See [PC names or IP addresses](#pc-names-or-ip-addresses) |
| runs a different KvmLink version | These two versions do not work together. Update both PCs |
| Port … is used by another program | Choose another port, the same on all PCs |
| mouse over TCP | UDP does not get through. Everything still works, slightly less smoothly |

## Known limits

* Only the session at the PC's own screen is controlled, not Remote Desktop sessions.
* Touch and pen input is not forwarded.
* Caps Lock and Num Lock are separate on every PC.

KvmLink is a young project. It has automated tests for switching, mirroring, clipboard, encryption and settings, but has not been used on many different PCs yet. If something goes wrong on yours, please [open an issue](https://github.com/MMamdouh996/KvmLink/issues).

## For developers

```powershell
git clone https://github.com/MMamdouh996/KvmLink.git
cd KvmLink
.\scripts\build.ps1     # runs the tests, then builds both versions into publish\
```

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The [technical guide](docs/TECHNICAL.md) explains the architecture, the protocol, every setting and the security design.

## License

[MIT](LICENSE). You may use, change and share KvmLink, as long as you keep the copyright notice.

---

<div align="center">

**Made By LordMido, Using Claude**

</div>
