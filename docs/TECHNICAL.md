# KvmLink technical guide

How KvmLink is built, configured and secured. For everyday use, see the [README](../README.md).

## Install as a service

1. Download `KvmLink-Installer.zip` from the [latest release](https://github.com/MMamdouh996/KvmLink/releases/latest) and unpack it on each PC.
2. On the master, in PowerShell **as administrator**:

   ```powershell
   Set-ExecutionPolicy -Scope Process Bypass
   .\install.ps1 -Role Master
   ```

   It shows a random **shared secret** at the end.
3. On each slave, also as administrator:

   ```powershell
   Set-ExecutionPolicy -Scope Process Bypass
   .\install.ps1 -Role Slave -Secret "the secret from the master"
   ```

4. On the master: tray icon → *Settings* → *Slaves* → **Find PCs**, drag each PC to where it stands, **Save**.

The network must be marked *Private* in Windows, otherwise the firewall blocks KvmLink.

Settings and logs are in `C:\ProgramData\KvmLink`; the portable version keeps them in `KvmLink-Data` next to its exe.

To update, run `.\install.ps1` from the new package on every PC; the settings are kept. To remove, run `.\uninstall.ps1` (`-RemoveData` also deletes settings and logs).

The installer copies the files to `C:\Program Files\KvmLink`, creates the `KvmLink` service (automatic, LocalSystem, restarts on failure), adds a firewall rule (Private/Domain), sets the policy `SoftwareSASGeneration=1` so the service may generate Ctrl+Alt+Del, and starts the tray at logon.

## Build

Requirements: Windows 10/11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\scripts\build.ps1                 # runs the tests, then builds publish\KvmLink and publish\Portable (no .NET needed on the PCs)
dotnet test                         # tests only
```

The tests use a pretend screen, keyboard and mouse but real network connections on this PC, so they never touch your real input.

### Without installing (development)

On both PCs, no administrator needed:

```powershell
dotnet run --project src\KvmLink.Agent -- -console
dotnet run --project src\KvmLink.Tray -- -settings
```

The lock screen, UAC prompts and sending Ctrl+Alt+Del need the service. The clipboard needs the tray app.

## Architecture

```
 MASTER PC                                               SLAVE PC
 ┌───────────────────────────────┐                      ┌───────────────────────────────┐
 │ KvmLink.Service (LocalSystem) │                      │ KvmLink.Service (LocalSystem) │
 │  • keeps the agent running    │                      │  • keeps the agent running    │
 └──────────────┬────────────────┘                      │  • SendSAS() on request       │
                │ CreateProcessAsUser                   └──────────────┬────────────────┘
 ┌──────────────▼────────────────┐   TCP + UDP 47110    ┌──────────────▼────────────────┐
 │ KvmLink.Agent (Master role)   │   AES-256-GCM        │ KvmLink.Agent (Slave role)    │
 │  • keyboard/mouse hooks       │ ───────────────────▶ │  • SendInput on the desktop   │
 │  • decides who has control    │  input, clipboard    │    that receives input        │
 │  • macros, mirroring          │ ◀─────────────────── │  • reports the exit edge      │
 └──────────────┬────────────────┘  exit edge, clipboard└──────────────┬────────────────┘
                │ \\.\pipe\KvmLink.Status                              │
 ┌──────────────▼────────────────┐                      ┌──────────────▼────────────────┐
 │ KvmLink.Tray (user, WPF)      │                      │ KvmLink.Tray                  │
 │  settings, status, clipboard  │                      │  status, clipboard            │
 └───────────────────────────────┘                      └───────────────────────────────┘
```

| Project | What it does |
|---|---|
| `KvmLink.Core` | Config and its validation, hotkeys, macro parser, wire protocol, encrypted channel, discovery, logging. No Windows APIs. |
| `KvmLink.Agent` | The engine. Runs as SYSTEM when launched by the service, or as you with `-console`. |
| `KvmLink.Service` | Native Windows service. Keeps one agent alive in the active console session. |
| `KvmLink.Tray` | Settings window, tray icon, clipboard access. |
| `KvmLink.Portable` | Tray and agent in one exe, for use without installation. |
| `KvmLink.Tests` | Unit tests and end-to-end tests. |

**Why SYSTEM in the user session?** A normal process cannot inject input into the secure desktop (lock screen, UAC). The service starts the agent with its own SYSTEM token moved into the user's session, and the injector thread attaches to whichever desktop receives input before every action.

**Why does the tray handle the clipboard?** It runs as the user. An agent running as SYSTEM could be tricked into sending files the user may not read.

**Mouse over UDP.** Each packet carries the total movement since the switch, not a step, so lost or late packets do no harm. Before every click or key, and 50 ms after the mouse stops, the exact position is also sent over TCP. UDP is only used while the slave confirms that packets arrive.

**Host names.** The master looks up a slave's name for every connection attempt and tries all its addresses, IPv4 first. A slave with `AllowedMasters` checks IP addresses first, then looks up the names in the list (at most 2 seconds) and compares them with the caller's address. A name that is not found matches nobody.

**Versions.** PCs work together when their protocol version is the same (`MsgCodec.ProtocolVersion`), whatever the program version is. Raise it when a message changes.

**Who decides?** Only the master. A slave reports the edge through which the cursor left; the master picks the next PC and steps over PCs that are offline.

## Configuration (`%ProgramData%\KvmLink\config.json`)

The portable version uses `KvmLink-Data\config.json` next to its exe.

The settings window writes this file; the agent reloads it when it changes.

```jsonc
{
  "Role": "Master",                     // Master | Slave
  "Port": 47110,                        // TCP and UDP
  "SharedSecret": "…",                  // at least 8 characters, the same on every PC
  "Discoverable": true,                 // answer searches (UDP 47111)
  "Clipboard": { "Enabled": true, "Files": true, "MaxMegabytes": 64 },
  "Master": {
    "ReturnMonitor": "Middle",          // Middle | Primary | 1..N (left to right); Middle = primary with an even number
    "ReturnOnCtrlAltDel": true,
    "ReturnOnSecureDesktop": true,      // lock screen / UAC on the master
    "ReturnHotkey": "Ctrl+Alt+Home",
    "SendCtrlAltDelHotkey": "Ctrl+Alt+Insert",
    "BroadcastHotkey": "Ctrl+Alt+End",  // mirror keyboard
    "MirrorMouseHotkey": "Ctrl+Alt+PageDown",
    "LockAllHotkey": "Ctrl+Alt+L",
    "EdgeSwitchKey": "None",            // None | Ctrl | Alt | Shift
    "EdgeSwitchDelayMs": 0,
    "HideCursor": true,
    "UdpMouse": true,
    "Slaves": [
      { "Name": "Laptop", "Host": "laptop", "Port": 0, "AttachedTo": "", "Edge": "Right", "Hotkey": "Ctrl+Alt+F1", "Enabled": true },
      { "Name": "Media", "Host": "192.168.1.30", "Port": 0, "AttachedTo": "Laptop", "Edge": "Top", "Hotkey": "", "Enabled": true }
    ],
    "Macros": [
      { "Name": "Notepad", "Hotkey": "Ctrl+Alt+N", "Target": "Active", "Script": "{Win+R}{Wait 300}notepad{Enter}" }  // Active | All | Master | a slave's name
    ]
  },
  "Slave": { "AllowedMasters": "" }     // host names or IP addresses, separated by commas, e.g. "MAIN-PC, 192.168.1.10"; empty = anyone with the secret
}
```

## Security

* Every message is encrypted with AES-256-GCM. The keys come from the shared secret (PBKDF2, 600,000 rounds) and a one-time key exchange (ECDH P-256), so recorded traffic stays unreadable even if the secret leaks later.
* A wrong secret is rejected at the first message. Without a usable secret a slave does not listen at all.
* Someone who records a connection attempt can try to guess a weak secret offline. Use the generated one.
* `AllowedMasters` limits which PCs may connect. Host names are looked up for every new connection, so they survive an address change, but a name can be faked on the local network more easily than an address. The shared secret is what protects the PC.
* The tray pipe only serves programs in the same Windows session; the service pipe only accepts SYSTEM and administrators.
* **Every user of a PC can read and change `config.json`, including the secret**, because the settings window runs without administrator rights. Do not install KvmLink on a PC shared with people you do not trust.

