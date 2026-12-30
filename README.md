# Canoe Shelf

Put movies and shows into the Plex folders of another Windows PC, and move finished downloads that are already on that PC into Plex, without getting up. No cloud, no account, nothing to install: one small `.exe` on each PC, on the same network.

![Sending Movie Name.mp4 to the Movies folder of another PC](docs/sending.png)

## Why

I sit outside with my laptop, watching Plex on a projector. When I download a movie there, I don't want to walk back to the house with a USB stick just to put it into the main Plex folder. Plex plays what is in its folders, but gives you no simple way to put files there from another PC. So this does that one thing.

## Get it

1. Download `CanoeShelf.exe` from [Releases](../../releases/latest) on both PCs and open it.
2. Windows may say "Windows protected your PC", because the app is not signed. Choose **More info**, then **Run anyway**. Prefer not to? [Build it yourself](#build-and-test), it takes a few seconds.
3. When Windows asks about network access, choose **Allow**.

It needs Windows 10 (1903 or newer) or Windows 11, 64-bit, with Edge or Chrome for the window.

## Set up the PC with Plex

1. Click the PC's name at the bottom left.
2. Click **Add Plex folder** and pick your main Plex folder. The Movies and TV folders inside it are added for you. Folders with unusual names can be added one at a time.
3. Click **Add downloads folder** and pick where new downloads arrive.
4. Right-click the TV in the tray and turn on **Start with Windows**.

![The folders on the PC with Plex](docs/folders.png)

### Turn on these Plex settings, if they are not on already

Without them, Plex does not show new files until you refresh the library by hand. In Plex, open **Settings**, then **Library** under your server. Click **Show Advanced** if some are missing.

| Setting | Set it to |
|---|---|
| **Scan my library automatically** | On |
| **Run a partial scan when changes are detected** | On |
| **Scan my library periodically** | On, every 15 minutes. It catches what the automatic scan misses, which is common on network drives |

Then click **Save Changes**.

## Use it from your other PC

1. Click the Plex PC on the left, then **Connect**.
2. Both PCs show a code. If it is the same on both, click **Same** here and **Same, allow** there. This is needed only once.
3. Drop movies onto a folder.

![The Plex PC shows the code and asks whether to allow the other one](docs/allow.png)

To move something that was downloaded on the Plex PC, open its downloads tab, tick it and click **Move to Movies**. This also works when you are sitting at the Plex PC.

![Moving finished downloads into Movies or TV](docs/downloads.png)

If the other PC does not appear, use **Add by address** with the address at the bottom left of its window. Guest Wi-Fi often stops PCs from reaching each other.

## What happens to your files

- **Nothing is replaced.** If a folder is already there, new files are added to it, so new episodes join their season. If a file is already there it stays, and the new one gets a number.
- **Sending copies.** The original stays on the PC you sent it from.
- **Moving moves.** Between two drives, the file is copied first, and the original is removed only when the copy is complete.
- Unfinished files wait in a hidden `.canoe-incoming` folder and are removed if something fails.
- Downloads that are unfinished, or open in another program, cannot be moved, as far as the app can tell. A torrent that is still seeding stops when its files move.

## Privacy and security

- Files go directly between the two PCs over an encrypted connection (TLS 1.2). The app's own code contacts nothing on the internet. Its window runs in Edge or Chrome, which may make background connections of their own.
- Each PC has its own certificate, made on first start. Once you have compared the code, the other PC is recognised by that certificate, not by its name. After five tries that nobody answers, new PCs have to wait ten minutes, so nobody can start over until the codes happen to match.
- A PC you allow can see what is in the folders you added, add files to the Plex folders, and move downloads there. It cannot reach any other folder. To take this back, open **Allowed PCs** and click **Remove**.
- **While it runs, the app announces your PC's name to the local network**, so the other PC can find it. On public Wi-Fi, quit it from the tray.
- Settings are in `%LOCALAPPDATA%\CanoeShelf`. Delete that folder to forget everything.

It has not been audited by anyone independent.

## How it works

| File | Role |
|---|---|
| `src/Program.cs` | start, tray icon, the window (Edge in app mode) and the local API it talks to |
| `src/Peers.cs` | finding PCs (UDP 48133), choosing the fastest link, connecting (TCP 48134) |
| `src/Shelves.cs` | the folders, what is in them, moving, and allowing a PC |
| `src/Transfers.cs` | sending and receiving: chunks of up to 8 MB on four connections, resent if a connection drops |
| `src/Common.cs` | settings, this PC's identity, encrypted messages, the code, file name checks |
| `ui/` | the window |

## Build and test

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This uses the C# compiler that is part of Windows and writes `dist\CanoeShelf.exe`.

`node test/run.js` runs copies of the app on one PC, and sends and moves real files between them. It needs Node.js 18 or newer and Git for Windows, and uses a spare drive letter while it runs.

## Licence and credits

The code is under the [MIT License](LICENSE). The font is [Inter](https://rsms.me/inter/), under the SIL Open Font License: `ui/Inter-OFL.txt`. Names and addresses in the pictures are made up.

Canoe Shelf is not made by, or connected to, Plex.
