# TRAPS — QuickLook.Plugin.ThreeMFViewer

Failure modes, not fixes. Grep this file before working in the area. A fixed
trap stays here, struck through only if it can never come back.

---

## QuickLook host

### Clicking outside the preview closes it — that is the host, not us
- Fault: `CloseOnLostFocus=True` in the user's QuickLook config. The preview
  window is opened with `ShowActivated=False`, so it only closes on deactivation
  after it has been focused once.
- How it showed: "the preview closes when I click a plate". Reproduced only with
  UI Automation `InvokePattern.Invoke()`, which activates the window; a real
  mouse click on the pill keeps it open. No exception, no dump, no crash event.
- 2026-12-10

### `QuickLook.exe <file>` is a toggle
- Fault: launching QuickLook with a path while a preview is open closes that
  preview instead of opening the new file.
- How it showed: harness opened a file and found no window; the trap log proved
  the file had loaded.
- 2026-12-11

### The host keeps the last preview's content after `Cleanup`
- Fault: QuickLook retains `ViewerContent` (and WPF retains its render data)
  until the next `View()` assigns new content. A hidden window never renders a
  frame, so WPF's native 3D buffers are not released.
- How it showed: after closing a 1 M-triangle model, working set was trimmed to
  ~190 MB but private commit stayed at ~510 MB with a 10 MB managed heap; it
  dropped to ~175 MB only when the next file was previewed.
- Consequence: clearing our visual tree in `Cleanup` frees the managed side but
  not the native side. The only real lever is the triangle budget.
- 2026-12-11

### A plugin exception degrades every preview in the process
- Fault: QuickLook hosts all plugins in one process. A throw from `View`,
  `CanHandle` or a timer can take the host down, not just this preview.
- 2026-12-09

## Rendering

### 3MF front is −Y; Helix's default camera looks at the back
- Fault: Helix's default camera sits at +Y looking towards −Y.
- How it showed: every model opened backwards. Fixed with an explicit
  `PerspectiveCamera` at `(2,−16,20)`, look `(−2,16,−10)`, up `(0,0,1)`, FOV 45.
- 2026-12-08

### Near-black filament renders as a flat silhouette
- Fault: diffuse-only shading on a `#000000` surface returns no light.
- How it showed: dark models had visible holes. Fixed with a luminance lift plus
  a soft specular component on dark colours only.
- 2026-12-09

### Per-mesh triangle cap is not a per-preview cap
- Fault: `ReduceMeshSet` ran once per `MeshSet`, so 1.5 M was per object, and an
  instanced mesh shared one buffer but rendered N times.
- How it showed: an 18-part file peaked near 1 GB private; a 12-object assembly
  could reach millions of triangles while the UI claimed "simplified".
- 2026-12-11

### WPF releases 3D render data only on a rendered frame
- Fault: clearing children or disposing the visual does not return the native
  vertex/index buffers; a frame has to be rendered.
- 2026-12-11

## Parsing

### A DOM costs seconds and 10x the memory
- Fault: loading `3dmodel.model` through `XDocument`/`XmlDocument` for a 46 MB
  model.
- How it showed: multi-second stalls and >1 GB peaks. The parser is a single
  streaming `XmlReader` pass on purpose; do not reintroduce a DOM.
- 2026-12-08

### `double.Parse` accepts NaN and Infinity
- Fault: a malformed vertex or transform poisons geometry and `ZoomExtents`,
  giving a blank preview with no error.
- How it showed: hand-edited files. Both `Double()` and `ParseMatrix()` need the
  check — fixing only the first leaves the second open.
- 2026-12-11

### Zip directory sizes can lie
- Fault: entry `Length` is attacker-controlled metadata, not a bound on
  decompressed bytes.
- 2026-12-11

## Image view

### The cover must not follow the plate selection
- Fault: `Show image` used the selected plate's picture, so the cover changed
  when a plate was picked.
- How it showed: "the image shows the image of the current plate". Fixed in
  0.3.4: always the file's own cover, fallback to the first plate picture once.
- 2026-12-11

### UIA still enumerates the plate pills while they are collapsed
- Fault: WPF automation peers stay in the tree for `Collapsed` buttons.
- How it showed: `buttons: Show image | All | 1 | 2 …` in image mode even though
  the screenshot shows no bar. Visual state is correct; do not "fix" the UIA
  tree.
- 2026-12-11

## Tooling / harness

### PowerShell `Measure` is an alias for `Measure-Object`
- Fault: a function named `Measure` is shadowed by the built-in alias (alias
  wins over function).
- How it showed: a whole memory-profiling run printed no samples at all.
- 2026-12-11

### `EnumWindows` delegate inside a PowerShell function cannot see its variables
- Fault: PowerShell closures do not capture into C# delegates created with
  `[SomeType+Delegate]{...}` reliably; the callback sees `$null` collections.
- How it showed: "did not open" for files that had loaded; fixed by moving the
  enumeration into a compiled C# helper.
- 2026-12-11

### `dotnet build <csproj>` failed, `dotnet build <sln>` worked
- Fault: `QuickLook.Common.csproj` ran a pre-build script via `$(SolutionDir)`,
  which is empty for a single-project build.
- Fixed by using `$(MSBuildThisFileDirectory)..\Scripts\update-version.ps1`.
- 2026-12-11

### The terminal steals foreground in this environment
- Fault: `SetForegroundWindow` + Space does not reliably activate QuickLook.
- How it showed: preview windows existed but were never found by title polling.
  Opening via `Start-Process QuickLook.exe "<file>"` worked.
- 2026-12-11

## Parser limits

### A stress file can trip the wrong guard
- Fault: the first over-cap test file (21 M full `<triangle v1= v2= v3=/>`,
  about 630 MB of XML) hit `MaxCharactersInDocument` (512 MB) before the
  20 M triangle guard, so the triangle guard was never exercised.
- How it showed: `XmlException` in the trap log instead of "over 20 million
  triangles". Use bare `<triangle/>` elements to test the triangle limit.
- 2026-12-12

### Memory scales with rendered triangles, not file size
- Fault: about 225 B of private memory per rendered triangle (smoothing
  clusters); a per-mesh cap multiplies by instance count (30 x 1 M).
- How it showed: Leafeon 3.89 M triangles = 1.03 GB; a 10 M budget would be
  about 2.5 GB. Budget is now global (4 M), not per mesh.
- 2026-12-12
