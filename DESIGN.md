# Nitpick design

Nitpick is a Windows 11 screenshot tool for PCs that mix HDR and SDR monitors. This document records its behavior, architecture, and measurements. The [README](README.md) explains how to install and use it. Items marked **(prototype)** are unverified and can still change.

## Scope

Nitpick includes:

- Region, full-screen, and active-window screenshots.
- Tonemapped SDR files, plus PQ PNG files for HDR content.
- Automatic save, clipboard copy, sound, and notification.
- An annotation editor.
- Video recordings of games and regions, with a clip editor that trims, crops, and compresses them.

Scrolling capture, OCR, uploads, a gallery, and annotation on the region overlay are out of scope.

## Capture behavior

| Key | Desktop | Fullscreen game |
| --- | --- | --- |
| PrtScn | Select a region | Capture the game's monitor |
| Ctrl+Shift+PrtScn | Capture the monitor under the cursor | Select a region |
| Alt+PrtScn | Capture the active window | Capture the active window |
| Ctrl+Alt+PrtScn | Record a region, or stop recording | Record the game's monitor, or stop recording |

- All hotkeys can be changed. "Edit last capture" and "Repeat last region" have their own hotkeys, unassigned by default.
- The swap in fullscreen games can be turned off. PrtScn then selects a region there too, and Ctrl+Shift+PrtScn captures the game's monitor.
- In a fullscreen game, Shift+PrtScn and Ctrl+PrtScn act like PrtScn, because games use those modifiers for movement.
- The first start checks whether Windows sends PrtScn to Snipping Tool and offers to turn that off. The settings window can switch it back. A successful `RegisterHotKey` call does not prove that the key works.
- While an administrator window has the focus, Windows does not pass PrtScn on to Nitpick. Ctrl+Alt+F9 still worked in a test. An optional helper fixes PrtScn, see below.
- Region mode captures all monitors first, then shows the frozen image for selection. Esc or a right-click cancels. Losing focus does not cancel.
- The frozen images stay on the graphics card, and only the selected area is copied to main memory.
- Three seconds after the start, Nitpick runs the capture path once without showing anything, so the first capture does not wait for Direct2D and other libraries to load. This waits while a fullscreen game has the focus.
- A delay timer and cursor capture are optional. The cursor is off by default.
- A setting opens every screenshot in the editor instead of showing a notification. In fullscreen games the notification stays, because the editor takes the focus from the game. A second setting opens it there, too.

### Hotkeys over administrator windows

