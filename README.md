<img src="docs/after-hours.svg" width="100%" alt="CampusStudio — Nearside   /   One service, three interfaces">

# CampusStudio

One local chat service shares identity, pairing, history and files across normal chat, calculator and RStudio Viewer interfaces.

**Status:** Windows preview · cross-published Mac RStudio source preview (untested). Not production-ready.

[Releases](https://github.com/parvnar/CampusStudio/releases) · [Source layout](#source-layout) · [Usage and setup](#usage-and-setup)

## Download the preview

- [Windows preview ZIP](https://github.com/parvnar/CampusStudio/releases/download/v0.3.0-preview/CampusStudio-shared-Windows-preview-v3.zip) — extract the entire archive before running.
- [Mac RStudio service and source preview](https://github.com/parvnar/CampusStudio/releases/download/v0.3.0-preview/CampusStudio-RStudio-Mac-source-preview-v3.zip) — not a compiled Mac desktop app; see [Mac setup notes](README-Mac.md).

Preview downloads are supplied as-is. Use on networks and in settings where messaging is permitted. Review the security scope and platform limitations below before use.

## Source layout

| Folder | Purpose |
| :-- | :-- |
| `Desktop/` | Normal chat and calculator desktop shell |
| `Server/ + ServerMac/` | Platform-specific service hosts |
| `Service/ + CampusCalc.Core/` | Shared local chat state and networking |
| `R/` | RStudio addin |

## Usage and setup

This is a new build with one local chat service and three ways to use it: a normal chat window, a calculator window, and an RStudio Viewer addin. All three use one identity, pairings, encrypted history, group and broadcast lists, and file directory on each laptop. The older CampusLink and CampusCalc ZIPs remain separate and unchanged; close them before starting this build because they can occupy the same LAN port.

## Windows

1. Extract the whole Windows ZIP to a folder. Keep `Desktop` and `RStudio` together.
2. Open `Open-Chat.cmd` for the normal window, or `Open-Calculator.cmd` for the calculator window. The chat service starts in the background and keeps receiving while the interface is closed.
3. For RStudio, run `Install-RStudio.ps1` once, restart RStudio, and choose **Addins → Workspace Preview**. You can assign it a shortcut in RStudio's keyboard shortcut settings. The addin shows a real list of objects in the current R environment and does not run a Shiny gadget in the R console.
4. In the Viewer, click outside the Filter field and press **C** five times. Record 5–12 letter/number keys, press **Save**, repeat them, and press **Save** again. Later, type that sequence while the Viewer is focused to open chat. The chat view hides after 30 seconds without interaction. **Alt+Z** also hides it.
5. In the calculator window, press **C** five times and choose a separate 5–12 calculator-button sequence. The normal chat window opens directly.

Pair with a friend by opening chat, choosing **⋯ → My invite** on both laptops, and adding each other's `HOST|FINGERPRINT` invite. The LAN service uses port **5051**; the local Viewer uses `127.0.0.1:5052`. Both laptops must be able to reach each other across the institute network. Internet is not needed.

## Privacy and scope

The Viewer initially resembles a local workspace preview; opening chat still makes messages visible to anyone looking at the screen. Its Addins entry remains discoverable in RStudio. The Viewer and desktop windows connect only to a loopback service on the same laptop. Peer traffic uses pinned mutual TLS. The service stores the identity and chat encryption keys with Windows DPAPI or the macOS Keychain and encrypts local chat state with AES-GCM. Received files remain ordinary files in the local `CampusStudio/CampusCalc/Received` directory.

The background service stays active until logout or process exit. This preview has been built and API-tested on Windows. The macOS RStudio service is cross-published but has not been run on a Mac; the MAUI desktop shell must be built on macOS with the MAUI workload and Xcode before it can be distributed there.

## Build

Windows service: `dotnet publish Server/CampusStudio.Server.csproj -c Release -r win-x64 -p:SelfContained=true`

Windows desktop: `dotnet publish Desktop/CampusStudio.Desktop.csproj -f net10.0-windows10.0.19041.0 -c Release -p:RuntimeIdentifierOverride=win-x64 -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true`

Mac service: `dotnet publish ServerMac/CampusStudio.Server.Mac.csproj -c Release -r osx-arm64 -p:SelfContained=true` (or `osx-x64`).

---

**Related projects:** [CampusLink](https://github.com/parvnar/CampusLink) · [CampusCalc](https://github.com/parvnar/CampusCalc) · [CampusStudio](https://github.com/parvnar/CampusStudio)

<sub>Part of the [Parv Nar portfolio](https://github.com/parvnar). Preview software; see each repository's specific platform and testing status.</sub>
