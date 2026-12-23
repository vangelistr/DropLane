# DropLane: plan

## Goal
Move files, photos, text and links between this Windows PC and iPhone, iPad or Mac
with as few steps as AirDrop, and with nothing to install on the Apple device.

## Why it is not AirDrop itself
AirDrop runs over AWDL, a private Apple radio protocol that Windows Wi-Fi drivers do not offer.
- OpenDrop + OWL (open source) needs Linux or macOS and a card with monitor mode and frame injection.
- winawdl (Windows, pre-release) supports only the Realtek RTL8852CE and turns Wi-Fi off while in use.
- Most Windows PCs have a Wi-Fi card that neither supports.

DropLane uses the Wi-Fi network both devices are already on.

## Design
| Part | Choice | Reason |
|---|---|---|
| Windows app | .NET 9, WPF, tray icon | Drag and drop with real file paths, one program |
| Transfer | Built-in HTTP server, port 53530 | Every Apple device already has a client: Safari |
| Pairing | QR code holding a random 128-bit key | Scan once; other people on the Wi-Fi cannot get in |
| Share sheet | Apple Shortcuts posting to the same server | Gives a DropLane entry in the iPhone Share menu |
| Live updates | Server-sent events | New files appear on the phone without a refresh |

## Safety rules
- Listens only on this PC until the user presses "Allow my devices" (one admin prompt).
- The firewall rule covers this program, one port, and the local network only.
- Every request needs the key. "Disconnect all devices" replaces the key.
- Incoming names are cleaned, never overwrite a file, and never leave the DropLane folder.
- The phone sees only what was explicitly added, never the rest of the disk.
- Files are never opened automatically.
- Traffic is not encrypted (plain HTTP), so use it on trusted Wi-Fi only.

## Steps
1. Transfer server and file store
2. Phone page
3. Windows window, tray, single instance, "Send to" menu
4. Automated end-to-end test, then a visual check of both screens
