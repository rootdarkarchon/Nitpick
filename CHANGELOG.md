# Changelog

## 0.13.1

- Fixed: with an AMD Radeon RX 7000 graphics card, most regions and ultrawide screens could not be exported, because the card encodes AV1 only in some sizes. Nitpick now adds narrow black bars to the others. Some players hide the bars.
- Fixed: with an AMD graphics card, clips exported in H.264 played their frames in the wrong order.

## 0.13.0

- The region selection appears about twice as fast after you press the hotkey, and three times as fast for the first screenshot after Nitpick starts.
- Screenshots are saved faster, above all large ones. A 4K screenshot of an HDR game takes about 0.25 seconds instead of 2.
- Nitpick needs less memory while it takes a screenshot, and keeps less after large screenshots without HDR content. While it waits for the first screenshot, it needs about 20 MB more than before.
- A recording is ready sooner after you stop it.
- The download is about half as large.

## 0.12.3

- Fixed: moving the mouse in the screenshot editor and playing a clip in the clip editor could turn on variable refresh rate, which made some monitors flicker.

## 0.12.2

- The clip editor needs about half as much graphics memory. A list next to the zoom sets the preview to 100%, 50%, 33%, or 25% of the resolution, which saves more. Exports and **Edit this frame** always use the full resolution.
- Fixed: Hindsight and recordings kept about 300 MB of graphics memory (in 4K HDR) each time they stopped, also when Hindsight paused because you left the game. It could add up to more than 1 GB and slow down games that need a lot of graphics memory.

## 0.12.1

- The question before the editor deletes a screenshot has a **Don't ask again** checkbox. **Settings > Screenshots > Ask before deleting a screenshot** turns the question back on.

## 0.12.0

- You can turn off saving under **Settings > Screenshots > Save screenshots automatically**. Screenshots are then copied and can be opened in the editor, but they get a file only when you save them there.
- The editor can delete a screenshot. It asks first. The files go to the recycle bin, if Windows uses one for that drive.
- Delete, copy, and save in the editor are buttons with icons.
- Esc closes the editor when there is nothing else to cancel.

## 0.11.1

- Tooltips stay open when you press PrtScn with **Work over administrator windows** turned on. This needs an update of the helper, which Nitpick offers after it starts.

## 0.11.0

- Screenshots are saved as nearly lossless PNG by default. Colors look like the original, where the earlier compressed PNG had only 256 of them. Files with photos or games are larger than before, but smaller than lossless PNG. If you used the compressed PNG, Nitpick switches to the new format by itself.

## 0.10.2

- Hindsight no longer starts twice for the same game at rare moments, which made Nitpick hang.

## 0.10.1

- Recordings open on PCs without the "HEVC Video Extensions" from the Microsoft Store. Nitpick then records in AV1, or in H.264 if the graphics card cannot encode AV1. H.264 recordings do not keep HDR.
- If Windows cannot play a recording, the clip editor names the extension that is missing.

## 0.10.0

- Nitpick speaks German and Korean. It follows the language of Windows, and you can choose another one under **Settings > General > Language**.
- The rectangle tool also draws ellipses. The bar below the toolbar switches between them.
- The editor can open after each screenshot in fullscreen games, too. The setting is under **Settings > Screenshots**.
- Selecting a region no longer turns on variable refresh rate, which could make the monitor flicker.
- The settings can install a new version, not only find it.

## 0.9.1

- Checking for updates also works in networks that many people share, where GitHub limits how often it can be asked.

## 0.9.0

The first release.

- **Screenshots**: capture a region, a window, or a whole screen, in SDR and HDR. Edit them with drawings, text, and censoring.
- **Clips**: record a region or a monitor with sound. Trim, crop, and export recordings in the clip editor, which has a tab for each one. Presets keep files below an upload limit.
- **Hindsight**: keep the last moments of a game and save them with `Alt+F10`, for every game or a single one.
- **Games**: capture games without interrupting them, with a folder for each game.
- **Updates**: Nitpick tells you when there is a new version and installs it when you agree. It can also do that by itself while you are away.
