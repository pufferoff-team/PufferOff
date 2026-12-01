# PufferOff

Cuts adverts, ACR (screen recognition), telemetry and bloat on smart TVs from a Windows PC. You tick what to change. Nothing is sent until you press Apply, and changes are recorded first so they can be undone.

![PufferOff testing a TV — capability results](docs/demo-capabilities.png)
![PufferOff — pick exactly what to change](docs/demo-changes.png)

Two ways to run it (Windows 10/11, x64, no runtime to install):

- `dist\PufferOff.exe` — fully portable, nothing to install.
- `dist\PufferOff-Setup.exe` — a system-wide installer (all users; asks for admin once) with optional **Start Menu** and **desktop** shortcuts. It registers in Add/Remove Programs (so it shows in Windows' and third-party uninstallers), and its uninstaller removes everything it created *and* every user's PufferOff data, leaving no trace.

## Disclaimer

Removing or disabling system apps can break core TV features, cause boot loops, or permanently damage your device. This tool is provided "as is." The developers assume no responsibility for bricked devices, voided warranties, loss of data, or loss of functionality. Proceed at your own risk.

PufferOff shows this on first launch and asks you to accept it before anything can be changed; it is also on the About tab.

## Use

1. Press **Find TVs**, or type the TV's address, then **Connect**.
2. On Samsung and LG, press **Test this TV**. It tries each method and shows what the TV answered. Only methods that work unlock changes.
3. Pick a preset or tick items yourself. The default preset touches only adverts, ACR and telemetry: never the home screen, voice, casting or streaming apps.
4. **Preview** shows the exact commands. **Apply** sends them and reads the TV back.
5. **Undo** reverses a whole run or single changes.

| TV | How it connects | What can be changed |
|---|---|---|
| Android TV, Google TV | ADB (turn on USB or wireless debugging) | Apps, settings, private DNS, microphone, optional home screen |
| Fire TV (Fire OS) | ADB | Apps, settings, private DNS. Not the home screen |
| Samsung (Tizen) | Network API, debug port 26101 | Uninstall non-system apps where the TV allows it, install signed packages, menu steps, DNS blocklist |
| LG (webOS) | Phone-remote API; root SSH if rooted | Privacy settings. With root also ACR and telemetry services and a hosts blocklist |
| Vizio | SmartCast API after pairing | Privacy switches if the firmware exposes them, menu steps |
| Roku, VIDAA, Vega OS | - | Menu steps and DNS blocklist |

Android and Fire TVs need Google's `adb.exe` (SDK Platform-Tools). It is found on PATH or beside the EXE; otherwise the app asks for it.

## Safety

- Core packages, HDMI and tuner inputs, keyboards, the owner of the saved Wi-Fi, the only home screen and Amazon's load-bearing packages are refused, and this is checked again just before each command.
- Google TV's own home screen cannot be turned off over the network, because that has left TVs on a black screen.
- Phones and tablets are refused.
- Undo records are in `%LOCALAPPDATA%\PufferOff\undo`. Pairing keys are encrypted for your Windows account.
- Uninstalling an app on Samsung cannot be undone from the PC. Presets never tick it.
- "Remove apps" first copies each app to `%LOCALAPPDATA%\PufferOff\apps` and skips any app it cannot copy when it would need that copy. Undo reinstalls it. App data such as sign-ins may be lost.
- The capability test reads the TV's clock. An unset or out-of-date date and time breaks secure connections, so sign-ins and streaming (on Samsung: the account, App Store and TV Plus) can fail — and on Tizen 8 a failed sign-in blocks reaching Developer Mode. PufferOff flags a clock that is badly off.
- Turn debugging off on the TV when you are finished.

## Updating the lists

Put an edited copy of any file from `src\PufferOff.Core\Catalog` in a `catalog` folder next to the EXE. It replaces the built-in one.

## Status

Proven on a real 32-inch Samsung (Tizen 8.0): connecting and the read-only checks work, including the debug link, and a Partner-signed Tizen package (TizenTube Cobalt) installs and runs — so the sideload path works on real hardware. Other platforms (Google TV, Sony, LG, Vizio, Roku) are validated against a simulated-TV harness; Android is driven through the real `adb.exe`. Some paths — write operations on Samsung, a real SSH login, wireless code pairing — have not been exercised on physical devices yet.

## Build

    dotnet publish src\PufferOff.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist

Build the installer (needs [Inno Setup 6](https://jrsoftware.org/isinfo.php)); it reads `dist\PufferOff.exe` and writes `dist\PufferOff-Setup.exe`:

    ISCC installer\PufferOff.iss

The **Help** tab lists what can be changed on each TV. **Attributions**, linked from the **About** tab, and [NOTICE.md](NOTICE.md) credit the projects this builds on.

## License

PufferOff is free software under the **GNU General Public License v3.0** — see [LICENSE](LICENSE). You may use, study, share and modify it; any distributed fork must stay open under the same licence. © PufferOff Team.

Bundled components keep their own licences (MIT for the .NET runtime, Windows Forms, SSH.NET and Bouncy Castle, among others). The projects PufferOff reuses data or patterns from are MIT-licensed; those it only learned from contribute no code. See the **Attributions** view (About tab) and [NOTICE.md](NOTICE.md) for the full list.
