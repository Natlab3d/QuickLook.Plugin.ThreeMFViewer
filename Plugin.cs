// QuickLook.Plugin.ThreeMFViewer - GPLv3, see LICENSE.txt. Copyright (C) 2026 Natlab3d.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Threading;
using System.Threading.Tasks;
using HelixToolkit.Wpf;
using QuickLook.Common.Plugin;

namespace QuickLook.Plugin.ThreeMFViewer
{
    public class Plugin : IViewer
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

        // QuickLook builds a fresh Plugin for each preview, so the generation has to
        // be shared: the previous preview's Cleanup timer must see that a new load
        // started and skip its GC / working-set trim.
        private static int _viewGeneration;
        private static volatile Plugin _activeInstance;
        private CancellationTokenSource _loadCts;

        // QuickLook's own working set before our preview started, so a big preview is
        // trimmed back to what this machine normally uses, not to a fixed number.
        private static long _baselineWs;
        private static volatile bool _previewOpen;
        private const long Slack = 40L * 1024 * 1024;   // extra memory left resident above that

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, IntPtr min, IntPtr max, uint flags);
        // Higher than baseline viewers (priority 0): on QL 4.5 the built-in
        // HelixViewer cannot load assimp.dll for .3mf, so we should win the routing.
        public int Priority => 10;

        // ---------------- trap log -------------------------------------------
        // Appends diagnostic lines to %TEMP%\QuickLook.ThreeMFViewer.trap.log so
        // failures and stolen mouse events can be diagnosed from the user's side.
        // Quietly no-ops in the worst case; it must never crash the host.
        private static int _trapLines;
        private static readonly object TrapLock = new object();

        internal static void Trap(string msg)
        {
            try
            {
                lock (TrapLock)
                {
                    var dir = Environment.GetEnvironmentVariable("TEMP");
                    var file = Path.Combine(string.IsNullOrEmpty(dir) ? @"C:\Temp" : dir,
                        "QuickLook.ThreeMFViewer.trap.log");

                    // Roll over instead of going silent: QuickLook can run for days, and
                    // the old cap stopped all logging for the rest of the process.
                    if (_trapLines > 2000)
                    {
                        try { File.Delete(file); } catch { /* keep going */ }
                        _trapLines = 0;
                    }

                    try
                    {
                        if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024)
                            File.Delete(file);   // fresh run, fresh log
                    }
                    catch { /* keep going */ }

                    File.AppendAllText(file, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + Scrub(msg, null) + Environment.NewLine);
                    _trapLines++;
                }
            }
            catch { /* never crash the host */ }
        }

        // Keep the user's file path and profile folder out of the log.
        private static string Scrub(string text, string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path)) text = text.Replace(path, "<file>");
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(profile)) text = text.Replace(profile, "<user folder>");
            }
            catch { /* never crash the host */ }
            return text;
        }

        // ---------------- orbit around model pivot ----------------------------
        // Rotate the camera around the scene center while keeping that point
        // under the cursor's pivot, like the standard 3D preview interaction.
        private static Vector3D Rotate(Vector3D vector, Quaternion rotation)
        {
            var transform = new RotateTransform3D(new QuaternionRotation3D(rotation));
            return transform.Transform(vector);
        }

        private static BitmapImage DecodeThumbnail(byte[] data)
        {
            // A few hundred compressed kilobytes can expand to a huge pixel buffer.
            // Read the header first and decode oversized images at a bounded width.
            const int maxSide = 4096;
            int width = 0, height = 0;
            try
            {
                using (var probe = new MemoryStream(data, false))
                {
                    var frame = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None);
                    width = frame.PixelWidth;
                    height = frame.PixelHeight;
                }
            }
            catch { /* undecodable: let the normal decode below report it */ }

            using (var stream = new MemoryStream(data, false))
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                if (width > maxSide || height > maxSide)
                    image.DecodePixelWidth = maxSide;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }

        // First descendant of the given type, or null. Used to reach Helix's
        // camera controller inside the viewport template.
        private static T FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) return null;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) return match;
                var nested = FindDescendant<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        // Slide the camera parallel to the screen so the model follows the
        // pointer without changing its orientation or zoom.
        private static void Pan(HelixViewport3D vp, double modelRadius, double dx, double dy)
        {
            try
            {
                var cam = vp.Camera as PerspectiveCamera;
                if (cam == null) { Trap("pan: camera is not a PerspectiveCamera"); return; }

                var look = cam.LookDirection;
                if (look.Length < 1e-9) return;
                look.Normalize();
                var right = Vector3D.CrossProduct(look, cam.UpDirection);
                if (right.Length < 1e-9) return;
                right.Normalize();
                var up = Vector3D.CrossProduct(right, look);
                up.Normalize();

                var worldPerPixel = 2.0 * modelRadius / Math.Max(64.0, vp.ActualHeight);
                cam.Position += (-dx * right + dy * up) * worldPerPixel;
            }
            catch (Exception e)
            {
                Trap("pan exception: " + e.Message);
            }
        }

        private static void Orbit(HelixViewport3D vp, double dx, double dy)
        {
            try
            {
                var cam = vp.Camera as PerspectiveCamera;
                if (cam == null) { Trap("orbit: camera is not a PerspectiveCamera"); return; }

                // Pivot on the current look target so a previous pan is kept.
                var pivot = cam.Position + cam.LookDirection;
                var offset = cam.Position - pivot;
                var up = cam.UpDirection;
                if (offset.Length < 1e-9 || up.Length < 1e-9) return;
                up.Normalize();

                // Horizontal motion yaws around camera-up; vertical motion
                // pitches around camera-right. Both keep the scene center fixed.
                var yaw = new Quaternion(up, -dx * 0.35);
                offset = Rotate(offset, yaw);
                up = Rotate(up, yaw);

                var look = -offset;
                look.Normalize();
                var right = Vector3D.CrossProduct(look, up);
                if (right.Length < 1e-9) return;
                right.Normalize();
                // Screen Y grows downward; negate it so dragging upward rotates
                // the model upward in the expected direction.
                var pitch = new Quaternion(right, -dy * 0.35);
                offset = Rotate(offset, pitch);
                up = Rotate(up, pitch);

                cam.Position = pivot + offset;
                cam.LookDirection = pivot - cam.Position;
                cam.UpDirection = up;
            }
            catch (Exception e)
            {
                Trap("orbit exception: " + e.Message);
            }
        }

        public void Init()
        {
            NoteBaseline();   // QuickLook's size at startup, before any preview window exists
        }

        // Keep the lowest working set seen: that is how big this machine's QuickLook is when idle.
        private static void NoteBaseline()
        {
            using (var self = System.Diagnostics.Process.GetCurrentProcess())
            {
                var ws = self.WorkingSet64;
                if (_baselineWs == 0 || ws < _baselineWs) _baselineWs = ws;
            }
        }

        public bool CanHandle(string path)
        {
            if (Directory.Exists(path))
                return false;

            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".3mf" && ext != ".bambu" && ext != ".bambustudio")
                return false;

            // Header check: ZIP local-file signature, so a renamed non-archive won't be claimed.
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var b = new byte[4];
                    if (fs.Read(b, 0, 4) < 4)
                        return false;
                    return b[0] == 0x50 && b[1] == 0x4B && (b[2] == 0x03 || b[2] == 0x05 || b[2] == 0x07);
                }
            }
            catch
            {
                return false;
            }
        }

        public void Prepare(string path, ContextObject context)
        {
            context.PreferredSize = new Size { Width = 760, Height = 560 };
        }

        public void View(string path, ContextObject context)
        {
            var generation = Interlocked.Increment(ref _viewGeneration);
            _activeInstance = this;
            // Abandon any load still running for the previous preview.
            _loadCts?.Cancel();
            var loadCts = new CancellationTokenSource();
            _loadCts = loadCts;
            var token = loadCts.Token;
            var dispatcher = Application.Current.Dispatcher;
            if (!_previewOpen) // otherwise a previous preview of ours is still being cleaned up
            {
                NoteBaseline();
                _previewOpen = true;
            }
            context.IsBusy = true;
            context.Title = Path.GetFileName(path);
            string sizeText;
            try
            {
                // The file can be renamed, deleted or still being written between the
                // selection and this call; a missing size must not kill the preview.
                sizeText = $"{new FileInfo(path).Length / 1024.0 / 1024.0:0.#} MB";
            }
            catch
            {
                sizeText = "unknown size";
            }
            Trap($"===== View {Path.GetExtension(path)} ({sizeText})");

            // Parsing and mesh preparation are CPU-heavy. Keep them off QuickLook's UI
            // thread so large 3MFs do not make the whole preview appear hung.
            // Show a live count while loading so a big file does not look stuck.
            var progress = new LoadProgress();
            var loading = new TextBlock
            {
                Margin = new Thickness(16),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                FontSize = 16,
                Text = "Loading…",
            };
            var timer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, dispatcher)
            { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (s, e) =>
            {
                if (generation != Volatile.Read(ref _viewGeneration)) { timer.Stop(); return; }
                var n = progress.Triangles;
                loading.Text = n > 0
                    ? $"Loading… {n:N0} triangles read\n{progress.Phase}"
                    : $"Loading… {progress.Phase}";
                // The busy indicator may cover the view, so show the count in the title too.
                context.Title = Path.GetFileName(path) + (n > 0 ? $"   —   loading {n:N0} triangles" : "   —   loading…");
            };
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (generation != Volatile.Read(ref _viewGeneration)) return;
                context.ViewerContent = loading;
                timer.Start();
            }));

            Task.Run(() => ThreeMFScene.Load(path, progress, token), token).ContinueWith(task =>
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    timer.Stop();
                    // A newer preview may have replaced this one while loading.
                    if (generation != Volatile.Read(ref _viewGeneration)) return;
                    if (task.IsCanceled) return;
                    if (task.IsFaulted)
                    {
                        var error = task.Exception?.GetBaseException() ?? new Exception("Unknown load error.");
                        if (error is OperationCanceledException) return;
                        Trap("VIEW EXCEPTION: " + Scrub(error.ToString(), path));
                        context.ViewerContent = new TextBlock
                        {
                            Margin = new Thickness(16),
                            Text = "3MF preview failed:\n" + Scrub(error.Message, path),
                        };
                        context.IsBusy = false;
                        return;
                    }
                    ShowScene(path, context, task.Result);
                }));
            }, TaskScheduler.Default);
        }

        private void ShowScene(string path, ContextObject context, ThreeMFScene scene)
        {
            try
            {
                Trap($"parse: parts={scene.PartCount} renderMeshes={scene.Parts.Count} palette={scene.FilamentColours.Length} simplified={scene.Simplified} tris={scene.RenderedTriangles} center={scene.Center:0} radius={scene.Radius:0}");

                // info bar, docked to the window bottom so it can never be pushed away
                var info = new TextBlock
                {
                    Margin = new Thickness(10, 6, 10, 8),
                    TextWrapping = TextWrapping.Wrap,
                    Background = Brushes.Transparent,
                };

                if (scene.Parts.Count > 0)
                {
                    Trap("branch: 3D viewport");
                    // ---- colored 3D view, transparent over the system backdrop ----
                    var viewport = new HelixViewport3D
                    {
                        ZoomExtentsWhenLoaded = true,
                        Background = Brushes.Transparent,
                        ShowViewCube = false,          // the square/ring widget bottom-right
                        ShowCoordinateSystem = false,
                    };

                    // Helix's default camera sits at +Y looking toward -Y, which
                    // is the back of a 3MF model: slicers put the front toward -Y.
                    // Start from the front instead, keeping the same three-quarter
                    // angle and height.
                    viewport.Camera = new PerspectiveCamera
                    {
                        Position = new Point3D(2, -16, 20),
                        LookDirection = new Vector3D(-2, 16, -20),
                        UpDirection = new Vector3D(0, 0, 1),
                        FieldOfView = 45,
                    };

                    // --- left-drag orbits and right-drag pans; capture input so
                    //     QuickLook's window drag does not take over ---
                    var rotating = false;
                    var panning = false;
                    var last = default(Point);

                    viewport.PreviewMouseLeftButtonDown += (s, e) =>
                    {
                        e.Handled = true;
                        rotating = true;
                        last = e.GetPosition(viewport);
                        Mouse.Capture(viewport);
                    };
                    viewport.PreviewMouseMove += (s, e) =>
                    {
                        if ((!rotating && !panning) || Mouse.Captured != viewport) return;
                        var p = e.GetPosition(viewport);
                        var dx = p.X - last.X;
                        var dy = p.Y - last.Y;
                        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return;
                        last = p;
                        if (rotating) Orbit(viewport, dx, dy);
                        else Pan(viewport, scene.Radius, dx, dy);
                    };
                    viewport.PreviewMouseLeftButtonUp += (s, e) =>
                    {
                        if (rotating)
                        {
                            rotating = false;
                            if (Mouse.Captured == viewport) Mouse.Capture(null);
                            e.Handled = true;
                        }
                    };
                    viewport.PreviewMouseRightButtonDown += (s, e) =>
                    {
                        e.Handled = true;
                        panning = true;
                        last = e.GetPosition(viewport);
                        Mouse.Capture(viewport);
                    };
                    viewport.PreviewMouseRightButtonUp += (s, e) =>
                    {
                        if (panning)
                        {
                            panning = false;
                            if (Mouse.Captured == viewport) Mouse.Capture(null);
                            e.Handled = true;
                        }
                    };
                    viewport.LostMouseCapture += (s, e) =>
                    {
                        rotating = false;
                        panning = false;
                    };

                    var lights = new DefaultLights();
                    viewport.Children.Add(lights);

                    // One visual per part, tagged with its plate, so switching a
                    // plate only adds/removes visuals and reuses the geometry.
                    var partVisuals = new List<KeyValuePair<int, ModelVisual3D>>();
                    foreach (var part in scene.Parts)
                    {
                        var model = new GeometryModel3D
                        {
                            Geometry = part.Mesh,
                            Material = scene.FilamentMaterial(part.Filament),
                            BackMaterial = scene.FilamentMaterial(part.Filament),
                            Transform = new MatrixTransform3D(part.Transform),
                        };
                        var vis = new ModelVisual3D { Content = model };
                        partVisuals.Add(new KeyValuePair<int, ModelVisual3D>(part.Plate, vis));
                        viewport.Children.Add(vis);
                    }

                    var infoLine = new Run(string.Empty);
                    info.Inlines.Add(infoLine);

                    // The count follows the plate filter: a fixed file total next to
                    // a single-plate view reads as wrong. Names are optional extras
                    // from the slicer, so the plate number always stays the anchor.
                    Action<int> setInfo = plate =>
                    {
                        var parts = plate == 0
                            ? scene.PartCount
                            : (scene.PartCountByPlate.TryGetValue(plate, out var onPlate) ? onPlate : 0);
                        var text = parts == 1 ? "1 part" : $"{parts} parts";
                        if (plate > 0)
                        {
                            text += $" · plate {plate}";
                            if (scene.PlateNames.TryGetValue(plate, out var plateName))
                                text += " · " + plateName;
                        }
                        else if (scene.PlateNumbers.Length > 1)
                        {
                            text += $" · {scene.PlateNumbers.Length} plates";
                        }
                        if (scene.Simplified)
                            text += "   (simplified for preview)";
                        infoLine.Text = text;
                    };
                    setInfo(0);
                    info.Inlines.Add(new Run("\nLeft-drag to rotate, right-drag to pan, scroll to zoom.")
                    {
                        Foreground = new SolidColorBrush(Color.FromRgb(176, 176, 176)),
                    });

                    var preview = new Grid { ClipToBounds = true };
                    preview.Children.Add(viewport);

                    // The bar is hidden while the image view is showing, so it always
                    // means "show in 3D".
                    StackPanel plateBar = null;

                    BitmapImage thumbnail = null;
                    if (scene.EmbeddedThumbnail != null)
                    {
                        try
                        {
                            thumbnail = DecodeThumbnail(scene.EmbeddedThumbnail);
                        }
                        catch (Exception e)
                        {
                            Trap("embedded thumbnail decode failed: " + e.Message);
                        }
                    }
                    // The picture always shows the file's own cover. When the file has
                    // none, the first plate picture is used instead, so the image does
                    // not change when you pick a plate. Only that one is decoded: plate
                    // pictures are not shown on the buttons.
                    if (thumbnail == null && scene.PlateThumbnails.Count > 0)
                    {
                        try
                        {
                            thumbnail = DecodeThumbnail(
                                scene.PlateThumbnails.OrderBy(p => p.Key).First().Value);
                        }
                        catch (Exception e)
                        {
                            Trap("plate thumbnail decode failed: " + e.Message);
                        }
                    }

                    if (thumbnail != null)
                    {
                        var scale = new ScaleTransform(1, 1);
                        var imageView = new Image
                        {
                            Source = thumbnail,
                            Stretch = Stretch.Uniform,
                            RenderTransformOrigin = new Point(0.5, 0.5),
                            RenderTransform = scale,
                            Visibility = Visibility.Collapsed,
                        };
                        imageView.MouseWheel += (s, e) =>
                        {
                            var factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
                            var zoom = Math.Max(1.0, Math.Min(6.0, scale.ScaleX * factor));
                            scale.ScaleX = zoom;
                            scale.ScaleY = zoom;
                            e.Handled = true;
                        };

                        var toggleImage = new Button
                        {
                            Content = "Show image",
                            Padding = new Thickness(10, 5, 10, 5),
                            Margin = new Thickness(12),
                            HorizontalAlignment = HorizontalAlignment.Right,
                            VerticalAlignment = VerticalAlignment.Top,
                            Background = new SolidColorBrush(Color.FromArgb(220, 48, 48, 48)),
                            Foreground = Brushes.White,
                            BorderBrush = new SolidColorBrush(Color.FromRgb(110, 110, 110)),
                            BorderThickness = new Thickness(1),
                            Focusable = false,
                        };
                        bool showingImage = false;
                        var controlHint = (Run)info.Inlines.LastInline;
                        toggleImage.Click += (s, e) =>
                        {
                            showingImage = !showingImage;
                            viewport.Visibility = showingImage ? Visibility.Collapsed : Visibility.Visible;
                            imageView.Visibility = showingImage ? Visibility.Visible : Visibility.Collapsed;
                            toggleImage.Content = showingImage ? "Show 3D model" : "Show image";
                            controlHint.Text = showingImage
                                ? "\nImage view: scroll to zoom."
                                : "\nLeft-drag to rotate, right-drag to pan, scroll to zoom.";
                            if (!showingImage)
                            {
                                scale.ScaleX = 1;
                                scale.ScaleY = 1;
                            }
                            if (plateBar != null)
                                plateBar.Visibility = showingImage ? Visibility.Collapsed : Visibility.Visible;
                            Trap("image mode " + (showingImage ? "on" : "off"));
                        };

                        preview.Children.Add(imageView);
                        preview.Children.Add(toggleImage);
                    }

                    if (scene.PlateNumbers.Length > 1)
                    {
                        var bar = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Margin = new Thickness(12),
                            HorizontalAlignment = HorizontalAlignment.Left,
                            VerticalAlignment = VerticalAlignment.Top,
                        };
                        plateBar = bar;
                        var pills = new List<Button>();

                        Action<int> setActive = plate =>
                        {
                            foreach (var pill in pills)
                            {
                                var selected = (int)pill.Tag == plate;
                                pill.Background = new SolidColorBrush(selected
                                    ? Color.FromRgb(64, 104, 170)
                                    : Color.FromArgb(220, 48, 48, 48));
                                pill.BorderBrush = new SolidColorBrush(selected
                                    ? Color.FromRgb(130, 170, 230)
                                    : Color.FromRgb(110, 110, 110));
                            }
                        };

                        Action<int> showPlate = plate =>
                        {
                            try
                            {
                                var shown = 0;
                                foreach (var entry in partVisuals)
                                {
                                    var show = plate == 0 || entry.Key == plate;
                                    if (show)
                                    {
                                        shown++;
                                        if (!viewport.Children.Contains(entry.Value))
                                            viewport.Children.Add(entry.Value);
                                    }
                                    else
                                    {
                                        viewport.Children.Remove(entry.Value);
                                    }
                                }
                                setActive(plate);
                                setInfo(plate);
                                // An empty plate has nothing to fit: asking the camera to
                                // frame it would put the viewer in a broken state.
                                if (shown > 0)
                                    viewport.ZoomExtents(120);
                                else
                                    Trap($"plate {plate}: no parts, camera left alone");
                                Trap($"plate {plate}: {shown} part(s) shown");
                            }
                            catch (Exception e)
                            {
                                // A plate switch must never cost the preview window.
                                Trap($"showPlate({plate}) failed: {e.GetType().Name}: {e.Message}");
                            }
                        };

                        Action<int, string> addPill = (plate, label) =>
                        {
                            var pill = new Button
                            {
                                Content = label,
                                Tag = plate,
                                Padding = new Thickness(9, 4, 9, 4),
                                Margin = new Thickness(0, 0, 6, 0),
                                Foreground = Brushes.White,
                                BorderThickness = new Thickness(1),
                                Focusable = false,
                            };
                            if (scene.PlateNames.TryGetValue(plate, out var plateName))
                                pill.ToolTip = plateName;
                            pill.Click += (s, e) => showPlate(plate);
                            pills.Add(pill);
                            bar.Children.Add(pill);
                        };

                        addPill(0, "All");
                        foreach (var plate in scene.PlateNumbers)
                            addPill(plate, plate.ToString());

                        preview.Children.Add(bar);
                        // Do not focus the preview on load, and keep clicks on the
                        // 3D view from activating QuickLook's window either. File
                        // switching by arrow keys only works while Explorer owns the
                        // keyboard; once this window is foreground QuickLook cannot
                        // read the selection, and Helix's camera controller takes
                        // the arrows and rotates the model instead.
                        // Plate shortcuts still work when the window is active
                        // (e.g. it was activated from its title bar).
                        preview.Loaded += (s, e) =>
                        {
                            var host = Window.GetWindow(preview);
                            if (host == null) return;
                            KeyEventHandler keys = (s2, e2) =>
                            {
                                if (e2.Key < Key.D0 || e2.Key > Key.D9) return;
                                var plate = e2.Key - Key.D0;
                                if (plate == 0 || scene.PlateNumbers.Contains(plate))
                                {
                                    showPlate(plate);
                                    e2.Handled = true;
                                }
                            };
                            host.PreviewKeyDown += keys;
                            preview.Unloaded += (s2, e2) => host.PreviewKeyDown -= keys;
                        };
                        setActive(0);
                    }

                    var dock = new DockPanel();
                    DockPanel.SetDock(info, Dock.Bottom);
                    dock.Children.Add(info);
                    dock.Children.Add(preview);

                    // Focus and arrow keys are protected for every file, including the
                    // single-plate ones: clicking the model must not take the keyboard
                    // away from Explorer's file list.
                    dock.Loaded += (s, e) =>
                    {
                        // Helix focuses its camera controller on mouse-down, and that
                        // Focus() activates QuickLook's window; arrows would then orbit
                        // the model instead of changing files.
                        var controller = FindDescendant<CameraController>(preview);
                        if (controller != null) controller.Focusable = false;

                        // The window-level hook is what keeps a click from activating
                        // QuickLook. It covers the whole dock, so the info line counts
                        // too, not just the 3D area.
                        var source = PresentationSource.FromVisual(dock) as HwndSource;
                        if (source != null)
                        {
                            HwndSourceHook hook = (IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                            {
                                if (msg != WM_MOUSEACTIVATE || !dock.IsMouseOver)
                                    return IntPtr.Zero;
                                handled = true;
                                return (IntPtr)MA_NOACTIVATE;
                            };
                            source.AddHook(hook);
                            dock.Unloaded += (s2, e2) => source.RemoveHook(hook);
                        }

                        // Arrows belong to file navigation, never to the camera.
                        dock.PreviewKeyDown += (s2, e2) =>
                        {
                            if (e2.Key == Key.Left || e2.Key == Key.Right ||
                                e2.Key == Key.Up || e2.Key == Key.Down)
                                e2.Handled = true;
                        };
                    };
                    context.ViewerContent = dock;
                }
                else
                {
                    Trap("branch: no-picture notice");
                    // ---- no picture: the model IS the preview, never a fallback image ----
                    info.Text = "No renderable model found in this file.";
                    info.VerticalAlignment = VerticalAlignment.Bottom;

                    var dock = new DockPanel();
                    DockPanel.SetDock(info, Dock.Bottom);
                    dock.Children.Add(info);
                    context.ViewerContent = dock;
                }

                // Match QuickLook's built-in STL viewer: identify the local file
                // in the title bar rather than using embedded designer metadata.
                context.Title = Path.GetFileName(path);
            }
            catch (Exception e)
            {
                // Never crash the host process: degrade to an error panel.
                Trap("VIEW EXCEPTION: " + Scrub(e.ToString(), path));
                context.ViewerContent = new TextBlock
                {
                    Margin = new Thickness(16),
                    Text = "3MF preview failed:\n" + Scrub(e.Message, path),
                };
                context.Title = Path.GetFileName(path);
            }
            finally
            {
                context.IsBusy = false;
            }
        }

        public void Cleanup()
        {
            _loadCts?.Cancel();
            // If a newer preview has already taken over, this instance must not
            // collect or trim: that would run in the middle of the new load.
            if (!ReferenceEquals(_activeInstance, this))
                return;
            var generation = Interlocked.Increment(ref _viewGeneration);
            // Once QuickLook has dropped the preview, release its large lists and 3D
            // render data now; an idle process may not collect them for a long time.
            Task.Delay(1000).ContinueWith(_ =>
            {
                if (!ReferenceEquals(_activeInstance, this)) return;
                if (generation != Volatile.Read(ref _viewGeneration)) return; // another preview started
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                // A hidden preview window gets no render pass, so WPF can keep the closed
                // preview's 3D buffers resident until the next preview is shown. If QuickLook
                // is far above the size it had before our preview, trim it back to about that
                // size (plus some slack): the most recently used pages stay resident, and
                // the cap is lifted at once.
                var target = _baselineWs + Slack;
                using (var self = System.Diagnostics.Process.GetCurrentProcess())
                {
                    if (self.WorkingSet64 > _baselineWs + 2 * Slack)
                    {
                        SetProcessWorkingSetSizeEx(self.Handle, (IntPtr)Math.Min(16L * 1024 * 1024, target), (IntPtr)target, 0);
                        SetProcessWorkingSetSizeEx(self.Handle, (IntPtr)(200L * 1024), new IntPtr(IntPtr.Size == 8 ? 1L << 40 : int.MaxValue), 0);
                    }
                }
                _previewOpen = false;
            }, TaskScheduler.Default);
        }
    }
}

