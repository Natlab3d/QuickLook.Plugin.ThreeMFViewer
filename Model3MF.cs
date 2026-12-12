// QuickLook.Plugin.ThreeMFViewer - GPLv3, see LICENSE.txt. Copyright (C) 2026 Natlab3d.
// Bambu-aware 3MF scene loader: joins standard 3MF geometry with
// Bambu Studio's private color metadata (extruder -> filament colour).
// Large meshes are stream-parsed and spatially simplified for preview when needed.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Xml;
using System.Xml.Linq;

namespace QuickLook.Plugin.ThreeMFViewer
{
    internal class ScenePart
    {
        public MeshGeometry3D Mesh;
        public Matrix3D Transform;        // full placement (build item * component)
        public int Filament = 1;          // 1-based index into filament colours
        public int Plate;                 // Bambu plate number, 0 if unknown
    }

    // Raw geometry for one filament, kept on plain lists so the heavy steps can run
    // in parallel. WPF meshes belong to the thread that made them until frozen,
    // so they are only built (and frozen) once the lists are final.
    internal sealed class MeshBuffer
    {
        public List<Point3D> Positions = new List<Point3D>();
        public List<Vector3D> Normals;
        public List<int> TriangleIndices = new List<int>();

        public MeshGeometry3D ToMesh()
        {
            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection(Positions),
                TriangleIndices = new Int32Collection(TriangleIndices),
            };
            if (Normals != null) mesh.Normals = new Vector3DCollection(Normals);
            return mesh;
        }
    }

    // Exact-match key for vertex dedupe. Point3D's own hash is a plain XOR of the
    // three coordinates, which collides heavily on mesh data.
    internal struct PointKey : IEquatable<PointKey>
    {
        private readonly double _x, _y, _z;
        public PointKey(Point3D p) { _x = p.X + 0.0; _y = p.Y + 0.0; _z = p.Z + 0.0; } // + 0.0 folds -0 into +0
        public bool Equals(PointKey o) => _x.Equals(o._x) && _y.Equals(o._y) && _z.Equals(o._z);
        public override bool Equals(object obj) => obj is PointKey o && Equals(o);
        public override int GetHashCode()
        {
            unchecked { return (_x.GetHashCode() * 397 ^ _y.GetHashCode()) * 397 ^ _z.GetHashCode(); }
        }
    }

    internal sealed class MeshSet
    {
        private readonly Dictionary<int, Dictionary<PointKey, int>> _vertexLookup =
            new Dictionary<int, Dictionary<PointKey, int>>();

        // Raw geometry while loading; ByFilament holds the frozen WPF meshes once prepared.
        public readonly Dictionary<int, MeshBuffer> Buffers = new Dictionary<int, MeshBuffer>();
        public readonly Dictionary<int, MeshGeometry3D> ByFilament =
            new Dictionary<int, MeshGeometry3D>();
        public bool Prepared;

        public void DropLookup() => _vertexLookup.Clear();

        public void AddTriangle(int filament, Point3D a, Point3D b, Point3D c)
        {
            if (!Buffers.TryGetValue(filament, out var mesh))
            {
                Buffers[filament] = mesh = new MeshBuffer();
                _vertexLookup[filament] = new Dictionary<PointKey, int>();
            }

            var lookup = _vertexLookup[filament];
            mesh.TriangleIndices.Add(GetVertex(mesh, lookup, a));
            mesh.TriangleIndices.Add(GetVertex(mesh, lookup, b));
            mesh.TriangleIndices.Add(GetVertex(mesh, lookup, c));
        }

        private static int GetVertex(MeshBuffer mesh, Dictionary<PointKey, int> lookup, Point3D point)
        {
            var key = new PointKey(point);
            if (lookup.TryGetValue(key, out var index))
                return index;
            index = mesh.Positions.Count;
            mesh.Positions.Add(point);
            lookup.Add(key, index);
            return index;
        }
    }

    // Read from the UI thread to show that a long load is still moving.
    internal sealed class LoadProgress
    {
        public volatile int Triangles;
        public volatile string Phase = "Reading file";
    }

    internal class ThreeMFScene
    {
        private const int MaxRenderedTriangles = 4_000_000; // across every placed part
        private const int MinTrisPerMesh = 20_000;           // floor, so small parts stay intact
        private const int MaxParsedTriangles = 20_000_000;   // hard stop while reading
        private const long MaxParsedVertices = 20_000_000;
        private const int MaxModelFiles = 200;               // external 3dmodel files
        private const long MaxMetadataBytes = 16L * 1024 * 1024;
        private const long MaxModelBytes = 512L * 1024 * 1024;
        private const long MaxImageBytes = 20L * 1024 * 1024;

        public LoadProgress Progress = new LoadProgress();
        public List<ScenePart> Parts = new List<ScenePart>();
        public int PartCount;
        public long ParsedTriangles;
        public long ParsedVertices;
        internal readonly List<Placement> Pending = new List<Placement>();
        public string[] FilamentColours = Array.Empty<string>();
        public byte[] EmbeddedThumbnail;
        public int[] PlateNumbers = Array.Empty<int>();
        public readonly Dictionary<int, byte[]> PlateThumbnails = new Dictionary<int, byte[]>();
        public readonly Dictionary<int, string> PlateNames = new Dictionary<int, string>();
        public readonly Dictionary<int, int> PartCountByPlate = new Dictionary<int, int>();
        public string Title, Designer;
        public bool Simplified;
        public long RenderedTriangles;          // triangles actually placed, after the budget
        public readonly List<string> DebugLog = new List<string>();
        public Point3D Center = new Point3D();   // bounding centre after layout
        public double Radius = 1;                // bounding radius after layout

        public static ThreeMFScene Load(string path, LoadProgress progress = null, CancellationToken token = default)
        {
            var scene = new ThreeMFScene();
            if (progress != null) scene.Progress = progress;

            using (var zip = ZipFile.OpenRead(path))
            {
                var mainEntry = zip.GetEntry("3D/3dmodel.model")
                                ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("3dmodel.model", StringComparison.OrdinalIgnoreCase));
                if (mainEntry == null)
                    throw new IOException("not a 3MF package (no 3D model)");

                ReadBambuMetadata(zip, scene);
                scene.EmbeddedThumbnail = ReadEmbeddedThumbnail(zip);

                var cache = new Dictionary<string, Dictionary<int, MeshSet>>();

                token.ThrowIfCancellationRequested();
                // One streaming pass: metadata, build items, colour resources and
                // inline geometry. A DOM of a 46 MB model costs ~1 s and ~10x the
                // memory for the same result.
                var model = ReadModelContents(zip, mainEntry, scene, token);
                token.ThrowIfCancellationRequested();

                scene.Title = model.Title;
                scene.Designer = model.Designer;
                if (scene.FilamentColours.Length == 0)
                    ReadPrusaColours(zip, scene);

                foreach (var item in model.Items)
                {
                    token.ThrowIfCancellationRequested();
                    AddObject(model, cache, zip, item.ObjId, item.Mat, scene, token);
                }

                // Reduction needs the whole file: the budget is split across every
                // placed instance, not applied per mesh on first use.
                BuildParts(scene, token);

                LayoutClusters(scene);

                scene.PlateNumbers = scene.Parts.Select(p => p.Plate)
                    .Where(plate => plate > 0).Distinct().OrderBy(plate => plate).ToArray();
                ReadPlateThumbnails(zip, scene);

                var bounds = BoundsOf(scene.Parts);
                scene.Center = new Point3D((bounds.MinX + bounds.MaxX) / 2,
                                           (bounds.MinY + bounds.MaxY) / 2,
                                           (bounds.MinZ + bounds.MaxZ) / 2);
                scene.Radius = Math.Max(1e-3,
                    Math.Max(Math.Max(bounds.MaxX - bounds.MinX, bounds.MaxY - bounds.MinY),
                             bounds.MaxZ - bounds.MinZ) / 2);

                scene.DebugLog.Add($"build items: {model.Items.Count}");
            }

            // Free the temporary lists and lookups now, on this background thread,
            // instead of leaving them for whenever an idle process next collects.
            GC.Collect();
            return scene;
        }

        private static byte[] ReadEmbeddedThumbnail(ZipArchive zip)
        {
            // Prefer Bambu Studio's medium-resolution preview when present. The
            // small thumbnail is only 240x180 in many projects and looks blurry
            // when enlarged to fill the QuickLook image view.
            var preferredPaths = new[]
            {
                "Auxiliaries/.thumbnails/thumbnail_middle.png",
                "Metadata/plate_1.png",
                "Auxiliaries/.thumbnails/thumbnail_3mf.png",
                "Metadata/thumbnail.png",
                "3D/thumbnail.png",
            };

            foreach (var path in preferredPaths)
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName.TrimStart('/'), path, StringComparison.OrdinalIgnoreCase));
                if (entry == null || entry.Length == 0 || entry.Length > 20 * 1024 * 1024)
                    continue;

                using (var input = new CappedStream(entry.Open(), MaxImageBytes))
                using (var output = new MemoryStream())
                {
                    input.CopyTo(output);
                    return output.ToArray();
                }
            }

            return null;
        }

        // Bambu stores one preview per plate; standard 3MF does not. Missing
        // plates simply fall back to the embedded thumbnail in the UI.
        private static void ReadPlateThumbnails(ZipArchive zip, ThreeMFScene scene)
        {
            foreach (var plate in scene.PlateNumbers)
            {
                var name = "Metadata/plate_" + plate + ".png";
                var entry = zip.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName.TrimStart('/'), name, StringComparison.OrdinalIgnoreCase));
                if (entry == null || entry.Length == 0 || entry.Length > MaxImageBytes)
                    continue;

                using (var input = new CappedStream(entry.Open(), MaxImageBytes))
                using (var output = new MemoryStream())
                {
                    input.CopyTo(output);
                    scene.PlateThumbnails[plate] = output.ToArray();
                }
            }
        }

        private static void ReadBambuMetadata(ZipArchive zip, ThreeMFScene scene)
        {
            var ps = zip.GetEntry("Metadata/project_settings.config");
            if (ps != null)
            {
                var text = ReadEntry(ps, MaxMetadataBytes);
                var m = Regex.Match(text, @"""filament_colour""\s*:\s*\[(?<c>[^\]]*)\]");
                if (m.Success)
                    scene.FilamentColours = m.Groups["c"].Value.Split(',')
                        .Select(s => s.Trim().Trim('"'))
                        .Where(s => s.Length > 0)
                        // Bambu writes #RRGGBBAA; WPF needs #AARRGGBB. Its
                        // "#00000000" entry means "unused", so show it opaque
                        // rather than rendering invisible geometry.
                        .Select(s => NormaliseColour(s) ?? s)
                        .Select(s => s.Length == 9 && s.StartsWith("#00", StringComparison.Ordinal)
                            ? "#FF" + s.Substring(3)
                            : s)
                        .ToArray();
            }

            var ms = zip.GetEntry("Metadata/model_settings.config");
            if (ms != null)
            {
                var text = ReadEntry(ms, MaxMetadataBytes);

                var rx = new Regex(@"<object id=""(?<id>\d+)""(?si).*?(?=<object id=""|</config|</plate)");
                foreach (Match om in rx.Matches(text))
                {
                    var me = Regex.Match(om.Value, @"key=""extruder"" value=""(?<n>\d+)""");
                    if (me.Success &&
                        int.TryParse(om.Groups["id"].Value, out var extruderObjectId) &&
                        int.TryParse(me.Groups["n"].Value, out var extruderValue))
                        scene._extruderByObject[extruderObjectId] = extruderValue;
                }

                // Bambu stores overrides for individual components as <part id="...">
                // under their parent object. Component IDs repeat between objects, so
                // retain both IDs when looking up the override in AddObject.
                try
                {
                    var settings = XDocument.Parse(text);
                    foreach (var objectEl in settings.Descendants().Where(e => e.Name.LocalName == "object"))
                    {
                        if (!int.TryParse(objectEl.Attribute("id")?.Value, out var objectId))
                            continue;

                        foreach (var partEl in objectEl.Elements().Where(e => e.Name.LocalName == "part"))
                        {
                            if (!int.TryParse(partEl.Attribute("id")?.Value, out var partId))
                                continue;

                            var subtype = (string)partEl.Attribute("subtype");
                            if (IsNonModelSubtype(subtype))
                                scene._nonModelParts.Add(PartKey(objectId, partId));

                            var extruder = partEl.Elements()
                                .Where(e => e.Name.LocalName == "metadata" &&
                                            (string)e.Attribute("key") == "extruder")
                                .Select(e => (string)e.Attribute("value"))
                                .FirstOrDefault();
                            if (int.TryParse(extruder, out var partExtruder))
                                scene._extruderByPart[PartKey(objectId, partId)] = Math.Max(1, partExtruder);
                        }

                        var parts = objectEl.Elements().Where(e => e.Name.LocalName == "part").ToList();
                        if (parts.Count > 0 && parts.All(p => IsNonModelSubtype((string)p.Attribute("subtype"))))
                            scene._nonModelObjects.Add(objectId);
                    }
                }
                catch (Exception ex)
                {
                    scene.DebugLog.Add($"Could not read Bambu per-part extruders: {ex.Message}");
                }

                // plates: <plate> blocks listing member objects via model_instance/object_id
                var rxPlate = new Regex(@"<plate>(?si).*?</plate>");
                var plateIndex = 0;
                foreach (Match pm in rxPlate.Matches(text))
                {
                    plateIndex++;
                    var rxObj = new Regex(@"key=""object_id"" value=""(?<id>\d+)""");
                    foreach (Match om2 in rxObj.Matches(pm.Value))
                        if (int.TryParse(om2.Groups["id"].Value, out var plateObjectId))
                            scene._plateByObject[plateObjectId] = plateIndex;

                    // Optional human name the user gave the plate in the slicer.
                    var name = Regex.Match(pm.Value, @"key=""plater_name"" value=""(?<n>[^""]*)""");
                    if (name.Success && !string.IsNullOrWhiteSpace(name.Groups["n"].Value))
                    {
                        var plateName = Clean(name.Groups["n"].Value);
                        if (plateName.Length > 60)
                            plateName = plateName.Substring(0, 57) + "...";
                        scene.PlateNames[plateIndex] = plateName;
                    }
                }
            }
        }

        // ---- standard 3MF colour (core + materials extension) ----
        // Colours are indexed per resource (pid -> start) and referenced from
        // objects, components and triangles with pid/p1. Only used when Bambu's
        // own palette is absent, so Bambu files keep behaving exactly as before.
        private readonly Dictionary<int, ColourResource> _colourResources =
            new Dictionary<int, ColourResource>();

        private const string DefaultColour = "#B0B0B0";

        // Called while streaming the model, before its objects are read, so the
        // palette length is known when triangles are decoded.
        private void ReadColourResource(XmlReader reader, List<string> colours)
        {
            using (var sub = reader.ReadSubtree())
            {
                var res = XElement.Load(sub);
                if (!int.TryParse(res.Attribute("id")?.Value, out var resourceId))
                    return;
                if (_colourResources.ContainsKey(resourceId))
                    return;

                var start = colours.Count;
                foreach (var child in res.Elements())
                {
                    string hex;
                    if (child.Name.LocalName == "base")
                        hex = NormaliseColour(child.Attribute("displaycolor")?.Value);
                    else if (child.Name.LocalName == "color")
                        hex = NormaliseColour(child.Attribute("color")?.Value);
                    else
                        continue;
                    colours.Add(hex ?? DefaultColour);
                }

                var count = colours.Count - start;
                if (count == 0)
                    return;
                _colourResources[resourceId] = new ColourResource { Start = start, Count = count };
                FilamentColours = colours.ToArray();
            }
        }

        // Bambu keeps its palette in project_settings.config; a PrusaSlicer project
        // only has one in Slic3r_PE.config, written as "key = value" (defaults are
        // commented out, so strip a leading ';' to get the effective value).
        private static void ReadPrusaColours(ZipArchive zip, ThreeMFScene scene)
        {
            var entry = zip.GetEntry("Metadata/Slic3r_PE.config");
            if (entry == null) return;

            string value = null;
            foreach (var raw in ReadEntry(entry, MaxMetadataBytes).Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith(";", StringComparison.Ordinal))
                    line = line.Substring(1).Trim();
                if (!line.StartsWith("filament_colour", StringComparison.OrdinalIgnoreCase))
                    continue;
                var equals = line.IndexOf('=');
                if (equals >= 0)
                    value = line.Substring(equals + 1).Trim();
            }

            if (string.IsNullOrEmpty(value)) return;
            var colours = value.Split(';')
                .Select(part => NormaliseColour(part.Trim()))
                .Where(hex => hex != null)
                .ToArray();
            if (colours.Length > 0)
                scene.FilamentColours = colours;
        }

        // Resolve pid/p1 on an object, component or triangle to a 1-based palette
        // index, or return fallback when the element does not reference a colour.
        private int ResolveColour(string pid, string p1, int fallback)
        {
            if (_colourResources.Count == 0 || pid == null) return fallback;
            if (!int.TryParse(pid, out var resourceId)) return fallback;
            var index = int.TryParse(p1, out var p1Value) ? p1Value : 0;
            var colour = ResolveStandardColour(resourceId, index);
            return colour != 0 ? colour : fallback;
        }

        private int ResolveStandardColour(int resourceId, int index)
        {
            if (!_colourResources.TryGetValue(resourceId, out var resource)) return 0;
            if (index < 0 || index >= resource.Count) return 0;
            return resource.Start + index + 1;
        }

        private static string NormaliseColour(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var hex = value.Trim();
            if (hex.Length != 7 && hex.Length != 9) return null;
            if (!hex.StartsWith("#", StringComparison.Ordinal)) return null;
            // 3MF writes #RRGGBBAA; WPF expects #AARRGGBB.
            return hex.Length == 9
                ? "#" + hex.Substring(7, 2) + hex.Substring(1, 6)
                : hex;
        }

        private struct ColourResource
        {
            public int Start;
            public int Count;
        }

        internal readonly Dictionary<int, int> _extruderByObject = new Dictionary<int, int>();
        internal readonly Dictionary<string, int> _extruderByPart = new Dictionary<string, int>();
        internal readonly HashSet<string> _nonModelParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<int> _nonModelObjects = new HashSet<int>();
        internal readonly Dictionary<int, int> _plateByObject = new Dictionary<int, int>();

        private static string PartKey(int objectId, int partId) => objectId + ":" + partId;

        private static bool IsNonModelSubtype(string subtype)
            => string.Equals(subtype, "negative_part", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(subtype, "modifier_part", StringComparison.OrdinalIgnoreCase);

        // Arrange the model: plates in a tidy row, everything resting on Z = 0.
        private static void LayoutClusters(ThreeMFScene scene)
        {
            if (scene.Parts.Count == 0) return;

            var groups = scene.Parts.GroupBy(p => p.Plate).OrderBy(g => g.Key).ToList();

            // line up each plate cluster left-to-right with a small gap,
            // and stack them on a common centre line in Y
            var centers = groups.Select(g => BoundsOf(g)).Select(b => (b.MinY + b.MaxY) / 2).ToList();
            var targetY = centers.Average();

            var cursor = 0.0;
            foreach (var g in groups)
            {
                var b = BoundsOf(g);
                var dx = cursor - b.MinX;
                var dyC = targetY - (b.MinY + b.MaxY) / 2;
                var shift = new Matrix3D(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, dx, dyC, 0, 1);
                foreach (var part in g)
                    part.Transform = Transform(part.Transform, shift);
                cursor = b.MaxX + dx + 4;
            }

            // drop onto the ground plane and center vertically
            var all = BoundsOf(scene.Parts);
            var dz = -all.MinZ;
            var dy = -(all.MinY + all.MaxY) / 2;
            var ground = new Matrix3D(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, dy, dz, 1);
            foreach (var part in scene.Parts)
                part.Transform = Transform(part.Transform, ground);

            foreach (var g in groups)
            {
                var b = BoundsOf(g);
                scene.DebugLog.Add($"cluster plate={g.Key} parts={g.Count()} X[{b.MinX:0}..{b.MaxX:0}] Y[{b.MinY:0}..{b.MaxY:0}] Z[{b.MinZ:0}..{b.MaxZ:0}]");
            }
        }

        private static Matrix3D Transform(Matrix3D a, Matrix3D b) => a * b;

        private sealed class Bounds
        {
            public double MinX, MaxX, MinY, MaxY, MinZ, MaxZ;
        }

        private static Bounds BoundsOf(IEnumerable<ScenePart> parts)
        {
            var b = new Bounds { MinX = double.MaxValue, MinY = double.MaxValue, MinZ = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue, MaxZ = double.MinValue };
            foreach (var part in parts)
            {
                var r = part.Mesh.Bounds;
                foreach (var corner in new[]
                {
                    new Point3D(r.X, r.Y, r.Z),
                    new Point3D(r.X + r.SizeX, r.Y, r.Z),
                    new Point3D(r.X, r.Y + r.SizeY, r.Z),
                    new Point3D(r.X, r.Y, r.Z + r.SizeZ),
                    new Point3D(r.X + r.SizeX, r.Y + r.SizeY, r.Z),
                    new Point3D(r.X + r.SizeX, r.Y, r.Z + r.SizeZ),
                    new Point3D(r.X, r.Y + r.SizeY, r.Z + r.SizeZ),
                    new Point3D(r.X + r.SizeX, r.Y + r.SizeY, r.Z + r.SizeZ),
                })
                {
                    var t = part.Transform.Transform(corner);
                    b.MinX = Math.Min(b.MinX, t.X); b.MaxX = Math.Max(b.MaxX, t.X);
                    b.MinY = Math.Min(b.MinY, t.Y); b.MaxY = Math.Max(b.MaxY, t.Y);
                    b.MinZ = Math.Min(b.MinZ, t.Z); b.MaxZ = Math.Max(b.MaxZ, t.Z);
                }
            }
            return b;
        }

        private static void AddObject(ModelDocument model,
            Dictionary<string, Dictionary<int, MeshSet>> cache,
            ZipArchive zip, int objId, Matrix3D mat, ThreeMFScene scene, CancellationToken token)
        {
            if (scene._nonModelObjects.Contains(objId))
                return;

            if (!model.Objects.TryGetValue(objId, out var obj))
                return;

            token.ThrowIfCancellationRequested();

            var fil = obj.Colour != 0
                ? obj.Colour
                : (scene._extruderByObject.TryGetValue(objId, out var n) ? Math.Max(1, n) : 1);
            var plate = scene._plateByObject.TryGetValue(objId, out var pl) ? pl : 0;

            if (obj.Components != null)
            {
                foreach (var comp in obj.Components)
                {
                    // Negative volumes and modifiers affect slicing but are not
                    // visible printable geometry, so omit them from the preview.
                    if (scene._nonModelParts.Contains(PartKey(objId, comp.ObjectId)))
                        continue;

                    // WPF Matrix3D transforms row vectors: apply the component's local
                    // placement first, then the parent build-item placement.
                    var compMat = comp.Transform * mat;
                    var partFilament = scene._extruderByPart.TryGetValue(PartKey(objId, comp.ObjectId), out var partExtruder)
                        ? partExtruder
                        : (comp.Colour != 0 ? comp.Colour : fil);

                    if (comp.Path == null)
                    {
                        // same-file reference (valid 3MF, rare in Bambu exports)
                        model.Objects.TryGetValue(comp.ObjectId, out var subObj);
                        AddMeshSet(scene, subObj?.Mesh, compMat, partFilament, plate, token);
                        continue;
                    }

                    if (!cache.TryGetValue(comp.Path, out var fileMeshes))
                    {
                        if (cache.Count >= MaxModelFiles)
                            throw new InvalidDataException(
                                "This file references too many model parts to preview.");
                        cache[comp.Path] = fileMeshes = LoadMeshFile(zip, comp.Path, scene, token);
                    }

                    scene.DebugLog.Add($"comp path={comp.Path} localId={comp.ObjectId} fileMeshes=[{(string.Join(",", fileMeshes.Keys))}] found={fileMeshes.ContainsKey(comp.ObjectId)}");

                    if (fileMeshes.TryGetValue(comp.ObjectId, out var meshSet) && meshSet != null)
                        AddMeshSet(scene, meshSet, compMat, partFilament, plate, token);
                }
            }
            else
            {
                AddMeshSet(scene, obj.Mesh, mat, fil, plate, token);
            }
        }

        // Geometry is only recorded here. Reduction needs the whole file so the
        // budget can be split across every placed instance; see BuildParts.
        private static void AddMeshSet(ThreeMFScene scene, MeshSet meshSet, Matrix3D transform, int fallbackFilament, int plate, CancellationToken token)
        {
            if (meshSet == null)
                return;

            scene.Pending.Add(new Placement
            {
                Set = meshSet,
                Transform = transform,
                Filament = fallbackFilament,
                Plate = plate,
            });
        }

        internal sealed class Placement
        {
            public MeshSet Set;
            public Matrix3D Transform;
            public int Filament;
            public int Plate;
        }

        private static long TriangleCount(MeshSet meshSet)
        {
            long n = 0;
            foreach (var buffer in meshSet.Buffers.Values)
                n += buffer.TriangleIndices.Count / 3;
            return n;
        }

        // One budget for the whole preview, split in proportion to how much each
        // mesh contributes after instancing: a 1.5 M mesh placed 20 times costs
        // 30 M rendered triangles even though it shares one buffer.
        private static void BuildParts(ThreeMFScene scene, CancellationToken token)
        {
            scene.Progress.Phase = "Simplifying and shading";

            var cost = new Dictionary<MeshSet, long>();
            var instances = new Dictionary<MeshSet, int>();
            foreach (var placement in scene.Pending)
            {
                var set = placement.Set;
                if (!cost.ContainsKey(set))
                {
                    cost[set] = TriangleCount(set);
                    instances[set] = 0;
                }
                instances[set]++;
            }

            long total = 0;
            foreach (var set in cost.Keys) total += cost[set] * instances[set];

            // First pass: proportional share per mesh, with a floor so small parts
            // are not crushed. Then, if the floors alone would blow the budget,
            // scale every share down: the total must win over the floor.
            var wanted = new Dictionary<MeshSet, long>();
            long target = 0;
            foreach (var set in cost.Keys)
            {
                var rendered = cost[set] * instances[set];
                var share = total > MaxRenderedTriangles && total > 0
                    ? (long)(MaxRenderedTriangles * (double)rendered / total)
                    : long.MaxValue;
                var bound = share == long.MaxValue
                    ? long.MaxValue
                    : Math.Max(MinTrisPerMesh, Math.Min(int.MaxValue, share));
                wanted[set] = bound;
                if (bound != long.MaxValue) target += bound;
            }

            if (target > MaxRenderedTriangles)
            {
                foreach (var set in wanted.Keys.ToList())
                {
                    var bound = wanted[set];
                    if (bound == long.MaxValue) continue;
                    wanted[set] = Math.Max(1, (long)((double)bound * MaxRenderedTriangles / target));
                }
            }

            foreach (var set in cost.Keys)
            {
                token.ThrowIfCancellationRequested();
                var bound = wanted[set];
                var limit = bound == long.MaxValue
                    ? int.MaxValue
                    : (int)Math.Max(1, Math.Min(int.MaxValue, bound / Math.Max(1, instances[set])));

                set.DropLookup();
                ReduceMeshSet(set, limit, scene, token);
                token.ThrowIfCancellationRequested();

                var parallel = new ParallelOptions { CancellationToken = token };
                Parallel.ForEach(set.Buffers.Values.ToList(), parallel, AddCreaseAwareNormals);
                foreach (var pair in set.Buffers)
                {
                    var mesh = pair.Value.ToMesh();
                    if (mesh.CanFreeze) mesh.Freeze();
                    set.ByFilament[pair.Key] = mesh;
                }
                set.Buffers.Clear();
                set.Prepared = true;
            }

            foreach (var placement in scene.Pending)
            {
                var added = false;
                foreach (var pair in placement.Set.ByFilament)
                {
                    var mesh = pair.Value;
                    if (mesh.Positions.Count == 0 || mesh.TriangleIndices.Count == 0)
                        continue;
                    scene.Parts.Add(new ScenePart
                    {
                        Mesh = mesh,
                        Transform = placement.Transform,
                        Filament = pair.Key > 0 ? pair.Key : placement.Filament,
                        Plate = placement.Plate,
                    });
                    scene.RenderedTriangles += mesh.TriangleIndices.Count / 3;
                    added = true;
                }
                if (added)
                {
                    scene.PartCount++;
                    scene.PartCountByPlate[placement.Plate] =
                        (scene.PartCountByPlate.TryGetValue(placement.Plate, out var onPlate) ? onPlate : 0) + 1;
                }
            }

            scene.Pending.Clear();
        }

        internal void CountTriangle()
        {
            Progress.Triangles++;
            if (++ParsedTriangles > MaxParsedTriangles)
                throw new InvalidDataException(
                    "This file is too large to preview (over 20 million triangles).");
        }

        internal void CountVertex()
        {
            if (++ParsedVertices > MaxParsedVertices)
                throw new InvalidDataException(
                    "This file is too large to preview (over 20 million vertices).");
        }

        private struct GridKey : IEquatable<GridKey>
        {
            public long X, Y, Z;
            public bool Equals(GridKey other) => X == other.X && Y == other.Y && Z == other.Z;
            public override bool Equals(object obj) => obj is GridKey other && Equals(other);
            public override int GetHashCode() => unchecked((X.GetHashCode() * 397 ^ Y.GetHashCode()) * 397 ^ Z.GetHashCode());
        }

        // If a mesh exceeds the preview budget, merge nearby vertices and keep
        // every surviving local face. Sparse every-Nth-face sampling creates
        // disconnected shards and long spikes.
        private static void ReduceMeshSet(MeshSet meshSet, int triangleLimit, ThreeMFScene scene, CancellationToken token)
        {
            var totalTriangles = meshSet.Buffers.Values.Sum(m => m.TriangleIndices.Count / 3);
            if (totalTriangles <= triangleLimit) return;

            var minX = double.MaxValue; var minY = double.MaxValue; var minZ = double.MaxValue;
            var maxX = double.MinValue; var maxY = double.MinValue; var maxZ = double.MinValue;
            foreach (var mesh in meshSet.Buffers.Values)
                foreach (var p in mesh.Positions)
                {
                    minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                    minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
                    minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z);
                }
            if (minX == double.MaxValue) return;
            var maxDimension = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
            if (maxDimension <= 1e-12) return;

            var cellSize = maxDimension / Math.Sqrt(triangleLimit / 2.0);
            for (var attempt = 0; attempt < 8 && totalTriangles > triangleLimit; attempt++, cellSize *= 1.5)
            {
                var size = cellSize;
                var keys = meshSet.Buffers.Keys.ToList();
                var clustered = new MeshBuffer[keys.Count];
                var cells = BuildCells(meshSet, size, minX, minY, minZ);
                Parallel.For(0, keys.Count, new ParallelOptions { CancellationToken = token },
                    k => clustered[k] = ClusterVertices(meshSet.Buffers[keys[k]], size, minX, minY, minZ, cells));
                for (var k = 0; k < keys.Count; k++)
                    meshSet.Buffers[keys[k]] = clustered[k];
                totalTriangles = meshSet.Buffers.Values.Sum(m => m.TriangleIndices.Count / 3);
            }
            scene.Simplified = true;
        }

        private sealed class CellAcc { public double X, Y, Z; public int N; }

        // Mean position of every original vertex that falls in each grid cell,
        // taken across all filaments so shared colour borders still line up.
        // Snapping to the cell centre instead gives visible stair-steps.
        private static Dictionary<GridKey, CellAcc> BuildCells(MeshSet ms, double cell, double minX, double minY, double minZ)
        {
            var d = new Dictionary<GridKey, CellAcc>();
            foreach (var b in ms.Buffers.Values)
                foreach (var p in b.Positions)
                {
                    var key = new GridKey
                    {
                        X = (long)Math.Floor((p.X - minX) / cell),
                        Y = (long)Math.Floor((p.Y - minY) / cell),
                        Z = (long)Math.Floor((p.Z - minZ) / cell),
                    };
                    if (!d.TryGetValue(key, out var a)) d.Add(key, a = new CellAcc());
                    a.X += p.X; a.Y += p.Y; a.Z += p.Z; a.N++;
                }
            return d;
        }

        private static MeshBuffer ClusterVertices(MeshBuffer source, double cellSize,
            double minX, double minY, double minZ, Dictionary<GridKey, CellAcc> cells)
        {
            var result = new MeshBuffer();
            var remap = new int[source.Positions.Count];
            var lookup = new Dictionary<GridKey, int>();
            for (var i = 0; i < source.Positions.Count; i++)
            {
                var p = source.Positions[i];
                var key = new GridKey
                {
                    X = (long)Math.Floor((p.X - minX) / cellSize),
                    Y = (long)Math.Floor((p.Y - minY) / cellSize),
                    Z = (long)Math.Floor((p.Z - minZ) / cellSize),
                };
                if (!lookup.TryGetValue(key, out remap[i]))
                {
                    remap[i] = result.Positions.Count;
                    lookup.Add(key, remap[i]);
                    // The cell mean is shared by every filament mesh, so adjacent
                    // meshes still collapse a shared boundary vertex to one point.
                    if (cells.TryGetValue(key, out var acc))
                        result.Positions.Add(new Point3D(acc.X / acc.N, acc.Y / acc.N, acc.Z / acc.N));
                    else
                        result.Positions.Add(new Point3D(
                            minX + (key.X + 0.5) * cellSize,
                            minY + (key.Y + 0.5) * cellSize,
                            minZ + (key.Z + 0.5) * cellSize));
                }
            }

            for (var i = 0; i + 2 < source.TriangleIndices.Count; i += 3)
            {
                var a = source.TriangleIndices[i]; var b = source.TriangleIndices[i + 1]; var c = source.TriangleIndices[i + 2];
                if (a < 0 || b < 0 || c < 0 || a >= remap.Length || b >= remap.Length || c >= remap.Length) continue;
                a = remap[a]; b = remap[b]; c = remap[c];
                if (a == b || b == c || c == a) continue;
                result.TriangleIndices.Add(a); result.TriangleIndices.Add(b); result.TriangleIndices.Add(c);
            }
            return result;
        }

        private static Dictionary<int, MeshSet> LoadMeshFile(ZipArchive zip, string path, ThreeMFScene scene, CancellationToken token)
        {
            scene.Progress.Phase = "Reading file";
            var res = new Dictionary<int, MeshSet>();
            var entryName = path.TrimStart('/');
            var entry = zip.GetEntry(entryName)
                        ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals(entryName, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return res;

            using (var stream = entry.Open())
            using (var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
                MaxCharactersInDocument = MaxModelBytes,
            }))
            {
                int currentObjectId = -1;
                MeshSet meshSet = null;
                var positions = new List<Point3D>();

                var readCount = 0;
                while (reader.Read())
                {
                    if ((++readCount & 0x3FF) == 0)
                        token.ThrowIfCancellationRequested();
                    // save a completed mesh when its </mesh> arrives
                    if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "mesh" && meshSet != null)
                    {
                        meshSet.DropLookup();
                        if (currentObjectId >= 0 && meshSet.Buffers.Count > 0)
                            res[currentObjectId] = meshSet;
                        meshSet = null;
                        positions = new List<Point3D>();
                        continue;
                    }

                    if (reader.NodeType != XmlNodeType.Element) continue;

                    switch (reader.LocalName)
                    {
                        case "object":
                            currentObjectId = int.TryParse(reader.GetAttribute("id"), out var oid) ? oid : -1;
                            meshSet = null;
                            break;

                        case "mesh":
                            meshSet = new MeshSet();
                            break;

                        case "vertex" when meshSet != null:
                            scene.CountVertex();
                            positions.Add(new Point3D(
                                Double(reader.GetAttribute("x")),
                                Double(reader.GetAttribute("y")),
                                Double(reader.GetAttribute("z"))));
                            break;

                        case "triangle" when meshSet != null:
                            scene.CountTriangle();
                            AddTriangle(meshSet, positions,
                                (int)Double(reader.GetAttribute("v1")),
                                (int)Double(reader.GetAttribute("v2")),
                                (int)Double(reader.GetAttribute("v3")),
                                GetPaintAttribute(reader), 0, scene.FilamentColours.Length);
                            break;
                    }
                }
            }

            return res;
        }

        // One pass over the main model. Geometry is read straight into MeshSets as
        // it appears, so a large inline model never becomes a DOM.
        private static ModelDocument ReadModelContents(ZipArchive zip, ZipArchiveEntry entry, ThreeMFScene scene, CancellationToken token)
        {
            var model = new ModelDocument();
            var readStandardColours = scene.FilamentColours.Length == 0;

            using (var stream = entry.Open())
            using (var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                MaxCharactersInDocument = MaxModelBytes,
            }))
            {
                string pendingMetadata = null;
                var readCount = 0;

                while (reader.Read())
                {
                    if ((++readCount & 0x3FF) == 0)
                        token.ThrowIfCancellationRequested();

                    if (reader.NodeType == XmlNodeType.Text)
                    {
                        if (pendingMetadata == "Title") model.Title = Clean(reader.Value);
                        else if (pendingMetadata == "Designer") model.Designer = Clean(reader.Value);
                        pendingMetadata = null;
                        continue;
                    }

                    if (reader.NodeType != XmlNodeType.Element)
                        continue;

                    pendingMetadata = null;
                    switch (reader.LocalName)
                    {
                        case "metadata":
                            var key = Attr(reader, "name");
                            if (key == "Title" || key == "Designer")
                                pendingMetadata = key;
                            break;

                        case "basematerials":
                        case "colorgroup":
                            if (readStandardColours)
                                scene.ReadColourResource(reader, model.Colours);
                            break;

                        case "build":
                            ReadBuild(reader, model);
                            break;

                        case "object":
                            ReadObject(reader, model, scene, token);
                            break;
                    }
                }
            }

            return model;
        }

        private static void ReadBuild(XmlReader reader, ModelDocument model)
        {
            using (var sub = reader.ReadSubtree())
            {
                var build = XElement.Load(sub);
                foreach (var item in build.Elements().Where(e => e.Name.LocalName == "item"))
                {
                    if (!int.TryParse(item.Attribute("objectid")?.Value, out var objId))
                        continue;
                    model.Items.Add(new BuildItem
                    {
                        ObjId = objId,
                        Mat = ParseMatrix(item.Attribute("transform")?.Value ?? "1 0 0 0 1 0 0 0 1 0 0 0"),
                    });
                }
            }
        }

        private static void ReadObject(XmlReader reader, ModelDocument model, ThreeMFScene scene, CancellationToken token)
        {
            if (!int.TryParse(Attr(reader, "id"), out var id))
                return;

            var obj = new ModelObject
            {
                Id = id,
                Colour = scene.ResolveColour(Attr(reader, "pid"), Attr(reader, "p1"), 0),
            };
            var depth = reader.Depth;

            if (!reader.IsEmptyElement)
            {
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth && reader.LocalName == "object")
                        break;
                    if (reader.NodeType != XmlNodeType.Element)
                        continue;

                    switch (reader.LocalName)
                    {
                        case "component":
                            if (!int.TryParse(Attr(reader, "objectid"), out var componentId))
                                break;
                            if (obj.Components == null)
                                obj.Components = new List<ModelComponent>();
                            obj.Components.Add(new ModelComponent
                            {
                                ObjectId = componentId,
                                Path = Attr(reader, "path"),
                                Transform = ParseMatrix(Attr(reader, "transform") ?? "1 0 0 0 1 0 0 0 1 0 0 0"),
                                Colour = scene.ResolveColour(Attr(reader, "pid"), Attr(reader, "p1"), 0),
                            });
                            break;

                        case "mesh":
                            ReadMesh(reader, obj, scene, token);
                            break;
                    }
                }
            }

            model.Objects[id] = obj;
        }

        private static void ReadMesh(XmlReader reader, ModelObject obj, ThreeMFScene scene, CancellationToken token)
        {
            var depth = reader.Depth;
            var meshSet = new MeshSet();
            var positions = new List<Point3D>();
            var paletteCount = scene.FilamentColours.Length;
            var readCount = 0;

            if (!reader.IsEmptyElement)
            {
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth && reader.LocalName == "mesh")
                        break;
                    if (reader.NodeType != XmlNodeType.Element)
                        continue;

                    if ((++readCount & 0x3FF) == 0)
                        token.ThrowIfCancellationRequested();

                    switch (reader.LocalName)
                    {
                        case "vertex":
                            double x = 0, y = 0, z = 0;
                            if (reader.MoveToFirstAttribute())
                            {
                                do
                                {
                                    switch (reader.LocalName)
                                    {
                                        case "x": x = Double(reader.Value); break;
                                        case "y": y = Double(reader.Value); break;
                                        case "z": z = Double(reader.Value); break;
                                    }
                                } while (reader.MoveToNextAttribute());
                                reader.MoveToElement();
                            }
                            positions.Add(new Point3D(x, y, z));
                            scene.CountVertex();
                            break;

                        case "triangle":
                            scene.CountTriangle();
                            // One sweep of the attribute list: GetAttribute only
                            // matches unqualified names, and a per-attribute fallback
                            // scan costs more than the whole geometry pass.
                            int v1 = -1, v2 = -1, v3 = -1;
                            string pid = null, p1 = null, paint = null;
                            if (reader.MoveToFirstAttribute())
                            {
                                do
                                {
                                    switch (reader.LocalName)
                                    {
                                        case "v1": v1 = (int)Double(reader.Value); break;
                                        case "v2": v2 = (int)Double(reader.Value); break;
                                        case "v3": v3 = (int)Double(reader.Value); break;
                                        case "pid": pid = reader.Value; break;
                                        case "p1": p1 = reader.Value; break;
                                        case "paint_color":
                                        case "mmu_segmentation": paint = reader.Value; break;
                                    }
                                } while (reader.MoveToNextAttribute());
                                reader.MoveToElement();
                            }

                            // Keep the fallback at the object's own colour (0 when it
                            // has none): AddMeshSet then applies the extruder or the
                            // component-level colour, exactly as before.
                            AddTriangle(meshSet, positions, v1, v2, v3, paint,
                                scene.ResolveColour(pid, p1, obj.Colour),
                                paletteCount);
                            break;
                    }
                }
            }

            meshSet.DropLookup();
            obj.Mesh = meshSet;
        }

        private static string Attr(XmlReader reader, string name)
        {
            var value = reader.GetAttribute(name);
            if (value != null)
                return value;
            if (!reader.HasAttributes)
                return null;

            // GetAttribute only matches unqualified attributes; fall back to a
            // local-name scan, restoring the reader to the element afterwards.
            if (reader.NodeType == XmlNodeType.Attribute)
                reader.MoveToElement();
            reader.MoveToFirstAttribute();
            do
            {
                if (reader.LocalName == name)
                {
                    value = reader.Value;
                    break;
                }
            } while (reader.MoveToNextAttribute());
            reader.MoveToElement();
            return value;
        }

        private sealed class PaintNode
        {
            public int SplitSides;
            public int SpecialSide;
            public int Filament;
            public PaintNode[] Children;
        }

        private static string GetPaintAttribute(XmlReader reader)
        {
            if (!reader.HasAttributes) return null;
            string value = null;
            while (reader.MoveToNextAttribute())
            {
                if (reader.LocalName == "paint_color" || reader.LocalName == "mmu_segmentation")
                {
                    value = reader.Value;
                    break;
                }
            }
            reader.MoveToElement();
            return value;
        }

        private static void AddTriangle(MeshSet meshSet, IList<Point3D> positions,
            int a, int b, int c, string paintData, int fallbackFilament, int paletteCount)
        {
            if (a < 0 || b < 0 || c < 0 || a >= positions.Count || b >= positions.Count || c >= positions.Count)
                return;

            var tree = DecodePaintTree(paintData);
            if (tree == null)
            {
                meshSet.AddTriangle(fallbackFilament, positions[a], positions[b], positions[c]);
                return;
            }
            EmitPaintedTriangle(meshSet, tree,
                new[] { positions[a], positions[b], positions[c] },
                fallbackFilament, paletteCount, 0);
        }

        // Bambu/Prusa encode facet painting as a reversed hex string containing
        // little-endian 4-bit TriangleSelector records, one subdivision tree per face.
        private static PaintNode DecodePaintTree(string data)
        {
            if (string.IsNullOrEmpty(data)) return null;
            var nibbles = new List<int>(data.Length);
            for (var i = data.Length - 1; i >= 0; i--)
            {
                var digit = data[i];
                int value;
                if (digit >= '0' && digit <= '9') value = digit - '0';
                else if (digit >= 'A' && digit <= 'F') value = digit - 'A' + 10;
                else if (digit >= 'a' && digit <= 'f') value = digit - 'a' + 10;
                else return null;
                nibbles.Add(value);
            }

            var cursor = 0;
            var nodeCount = 0;
            if (!TryReadPaintNode(nibbles, ref cursor, 0, ref nodeCount, out var root) || cursor != nibbles.Count)
                return null;
            return root;
        }

        private static bool TryReadPaintNode(IList<int> nibbles, ref int cursor, int depth,
            ref int nodeCount, out PaintNode node)
        {
            node = null;
            if (depth > 64 || ++nodeCount > 20000 || cursor >= nibbles.Count)
                return false;

            var code = nibbles[cursor++];
            var splitSides = code & 0x3;
            node = new PaintNode { SplitSides = splitSides, SpecialSide = code >> 2 };
            if (splitSides == 0)
            {
                var state = 0;
                if ((code & 0xC) == 0xC)
                {
                    if (cursor >= nibbles.Count) return false;
                    var next = nibbles[cursor++];
                    var extra = 0;
                    while (next == 0xF)
                    {
                        if (++extra > 32 || cursor >= nibbles.Count) return false;
                        next = nibbles[cursor++];
                    }
                    state = next + 15 * extra + 3;
                }
                else
                {
                    state = code >> 2;
                }
                node.Filament = state;
                return true;
            }

            if ((splitSides == 3 && node.SpecialSide != 0) ||
                (splitSides < 3 && node.SpecialSide > 2))
                return false;

            var childCount = splitSides + 1;
            node.Children = new PaintNode[childCount];
            // TriangleSelector writes child subtrees in reverse order.
            for (var child = childCount - 1; child >= 0; child--)
                if (!TryReadPaintNode(nibbles, ref cursor, depth + 1, ref nodeCount, out node.Children[child]))
                    return false;
            return true;
        }

        private static void EmitPaintedTriangle(MeshSet meshSet, PaintNode node, Point3D[] triangle,
            int fallbackFilament, int paletteCount, int depth)
        {
            if (node == null || node.Children == null || depth > 64)
            {
                var filament = node?.Filament ?? 0;
                if (filament <= 0 || (paletteCount > 0 && filament > paletteCount)) filament = fallbackFilament;
                meshSet.AddTriangle(filament, triangle[0], triangle[1], triangle[2]);
                return;
            }

            var a = triangle[node.SpecialSide % 3];
            var b = triangle[(node.SpecialSide + 1) % 3];
            var c = triangle[(node.SpecialSide + 2) % 3];
            var ab = Midpoint(a, b);
            var bc = Midpoint(b, c);
            var ca = Midpoint(c, a);
            Point3D[][] children;
            switch (node.SplitSides)
            {
                case 1:
                    children = new[] { new[] { a, b, bc }, new[] { bc, c, a } };
                    break;
                case 2:
                    children = new[] { new[] { a, ab, ca }, new[] { ab, b, ca }, new[] { b, c, ca } };
                    break;
                default:
                    children = new[] { new[] { a, ab, ca }, new[] { ab, b, bc }, new[] { bc, c, ca }, new[] { ab, bc, ca } };
                    break;
            }
            for (var i = 0; i < children.Length && i < node.Children.Length; i++)
                EmitPaintedTriangle(meshSet, node.Children[i], children[i], fallbackFilament, paletteCount, depth + 1);
        }

        private static Point3D Midpoint(Point3D a, Point3D b)
            => new Point3D((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.Z + b.Z) / 2);

        private sealed class NormalCluster
        {
            public Vector3D Seed;
            public Vector3D Sum;
            public int NewIndex;
        }

        // 3MF stores indexed triangles but not smooth vertex normals. Build a
        // shaded mesh by averaging neighboring face normals, splitting vertices
        // at sharp creases so embossed edges and medal rims stay defined.
        private static void AddCreaseAwareNormals(MeshBuffer mesh)
        {
            if (mesh == null || mesh.Positions.Count == 0 || mesh.TriangleIndices.Count < 3)
                return;

            const double creaseCosine = 0.5; // preserve edges sharper than 60 degrees
            var clustersByVertex = new List<NormalCluster>[mesh.Positions.Count];
            var smoothed = new MeshBuffer { Normals = new List<Vector3D>() };
            var sourceIndices = mesh.TriangleIndices;

            for (var i = 0; i + 2 < sourceIndices.Count; i += 3)
            {
                var ids = new[] { sourceIndices[i], sourceIndices[i + 1], sourceIndices[i + 2] };
                if (ids.Any(id => id < 0 || id >= mesh.Positions.Count))
                    continue;

                var a = mesh.Positions[ids[0]];
                var b = mesh.Positions[ids[1]];
                var c = mesh.Positions[ids[2]];
                var faceNormal = Vector3D.CrossProduct(b - a, c - a);
                if (faceNormal.LengthSquared < 1e-20)
                    faceNormal = new Vector3D(0, 0, 1);
                else
                    faceNormal.Normalize();

                for (var corner = 0; corner < 3; corner++)
                {
                    var vertexId = ids[corner];
                    var clusters = clustersByVertex[vertexId] ?? (clustersByVertex[vertexId] = new List<NormalCluster>());
                    var cluster = clusters.FirstOrDefault(candidate => Vector3D.DotProduct(candidate.Seed, faceNormal) >= creaseCosine);
                    if (cluster == null)
                    {
                        cluster = new NormalCluster
                        {
                            Seed = faceNormal,
                            NewIndex = smoothed.Positions.Count,
                        };
                        clusters.Add(cluster);
                        smoothed.Positions.Add(mesh.Positions[vertexId]);
                        smoothed.Normals.Add(new Vector3D());
                    }

                    cluster.Sum += faceNormal;
                    smoothed.TriangleIndices.Add(cluster.NewIndex);
                }
            }

            for (var vertexId = 0; vertexId < clustersByVertex.Length; vertexId++)
            {
                var clusters = clustersByVertex[vertexId];
                if (clusters == null) continue;
                foreach (var cluster in clusters)
                {
                    var normal = cluster.Sum;
                    if (normal.LengthSquared < 1e-20)
                        normal = cluster.Seed;
                    else
                        normal.Normalize();
                    smoothed.Normals[cluster.NewIndex] = normal;
                }
            }

            mesh.Positions = smoothed.Positions;
            mesh.Normals = smoothed.Normals;
            mesh.TriangleIndices = smoothed.TriangleIndices;
        }

        private static double Double(string s)
        {
            // NaN and Infinity parse happily and then poison the geometry and the
            // camera fit, which looks like a blank preview with no error.
            if (s == null || !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return 0;
            return double.IsNaN(d) || double.IsInfinity(d) ? 0 : d;
        }

        // 3MF matrix = "m00 m01 m02 m10 m11 m12 m20 m21 m22 tx ty tz" (row-major 3x4)
        private static Matrix3D ParseMatrix(string s)
        {
            try
            {
                var v = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(t => double.Parse(t, CultureInfo.InvariantCulture)).ToArray();
                if (v.Length < 12) return Matrix3D.Identity;
                foreach (var value in v)
                    if (double.IsNaN(value) || double.IsInfinity(value))
                        return Matrix3D.Identity;
                return new Matrix3D(v[0], v[1], v[2], 0, v[3], v[4], v[5], 0, v[6], v[7], v[8], 0, v[9], v[10], v[11], 1);
            }
            catch { return Matrix3D.Identity; }
        }

        private static string ReadEntry(ZipArchiveEntry entry, long limit)
        {
            using (var s = new CappedStream(entry.Open(), limit))
            using (var r = new StreamReader(s))
                return r.ReadToEnd();
        }

        private static string Clean(string s)
            => s == null ? null : Regex.Replace(s, "&[a-z]+;", " ").Trim();

        public string FilamentBrushHex(int n)
        {
            if (FilamentColours.Length == 0) return null;
            return n >= 1 && n <= FilamentColours.Length ? FilamentColours[n - 1] : null;
        }

        public Brush FilamentBrush(int n)
        {
            string hex = FilamentBrushHex(n);
            try { return hex != null && hex.Length > 0 ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)) : Brushes.Silver; }
            catch { return Brushes.Silver; }
        }

        // A true #000000 surface reflects no light, so diffuse-only shading turns
        // it into a flat silhouette. Near-black filaments get a small lift towards
        // grey plus a soft highlight so faces and inner walls stay readable.
        // Brighter colours are returned unchanged, so existing previews keep
        // rendering exactly as before.
        public Material FilamentMaterial(int n)
        {
            var brush = FilamentBrush(n) as SolidColorBrush;
            var colour = brush != null ? brush.Color : Colors.Silver;

            var luminance = (0.2126 * colour.R + 0.7152 * colour.G + 0.0722 * colour.B) / 255.0;
            const double darkLimit = 0.16;
            if (luminance >= darkLimit)
                return new DiffuseMaterial(new SolidColorBrush(colour));

            var strength = 1.0 - luminance / darkLimit;
            var lift = 0.18 * strength;
            var lifted = Color.FromRgb(
                (byte)Math.Round(colour.R + (255 - colour.R) * lift),
                (byte)Math.Round(colour.G + (255 - colour.G) * lift),
                (byte)Math.Round(colour.B + (255 - colour.B) * lift));

            var group = new MaterialGroup();
            group.Children.Add(new DiffuseMaterial(new SolidColorBrush(lifted)));
            group.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(120, 120, 120)), 24));
            return group;
        }

        private sealed class BuildItem
        {
            public int ObjId;
            public Matrix3D Mat;
        }

        // Structure of the main model as collected by the streaming pass.
        private sealed class ModelDocument
        {
            public readonly Dictionary<int, ModelObject> Objects = new Dictionary<int, ModelObject>();
            public readonly List<BuildItem> Items = new List<BuildItem>();
            public readonly List<string> Colours = new List<string>();
            public string Title, Designer;
        }

        private sealed class ModelObject
        {
            public int Id;
            public int Colour;                 // object-level pid/p1, 0 when unset
            public List<ModelComponent> Components;
            public MeshSet Mesh;               // inline geometry, null when the object only references others
        }

        private sealed class ModelComponent
        {
            public int ObjectId;
            public string Path;                // null for a same-file reference
            public Matrix3D Transform;
            public int Colour;                 // component-level pid/p1, 0 when unset
        }

        // Zip entry sizes come from the archive's own directory and can lie. Cap
        // what we read so a crafted package cannot make the preview allocate
        // without bound (decompression bomb).
        private sealed class CappedStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _limit;
            private long _read;

            public CappedStream(Stream inner, long limit)
            {
                _inner = inner;
                _limit = limit;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count == 0) return 0;
                var remaining = _limit - _read;
                if (remaining <= 0)
                {
                    // Sitting exactly at the cap is EOF, not a bomb: only complain
                    // when the entry still has data beyond the limit.
                    if (_inner.Read(buffer, offset, 1) == 0) return 0;
                    throw new InvalidDataException("ZIP entry exceeds the safe size limit.");
                }
                var read = _inner.Read(buffer, offset, (int)Math.Min(count, remaining));
                _read += read;
                return read;
            }

            public override int ReadByte()
            {
                if (_read >= _limit)
                {
                    var probe = _inner.ReadByte();
                    if (probe < 0) return -1;
                    throw new InvalidDataException("ZIP entry exceeds the safe size limit.");
                }
                var b = _inner.ReadByte();
                if (b >= 0) _read++;
                return b;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => _read;
                set => throw new NotSupportedException();
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}

