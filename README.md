# ChestTracker Linux

Native Linux desktop app for tracking Fortnite chests, treasures, daily stats, and match history from `.replay` files — with a live dark dashboard, transparent click-through in-game overlay (Wayland + Xorg), system tray icon, and `.AppImage` packaging.

Built on the patched `Unreal.Core` and `FortniteReplayReader` libraries and chest-counting logic from [LED-N/Fortnite-ChestCounter](https://github.com/LED-N/Fortnite-ChestCounter).

## Quick Start on Arch Linux

### 1. Install dependencies
```bash
sudo pacman -S --needed git dotnet-sdk-10.0 aspnet-targeting-pack-10.0 cmake gcc pkgconf gtk3 webkit2gtk-4.1 gtk-layer-shell libayatana-appindicator libx11 libxext curl fuse2
```

### 2. Clone the repository
```bash
git clone https://github.com/Stilsky/ChestTrackerLinux.git
cd ChestTrackerLinux
```

### 3. Build the AppImage
```bash
chmod +x packaging/build-appimage.sh packaging/AppRun
./packaging/build-appimage.sh
```
This builds the self-contained `.NET` backend + native GTK3/WebKitGTK shell and outputs:
`dist/ChestTracker-x86_64.AppImage`

### 4. Run it
```bash
./dist/ChestTracker-x86_64.AppImage
```

## Replay Folder Configuration

By default, ChestTracker automatically checks common Linux Wine/Proton prefix paths, including:
```text
~/.local/share/com.epicgames.eglv2/compat/compatdata/Fortnite/pfx/drive_c/users/steamuser/AppData/Local/FortniteGame/Saved/Demos/
```
(as well as Heroic, Steam `compatdata`, Bottles, Lutris, and `~/.wine`).

You can also override the replay directory in any of three ways:
1. **CLI flag:**
   ```bash
   ./dist/ChestTracker-x86_64.AppImage --replay-dir /path/to/FortniteGame/Saved/Demos
   ```
2. **Environment variable:**
   ```bash
   FORTNITE_REPLAY_DIR=/path/to/FortniteGame/Saved/Demos ./dist/ChestTracker-x86_64.AppImage
   ```
3. **In-app Settings:** Click the **Settings** button in the dashboard (or via the system tray icon) to set and save it to `~/.config/chesttracker/config.json`.

> **Note:** Make sure **Record Replays** is enabled inside Fortnite (`Settings → Game → Replays → Record Replays`).

## System Tray & In-Game Overlay

- **Open Dashboard**: Opens the live stats dashboard (`http://127.0.0.1:17432`). Closing the window hides it to the tray.
- **Show Overlay**: Toggles the transparent in-game overlay (`/overlay`).
- **Lock Overlay (Click-Through)**:
  - **Locked (default)**: Mouse and keyboard input pass straight through to the game (Wayland `wlr-layer-shell` overlay layer with empty input region; Xorg ARGB window with `XShape` input passthrough).
  - **Unlocked**: Drag the overlay anywhere on screen to reposition it, then re-lock it from the tray.
- **Settings**: Opens the dashboard directly to the replay folder / profile settings modal.
- **Quit**: Stops the local backend cleanly and exits.
