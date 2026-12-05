using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Windows.Foundation;
using Windows.UI;

namespace Preview.Documents.Slides;

/// <summary>
/// Reads a PowerPoint (.pptx) file into simple drawable shapes: text boxes, pictures,
/// basic shapes, tables and backgrounds, including what the slide inherits from its
/// layout, master and theme. Units are points (1/72 inch).
/// Charts, SmartArt, effects and animations are left out.
/// </summary>
public sealed class PptxDocument : IPagedSource
{
    internal static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    internal static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    internal static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    internal const double EmuPerPoint = 12700;

    private readonly ZipArchive _zip;
    private readonly Dictionary<string, XDocument?> _xml = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _rels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]?> _media = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _slidePaths = [];
    private readonly Slide?[] _slides;
    private XElement? _defaultTextStyle;

    private PptxDocument(ZipArchive zip)
    {
        _zip = zip;
        var pres = GetXml("ppt/presentation.xml") ?? throw new InvalidDataException("presentation.xml이 없어요.");
        var root = pres.Root!;
        var size = root.Element(P + "sldSz");
        Width = Emu(size?.Attribute("cx"), 9144000);
        Height = Emu(size?.Attribute("cy"), 6858000);
        _defaultTextStyle = root.Element(P + "defaultTextStyle");

        var rels = GetRels("ppt/presentation.xml");
        foreach (var id in root.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? [])
        {
            if (id.Attribute(R + "id")?.Value is { } rid && rels.TryGetValue(rid, out var target)) _slidePaths.Add(target);
        }

        _slides = new Slide?[_slidePaths.Count];
    }

    /// <summary>Slide width in points.</summary>
    public double Width { get; }

    /// <summary>Slide height in points.</summary>
    public double Height { get; }

    public int SlideCount => _slidePaths.Count;

    public static PptxDocument Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return new PptxDocument(new ZipArchive(stream, ZipArchiveMode.Read));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Dispose() => _zip.Dispose();

    public byte[]? GetMedia(string partPath)
    {
        lock (_zip)
        {
            if (_media.TryGetValue(partPath, out var cached)) return cached;
            byte[]? data = null;
            if (_zip.GetEntry(partPath) is { } entry && entry.Length < 64 * 1024 * 1024)
            {
                using var s = entry.Open();
                using var ms = new MemoryStream((int)entry.Length);
                s.CopyTo(ms);
                data = ms.ToArray();
            }

            _media[partPath] = data;
            return data;
        }
    }

    public Slide GetSlide(int index)
    {
        lock (_zip)
        {
            return _slides[index] ??= LoadSlide(_slidePaths[index]);
        }
    }

    // ---- Package helpers ---------------------------------------------------

    private XDocument? GetXml(string partPath)
    {
        if (_xml.TryGetValue(partPath, out var doc)) return doc;
        doc = null;
        if (_zip.GetEntry(partPath) is { } entry)
        {
            try
            {
                using var s = entry.Open();
                doc = XDocument.Load(s);
            }
            catch (System.Xml.XmlException)
            {
                doc = null;
            }
        }

        _xml[partPath] = doc;
        return doc;
    }

    /// <summary>Relationship id → absolute part path for a part.</summary>
    private Dictionary<string, string> GetRels(string partPath)
    {
        if (_rels.TryGetValue(partPath, out var map)) return map;
        map = new Dictionary<string, string>(StringComparer.Ordinal);
        string dir = partPath.Contains('/') ? partPath[..partPath.LastIndexOf('/')] : string.Empty;
        string relsPath = (dir.Length > 0 ? dir + "/" : string.Empty) + "_rels/" + partPath[(partPath.LastIndexOf('/') + 1)..] + ".rels";
        if (GetXml(relsPath)?.Root is { } root)
        {
            foreach (var r in root.Elements(Rel + "Relationship"))
            {
                if (r.Attribute("Id")?.Value is not { } id || r.Attribute("Target")?.Value is not { } target) continue;
                if (r.Attribute("TargetMode")?.Value == "External") continue;
                map[id] = ResolvePath(dir, target);
            }
        }

        _rels[partPath] = map;
        return map;
    }

    private static string ResolvePath(string baseDir, string target)
    {
        if (target.StartsWith('/')) return target.TrimStart('/');
        var parts = new List<string>(baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var seg in target.Split('/'))
        {
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (seg != "." && seg.Length > 0) parts.Add(seg);
        }

        return string.Join('/', parts);
    }

    private string? RelTarget(string partPath, string? rid) =>
        rid is not null && GetRels(partPath).TryGetValue(rid, out var t) ? t : null;

    private string? FindRelOfType(string partPath, string typeSuffix)
    {
        string dir = partPath[..partPath.LastIndexOf('/')];
        string relsPath = dir + "/_rels/" + partPath[(partPath.LastIndexOf('/') + 1)..] + ".rels";
        foreach (var r in GetXml(relsPath)?.Root?.Elements(Rel + "Relationship") ?? [])
        {
            if (r.Attribute("Type")?.Value.EndsWith(typeSuffix, StringComparison.Ordinal) == true && r.Attribute("Target")?.Value is { } t)
            {
                return ResolvePath(dir, t);
            }
        }

        return null;
    }

    // ---- Slide loading ---------------------------------------------------------

    /// <summary>Everything one part (slide, layout or master) needs to resolve colors, fonts and pictures.</summary>
    private sealed class PartContext
    {
        public required string Path { get; init; }
        public required XElement Root { get; init; }
        public required Theme Theme { get; init; }
    }

    private Slide LoadSlide(string slidePath)
    {
        var slideRoot = GetXml(slidePath)?.Root ?? throw new InvalidDataException("슬라이드를 읽을 수 없어요.");
        string? layoutPath = FindRelOfType(slidePath, "/slideLayout");
        var layoutRoot = layoutPath is null ? null : GetXml(layoutPath)?.Root;
        string? masterPath = layoutPath is null ? null : FindRelOfType(layoutPath, "/slideMaster");
        var masterRoot = masterPath is null ? null : GetXml(masterPath)?.Root;
        string? themePath = masterPath is null ? null : FindRelOfType(masterPath, "/theme");
        var theme = new Theme(themePath is null ? null : GetXml(themePath)?.Root, masterRoot?.Element(P + "clrMap"));

        var slideCtx = new PartContext { Path = slidePath, Root = slideRoot, Theme = theme };
        var layoutCtx = layoutRoot is null ? null : new PartContext { Path = layoutPath!, Root = layoutRoot, Theme = theme };
        var masterCtx = masterRoot is null ? null : new PartContext { Path = masterPath!, Root = masterRoot, Theme = theme };

        var builder = new SlideBuilder(this, slideCtx, layoutCtx, masterCtx);
        return builder.Build();
    }

    private sealed class SlideBuilder(PptxDocument doc, PartContext slide, PartContext? layout, PartContext? master)
    {
        private readonly List<SlideElement> _elements = [];

        public Slide Build()
        {
            var bg = ReadBackground(slide) ?? (layout is null ? null : ReadBackground(layout)) ?? (master is null ? null : ReadBackground(master));

            bool showMaster = slide.Root.Attribute("showMasterSp")?.Value != "0";
            bool layoutShowsMaster = layout?.Root.Attribute("showMasterSp")?.Value != "0";
            if (showMaster)
            {
                if (master is not null && layoutShowsMaster) AddTree(master, master.Root.Element(P + "cSld")?.Element(P + "spTree"), Transform.Identity, decorationsOnly: true);
                if (layout is not null) AddTree(layout, layout.Root.Element(P + "cSld")?.Element(P + "spTree"), Transform.Identity, decorationsOnly: true);
            }

            AddTree(slide, slide.Root.Element(P + "cSld")?.Element(P + "spTree"), Transform.Identity, decorationsOnly: false);
            return new Slide(bg ?? new Fill { Color = Color.FromArgb(255, 255, 255, 255) }, _elements);
        }

        private Fill? ReadBackground(PartContext ctx)
        {
            var bg = ctx.Root.Element(P + "cSld")?.Element(P + "bg");
            if (bg is null) return null;
            if (bg.Element(P + "bgPr") is { } pr) return ReadFill(ctx, pr, null);
            if (bg.Element(P + "bgRef") is { } bgRef && ctx.Theme.ReadColor(bgRef) is { } c) return new Fill { Color = c };
            return null;
        }

        // ---- Shape tree -----------------------------------------------------

        private void AddTree(PartContext ctx, XElement? tree, Transform tf, bool decorationsOnly)
        {
            if (tree is null) return;
            foreach (var el in tree.Elements())
            {
                var e = el;
                if (e.Name == Mc + "AlternateContent")
                {
                    e = e.Element(Mc + "Fallback")?.Elements().FirstOrDefault() ?? e.Elements(Mc + "Choice").FirstOrDefault()?.Elements().FirstOrDefault();
                    if (e is null) continue;
                }

                try
                {
                    if (e.Name == P + "sp") AddShape(ctx, e, tf, decorationsOnly);
                    else if (e.Name == P + "cxnSp") AddShape(ctx, e, tf, decorationsOnly);
                    else if (e.Name == P + "pic") AddPicture(ctx, e, tf);
                    else if (e.Name == P + "grpSp") AddGroup(ctx, e, tf, decorationsOnly);
                    else if (e.Name == P + "graphicFrame") AddGraphicFrame(ctx, e, tf);
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or NullReferenceException or InvalidOperationException)
                {
                    // One odd shape shouldn't stop the whole slide from drawing.
                }
            }
        }

        private void AddGroup(PartContext ctx, XElement grp, Transform tf, bool decorationsOnly)
        {
            var xfrm = grp.Element(P + "grpSpPr")?.Element(A + "xfrm");
            if (xfrm is null)
            {
                AddTree(ctx, grp, tf, decorationsOnly);
                return;
            }

            var off = xfrm.Element(A + "off");
            var ext = xfrm.Element(A + "ext");
            var chOff = xfrm.Element(A + "chOff");
            var chExt = xfrm.Element(A + "chExt");
            double ox = Emu(off?.Attribute("x")), oy = Emu(off?.Attribute("y"));
            double ex = Emu(ext?.Attribute("cx")), ey = Emu(ext?.Attribute("cy"));
            double cx = Emu(chOff?.Attribute("x")), cy = Emu(chOff?.Attribute("y"));
            double cex = Emu(chExt?.Attribute("cx"), ex * EmuPerPoint), cey = Emu(chExt?.Attribute("cy"), ey * EmuPerPoint);
            double sx = cex > 0 ? ex / cex : 1, sy = cey > 0 ? ey / cey : 1;
            var inner = new Transform(sx, sy, ox - cx * sx, oy - cy * sy);
            AddTree(ctx, grp, tf.Then(inner), decorationsOnly);
        }

        private void AddShape(PartContext ctx, XElement sp, Transform tf, bool decorationsOnly)
        {
            var ph = sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
            if (decorationsOnly && ph is not null) return; // layout/master placeholders are prompts, not content

            var spPr = sp.Element(P + "spPr");
            var phChain = ph is null ? [] : FindPlaceholderChain(ph);

            var xfrm = spPr?.Element(A + "xfrm") ?? phChain.Select(x => x.Element.Element(P + "spPr")?.Element(A + "xfrm")).FirstOrDefault(x => x is not null);
            if (xfrm is null) return;
            var (bounds, rot, flipH, flipV) = ReadXfrm(xfrm, tf);

            var style = sp.Element(P + "style");
            var shape = new ShapeElement
            {
                Bounds = bounds,
                Rotation = rot,
                FlipH = flipH,
                FlipV = flipV,
            };

            ReadGeometry(spPr, shape, phChain);

            // Fill
            shape.Fill = spPr is null ? null : ReadFill(ctx, spPr, style?.Element(A + "fillRef"));
            if (shape.Fill is null && spPr?.Element(A + "noFill") is null && FindFillElement(spPr) is null)
            {
                foreach (var (inheritCtx, inherit) in phChain)
                {
                    if (inherit.Element(P + "spPr") is { } ipr && ReadFill(inheritCtx, ipr, null) is { } f) { shape.Fill = f; break; }
                }
            }

            // Outline
            ReadLine(ctx, spPr?.Element(A + "ln"), style?.Element(A + "lnRef"), shape);

            // Text
            if (sp.Element(P + "txBody") is { } txBody)
            {
                shape.Text = ReadTextBody(ctx, txBody, ph, phChain, style?.Element(A + "fontRef"));
            }

            if (shape.Fill is null && shape.LineColor is null && (shape.Text is null || shape.Text.IsEmpty)) return;
            _elements.Add(shape);
        }

        private void AddPicture(PartContext ctx, XElement pic, Transform tf)
        {
            var xfrm = pic.Element(P + "spPr")?.Element(A + "xfrm");
            if (xfrm is null) return;
            var blip = pic.Element(P + "blipFill")?.Element(A + "blip");
            string? target = doc.RelTarget(ctx.Path, blip?.Attribute(R + "embed")?.Value);
            if (target is null) return;
            var (bounds, rot, flipH, flipV) = ReadXfrm(xfrm, tf);
            var src = pic.Element(P + "blipFill")?.Element(A + "srcRect");
            _elements.Add(new PictureElement
            {
                Bounds = bounds,
                Rotation = rot,
                FlipH = flipH,
                FlipV = flipV,
                MediaPath = target,
                CropLeft = Pct(src?.Attribute("l")),
                CropTop = Pct(src?.Attribute("t")),
                CropRight = Pct(src?.Attribute("r")),
                CropBottom = Pct(src?.Attribute("b")),
                Geometry = pic.Element(P + "spPr")?.Element(A + "prstGeom")?.Attribute("prst")?.Value ?? "rect",
            });
        }

        private void AddGraphicFrame(PartContext ctx, XElement frame, Transform tf)
        {
            var xfrm = frame.Element(P + "xfrm");
            if (xfrm is null) return;
            var (bounds, _, _, _) = ReadXfrm(xfrm, tf);
            var data = frame.Element(A + "graphic")?.Element(A + "graphicData");
            if (data?.Element(A + "tbl") is { } tbl)
            {
                AddTable(ctx, tbl, bounds, tf);
                return;
            }

            // Charts, SmartArt, OLE: show a quiet placeholder so the slide doesn't look broken.
            _elements.Add(new ShapeElement
            {
                Bounds = bounds,
                Fill = new Fill { Color = Color.FromArgb(18, 0, 0, 0) },
                LineColor = Color.FromArgb(60, 0, 0, 0),
                LineWidth = 0.75,
                Text = TextBody.Simple(data?.Element(PptxNames.Chart) is not null ? "차트" : "표시할 수 없는 개체", 12, Color.FromArgb(160, 0, 0, 0)),
            });
        }

        private void AddTable(PartContext ctx, XElement tbl, Rect bounds, Transform tf)
        {
            var cols = tbl.Element(A + "tblGrid")?.Elements(A + "gridCol").Select(c => Emu(c.Attribute("w")) * tf.ScaleX).ToList() ?? [];
            var table = new TableElement { Bounds = bounds, Columns = cols };
            bool firstRow = tbl.Element(A + "tblPr")?.Attribute("firstRow")?.Value is "1" or "true";
            var accent = ctx.Theme.Scheme("accent1") ?? Color.FromArgb(255, 68, 114, 196);
            int r = 0;
            foreach (var tr in tbl.Elements(A + "tr"))
            {
                var row = new TableRow { Height = Emu(tr.Attribute("h")) * tf.ScaleY };
                foreach (var tc in tr.Elements(A + "tc"))
                {
                    var tcPr = tc.Element(A + "tcPr");
                    var cell = new TableCell
                    {
                        GridSpan = int.TryParse(tc.Attribute("gridSpan")?.Value, out var gs) ? gs : 1,
                        RowSpan = int.TryParse(tc.Attribute("rowSpan")?.Value, out var rs) ? rs : 1,
                        Merged = tc.Attribute("hMerge")?.Value is "1" or "true" || tc.Attribute("vMerge")?.Value is "1" or "true",
                        Fill = tcPr is null ? null : ReadFill(ctx, tcPr, null),
                    };
                    if (cell.Fill is null && tcPr?.Element(A + "noFill") is null)
                    {
                        // Approximate the default table style: colored header, light banded body.
                        cell.Fill = new Fill
                        {
                            Color = firstRow && r == 0 ? accent : (r % 2 == 1 ? Mix(accent, 0.2) : Mix(accent, 0.1)),
                        };
                    }

                    Color? defaultText = firstRow && r == 0 && tcPr?.Element(A + "solidFill") is null ? Color.FromArgb(255, 255, 255, 255) : null;
                    if (tc.Element(A + "txBody") is { } body)
                    {
                        cell.Text = ReadTextBody(ctx, body, null, [], null, defaultText, firstRow && r == 0);
                        cell.Text.InsetLeft = Emu(tcPr?.Attribute("marL"), 91440);
                        cell.Text.InsetRight = Emu(tcPr?.Attribute("marR"), 91440);
                        cell.Text.InsetTop = Emu(tcPr?.Attribute("marT"), 45720);
                        cell.Text.InsetBottom = Emu(tcPr?.Attribute("marB"), 45720);
                        cell.Text.Anchor = tcPr?.Attribute("anchor")?.Value switch { "ctr" => TextAnchor.Middle, "b" => TextAnchor.Bottom, _ => TextAnchor.Top };
                    }

                    row.Cells.Add(cell);
                }

                table.Rows.Add(row);
                r++;
            }

            _elements.Add(table);
        }

        private static Color Mix(Color c, double amount) => Color.FromArgb(255,
            (byte)(255 - (255 - c.R) * amount), (byte)(255 - (255 - c.G) * amount), (byte)(255 - (255 - c.B) * amount));

        // ---- Placeholders -------------------------------------------------

        /// <summary>The matching placeholder on the layout, then on the master.</summary>
        private List<(PartContext Ctx, XElement Element)> FindPlaceholderChain(XElement ph)
        {
            var chain = new List<(PartContext, XElement)>();
            string type = ph.Attribute("type")?.Value ?? "body";
            string? idx = ph.Attribute("idx")?.Value;
            if (layout is not null && FindPlaceholder(layout.Root, type, idx) is { } l) chain.Add((layout, l));
            if (master is not null && FindPlaceholder(master.Root, type, null) is { } m) chain.Add((master, m));
            return chain;
        }

        private static XElement? FindPlaceholder(XElement root, string type, string? idx)
        {
            var shapes = root.Element(P + "cSld")?.Element(P + "spTree")?.Descendants(P + "sp").ToList() ?? [];
            XElement? byType = null;
            string normType = NormalizeType(type);
            foreach (var sp in shapes)
            {
                var ph = sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
                if (ph is null) continue;
                string t = ph.Attribute("type")?.Value ?? "body";
                if (idx is not null && ph.Attribute("idx")?.Value == idx && (t == type || NormalizeType(t) == normType || type == "body" || t == "body")) return sp;
                if (byType is null && NormalizeType(t) == normType) byType = sp;
            }

            return byType;
        }

        private static string NormalizeType(string type) => type switch
        {
            "ctrTitle" or "title" => "title",
            "subTitle" or "obj" or "body" => "body",
            _ => type,
        };

        // ---- Geometry, fills and lines --------------------------------------

        private static (Rect Bounds, double Rotation, bool FlipH, bool FlipV) ReadXfrm(XElement xfrm, Transform tf)
        {
            var off = xfrm.Element(A + "off");
            var ext = xfrm.Element(A + "ext");
            var rect = new Rect(Emu(off?.Attribute("x")), Emu(off?.Attribute("y")), Math.Max(0, Emu(ext?.Attribute("cx"))), Math.Max(0, Emu(ext?.Attribute("cy"))));
            double rot = double.TryParse(xfrm.Attribute("rot")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r / 60000.0 : 0;
            return (tf.Apply(rect), rot, xfrm.Attribute("flipH")?.Value is "1" or "true", xfrm.Attribute("flipV")?.Value is "1" or "true");
        }

        private static void ReadGeometry(XElement? spPr, ShapeElement shape, List<(PartContext Ctx, XElement Element)> phChain)
        {
            var prst = spPr?.Element(A + "prstGeom");
            if (prst is not null)
            {
                shape.Geometry = prst.Attribute("prst")?.Value ?? "rect";
                foreach (var gd in prst.Element(A + "avLst")?.Elements(A + "gd") ?? [])
                {
                    if (gd.Attribute("name")?.Value is { } name && gd.Attribute("fmla")?.Value is { } f && f.StartsWith("val ", StringComparison.Ordinal)
                        && double.TryParse(f[4..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    {
                        shape.Adjust[name] = v;
                    }
                }

                return;
            }

            if (spPr?.Element(A + "custGeom") is { } cust)
            {
                shape.Geometry = "custom";
                foreach (var path in cust.Element(A + "pathLst")?.Elements(A + "path") ?? [])
                {
                    var geo = new CustomPath
                    {
                        Width = Num(path.Attribute("w")),
                        Height = Num(path.Attribute("h")),
                        Filled = path.Attribute("fill")?.Value != "none",
                        Stroked = path.Attribute("stroke")?.Value != "0",
                    };
                    foreach (var cmd in path.Elements())
                    {
                        var pts = cmd.Elements(A + "pt").Select(pt => new Point(Num(pt.Attribute("x")), Num(pt.Attribute("y")))).ToArray();
                        switch (cmd.Name.LocalName)
                        {
                            case "moveTo": geo.Commands.Add(new PathCommand('M', pts)); break;
                            case "lnTo": geo.Commands.Add(new PathCommand('L', pts)); break;
                            case "cubicBezTo": geo.Commands.Add(new PathCommand('C', pts)); break;
                            case "quadBezTo": geo.Commands.Add(new PathCommand('Q', pts)); break;
                            case "close": geo.Commands.Add(new PathCommand('Z', [])); break;
                            case "arcTo":
                                geo.Commands.Add(new PathCommand('A', [
                                    new Point(Num(cmd.Attribute("wR")), Num(cmd.Attribute("hR"))),
                                    new Point(Num(cmd.Attribute("stAng")) / 60000.0, Num(cmd.Attribute("swAng")) / 60000.0)]));
                                break;
                        }
                    }

                    shape.Paths.Add(geo);
                }

                return;
            }

            // Placeholders without their own geometry are rectangles.
            shape.Geometry = "rect";
        }

        private static XElement? FindFillElement(XElement? pr) =>
            pr?.Elements().FirstOrDefault(e => e.Name == A + "solidFill" || e.Name == A + "gradFill" || e.Name == A + "blipFill" || e.Name == A + "pattFill" || e.Name == A + "grpFill");

        private Fill? ReadFill(PartContext ctx, XElement pr, XElement? fillRef)
        {
            if (pr.Element(A + "noFill") is not null) return null;
            if (pr.Element(A + "solidFill") is { } solid) return ctx.Theme.ReadColor(solid) is { } c ? new Fill { Color = c } : null;
            if (pr.Element(A + "gradFill") is { } grad)
            {
                var stops = grad.Element(A + "gsLst")?.Elements(A + "gs")
                    .Select(gs => (Pos: Num(gs.Attribute("pos")) / 100000.0, Color: ctx.Theme.ReadColor(gs)))
                    .Where(s => s.Color is not null)
                    .Select(s => (s.Pos, s.Color!.Value))
                    .OrderBy(s => s.Pos)
                    .ToList() ?? [];
                if (stops.Count == 0) return null;
                double angle = Num(grad.Element(A + "lin")?.Attribute("ang")) / 60000.0;
                return new Fill { Color = stops[0].Item2, Gradient = stops, GradientAngle = angle };
            }

            if (pr.Element(A + "blipFill") is { } blipFill)
            {
                string? target = doc.RelTarget(ctx.Path, blipFill.Element(A + "blip")?.Attribute(R + "embed")?.Value);
                return target is null ? null : new Fill { ImagePath = target, Color = Color.FromArgb(0, 0, 0, 0) };
            }

            if (pr.Element(A + "pattFill") is { } patt)
            {
                return ctx.Theme.ReadColor(patt.Element(A + "fgClr")) is { } c ? new Fill { Color = c } : null;
            }

            if (fillRef is not null && Num(fillRef.Attribute("idx")) > 0 && ctx.Theme.ReadColor(fillRef) is { } refColor)
            {
                return new Fill { Color = refColor };
            }

            return null;
        }

        private static void ReadLine(PartContext ctx, XElement? ln, XElement? lnRef, ShapeElement shape)
        {
            if (ln?.Element(A + "noFill") is not null) return;
            Color? color = ln?.Element(A + "solidFill") is { } solid ? ctx.Theme.ReadColor(solid) : null;
            if (color is null && ln?.Element(A + "gradFill")?.Descendants(A + "gs").FirstOrDefault() is { } gs) color = ctx.Theme.ReadColor(gs);
            if (color is null && lnRef is not null && Num(lnRef.Attribute("idx")) > 0) color = ctx.Theme.ReadColor(lnRef);
            if (color is null) return;

            shape.LineColor = color;
            shape.LineWidth = ln?.Attribute("w") is { } w ? Emu(w) : 0.75;
            shape.LineDash = ln?.Element(A + "prstDash")?.Attribute("val")?.Value is { } dash && dash != "solid";
            shape.HeadArrow = ln?.Element(A + "headEnd")?.Attribute("type")?.Value is { } h && h != "none";
            shape.TailArrow = ln?.Element(A + "tailEnd")?.Attribute("type")?.Value is { } t && t != "none";
        }

        // ---- Text -----------------------------------------------------------

        private TextBody ReadTextBody(
            PartContext ctx,
            XElement txBody,
            XElement? ph,
            List<(PartContext Ctx, XElement Element)> phChain,
            XElement? fontRef,
            Color? defaultColor = null,
            bool defaultBold = false)
        {
            var bodyPr = txBody.Element(A + "bodyPr");
            var inheritedBodyPr = phChain.Select(x => x.Element.Element(P + "txBody")?.Element(A + "bodyPr")).Where(b => b is not null).ToList();
            string? BodyAttr(string name) => bodyPr?.Attribute(name)?.Value ?? inheritedBodyPr.Select(b => b!.Attribute(name)?.Value).FirstOrDefault(v => v is not null);

            var body = new TextBody
            {
                InsetLeft = Emu(BodyAttr("lIns"), 91440),
                InsetRight = Emu(BodyAttr("rIns"), 91440),
                InsetTop = Emu(BodyAttr("tIns"), 45720),
                InsetBottom = Emu(BodyAttr("bIns"), 45720),
                Anchor = BodyAttr("anchor") switch { "ctr" => TextAnchor.Middle, "b" => TextAnchor.Bottom, _ => TextAnchor.Top },
                Wrap = BodyAttr("wrap") != "none",
                Vertical = BodyAttr("vert") is "vert" or "eaVert" or "vert270",
            };

            var autofit = bodyPr?.Element(A + "normAutofit");
            double fontScale = autofit?.Attribute("fontScale") is { } fs ? Num(fs) / 100000.0 : 1;
            double spaceReduction = autofit?.Attribute("lnSpcReduction") is { } lr ? Num(lr) / 100000.0 : 0;
            if (fontScale <= 0) fontScale = 1;

            // Where list-level defaults come from, most specific first.
            string type = ph?.Attribute("type")?.Value ?? (ph is null ? "other" : "body");
            var styleSources = new List<(PartContext Ctx, XElement Style)>();
            if (txBody.Element(A + "lstStyle") is { } own) styleSources.Add((ctx, own));
            foreach (var (c, e) in phChain)
            {
                if (e.Element(P + "txBody")?.Element(A + "lstStyle") is { } ls) styleSources.Add((c, ls));
            }

            if (master is not null)
            {
                var txStyles = master.Root.Element(P + "txStyles");
                var category = ph is null ? null : NormalizeType(type) switch
                {
                    "title" => txStyles?.Element(P + "titleStyle"),
                    "body" => txStyles?.Element(P + "bodyStyle"),
                    _ => txStyles?.Element(P + "otherStyle"),
                };
                if (category is not null) styleSources.Add((master, category));
            }

            if (doc._defaultTextStyle is { } def && master is not null) styleSources.Add((master, def));

            Color? refColor = fontRef is null ? null : ctx.Theme.ReadColor(fontRef);
            string? refFont = fontRef?.Attribute("idx")?.Value switch { "major" => "+mj-lt", "minor" => "+mn-lt", _ => null };

            int autoNumber = 0;
            foreach (var p in txBody.Elements(A + "p"))
            {
                var pPr = p.Element(A + "pPr");
                int level = (int)Num(pPr?.Attribute("lvl"));
                string lvlName = $"lvl{level + 1}pPr";
                var levelStyles = styleSources.Select(s => (s.Ctx, Style: s.Style.Element(A + lvlName))).Where(s => s.Style is not null).ToList();

                string? PAttr(string name) => pPr?.Attribute(name)?.Value ?? levelStyles.Select(s => s.Style!.Attribute(name)?.Value).FirstOrDefault(v => v is not null);
                XElement? PElem(XName name) => pPr?.Element(name) ?? levelStyles.Select(s => s.Style!.Element(name)).FirstOrDefault(v => v is not null);

                var para = new TextParagraph
                {
                    Align = PAttr("algn") switch { "ctr" => TextAlign.Center, "r" => TextAlign.Right, "just" or "dist" => TextAlign.Justify, _ => TextAlign.Left },
                    MarginLeft = Emu(PAttr("marL")),
                    Indent = Emu(PAttr("indent")),
                    SpaceBefore = Spacing(PElem(A + "spcBef")),
                    SpaceAfter = Spacing(PElem(A + "spcAft")),
                    LineSpacing = Math.Max(0.5, (LineSpacingPct(PElem(A + "lnSpc")) ?? 1.0) - spaceReduction),
                };

                // Run defaults for this level: paragraph endParaRPr/defRPr, then the inherited level styles.
                var defaults = new List<(PartContext Ctx, XElement RPr)>();
                if (pPr?.Element(A + "defRPr") is { } pdef) defaults.Add((ctx, pdef));
                foreach (var (c, s) in levelStyles)
                {
                    if (s!.Element(A + "defRPr") is { } d) defaults.Add((c, d));
                }

                foreach (var child in p.Elements())
                {
                    if (child.Name == A + "r" || child.Name == A + "fld")
                    {
                        string text = child.Element(A + "t")?.Value ?? string.Empty;
                        para.Runs.Add(ReadRun(ctx, text, child.Element(A + "rPr"), defaults, fontScale, refColor ?? defaultColor, refFont, defaultBold));
                    }
                    else if (child.Name == A + "br")
                    {
                        para.Runs.Add(ReadRun(ctx, "\n", child.Element(A + "rPr"), defaults, fontScale, refColor ?? defaultColor, refFont, defaultBold));
                    }
                }

                // Empty paragraphs still take a line at the end-paragraph size.
                para.EmptySize = ReadRun(ctx, string.Empty, p.Element(A + "endParaRPr"), defaults, fontScale, refColor ?? defaultColor, refFont, defaultBold).Size;

                // Bullets: the paragraph's own setting wins, otherwise the first one the level styles define.
                if (para.Runs.Any(r => r.Text.Trim().Length > 0))
                {
                    static bool IsBullet(XElement e) => e.Name == A + "buNone" || e.Name == A + "buChar" || e.Name == A + "buAutoNum";
                    var bu = pPr?.Elements().FirstOrDefault(IsBullet)
                        ?? levelStyles.Select(s => s.Style!.Elements().FirstOrDefault(IsBullet)).FirstOrDefault(e => e is not null);
                    if (bu?.Name == A + "buChar" && bu.Attribute("char")?.Value is { Length: > 0 } ch)
                    {
                        para.Bullet = MapBulletChar(ch);
                    }
                    else if (bu?.Name == A + "buAutoNum")
                    {
                        autoNumber++;
                        para.Bullet = FormatAutoNumber(bu.Attribute("type")?.Value, autoNumber + (int)Num(bu.Attribute("startAt"), 1) - 1);
                    }

                    if (para.Bullet is not null)
                    {
                        var first = para.Runs.FirstOrDefault(r => r.Text.Length > 0);
                        para.BulletColor = PElem(A + "buClr") is { } buClr ? ctx.Theme.ReadColor(buClr) : first?.Color;
                        double sizePct = PElem(A + "buSzPct")?.Attribute("val") is { } sz ? Num(sz) / 100000.0 : 1;
                        para.BulletSize = (first?.Size ?? para.EmptySize) * sizePct;
                        para.BulletFont = PElem(A + "buFont")?.Attribute("typeface")?.Value is { } bf && !bf.StartsWith('+') && bf is not ("Wingdings" or "Symbol" or "Wingdings 2" or "Wingdings 3") ? bf : null;
                    }
                }

                if (para.Bullet is null) autoNumber = 0;
                body.Paragraphs.Add(para);
            }

            return body;
        }

        private TextRun ReadRun(PartContext ctx, string text, XElement? rPr, List<(PartContext Ctx, XElement RPr)> defaults, double fontScale, Color? fallbackColor, string? fallbackFont, bool defaultBold)
        {
            string? Attr(string name) => rPr?.Attribute(name)?.Value ?? defaults.Select(d => d.RPr.Attribute(name)?.Value).FirstOrDefault(v => v is not null);

            Color? color = null;
            if (rPr?.Element(A + "solidFill") is { } own) color = ctx.Theme.ReadColor(own);
            else if (rPr?.Element(A + "gradFill")?.Descendants(A + "gs").FirstOrDefault() is { } gs) color = ctx.Theme.ReadColor(gs);
            if (color is null && fallbackColor is not null) color = fallbackColor;
            if (color is null)
            {
                foreach (var (c, d) in defaults)
                {
                    if (d.Element(A + "solidFill") is { } f && c.Theme.ReadColor(f) is { } dc) { color = dc; break; }
                }
            }

            string? latin = rPr?.Element(A + "latin")?.Attribute("typeface")?.Value
                ?? rPr?.Element(A + "ea")?.Attribute("typeface")?.Value
                ?? defaults.Select(d => d.RPr.Element(A + "latin")?.Attribute("typeface")?.Value).FirstOrDefault(v => v is not null)
                ?? fallbackFont ?? "+mn-lt";
            string? ea = rPr?.Element(A + "ea")?.Attribute("typeface")?.Value
                ?? defaults.Select(d => d.RPr.Element(A + "ea")?.Attribute("typeface")?.Value).FirstOrDefault(v => v is not null)
                ?? (latin.StartsWith("+mj", StringComparison.Ordinal) ? "+mj-ea" : "+mn-ea");

            double size = (Attr("sz") is { } sz ? Num(sz) / 100.0 : 18) * fontScale;
            string? bold = Attr("b");
            return new TextRun
            {
                Text = Attr("cap") == "all" ? text.ToUpperInvariant() : text,
                Size = Math.Max(1, size),
                Bold = bold is null ? defaultBold : bold is "1" or "true",
                Italic = Attr("i") is "1" or "true",
                Underline = Attr("u") is { } u && u != "none",
                Strike = Attr("strike") is { } s && s != "noStrike",
                Color = color ?? ctx.Theme.Scheme("tx1") ?? Color.FromArgb(255, 0, 0, 0),
                FontFamily = ctx.Theme.ResolveFont(latin),
                EastAsianFontFamily = ctx.Theme.ResolveFont(ea),
                Baseline = Attr("baseline") is { } bl ? Num(bl) / 100000.0 : 0,
            };
        }

        private static string MapBulletChar(string ch) => ch switch
        {
            // Wingdings / Symbol code points that decks use most, mapped to ordinary characters.
            "§" => "■",
            "Ø" => "➢",
            "ü" => "✓",
            "q" => "❑",
            "v" => "❖",
            "n" => "■",
            "l" => "●",
            "o" => "○",
            "\uF0B7" => "•",
            _ => ch,
        };

        private static string FormatAutoNumber(string? type, int n)
        {
            type ??= "arabicPeriod";
            string num = type.StartsWith("alphaLc", StringComparison.Ordinal) ? ((char)('a' + (n - 1) % 26)).ToString()
                : type.StartsWith("alphaUc", StringComparison.Ordinal) ? ((char)('A' + (n - 1) % 26)).ToString()
                : type.StartsWith("romanLc", StringComparison.Ordinal) ? Roman(n).ToLowerInvariant()
                : type.StartsWith("romanUc", StringComparison.Ordinal) ? Roman(n)
                : type.StartsWith("circleNum", StringComparison.Ordinal) && n is >= 1 and <= 20 ? ((char)(0x2460 + n - 1)).ToString()
                : n.ToString(CultureInfo.InvariantCulture);
            if (type.EndsWith("ParenBoth", StringComparison.Ordinal)) return $"({num})";
            if (type.EndsWith("ParenR", StringComparison.Ordinal)) return num + ")";
            if (type.EndsWith("Period", StringComparison.Ordinal)) return num + ".";
            return num;
        }

        private static string Roman(int n)
        {
            var map = new (int, string)[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") };
            var sb = new System.Text.StringBuilder();
            foreach (var (v, s) in map)
            {
                while (n >= v) { sb.Append(s); n -= v; }
            }

            return sb.ToString();
        }

        /// <summary>Paragraph spacing in points; percentages are treated as a share of an 18pt line.</summary>
        private static double Spacing(XElement? spc)
        {
            if (spc?.Element(A + "spcPts")?.Attribute("val") is { } pts) return Num(pts) / 100.0;
            if (spc?.Element(A + "spcPct")?.Attribute("val") is { } pct) return Num(pct) / 100000.0 * 18;
            return 0;
        }

        private static double? LineSpacingPct(XElement? spc) =>
            spc?.Element(A + "spcPct")?.Attribute("val") is { } pct ? Num(pct) / 100000.0 : null;
    }

    // ---- Small parsing helpers ------------------------------------------------------

    internal static double Num(XAttribute? a, double fallback = 0) =>
        a is not null && double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    internal static double Num(string? s, double fallback = 0) =>
        s is not null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    /// <summary>An EMU attribute in points.</summary>
    internal static double Emu(XAttribute? a, double fallbackEmu = 0) => Num(a, fallbackEmu) / EmuPerPoint;

    private static double Emu(string? value, double fallbackEmu = 0) =>
        (value is not null && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallbackEmu) / EmuPerPoint;

    private static double Pct(XAttribute? a) => Num(a) / 100000.0;
}

internal static class PptxNames
{
    public static readonly XName Chart = XName.Get("chart", "http://schemas.openxmlformats.org/drawingml/2006/chart");
}

/// <summary>Maps a group's child coordinates onto the slide: x' = x * ScaleX + OffsetX.</summary>
internal readonly record struct Transform(double ScaleX, double ScaleY, double OffsetX, double OffsetY)
{
    public static Transform Identity => new(1, 1, 0, 0);

    /// <summary>Applies <paramref name="inner"/> first, then this transform.</summary>
    public Transform Then(Transform inner) =>
        new(ScaleX * inner.ScaleX, ScaleY * inner.ScaleY, inner.OffsetX * ScaleX + OffsetX, inner.OffsetY * ScaleY + OffsetY);

    public Rect Apply(Rect r) => new(r.X * ScaleX + OffsetX, r.Y * ScaleY + OffsetY, r.Width * ScaleX, r.Height * ScaleY);
}
