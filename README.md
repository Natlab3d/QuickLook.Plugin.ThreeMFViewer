# QuickLook.Plugin.ThreeMFViewer

Preview 3MF files without opening a slicer: select a `.3mf` file in Explorer (Bambu Studio `.bambu` and `.bambustudio` projects work too), press Space, and turn the model around.

![QuickLook previewing a 3MF file](docs/preview.gif)

This is a plugin for [QuickLook](https://github.com/QL-Win/QuickLook), the free app that brings macOS-style Quick Look to Windows. With it, the model opens in full colour, using the filament colours saved in the file.

## What it shows

- The model in the colours stored in the file: Bambu Studio filament colours (including painted regions), standard 3MF colour groups, or PrusaSlicer's project config. Standard colours kept inside separate model files are not read yet; those parts show in grey
- Rotate, pan and zoom with the mouse (see Controls below)
- If the file has a preview picture, a button switches between the picture and the 3D model
- For files with several plates, buttons (or the 1-9 keys) switch between them, using the plate numbers and names saved by the slicer
- With one plate selected, the info line counts only that plate's parts and shows the plate name when the slicer saved one
- While a big file loads, the window title shows how many triangles have been read

## Large files

Very detailed models are simplified a little so they open quickly, and the info line says "simplified for preview". The preview draws at most 4 million triangles across all parts of the file (a model that is placed many times shares that budget), and a file with more than 20 million triangles is refused with a "too large to preview" message instead of risking QuickLook's memory. Geometry is read straight from the package as it streams past, so a model stored inside the file is never parsed into a second full copy. A 46 MB file with its mesh inside opened in about 1.4 seconds on the author's PC and peaked around 650 MB; a very heavy file (around 4 million triangles) can still use around 1 GB while the preview is open. After you close it, the plugin trims QuickLook's memory back towards its normal size; the preview's graphics memory is fully released the next time you preview something.

## Install

Download `QuickLook.Plugin.ThreeMFViewer.qlplugin` from Releases, select it in Explorer, press Space, click Install, then restart QuickLook. Tested on QuickLook 4.5.0 (Microsoft Store version).

## Build

1. Open `QuickLook.Plugin.ThreeMFViewer.sln` in Visual Studio and build the **Release** configuration, or run `dotnet build QuickLook.Plugin.ThreeMFViewer.sln -c Release` from this directory.
2. Run `Scripts\pack-zip.ps1` from this directory to create `QuickLook.Plugin.ThreeMFViewer.qlplugin`.
3. In QuickLook, open the `.qlplugin` package and install it, then restart QuickLook.

The project targets .NET Framework 4.6.2 and uses WPF and HelixToolkit.Wpf.

## Controls

- Left-drag: rotate the model around its centre
- Right-drag: pan the model across the viewport
- Scroll wheel: zoom
- `1`-`9` or the plate buttons: show one plate of a multi-plate file; `0` or the **All** button shows every plate again
- Clicking the model does not take the keyboard: the arrow keys keep moving through the folder in Explorer
- When an embedded image exists, use **Show image** / **Show 3D model** to switch views; scroll to zoom the image. The plate bar is hidden while the image is shown, so it always means "show this plate in 3D". The picture is the file's own cover and does not change when you pick a plate.

## Offline harness

Build `harness\QL3MFHarness.csproj` and run `QL3MFHarness <file.3mf> <out.png>` to render a local test file to PNG.

## Licence

GPLv3 — see `LICENSE.txt`. `QuickLook.Common/` is a vendored copy of QuickLook's
plugin SDK, Copyright (C) 2017 Paddy Xu, also GPLv3; its original headers are kept.

## If something goes wrong

The plugin keeps a small log of what it did in `%TEMP%\QuickLook.ThreeMFViewer.trap.log` (paste that into the Explorer address bar to open the folder). It records the file type and size, the steps taken and any errors, but not the path of the file you opened. If a preview fails, attach this file to an issue and it will show what happened.
