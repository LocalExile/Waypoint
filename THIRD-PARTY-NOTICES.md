# Third-party notices

Waypoint is under the [MIT license](LICENSE). A released `Waypoint.exe` and `Waypoint-x86_64.AppImage` also carry the works
below, each under its own license. They are separate works: none of them changes Waypoint's license, and Waypoint's does not change theirs.

## DepotDownloader

- **What:** [DepotDownloader](https://github.com/SteamRE/DepotDownloader) 3.4.0, the program Waypoint runs to fetch a game
  client from Steam ([docs/launcher.md](docs/launcher.md), "The game client from Steam").
- **How it is carried:** the project's own release for Windows x64 (`DepotDownloader-windows-x64.zip`, SHA-256
  `41c9e9f0df54b3ad02e67a11726756e5c73283bd7c2e1b04acfa5ae4c2ed3767`), unchanged, inside `Waypoint.exe`, and its release for
  Linux x64 (`DepotDownloader-linux-x64.zip`, SHA-256 `a999dec66b4850fc961bd50366696d23c2d0fad7b18790e6a5647b2f19097a53`),
  unchanged, inside `Waypoint-x86_64.AppImage`. Waypoint unpacks it into its own data folder (`tools\DepotDownloader`), with
  the `LICENSE` file that comes in that zip, and runs it as a program of its own. Waypoint contains none of its code.
- **License:** GNU General Public License, version 2. Its full text is the `LICENSE` file beside the unpacked program, and
  <https://github.com/SteamRE/DepotDownloader/blob/DepotDownloader_3.4.0/LICENSE>.
- **Source:** the corresponding source is the tag
  [`DepotDownloader_3.4.0`](https://github.com/SteamRE/DepotDownloader/tree/DepotDownloader_3.4.0). Every Waypoint release
  that carries the program has that source attached beside `Waypoint.exe` and the AppImage, as
  `DepotDownloader-3.4.0-source.zip`.
- DepotDownloader is built on SteamKit2 (LGPL-2.1), protobuf-net and QRCoder, whose notices are in its own repository.

## SteamKit2

- **What:** [SteamKit2](https://github.com/SteamRE/SteamKit) 3.5.0, the .NET library Waypoint uses in `Launcher.Core` to
  download targeted Steam depot chunks for mod-declared game assets without downloading a full client.
- **License:** GNU Lesser General Public License, version 2.1 only (`LGPL-2.1-only`). Its full text is in
  [LICENSES/LGPL-2.1-only.txt](LICENSES/LGPL-2.1-only.txt), and at
  <https://licenses.nuget.org/LGPL-2.1-only> and <https://github.com/SteamRE/SteamKit/blob/master/LICENSE>.
- **Source:** <https://github.com/SteamRE/SteamKit> (tag/release `3.5.0`, commit
  `49387aec55c24104946af7a7b160148358e538b4`).
- **Relinking:** Waypoint is open-source under the MIT license. Anyone may rebuild Waypoint against a modified version of
  `SteamKit2` by replacing the `SteamKit2` NuGet package reference in `src/Launcher.Core/Launcher.Core.csproj` and running
  `dotnet build Waypoint.slnx` (Windows) or `dotnet build Waypoint.Linux.slnx` (Linux).
- **Transitive dependencies carried with SteamKit2:**
  - [protobuf-net](https://protobuf-net.dev/) 3.4.30 and `protobuf-net.Core` 3.4.30 by Marc Gravell — Apache License 2.0
    (<https://licenses.nuget.org/Apache-2.0>).
  - [ZstdSharp.Port](https://github.com/oleg-st/ZstdSharp) 0.8.8 by Oleg Stepanischev — MIT License
    (<https://licenses.nuget.org/MIT>).
  - [System.IO.Hashing](https://dot.net/) 10.0.12 by Microsoft — MIT License
    (<https://licenses.nuget.org/MIT>).
- **QR code rendering:** [QRCoder](https://github.com/codebude/QRCoder) 1.6.0 by Raffael Herrmann — MIT License
  (<https://licenses.nuget.org/MIT>), used to render SteamKit2 QR sign-in codes in Waypoint's targeted depot asset dialog.

## NeverSink's filter and FilterBlade's option file

The loot filter editor ([docs/launcher.md](docs/launcher.md), "Tools: the loot filter") downloads these when the player
first opens it. Waypoint does not carry them.

- [NeverSink's filter](https://github.com/NeverSinkDev/NeverSink-Filter) 8.20.2 by NeverSink, MIT
  (<https://github.com/NeverSinkDev/NeverSink-Filter/blob/master/LICENSE>). The filter the player writes is a copy of it
  with their changes.
- [FilterBlade-Public-Assets](https://github.com/NeverSinkDev/FilterBlade-Public-Assets), `FbPoe1Configs/CustomizerDefault.options`
  and `FbPoe1Configs/BaseTypes.csv`, MIT (<https://github.com/NeverSinkDev/FilterBlade-Public-Assets/blob/master/LICENSE>).
- [vgmstream](https://github.com/vgmstream/vgmstream) r2117 (`vgmstream-win64.zip` or `vgmstream-linux.zip`), ISC-style
  licence (its `COPYING`). The editor runs it to decode the alert sounds of the player's own client into WAV files in
  Waypoint's data; the sounds are the client's and are never published.

## OpenDyslexic

The reading font Waypoint offers, under the [SIL Open Font License](src/Waypoint/Fonts/OFL.txt).