- `Nitpick.Helper.exe` runs a keyboard hook with administrator rights, because such a hook still sees the keys. Nitpick itself stays a normal program. The approach comes from [Mellowcap](https://github.com/isbeorn/mellowcap).
- A switch in the settings installs it. Windows asks for permission once, and a scheduled task then starts the helper at every sign-in.
- Nitpick publishes its hotkeys as properties of its hidden window. The helper looks up each pressed combination there and posts `WM_HOTKEY`. It hides the key from everything else, so a press never counts twice.
- To let Nitpick show its overlay in front, the helper must be the source of the last input. It sends an empty mouse event, because many apps close their tooltip at any key. With Alt or the Windows key it sends an unassigned key instead, which keeps their menus closed.
- An elevated process must not help other programs gain rights. The helper is therefore installed in Program Files, reads no files or settings while it runs, and is native code, because environment variables can load foreign code into a .NET process. It reports only shortcuts, never keys that are needed for typing.

### Fullscreen and game detection

Detection runs only when a capture hotkey is pressed. There is no background watcher.

1. **Fullscreen**: the foreground window covers its whole monitor and is not a shell or cloaked window.
2. **Game**: check user overrides by full executable path, then Steam, Epic, GOG, and Xbox. Then check the list Windows keeps of recognized games, and finally look for game engine files. A fullscreen browser is not a game.
3. **Game name**: use the override, launcher name, product name, or executable name, in that order.

Overrides use the full path because two installs can share an executable name, such as live Tarkov and SPT.

## Color pipeline

Each monitor is captured as linear FP16 scRGB with its HDR state, SDR white level, bounds, and rotation. The captures are combined into one master image:

- SDR white is 1.0 on every monitor. HDR monitor pixels are divided by `sdr_white_nits / 80`.
- Coordinates are physical pixels. Nothing is resampled across monitors with different scaling.
- Areas inside a region that no monitor covers are transparent in PNG and filled in JPG.

### SDR output

One tone curve applies to the whole image. Per-monitor curves would create a visible seam.

- **Exact**, the desktop default: values up to SDR white are unchanged. Brighter values roll off to white with their hue preserved.
- **Balanced**, the game default: the BT.2390 roll-off. It adapts to the image's peak, so mild HDR scenes change little.
- **Soft**: a shoulder that starts at half of SDR white. It compresses the most and dims whites the most.

In every curve, colors whiten according to their luminance, so saturated colors such as a red HUD stay saturated.

Settings hold one curve for the desktop and one for games, and each game can override it. The editor can switch the curve and adjust exposure for a single image while it is open.

### PQ output

- PNG with BT.2020 primaries and PQ transfer, tagged with `cICP`.
- Values have 12-bit precision. PNG only offers 8 or 16 bits, so they are stored as 16-bit with the lowest 4 bits zero, which compresses about a third smaller. One 12-bit step is below the visible threshold.
- HDR monitor pixels keep their absolute brightness.
- SDR monitor white is placed at the HDR monitor's SDR white level, so both halves match.
- By default the file is written only if a pixel exceeds SDR white or the sRGB gamut. Settings also offer "always" and "never".

## Files

- **Base folders**: configurable, by default `Pictures\Nitpick` for screenshots and `Videos\Nitpick` for exported clips.
- **Game subfolders**: optional, on by default. When off, every capture goes in the base folder.
- **File name**: configurable pattern, default `2026-12-21_22-40-15.png`, with `_hdr` added for the PQ file. Name collisions get a numeric suffix.
- **SDR format**: nearly lossless PNG by default. Each color channel can be off by up to 2 of 255, which made a varied 4K desktop about a third smaller. The insides of flat areas and transparency stay exact. Images with up to 256 colors are stored with a palette instead, which changes nothing. Lossless PNG and JPG are optional. Each JPG overwrite loses quality.
- The clipboard is always lossless, and the PQ file always keeps its full precision. Settings that name the earlier 256-color PNG load as nearly lossless PNG.
- Files are written to a temporary file and then renamed, so a crash cannot leave a partial image.
- **Automatic save**: can be turned off. A capture then goes to the clipboard and the editor, and nothing is written to the drive, not even the picture for the notification. Saving in the editor picks the file name.

## Clipboard

- The clipboard receives the SDR image. "Copy HDR" is a separate command, because some apps show PQ PNG files with wrong colors.
- A capture is copied before its files are encoded. The clipboard PNG uses fast compression and the saved file uses better compression.
- Each completed edit in the editor replaces the clipboard contents. Saving is not required. Drawing, moving, or resizing an object counts as one edit, on release. Text counts when text entry ends.
- The copy is made after a short pause, or at once when the user switches to another app, so it never interrupts drawing.
- Undo and redo also update the clipboard.
- The Copy button and Ctrl+C copy the finished image again, for when something else was copied in between.
- Automatic copies and in-progress edits are excluded from clipboard history and cloud sync. This keeps uncensored images and intermediate steps out of Win+V. Copies made on save, with the Copy button, or with Ctrl+C are allowed in history.

## Notifications

- A toast shows the thumbnail. Clicking it opens the editor. Buttons offer "Show in folder" and "Delete". For a capture that is not saved, the toast has only text.
- A sound confirms the capture, because Windows can hide toasts during games. Nitpick ships its own sound, because Windows system sounds are silent when the sound scheme is "No Sounds". Any other WAV file can be chosen. `Assets\CREDITS.txt` names the author of the default sound.
- A previous toast is dismissed before the next capture, so it does not appear in the image. Windows needs up to 35 ms to remove one, and longer while it is still sliding in, so the capture waits 100 ms, or 300 ms within two seconds of the toast.
- The tray menu is drawn in the colors of the editor. It uses Windows Forms, so it opens without starting the editor thread. It also has "Edit last capture" and opens the folders for screenshots and videos.

## Settings

- The tray menu opens a settings window with pages for general settings, screenshots, recording, games, and hotkeys. Every change is saved and applied at once, and a change that cannot work is refused with the reason.
- Hotkeys are set by pressing them. A plain letter or navigation key is refused, because it would stop working in every other app.
- Single games can have their own name and tone curve, and an app can be marked as a game or not a game. Games are added from a list of open apps or by choosing the executable.
- Settings are stored in `settings.json`, which can also be edited by hand.

## Editor

- **Tools**: select, pencil, marker, arrow, rectangle, text, numbered items, censor, and crop.
- The editor opens with the last used drawing tool. The first time, that is the pencil.
- The toolbar holds the tools and colors. Options of the current tool, such as size, font, and fill, are in a small bar that floats below it. The bar is hidden when there is nothing to set, as with the select tool.
- The rectangle tool draws rectangles or ellipses. The options bar switches between them, for the selected shape or the next one.
- Both have an outline color and an optional fill color. The options bar shows the two colors, and swatches change the one that is active there.
- Buttons show the capture in its folder and open the settings window.
- **Censor**: solid fill by default. Pixelate and blur are available, but they can sometimes be reversed.

### Editable objects

The captured image never changes while the editor is open. Each annotation is a separate vector object drawn on top of it:

- Every object can be selected, moved, restyled, reordered, duplicated, and deleted at any time.
- Arrows have draggable endpoints. Rectangles, ellipses, markers, and censor areas have resize handles. Text can be retyped.
- Numbered items renumber automatically when one is removed. Click to place a number, drag to add a pointer, and type to add a caption.
- A pencil stroke is stored as points and drawn as a smoothed path. It is moved, scaled, and restyled as a whole; individual points are not editable.
- A crop can be adjusted until it is applied with the button or Enter. Esc cancels it. Choosing another tool, copying, or saving applies it too. Hidden areas can be restored later.
- Censor areas read from the captured image, so moving one reveals what it covered.

### Drawing and selecting

- A tool stays active after drawing. A new shape, text, or number shows its handles for immediate adjustment.
- With a drawing tool, dragging draws a new object, even when it starts on another one. This makes it easy to put shapes on top of each other.
- To move an object without changing the tool, click it first and then drag it. Handles that are visible can be dragged at once. The text tool moves existing text directly.
- The pencil and marker always draw, and show no handles afterwards. Holding Ctrl temporarily switches to the select tool.
- Holding Shift draws a straight pencil or marker line.
- Ctrl+C always copies the finished image. Ctrl+D duplicates the selected object.
- The canvas previews the SDR result by default, because that is what gets pasted. On an HDR monitor it can switch to the PQ result.

### Zoom

- The editor opens in fit mode: the whole image is visible, scaled down if needed but never above 100%.
- Fit mode recalculates continuously while the window is resized, when it moves to another monitor, and after a crop is applied.
- Zooming manually leaves fit mode. The chosen level then stays fixed during resizing, and the center of the view stays in place.
- Ctrl+wheel zooms toward the cursor. Ctrl+0 returns to fit mode, and Ctrl+1 sets 100%. Dragging with the middle mouse button pans.
- The current zoom level is always visible. Clicking it lists fit mode and preset levels.
- 100% means one image pixel per physical screen pixel, regardless of Windows display scaling.
- Handles and their grab areas keep the same on-screen size at every zoom level. Annotation sizes are in image pixels, so zooming never changes the saved result.
- The editor window's first size follows the image, limited to the monitor's work area.

### Color and size

Color and size work the same way for every tool that uses them:

- The color swatches are always on screen, and the size slider is visible for every tool that has a size. Neither is ever inside a menu or flyout.
- Keys 1 to 8 pick a swatch. The mouse wheel changes the size. Ctrl+wheel zooms.
- Right-clicking the canvas opens the same colors and sizes at the cursor.
- The cursor shows the current color and actual size before drawing.
- Swatches are editable. The last three picked or typed colors appear next to them.
- The eyedropper can be dragged from its button onto the image, or clicked and then used with a second click. A magnifier shows the pixels around the cursor and the color that will be picked.
- The size can be typed as a number. For text it is the font size, and text also has a font and a bold option. While text is being typed, color, size, and font change that text.
- Each tool remembers its last color and size, including after a restart. The first size follows the captured monitor's scaling.
- Otherwise, changes apply to the next object. If an object was explicitly selected by clicking it, changes apply to that object instead and leave the tool's settings alone.

The layout and look will be refined through daily use.

### Shortcuts

| Key | Action |
| --- | --- |
| V, P, M, A, R, T, N, X, C | Select, pencil, marker, arrow, rectangle or ellipse, text, number, censor, crop |
| 1 to 8 | Pick a swatch |
| I | Pick a color from the image |
| Mouse wheel, `[` and `]` | Change the size |
| Shift while drawing | Straight line, square, or 45 degree steps |
| Ctrl while clicking | Select instead of draw |
| Ctrl+Z, Ctrl+Y | Undo, redo |
| Ctrl+S, Ctrl+C | Save, copy the finished image |
| Ctrl+D, Delete | Duplicate, delete the selected object |
| Arrow keys | Move the selected object by 1 pixel, or 10 with Shift |
| Page Up, Page Down | Bring forward, send backward |
| Enter | Apply the crop |
| Esc | Finish typing, cancel the crop, or clear the selection. Without any of these, close the editor |
| Ctrl+wheel, Ctrl+0, Ctrl+1 | Zoom, fit, 100% |

Right-clicking a swatch stores the current color in it. While text or a caption is being typed, letters go to the text; Esc or a click elsewhere finishes it.

### Saving

- Saving overwrites the original SDR and PQ files. No unedited copy is kept.
- Objects stay editable after saving, and undo still works, until the editor closes. Closing makes the last saved result permanent.
- Closing with unsaved edits asks first. A capture that was never saved closes without a question if it has no edits.
- Deleting asks first, unless the user turned that off in the question or the settings. It moves the files to the recycle bin, and closes the editor. Windows deletes them for good if the recycle bin is turned off or the drive has none, so the question does not promise it. It is not available for a capture without files.
- Each capture opens in its own editor window.
- Annotations and censoring apply to the SDR file, the PQ file, and the clipboard.
- If an edit removes all HDR content, saving also removes the PQ file, unless PQ output is set to "always".

## Architecture

- **Runtime**: C# on .NET 11. Tiered compilation is off: a capture runs few methods over millions of pixels, and their unoptimized first versions made the first 4K HDR capture take 14 seconds of CPU time instead of 1. Starting takes about 90 ms longer.
- **Windows Runtime**: `Nitpick.WinRT` generates only the types Nitpick uses, because the full projection was 27 of the app's 31 MB. A new API needs its types added there; the build names the missing ones.
- **Tray app**: Windows Forms for the message loop, tray icon, and overlay windows. The settings window uses WPF, like the editor.
- **Editor UI**: WPF with its Windows 11 theme, on a thread of its own. It is part of .NET, so it adds no dependency or packaging step, unlike WinUI 3. WPF cannot display HDR, so the canvas is a native child window with Direct2D on an FP16 swap chain, like the region overlay.
- **Canvas timing**: the canvas draws at most one frame per monitor refresh, always from the newest input. Redraws must not use a WPF priority of `Input` or lower, because WPF holds that work back while mouse messages arrive, which stalls drawing during every stroke.
- **Annotation rendering**: annotations are drawn in linear light over either the tone-mapped image or the HDR original. The canvas, SDR file, PQ file, and clipboard share this code, so they match. Annotation colors are exact in SDR and relative to SDR white in PQ.
- **Overlay**: one window per monitor, because monitors differ in HDR state and scaling.
- **Capture API**: screenshots start Desktop Duplication and Windows.Graphics.Capture together, and each monitor uses the first picture. Duplication is faster, but delivers nothing while the screen does not change. It leaves out the cursor, so Nitpick draws it. If Windows has already drawn the cursor into the picture, the other API is used. If all monitors are black, each one is captured again with the API it did not use. Whether that helps with exclusive fullscreen games is still open **(prototype)**. Recordings use Windows.Graphics.Capture.
- **PNG encoding**: rows are filtered and compressed in blocks of about 1 MB on up to eight threads, which form one zlib stream. Files are about 0.1% larger than with one thread. The first row of a nearly lossless block uses no filter that refers to the row above, because another thread decides how that row decodes.
- **Memory**: the last capture stays available for the editor. Without HDR content only its lossless PNG is kept, which the editor decodes. With HDR content the full image is kept, 63 MB in 4K.
- **No injection**: Nitpick never hooks or injects into games, because of anti-cheat software.

Known limits:

- The region overlay goes through the desktop compositor. Drawn directly to the screen, a window that covers a monitor turns on variable refresh rate, and OLED monitors flicker when the rate follows the mouse. The canvases of both editors do the same.
- Open Start menus and notification panels stay above the region overlay, because Windows places them in a higher layer.
- Exclusive fullscreen capture is best effort. Nitpick retries a black frame with the other API and warns if it stays black. It cannot detect a stale frame yet.
- Overlays such as RTSS appear in captures.
- DRM-protected windows are black.
- Region mode takes focus from a game, which can pause or minimize it.
- Only the most recent capture can be opened in the editor, and only until Nitpick exits. Earlier editor windows stay open.
- If the graphics driver restarts while an editor is open, that editor has to be reopened.

## Video

A recording is first written as a high-quality master and encoded for sharing only on export. Trim, crop, and compression therefore never need decisions before recording, and the export can choose one fixed tone curve for the whole clip. A curve that adapts to each frame would flicker.

### Recording

- One hotkey starts and stops. Region selection and game detection work as for screenshots. The tray menu can also record a whole screen, and a click on the tray icon stops.
- A recording covers one monitor or a region within one monitor, at 30 or 60 fps. Regions smaller than 192 x 128 pixels grow to that size, because encoders need it.
- On the desktop, a thin frame and a bar with the time and a stop button show what is recorded. They do not appear in recordings or screenshots.
- In a fullscreen game, only a small timer appears in the upper right corner. Clicks go through it, it is not recorded, and a setting turns it off. The capture sound also confirms start and stop.
- A recording ends by itself after 5 minutes, so none is forgotten. The limit can be changed or turned off.
- It also ends when the recorded game closes, the monitor changes its resolution, or the drive has less than 1 GB left.
- **Sound**: the game only, all sounds, or none. The microphone is separate and off by default. Recordings of the desktop use all sounds, because they belong to no single app.
- **Master**: MP4 with HEVC, 10-bit PQ on an HDR monitor and 8-bit on an SDR monitor. The driver of the graphics card encodes HEVC, but Windows decodes it only with an extension that the Microsoft Store sells and only some PCs come with. Without it, masters use AV1 if the PC can encode it in the size of the recording and decode it, and otherwise H.264. H.264 cannot store HDR, so the recorder tone maps it with the curve of the game or the desktop. Hardware encoders limit H.264 to 4K at 60 fps. Larger recordings stay HEVC, and the clip editor names the missing extension. 4K at 60 fps uses 80 Mbit/s, about 600 MB per minute. Smaller sizes use proportionally less.
- **Frame timing**: every screen frame carries the time it was shown, and each video frame takes the one that fits its place best. Taking whatever is on screen at fixed moments would repeat and skip frames.

### Clip editor

- One window has a tab for each recording that is waiting. It opens when a recording stops, or when the game closes if a fullscreen game had the focus. Until then, a notification opens it. The tray menu opens it at any time.
- While it is open, new recordings become new tabs. During a game, this does not change the selected tab or take the focus.
- Only the selected tab uses the GPU and has its file open. The others keep their edits and position. Exports continue in the background, and their tabs show the progress.
- **Graphics memory**: games slow down when the graphics card runs out of it, and the editor can be open next to one. Timeline pictures and the search for the brightest spot use a decoder of their own, which closes two seconds after its work is done. The user can also reduce the resolution of the preview. The decoder itself always needs the full size, about 200 MB in 4K.
- It has a timeline with trim handles, playback, single-frame steps, crop, and mute.
- Export uses a preset: size limit or quality, codec, highest resolution, and frame rate. A few presets are included, and users can add their own. The window shows the resulting resolution and size before exporting.
- Copying exports the clip and puts the file on the clipboard.
- The current frame can be opened in the screenshot editor.
- Playback and scrubbing show the SDR result. On an HDR monitor, a button shows the HDR original.
- Edits can be undone. Nothing changes the master.
- A size limit is a promise: if a file comes out too large, it is encoded again with fewer bits. When the bits do not suffice for the resolution, the picture gets smaller, down to 720p at 60 fps, before the frame rate halves.
- Exports use the same names and game subfolders as screenshots, in the videos folder.
- Masters are temporary and stored in `Scratch` in the videos folder. What Nitpick knows about them stays in its data folder, so they are still found after the videos folder was changed. Closing a tab deletes its master and asks first if the clip was never exported.
- Closing the window asks nothing: it deletes the masters of exported clips and hides the rest, which come back as tabs, also after a restart. Edits stay until Nitpick exits, which asks first if they would be lost.

### Hindsight

Hindsight is instant replay: it keeps the last moments of a fullscreen game and saves them on request.

- It is off by default, because it needs memory and records without a separate command. A setting turns it on for every game. The tray menu does the opposite of the setting for one game, and the exception ends when that game closes.
- It records only while a fullscreen game has the focus. Switching windows pauses it at once, so a replay does not show the desktop. What was kept stays available, and later frames of the same game are joined to it. One minute after the game has closed, it is dropped.
- A normal recording pauses it, because both would encode the same picture.
- Instant Replay of the NVIDIA and AMD software pauses it for the same reason, and gets the key. Neither vendor documents how to ask for the state. For NVIDIA, a registry value under `NVSPCAPS` that several other tools rely on tells it; for AMD, `InstantReplayEnabled` under `AMD\DVR`. Both only count while the vendor's process runs. A notification, the tray menu, and the settings tell why Hindsight is paused.
- There is no permanent sign over the game: it could burn into OLED screens and would stay in view for hours. A short message appears when Hindsight starts and after saving. It is not recorded and can be turned off.
- A replay becomes a master like any other recording. It starts with a key frame, so it can be up to half a second longer than the chosen length.
- **Memory instead of files**: writing 600 MB per minute all the time would wear out the drive. The encoder's output stays in memory, and saving copies it into an MP4 file without encoding it again. Sound is kept uncompressed and encoded while saving.
- The buffer uses native memory in chunks that are reused, because .NET's garbage collector would stop the capture for large arrays. Saving keeps its chunks from being reused, so recording continues meanwhile.
- A file has a single format. When the resolution, HDR, or the frame rate changes, older content is dropped.

### Formats

- Shared clips are MP4 with AV1 if the graphics card can encode it, because it is the sharpest at the same size and can keep HDR. Without it, clips use H.264, or HEVC to keep HDR. A preset can also ask for one codec. The included H.264 preset is for devices that cannot play AV1.
- **AV1 on AMD**: the Radeon RX 7000 series encodes AV1 only in multiples of 64 by 16 pixels, and 1920 x 1080 with two black rows added. Other sizes get black bars. The encoder accepts every size and then refuses the frames, so Nitpick finds out by encoding a frame in an odd size. If the encoder refuses it, the driver's answer for Direct3D 12 tells which multiples it needs, and a second frame confirms them. Media Foundation has no such question. The check runs once in the background when the clip editor opens or, on PCs that cannot store recordings as HEVC, before a recording starts. A frame can also fail for another reason, such as a full drive. Without a confirmed answer, Nitpick uses multiples of 64 by 16 and checks again at the next of these occasions.
- **Black bars**: a picture in another size is put in the middle of the next larger size the card encodes, such as 1664 x 1392 for 1656 x 1388. The bars are at most 63 pixels in total across and 15 down. They take next to no space, so clips get the same codec, resolution and frame rate as on other cards. The file says which part to show (`clap`), and Media Foundation and FFmpeg follow it. Chromium, Firefox and VLC 3 show the bars, so the clip editor says when an export gets them. It adds that once the check is done instead of waiting for it. AV1 itself has no field for cropping, and WebM's `PixelCrop` only helps in Firefox and FFmpeg. The alternatives were H.264, which needs more bits, and stretching the picture to a size close by.
- Encoding uses the encoders that Windows provides, on the graphics card that captures. The prototype showed that they store HDR correctly, so ffmpeg is not needed.
- GIF export and a separate microphone track come later.

## Prototype

The prototype is `tools/Nitpick.Prototype`, a command-line tool plus test windows that draw known colors on the monitors. Run it without arguments for its commands. It saves raw FP16 captures, so curves can be compared again without a new capture.

Results on Windows 11 26H2 with one HDR monitor (SDR white 200 nits) and one rotated SDR monitor. Both capture APIs gave the same answers:

| Question | Result |
| --- | --- |
| Do all 256 SDR levels survive capture unchanged? | Yes, every tested pixel on both monitors, in gray, red, green, and blue |
| Does a window spanning both monitors show a seam? | No in SDR. In PQ the halves differ by less than 0.5 nits, about one 12-bit step |
| Do decoded PQ values match the known brightness? | Yes, within 0.1% from 50 to 1500 nits, including a color outside sRGB |
| Is the rotated monitor upright? | Yes |
| Can an unpackaged app hide the capture border? | Yes, so packaging is optional |
| What do real games return? | One borderless HDR game was captured correctly. Exclusive fullscreen is not tested yet |
| Which highlight curve looks best? | Too close to call in one game scene, so it is a setting. Balanced is the game default |

In that scene, 1.6% of pixels were brighter than SDR white. Balanced kept about as much highlight detail as Soft while visibly changing 2% of pixels instead of 6%. A shoulder starting at 0.75 kept the least detail and was dropped.

Screenshots are tone mapped on the CPU, which takes too long for video. Recordings are converted on the GPU.

### Video results

Measured on the same PC with an RTX 4090 and a 120 Hz HDR monitor. The `motion` command acts as a fullscreen HDR game and draws a clock into the picture, so every recorded frame can be checked. Files were decoded with ffmpeg.

| Question | Result |
| --- | --- |
| Does the encoder keep HDR brightness? | Yes, within 0.5% from 50 to 1500 nits, including a color outside sRGB. The file is tagged as BT.2020 PQ. AV1 needs its 10-bit profile set, or the encoder accepts the format and then refuses the frames |
| Are SDR colors correct? | Yes, within 2 of 255 for all gray, red, green, and blue levels |
| Are frames dropped in 4K at 60 fps? | No, in every run, including one of 60 seconds |
| Is motion even? | Yes for games locked to 60 or 120 fps, at 30 and 60 fps. A game with uneven frame times gives repeated frames when it holds a picture longer than one video frame |
| What does recording cost a game? | About 4% of the frame rate when the GPU is the limit, nothing visible when the game is locked to 60 or 120 fps |
| What does Hindsight cost a game? | About 7% of the frame rate when the GPU is the limit (68 to 63 fps), nothing visible when the game is locked to 120 fps. Saving causes no slow frames |
| Does Hindsight keep the desktop out of replays? | Yes. After switching to another window and back, none of the frames showed that window |
| What does the timer over a game cost? | Nothing measurable. A 120 fps test scene kept its frame times |
| How fast are exports? | A noisy 60-second 4K HDR clip takes 13 seconds for 20 MB (H.264, 720p60) and 53 seconds in 4K |
| Do exports respect size limits? | Yes, with noise and with game footage. 30 seconds of Tarkov became 19.8 MB at 900p60, and 17.0 MB at 1080p60 with AV1 |
| Does the GPU tone map like the CPU? | Yes, within one 8-bit step |
| How fast is seeking? | 70 ms on average to any frame of a 4K60 clip, 17 ms while scrubbing forward |
| Do sound and picture stay together? | Yes, no drift over 60 seconds. Sound of a single app works |

At the end of a recording, Nitpick waits until every sound source has delivered up to the last picture: at most 100 ms for a source that is silent, and 300 ms for one that is behind.

Still open:

- Variable refresh rate and exclusive fullscreen. One borderless game, Tarkov, was recorded for a minute without dropped frames or noticeable stutter.
- Intel graphics cards, and AMD cards other than the RX 7900 XTX. With that one, exports were tested but not recording games.
- B-frames. NVIDIA's Windows encoders refuse them. AMD's H.264 encoder writes them, but without the order they are shown in, so H.264 exports do not ask for them.
- Losing a sound device during a recording.
- If Nitpick crashes while recording, the unfinished file cannot be played. Fragmented MP4 would fix that, but the Windows writer for it does not accept HEVC.
- Starting takes about 0.3 seconds until the first frame is recorded.

## Benchmark

`tools/Nitpick.Benchmark` compares builds of Nitpick, and Mellowcap, from outside. It presses the real hotkeys, drags with the mouse, and watches the screen, the clipboard, and the files. A time only counts if the picture is correct. It takes over the PC while it runs and stops at any real input. Run it with `--help` for its options.

Medians of 7 or 8 captures on the PC from above, except that the first capture after the start has only 1 or 2 per picture. "Saved" counts from releasing the mouse button until all files are complete.

| | 0.12.3 | 0.13.0 | Mellowcap 5e2b464 |
| --- | --- | --- | --- |
| Hotkey to selection | 119 to 142 ms | 56 to 66 ms | 60 to 69 ms |
| The same, first capture after the start | 228 to 272 ms | 64 to 80 ms | 65 to 72 ms |
| Region of 1200 x 800 saved | 118 ms | 84 ms | 62 ms |
| 4K desktop saved | 348 ms | 126 ms | 104 ms |
| 4K HDR test picture saved | 509 ms | 142 ms | 175 ms |
| 4K HDR game saved | 1968 ms | 252 ms | 554 ms |
| CPU time for the 4K HDR game | 5.2 s | 3.1 s | 4.4 s |
| Private memory: idle | 125 MB | 144 MB | 116 MB |
| Private memory: 10 seconds after a 4K desktop capture | 272 MB | 207 MB | 160 MB |
| Private memory: 10 seconds after a 4K HDR game capture | 277 MB | 288 MB | 169 MB |
| Recording ready after stopping, with sound playing | 330 ms | 42 ms | 56 ms |
| Recording ready after stopping, without sound playing | 327 ms | 151 ms | 80 ms |

Mellowcap saves lossless PNG and Nitpick nearly lossless PNG, so the times to save do not compare the same work. The measured build waited 100 ms for every toast. One of its 48 captures right after another one showed the toast, which led to the longer wait above.

## Texts

All visible texts are in one `Strings.resx` per project. A source generator turns them into members, so a missing text or placeholder does not compile. A translation is one more file, such as `Strings.de.resx`. Texts that a translation lacks appear in English, and a test finds them.

- Nitpick follows the display language of Windows. `language` in the settings overrides it from the next start, because open windows keep their texts.
- Settings store identifiers, never visible texts. The built-in export presets are the exception: they are stored under their English names, and `PresetNames` translates them for display.
- Hotkeys are stored as `Ctrl+PrintScreen` in every language. Only `Hotkey.DisplayText` is translated.
- Dates and numbers follow the region set in Windows, not the language of the texts.

## Distribution

Nothing may depend on one PC's paths or monitors. Packaging as MSIX is not required for capture.

- **Version**: the git tag is the only source. A tag such as `v1.2.3` makes GitHub build, test, and publish that version. Builds between tags are development versions of the next one, so the app offers them the finished release.
- **Installer and updates**: [Velopack](https://velopack.io) builds the installer and replaces the app. A mistake in an updater cannot be fixed by an update, so Nitpick uses a proven one instead of its own.
- **Folders**: updates and the uninstaller own the program folder, `%LOCALAPPDATA%\Nitpick.App` by default. Settings stay in `%LOCALAPPDATA%\Nitpick`. The two must never be the same folder, because uninstalling would delete the settings.
- **Asking**: a new version is offered, not forced. Nothing appears during a fullscreen game or a recording. Installing by itself is a setting. It waits until the PC has not been used for 5 minutes, no window of Nitpick is open, no game has the focus, and Hindsight has nothing left to save.
- **Restarting**: an update exits the app as its tray menu does, so a recording is finished and unsaved work is asked about. Starting Nitpick a second time never installs a waiting update, because that would close the first one.
- **Helper**: replacing the elevated helper silently would let any program that can write to the app's folder become administrator. So the helper has a version of its own, and Nitpick asks before updating it. Windows then asks for permission.
- **Signing**: releases are not signed yet, so Windows warns about the download. SignPath signs open source projects for free, and Microsoft's Artifact Signing costs about 10 dollars per month.

`tools/Pack.ps1` builds the packages, on GitHub and locally. `tools/Install.ps1` installs such a build.
