<div align="center">

<img src="src/Assets/icon-180.png" width="88" alt="">

# DropLane

**Send videos, photos, files, text and links between a Windows PC and an iPhone, iPad or Mac, over your own network.**

Nothing to install on the Apple device. No account, no cloud.

<img src="docs/window.png" width="560" alt="The DropLane window: a QR code to scan, an area to drop files on, and lists of sent and received files">
<img src="docs/phone.png" width="242" alt="The DropLane page on a phone: a button to send photos or files, and a list of files ready to save">

</div>

> [!NOTE]
> DropLane is not Apple's AirDrop and does not appear in the AirDrop menu. It does the same job through a web page that your PC serves on your local network. [Why not AirDrop itself?](#why-not-airdrop-itself)

> [!IMPORTANT]
> Version 1.0 has been used successfully on a real device. The video and resume features added in 1.1 have so far been tested only with automated tests and a desktop browser. If you try them on an iPhone, please [open an issue](../../issues) and say how it went.

## Contents

- [Features](#features)
- [Install](#install)
- [Connect a device](#connect-a-device)
- [Send and receive](#send-and-receive)
- [Add DropLane to the iPhone Share menu](#add-droplane-to-the-iphone-share-menu)
- [How it works](#how-it-works)
- [Security](#security)
- [Troubleshooting](#troubleshooting)
- [Development](#development)
- [Contributing](#contributing)
- [License](#license)

## Features

- **Both directions.** Send from the PC to Apple devices, and from them to the PC.
- **Videos, photos, files, folders, text and links.** Folders are zipped for you.
- **Scan to connect.** Point the iPhone camera at a QR code. On a Mac, type a six-digit code.
- **Live list.** Files you drop on the PC appear on the phone without a refresh.
- **Built for large videos.** Uploads are written to disk as they arrive. If the Wi-Fi drops or the phone locks, they continue from where they stopped.
- **Watch before you save.** Videos show a preview picture and play on the page. DropLane never recompresses anything.
- **Several at once.** Up to three files upload together, with speed and time left.
- **Fits into Windows.** Drag and drop, Ctrl+V, the right-click *Send to* menu, a tray icon and optional start with Windows.
- **Fits into iOS.** Can be added to the Share menu with Apple's Shortcuts app.

## Install

Everyone runs their own copy on their own PC. Each copy creates its own private key, connects only to your own devices and keeps your files with you. There is no shared server and nothing to sign up for.

1. Open the [latest release](https://github.com/vangelistr/DropLane/releases/latest) and download the file for your PC:
   - **DropLane-win-x64.exe** for most PCs (Intel or AMD)
   - **DropLane-win-arm64.exe** for PCs with an ARM processor, such as Snapdragon
2. Move it to a folder where it can stay, because the firewall rule is tied to its location.
3. Open it. There is no installer, and nothing else to install.

Windows may say it protected your PC, because the program is not signed with a paid certificate. If you trust it, choose **More info**, then **Run anyway**. You can compare your download with `SHA256SUMS.txt` in the release, or [build it yourself](#development).

DropLane is made for Windows 10 and 11. The ARM version is built automatically but not tested.

**To remove it:** untick the two checkboxes, quit DropLane, then delete the program and the folder `%LOCALAPPDATA%\DropLane`. To remove the firewall rule, delete *DropLane* under Inbound Rules in Windows Defender Firewall. Your received files stay in `Downloads\DropLane`.

## Connect a device

1. In DropLane, press **Allow my devices** and approve the Windows prompt. You do this once.
2. Connect the device:
   - **iPhone or iPad:** point the camera at the QR code and tap the link.
   - **Mac:** open the address shown in the window and enter the six digits.
3. Bookmark the page so you can skip this step next time.

Both devices must be on the same network. The PC can use a cable if it goes to the same router as the Wi-Fi.

## Send and receive

| From | To | What to do |
|---|---|---|
| PC | Apple device | Drop files on the window, press **Choose files**, or copy something and press Ctrl+V. Tap **Save** on the device. |
| PC, File Explorer | Apple device | Tick **Add to right-click Send to**, then right-click a file and choose *Send to > DropLane*. On Windows 11, choose *Show more options* first. |
| Apple device | PC | Tap **Send photos, videos or files**, or type text and tap **Send**. |

Received files go to `Downloads\DropLane`. To save a picture to the Photos app, touch and hold it and choose **Save to Photos**. For a video, save it, open it in the Files app, tap **Share**, then **Save Video**.

**For the fastest transfers,** connect the PC to the router with a cable and use 5 GHz or 6 GHz Wi-Fi on the phone. The Wi-Fi is nearly always the limit, not DropLane.

Closing the window keeps DropLane running near the clock. To stop it, right-click its icon and choose **Quit**.

## Add DropLane to the iPhone Share menu

You set this up once in Apple's Shortcuts app.

1. On the DropLane page, open **Send from the iPhone Share menu** and copy the address. It contains your private key, so don't share it.
2. In Shortcuts, tap **+** and name the shortcut *DropLane*.
3. Open its details (the *i* button) and turn on **Show in Share Sheet**.
4. Add the action **Repeat with Each** and set its input to **Shortcut Input**.
5. Inside the repeat, add **Get Contents of URL** and paste the address.
6. Expand that action. Set **Method** to `POST` and **Request Body** to `Form`.
7. Add a new field of type **File**. Name it `file` and set its value to **Repeat Item**.

The first time you use it, allow access to your local network.

## How it works

DropLane is a small web server inside a Windows app. The Apple device only needs a browser.

```mermaid
sequenceDiagram
    participant PC as DropLane on the PC
    participant Phone as Safari on the iPhone
    Phone->>PC: Scan the QR code, open /key/
    PC-->>Phone: The DropLane page
    Phone->>PC: GET /key/events (stays open)
    Note over PC: You drop a file on the window
    PC-->>Phone: "changed"
    Phone->>PC: GET /key/items
    Phone->>PC: GET /key/file/id
    PC-->>Phone: The file, read from disk
    Phone->>PC: PUT or POST /key/upload
    Note over PC: Saved in Downloads\DropLane
```

- **Transport:** plain HTTP over TCP, port 53530.
- **Live updates:** Server-Sent Events.
- **PC to device:** files are read from where they are. Range requests are supported, which Safari needs to play video.
- **Device to PC:** data goes to a hidden `.part` file that gets its real name only when the transfer is complete.
- **Resuming:** each upload from the page has an ID. After a break, the page asks the PC how much arrived and sends only the rest. Unfinished uploads are kept for 12 hours, or until DropLane closes. Uploads from Shortcuts do not resume.

### Why not AirDrop itself?

AirDrop runs over AWDL, a private Apple radio protocol that ordinary Windows Wi-Fi drivers do not offer. DropLane uses the network both devices are already on, so it works with any network card. [PLAN.md](PLAN.md) has the details.

## Security

**What protects you**

- DropLane answers only the PC itself until you press **Allow my devices**.
- The firewall rule covers this program, one port and the local network only.
- Every link contains a random 128-bit key, and requests without it are refused.
- Five wrong guesses at the six-digit code lock it for five minutes.
- Devices see only what you add, never the rest of the disk.
- Received names are cleaned, never overwrite an existing file and cannot leave the DropLane folder. Received files are never opened automatically.

**What does not**

- **Traffic is not encrypted by DropLane.** Someone who can watch traffic on your network could read the files and the key. Use it on networks you trust, not on public Wi-Fi.
- **Anyone who has the link can use it.** If you shared it by mistake, press **Disconnect all devices**. That replaces the key, so every device has to connect again.

## Troubleshooting

| Problem | What to check |
|---|---|
| The phone can't open the page | Both devices must be on the same network. Guest networks often block devices from each other, and a VPN on either device can too. |
| It worked yesterday but not today | Your router probably gave the PC a new address. Scan the code again and update the address in your shortcut. Reserving the PC's address in the router prevents this. |
| You moved or renamed the program | Press **Allow my devices** again, and turn the two checkboxes off and on. |
| "Another program is using port 53530" | Close that program and press **Try again**. |

## Development

You need the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0), and Python 3 for the tests. The only NuGet package is [QRCoder](https://github.com/codebude/QRCoder).

```powershell
git clone https://github.com/vangelistr/DropLane.git
cd DropLane
dotnet publish src/DropLane.csproj -c Release -o app
python tests/test_droplane.py app/DropLane.exe
```

The tests start the real program on `127.0.0.1` with its own temporary data, so they don't touch your settings or need a phone. Every push is built and tested [on GitHub](https://github.com/vangelistr/DropLane/actions). Pushing a tag such as `v1.0.1` also publishes a release with the ready-made programs.

The tests cover transfers both ways, a 150 MB upload, interrupted and resumed uploads, video previews, hostile file names, key checks and the pairing lock.

| Path | Contents |
|---|---|
| `src/Server.cs` | Web server, uploads, downloads, pairing |
| `src/Store.cs` | Files on offer, saving what arrives, safe names |
| `src/ShellThumbnail.cs` | Preview pictures for videos |
| `src/Net.cs` | Local address and firewall rule |
| `src/Shell.cs` | Start with Windows, *Send to* menu, single instance |
| `src/MainWindow.xaml` | The Windows window |
| `src/Web/` | The page Apple devices see |
| `tests/` | End-to-end tests |

## Contributing

Changes are welcome through pull requests. Only the owner can push to `main`.

1. Fork the repository and create a branch in your fork.
2. Make the change and run the tests.
3. Open a pull request against `main` and say what it changes and why.

## License

DropLane is available under the [MIT License](LICENSE). You may use, change and share it, including commercially, as long as you keep the copyright and license notice. It comes without warranty. By sending a pull request you agree that your change is under the same license.

DropLane uses [QRCoder](https://github.com/codebude/QRCoder) and [.NET](https://github.com/dotnet), which are also under the MIT License.

---

AirDrop, iPhone, iPad, Mac and Safari are trademarks of Apple Inc. DropLane is an independent project, not affiliated with Apple.
