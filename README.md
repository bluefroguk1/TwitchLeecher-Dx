<p align="center">
  <img src="https://github.com/schneidermanuel/TwitchLeecher-Dx/assets/57318033/35f55b28-9970-4c95-89fb-01fac4ad5711" alt="Twitch Leecher DX" />
</p>

<p align="center">
  Twitch Leecher DX is an actively maintained fork of <a href="https://github.com/Franiac/TwitchLeecher">Twitch Leecher</a>.
</p>

<p align="center">
  If you like it, give the repository a star!
</p>

# Twitch Leecher-DX
If you are looking for an extremely fast and easy to use Twitch VOD downloader, this is your tool!

## Linux Version
There is an [aur package](https://aur.archlinux.org/packages/twitchleecher-dx) available!
- Requires `ffmpeg` to be installed (the aur package pulls it in)
- On other distributions, also install `xdg-utils` (used to open videos, folders and the browser sign-in) and `libwebkit2gtk-4.1-0` (sign-in inside the app). A minimal system may also need `libice6 libsm6 libfontconfig1` (Debian/Ubuntu package names).

## Windows Version
Download the executable [here](https://github.com/schneidermanuel/TwitchLeecher-Dx/releases/download/v3.9.0/twitchleecher-dx-3.9.0-setup.exe)
- Nothing else to install: the app is self-contained and ffmpeg is included

## What is the difference compared to other VOD downloaders?
Most well-known VOD downloaders hand the whole download to FFMPEG. That is slow: speeds rarely get past 1.5 Mbit, even on a connection 100 times faster.

Twitch Leecher-DX doesn't use FFMPEG to download anything. It fetches thousands of small video chunks in parallel and uses all of your available bandwidth. The chunks go straight into FFMPEG as they arrive, and it only joins them into one video file.
That means no big temporary file and no waiting at the end.

## Features
- Fresh updated UI
- Up to 20 times faster download speed compared to direct download with FFMPEG
- Browse and download past broadcasts, uploads, highlights and clips
- Support for subscriber only VODs
- Audio-Only download support
- Download only part of a VOD download
- Favorite your streamers for quick searching
- Watch a search: new videos and clips are downloaded automatically
- Run in the tray or start with Windows, so your downloads keep going
- Save the chat next to your video, with emotes
- Save the streamer's closed captions as subtitles: an `.srt` file next to your video, in step with the speech even when you download only part of a VOD. Most streams have no captions
- Shrink videos after they download to save space
- Downloaded videos have chapter support for each game played
- In English, German, Spanish, French and Brazilian Portuguese (experimental): choose yours in Settings > General
- Command-line tool (`tl`) for searching and downloading from a terminal or script

## Command-line tool

Twitch Leecher comes with a small command-line tool, `tl` (`tl.exe` on Windows), next to the app. It uses the same settings and Twitch sign-in as the app, so sign in once in Twitch Leecher first.

```
tl search <channel> [--type broadcast|highlight|upload] [--last <n>]
tl qualities <vod url or id>
tl info <vod url or id>
tl download <vod url or id> [--quality <q>] [--from <time>] [--to <time>] [--out <folder>] [--name <file name>] [--chat <format>] [--subtitles]
```

`tl info` prints the video's details, qualities and game chapters as JSON.

**Examples**

```
tl search somechannel --last 5
tl qualities https://www.twitch.tv/videos/123456789
tl download 123456789 --quality 1080p60 --from 1:00:00 --to 1:30:00
```

| Option | What it does | Default |
|---|---|---|
| `--type` | Video type to list | `broadcast` |
| `--last` | How many videos to list | `10` |
| `--quality` | e.g. `1080p60`, `720p`, `source` or `audio` | your default quality in Settings |
| `--from` / `--to` | Crop, as `h:mm:ss`, `m:ss` or seconds | the whole video |
| `--out` | Folder to save to | the download folder in Settings |
| `--name` | File name | the file name pattern in Settings |
| `--chat` | Also save the chat: `text`, `html`, `html-emotes` (emotes embedded) or `json` | no chat |
| `--subtitles` | Also save the streamer's closed captions as an `.srt` file. Most streams have none | no subtitles |

Downloads show their progress, and Ctrl+C cancels. `tl --help` shows all of this.

**Exit codes** (for scripts): `0` done, `1` failed (also when `--chat` or `--subtitles` was asked for but could not be saved; the video is still kept), `2` wrong usage, `3` not signed in.

## Building from source
You need the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).

```
dotnet build TwitchLeecher/TwitchLeecher/TwitchLeecher.csproj -c Release
dotnet publish TwitchLeecher/TwitchLeecher/TwitchLeecher.csproj -c Release -r win-x64 --self-contained -o publish
```

- On Windows, ffmpeg is downloaded (and checked against a SHA-256) on the first build, so there is nothing to add by hand. On Linux the app uses the `ffmpeg` installed on your system.
- Windows builds use Native AOT: the Native AOT build tools (the "Desktop development with C++" workload of Visual Studio Build Tools) must be installed to publish. The result starts faster and needs no .NET runtime.
- The Windows installer is made from the `publish` folder with [Inno Setup 6](https://jrsoftware.org/isinfo.php): `ISCC /DPublishDir=<full path of publish> TwitchLeecher/Installer/TwitchLeecher.iss`. It installs for the current user, without admin rights.
- The command-line tool is built the same way from `TwitchLeecher/TwitchLeecher.Cli/TwitchLeecher.Cli.csproj`.
- Every push is built for Windows and Linux by GitHub Actions.

## Translations
The texts are in [`TwitchLeecher/TwitchLeecher.Core/Languages`](TwitchLeecher/TwitchLeecher.Core/Languages): English in `Strings.resx`, and one `Strings.<code>.resx` each for German (`de`), Spanish (`es`), French (`fr`) and Brazilian Portuguese (`pt-BR`). The translations are experimental: please open an issue if something doesn't look right.

To add a language, copy `Strings.resx` to e.g. `Strings.it.resx`, translate the values (keep `{0}` and the other placeholders), and add the code (`it`) to `AvailableLanguages` in `PreferencesService.cs`. The tests check that no text or placeholder is missing. The What's new window, download logs and the command-line tool are always in English.

## Support & Issues

If you have any problem or wish a feature for Twitch Leecher-DX, feel free to open an issue on this page!
> **IMPORTANT:** Help me be efficient, please! I am developing Twitch Leecher in my free time for no money. Contribute to the project by posting complete, structured and helpful issues which I can reproduce quickly without asking for missing information. When creating a new issue please follow the below checklist:

- Windows Insider Builds are NOT supported!
- Upgrade to the latest version of Twitch Leecher DX
- Provide the version of Twitch Leecher-DX you are using
- Provide as much information about the VOD as possible (Url, Channel, ID)
- Provide information about your operating system (e.g. Windows 10 64 Bit)
- Try to describe the problem as detailed as possible, I cannot read your mind ;)
- Is there any additional information about the issue that might be interesting for me? Write it down!
- When you have a problem with a download, provide the download log created by Twitch Leecher (see screenshot below)
![A failed download on the Downloads page, with its View log button](docs/download-log-button.png)

![The download log](docs/download-log-window.png)

# Donate

If you wan't to support me and the development of this project, please consider donating! [Donate](https://www.tipeeestream.com/brainyxs/donation)

# Legal Disclaimer
1. Purpose of the Software
This software (Twitch Leecher DX) is provided as a technical tool for personal use only. It is intended to facilitate the download of video content from Twitch for offline viewing, archiving, or personal backup purposes (e.g., for creators to save their own broadcasts).

2. User Responsibility
By using this software, you agree to comply with all applicable copyright laws and the Twitch Terms of Service (ToS). The developer of this software does not encourage, support, or induce any form of copyright infringement or unauthorized distribution of content. You are solely responsible for the legality of the content you download.

3. Access to Restricted Content
This tool does not bypass or circumvent any digital rights management (DRM) or payment barriers.

Public Content: The tool only accesses publicly available video fragments.

Subscription-Only Content: Access to subscriber-only VODs requires a valid user-authorized token. This software only facilitates the download if the user already possesses the legal right to access said content through their own active subscription.

4. No Affiliation
This project is an independent open-source "fork" and is not affiliated with, authorized, maintained, sponsored, or endorsed by Twitch Interactive, Inc., Amazon.com, Inc., or any of their affiliates or subsidiaries. "Twitch" is a registered trademark of Twitch Interactive, Inc.

5. Limitation of Liability
The software is provided "as is", without warranty of any kind. The developer shall not be liable for any claims, damages, or other liabilities, including account suspensions or legal actions resulting from the use of this tool.

## LICENSE
[MIT License](https://github.com/schneidermanuel/TwitchLeecher-DX/blob/master/LICENSE)

Icons: [Font Awesome Free](https://fontawesome.com) by Fonticons, Inc., licensed [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
