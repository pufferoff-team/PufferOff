# Attributions

PufferOff stands on work that other people did first and shared openly. Thank you to everyone listed here. None of them made, reviewed or endorses PufferOff, so please report its problems to PufferOff and not to them.

Same content as the Attributions page in the app (About > Attributions). License texts are in `src/PufferOff.Core/Attribution/Licenses`. Links last checked 2026-12-01.

## Work reused in PufferOff

Data, patterns or protocol details from these projects are part of PufferOff, under the licenses shown.

- [CleanYourTV](https://github.com/Gathin23/cleanyourtv) ([website](https://cleanyour.tv/)), by Gathin and contributors. License: MIT. Package findings from about 520 TV models, the pattern that protects Android core packages, the ideas behind the home screen, input and Wi-Fi guards, menu paths, and lists of servers to block or keep.
- [Android TV Debloat Toolkit](https://github.com/seun-novodev/android-tv-debloat-toolkit), by seun-novodev. License: MIT. TCL package names and risk ratings.
- [own-your-glass](https://github.com/JulioFerrero/own-your-glass), by Julio Ferrero and contributors. License: MIT. LG privacy setting names, the LG services that are safe to stop, and LG advertising and telemetry servers.
- [LG Debloat](https://github.com/ChrisTitusTech/lg-debloat), by Chris Titus Tech and contributors. License: MIT. LG home screen promotion settings and LG firmware update servers.
- [Native Tv](https://github.com/ihtisham1211/native-tv), by Native Tv contributors and Rory Gallagher. License: MIT. How LG's screen recognition is controlled, and which LG servers must stay reachable.
- [webos-unclutter](https://github.com/sonodima/webos-unclutter), by sonodima. License: MIT. What individual LG servers do.
- [bscpylgtv](https://github.com/chros73/bscpylgtv), by chros73, Dennis Karpienski and contributors. License: MIT. The LG pairing request, and the way to reach a setting through an on-screen alert.

## Projects and research learned from

PufferOff contains no code from these. They taught it how TVs behave.

- [webOS Homebrew](https://github.com/webosbrew/webos-homebrew-channel) ([website](https://www.webosbrew.org/)), by The webOS Brew team. License: MIT (Homebrew Channel). Root SSH on LG TVs and where start-up scripts go.
- [TizenTube](https://github.com/reisxd/TizenTube), by Reis Can and contributors. License: GPL-3.0. What ad-free YouTube needs on each Tizen version. TizenTube is not included.
- [TizenBrew](https://github.com/reisxd/TizenBrew), by Reis Can and contributors. License: GPL-3.0. How Developer Mode and the debug connection interact on a Samsung TV. TizenBrew is not included.
- [TizenBrew Installer](https://github.com/reisxd/TizenBrewInstaller), by Reis Can and contributors. License: GPL-3.0. Which Samsung install steps and certificates each Tizen version expects. It is not included.
- [samsung-tv-ws-api](https://github.com/xchwarze/samsung-tv-ws-api), by xchwarze and contributors. License: LGPL-3.0. Samsung app IDs and what the network API offers.
- [Vizio SmartCast API](https://github.com/exiva/Vizio_SmartCast_API), by exiva and contributors. License: No license stated. Documentation of Vizio's pairing and settings calls.
- [LG TV Ad Block](https://github.com/hugobatista/lg-tv-ad-block), by Hugo Batista. License: GPL-3.0. Read to compare which LG servers are safe to block. Its list is not included.
- [LG TV Block Mini-How-to](https://forum.level1techs.com/t/lg-tv-block-mini-how-to/255178), by wendell, Level1Techs Forums. License: Forum post. Why LG's hosts table has to be replaced at every start-up. Its script is not included.
- [Watching the Watchers](https://github.com/IlgarNEU/Watching-the-Watchers), by Ilgar Mammadov, Het Rutul Joshi, Daniel J. Dubois and David Choffnes, Northeastern University. License: CC BY-NC-ND 4.0. Research into which services do screen recognition on smart TVs, cited by CleanYourTV. Its files are not included.
- [Rufus](https://github.com/pbatard/rufus) ([website](https://rufus.ie/)), by Pete Batard. License: GPL-3.0. The example for a small, plain Windows tool that puts function first.

## Software inside PufferOff.exe

- [.NET 10 runtime](https://github.com/dotnet/runtime), by .NET Foundation and contributors. License: MIT. Runs the app. Also covers ProtectedData and the Microsoft.Extensions libraries.
- [Windows Forms](https://github.com/dotnet/winforms), by .NET Foundation and contributors. License: MIT. The windows and controls.
- [SSH.NET 2026.0.1](https://github.com/sshnet/SSH.NET), by Renci, Oleg Kapeljushnik, Gert Driesen and contributors. License: MIT. SSH connections to rooted LG TVs.
- [Bouncy Castle 2.7.0](https://github.com/bcgit/bc-csharp) ([website](https://www.bouncycastle.org/download/bouncy-castle-c/)), by The Legion of the Bouncy Castle. License: MIT. Cryptography used by SSH.NET.
- [ISRG Root X1 and X2 certificates](https://letsencrypt.org/certificates/), by Internet Security Research Group (Let's Encrypt). License: Public root certificates. Can be added to TVs older than Android 7 that do not have them.

## Used from your PC, not included

- [Android SDK Platform-Tools (adb)](https://developer.android.com/tools/releases/platform-tools), by Google. License: Android SDK License. Talks to Android TV, Google TV and Fire TV. You download it from Google yourself.

## Design

The idea, requirements and real-TV findings come from the project's owner. PufferOff was built from them with Claude Code (Anthropic).


## Trademarks

Samsung, Tizen, LG, webOS, Sony, BRAVIA, Amazon, Fire TV, Google TV, Android TV, Roku, Vizio, Hisense, VIDAA, YouTube and other names belong to their owners. They are used only to say which TVs PufferOff works with.

