using Delta.SceneModules;
using SN = System.Numerics;

// A module's meshes on the GPU: its labels and boxes, and apart from them the triangles the hand may turn (GaiaTurn).
internal sealed class ModuleSurface(Mesh rest, Mesh? turning, SN.Vector3 centre, float radius) : IDisposable
{
    public Mesh Rest => rest;
    public Mesh? Turning => turning;
    public SN.Vector3 Centre => centre;
    public float Radius => radius;

    public static ModuleSurface Make(Vertex[] all, Func<Vertex[], Mesh> upload)
    {
        var (r, t, c, radius) = SceneModuleGeometry.Split(all);
        var restMesh = upload(r);
        try
        {
            return new(restMesh, t.Length > 0 ? upload(t) : null, c, radius);
        }
        catch
        {
            restMesh.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try { rest.Dispose(); }
        finally { turning?.Dispose(); }
    }
}

internal static class SceneModuleGeometry
{
    public static Vertex[] Compile(ModuleVisual visual, ModulePresentation presentation) => Compile(visual, null, presentation);

    // triangles is the host's checked copy (LoadedSceneModule.RenderTriangles), drawn matte after the boxes and labels.
    public static Vertex[] Compile(ModuleVisual visual, ModuleTriangleVisual? triangles, ModulePresentation presentation)
    {
        if (visual.Boxes.Count > 4096 || visual.Text.Count > 16) throw new InvalidDataException("Module geometry exceeds its budget.");
        List<Vertex> vertices = [];
        // What the labels are written on, as drawn: the module's boxes, then the host's own plates.
        List<(SN.Vector3 Centre, SN.Vector3 Size)> plates = [];
        void Plate(SN.Vector3 centre, SN.Vector3 size, SN.Vector3 color)
        {
            plates.Add((centre, size));
            Boxes.Add(vertices, centre, size, color);
        }

        foreach (var box in visual.Boxes)
        {
            if (!Point(box.Centre) || !Point(box.Size) || box.Size.X <= 0 || box.Size.Y <= 0 || box.Size.Z <= 0 || !Color(box.Color) || box.Material > (uint)Material.Glass)
                throw new InvalidDataException("Invalid module box.");
            plates.Add((box.Centre, box.Size));
            Boxes.Add(vertices, box.Centre, box.Size, new Finish(box.Color, (Material)box.Material));
        }
        foreach (var text in visual.Text)
        {
            // The bridge's state, longer or shorter than the module's own words: levelled on the module's plate.
            var said = GaiaPresence.Bridged(text.Text, presentation.Bridge, presentation.Language, presentation.BridgeSeen);
            Text(vertices, text with { Text = said }, plates, levelled: said != text.Text);
        }

        // This version is read from the code image loaded by the host, not supplied as cosmetic module text.
        var dark = new SN.Vector3(0.055f, 0.045f, 0.08f);
        Plate(new(0.88f, 0.166f, 0.35f), new(0.86f, 0.078f, 0.025f), dark);
        var blue = new SN.Vector3(0.2f, 0.55f, 1f);
        var green = new SN.Vector3(0.2f, 0.9f, 0.4f);
        Boxes.Add(vertices, new(0.49f, 0.166f, 0.37f), new(0.025f), presentation.ActiveSlot == "blue" ? blue : green);
        Text(vertices, new(presentation.ActiveLabel, new(0.90f, 0.169f, 0.368f), 0.73f, new(0.84f, 0.76f, 1f)), plates, 0.080f, levelled: true);
        if (presentation.Available is { } available)
        {
            Plate(new(0.88f, 0.095f, 0.375f), new(0.98f, 0.06f, 0.025f), dark);
            Boxes.Add(vertices, new(0.43f, 0.095f, 0.395f), new(0.022f), presentation.ActiveSlot == "blue" ? green : blue);
            var label = available < presentation.Version
                ? (presentation.Language == "fr" ? $"Revenir à v{available.ToString(2)}" : $"Revert to v{available.ToString(2)}")
                : (presentation.Language == "fr" ? $"Gaia v{available.ToString(2)} disponible" : $"Gaia v{available.ToString(2)} available");
            Text(vertices, new(label, new(0.91f, 0.100f, 0.395f), 0.86f, new(1f, 0.76f, 0.35f)), plates, Row, levelled: true);
        }
        else if (presentation.Error is not null)
        {
            var label = presentation.Language == "fr" ? "Mise à jour refusée" : "Update rejected";
            Text(vertices, new(label, new(0.88f, 0.100f, 0.395f), 0.80f, new(1f, 0.5f, 0.4f)), plates, Row, levelled: true);
        }
        else if (presentation.Retired is { } retired)
        {
            Boxes.Add(vertices, new(0.49f, 0.095f, 0.395f), new(0.022f), presentation.ActiveSlot == "blue" ? green : blue);
            var label = presentation.Language == "fr" ? $"v{retired.ToString(2)} retirée" : $"v{retired.ToString(2)} retired";
            Text(vertices, new(label, new(0.91f, 0.100f, 0.395f), 0.60f, new(0.6f)), plates, Row, levelled: true);
        }
        var preparation = presentation.PreparationLines;
        if (preparation.Length > 0)
        {
            var height = 0.48f + Math.Max(0, preparation.Length - 6) * 0.07f;
            Plate(new(0.82f, 1.49f - height / 2, 0.35f), new(1.18f, height, 0.025f), dark);
            for (var line = 0; line < preparation.Length; line++)
            {
                var width = Math.Min(1.08f, preparation[line].Length * 0.028f);
                Text(vertices, new(preparation[line], new(0.28f + width / 2, 1.43f - 0.07f * line, 0.37f), width, new(0.84f, 0.78f, 1f)), plates);
            }
        }
        if (triangles is not null) Triangles(vertices, triangles);
        return vertices.ToArray();
    }

    // The module's triangles painted with an image (Gaia's planet) apart from the rest, so that the host can turn them by
    // hand (GaiaTurn); their centre and radius. Without such triangles Turning is empty.
    public static (Vertex[] Others, Vertex[] Turning, SN.Vector3 Centre, float Radius) Split(Vertex[] all)
    {
        var turning = all.Where(v => v.Material == Material.Imaged).ToArray();
        var rest = all.Where(v => v.Material != Material.Imaged).ToArray();
        if (turning.Length == 0) return (rest, turning, default, 0f);
        var (lo, hi) = (turning[0].Pos, turning[0].Pos);
        foreach (var v in turning)
        {
            lo = SN.Vector3.Min(lo, v.Pos);
            hi = SN.Vector3.Max(hi, v.Pos);
        }

        return (rest, turning, (lo + hi) / 2, (hi.X - lo.X) / 2);
    }

    // The images the host holds for module triangles, by name, each its first layer in the Low shader's globe images
    // (Material.Imaged); set once they are loaded. A name it does not hold leaves those triangles in their colours.
    public static IReadOnlyDictionary<string, int> Images { get; set; } = new Dictionary<string, int>();

    // A triangle has no face edge to round: Edge (0, 0, 1, 1) keeps the Low shader's lean at zero, and the tangent, one of
    // the triangle's sides, is never parallel to its normals, so the shader's normalize stays defined. A triangle painted
    // with an image carries its corner's place on it in Edge instead, (u, v, the image's first layer, 0).
    private static void Triangles(List<Vertex> vertices, ModuleTriangleVisual triangles)
    {
        if (triangles.Triangles.Count > ModuleTriangleValidation.MaxTriangles) throw new InvalidDataException("Module triangles exceed their budget.");
        var flat = new SN.Vector4(0f, 0f, 1f, 1f);
        var uvs = triangles.Image is { } image && Images.TryGetValue(image.Name, out var layer) ? (image.Uvs, Layer: layer) : default;
        vertices.EnsureCapacity(vertices.Count + (3 * triangles.Triangles.Count));
        for (var i = 0; i < triangles.Triangles.Count; i++)
        {
            var t = triangles.Triangles[i];
            var tangent = SN.Vector3.Normalize(t.B.Position - t.A.Position);
            if (uvs.Uvs is not null && i < uvs.Uvs.Count)
            {
                var uv = uvs.Uvs[i];
                vertices.Add(new Vertex(t.A.Position, t.A.Normal, t.A.Color, Material.Imaged, tangent, new(uv.A, uvs.Layer, 0f)));
                vertices.Add(new Vertex(t.B.Position, t.B.Normal, t.B.Color, Material.Imaged, tangent, new(uv.B, uvs.Layer, 0f)));
                vertices.Add(new Vertex(t.C.Position, t.C.Normal, t.C.Color, Material.Imaged, tangent, new(uv.C, uvs.Layer, 0f)));
                continue;
            }

            foreach (var v in (ReadOnlySpan<ModuleVertex>)[t.A, t.B, t.C])
                vertices.Add(new Vertex(v.Position, v.Normal, v.Color, Material.Matte, tangent, flat));
        }
    }

    // The height of a line on the version's lower row, whose plate is 0.060 m high, its letters about half of it. By its
    // width alone, a text as short as "Revert to v1.0" came out twice as high as its plate, over the row above. Whatever
    // the line, its ink stands midway in the plate, and ends within it (Lettering).
    private const float Row = 0.070f;

    private static void Text(List<Vertex> vertices, ModuleText text, List<(SN.Vector3 Centre, SN.Vector3 Size)> plates, float height = float.PositiveInfinity, bool levelled = false)
    {
        if (text.Text.Length is < 1 or > 128 || text.Text.Any(char.IsControl) || !Point(text.Centre) || !float.IsFinite(text.Width) || text.Width is < 0.02f or > 2f || !Color(text.Color))
            throw new InvalidDataException("Invalid module label.");
        var (up, down) = Lettering.Room(text.Centre, text.Width, plates, []);
        GaiaPresence.Letter(vertices, text.Text, text.Centre, text.Width, new Finish(text.Color, Material.Matte), height: height, up: up, down: down, levelled: levelled);
    }

    // The labels as they are drawn, corner by corner, in the font the window has: for each of the bridge's states, version
    // rows and languages, every letter in front of its plate, facing the hall, and within the plate's edges. On Windows
    // that is Segoe UI, so this check, not an estimate of its widths, says that a label fits.
    public static void SelfTest(Action<bool, string> check)
    {
        SN.Vector3 violet = new(0.84f, 0.76f, 1f), amber = new(1f, 0.76f, 0.35f), grey = new(0.6f), red = new(1f, 0.5f, 0.4f), pale = new(0.82f, 0.87f, 0.91f), dark = new(0.055f, 0.045f, 0.08f);
        (SN.Vector3 At, SN.Vector3 Size) active = (new(0.88f, 0.166f, 0.35f), new(0.86f, 0.078f, 0.025f)), lower = (new(0.88f, 0.095f, 0.375f), new(0.98f, 0.06f, 0.025f)), status = (new(0.88f, 0.27f, 0.32f), new(0.86f, 0.12f, 0.025f));
        var tightest = (Room: float.PositiveInfinity, Label: "");
        var tested = 0;
        // Why the letters of one colour are not where they should be, or null. Left: what stands on the plate before them.
        string? Wrong(Vertex[] all, SN.Vector3 color, (SN.Vector3 At, SN.Vector3 Size) plate, float left, string label)
        {
            tested++;
            var letters = all.Where(v => v.Edge == new SN.Vector4(0f, 0f, 1f, 1f) && SN.Vector3.Distance(v.Color, color) < 1e-4f).ToArray();
            if (letters.Length < 60) return $"« {label} » is not lettered";
            var (half, face) = (plate.Size / 2, plate.At.Z + (plate.Size.Z / 2));
            for (var i = 0; i < letters.Length; i += 3)
            {
                var across = SN.Vector3.Cross(letters[i + 1].Pos - letters[i].Pos, letters[i + 2].Pos - letters[i].Pos);
                if (!(across.Z > 0f) || MathF.Abs(across.X) + MathF.Abs(across.Y) > across.Z * 1e-3f || letters[i].Normal.Z <= 0.5f) return $"« {label} » has a triangle that does not face the hall";
            }

            var (low, high) = (letters.Min(v => v.Pos.Y) - (plate.At.Y - half.Y), plate.At.Y + half.Y - letters.Max(v => v.Pos.Y));
            var room = MathF.Min(low, high);
            if (room < tightest.Room) tightest = (room, label);
            if (room < Lettering.Margin - 1e-4f) return $"« {label} » leaves {low * 1000:F1} mm under it and {high * 1000:F1} mm above it";
            if (letters.Min(v => v.Pos.X) < left + 0.004f || letters.Max(v => v.Pos.X) > plate.At.X + half.X - 0.004f) return $"« {label} » is wider than its plate";
            return letters.All(v => v.Pos.Z > face + 0.0005f && v.Pos.Z < face + 0.02f) ? null : $"« {label} » is not just in front of its plate";
        }

        List<string> wrong = [];
        void Take(string? why) { if (why is not null) wrong.Add(why); }
        foreach (var language in new[] { "en", "fr" })
        {
            var evening = new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.FromHours(-5));
            foreach (var bridge in GaiaPresence.Bridges)
            foreach (var seen in new[] { 0L, evening.AddMinutes(-11).ToUnixTimeSeconds(), evening.AddDays(-1).ToUnixTimeSeconds() })
            {
                var said = GaiaPresence.Seen(seen, evening, language);
                ModuleVisual placard = new([new(status.At, status.Size, dark)], [new(language == "fr" ? "Gaia - non raccordée" : "Gaia - disconnected", new(0.88f, 0.27f, 0.337f), 0.78f, pale)]);
                Take(Wrong(Compile(placard, new(new(1, 3), null, language, null) { Bridge = bridge, BridgeSeen = said }), pale, status, status.At.X - (status.Size.X / 2), GaiaPresence.Bridged("Gaia - disconnected", bridge, language, said)));
            }

            ModuleVisual none = new([], []);
            foreach (var version in new[] { new Version(1, 3), new Version(1, 11), new Version(10, 12) })
            foreach (var other in new[] { new Version(1, 0), new Version(1, 4), new Version(11, 12) })
            foreach (var validated in new[] { false, true })
            {
                ModulePresentation shown = new(version, other, language, null) { Validated = validated };
                var all = Compile(none, shown);
                Take(Wrong(all, violet, active, 0.49f + 0.0125f, shown.ActiveLabel));
                Take(Wrong(all, amber, lower, 0.43f + 0.011f, $"{language}: v{other.ToString(2)} beside v{version.ToString(2)}"));
            }
        }

        check(wrong.Count == 0, $"{tested} labels, in both languages: every letter faces the hall, in front of its plate and within it; the tightest is « {tightest.Label} », {tightest.Room * 1000:F1} mm from an edge{string.Concat(wrong.Take(4).Select(w => "; " + w))}");

        // Upright and not mirrored: an L has its stem on the left and its foot at the bottom.
        var ell = Lettering.Quads("L", default, 0.1f) ?? [];
        check(ell.Count > 0 && ell.MaxBy(q => q.C.Y) is var stem && ell.MinBy(q => q.A.Y) is var foot && ell.Min(q => q.A.X) == stem.A.X && stem.B.X < foot.B.X && foot.B.X == ell.Max(q => q.B.X), "a letter stands upright, and reads from the left");

        // The room a label has: its plate's, not a box's beside or before it, and half way to the next line.
        var room = Lettering.Room(new(0f, 0.01f, 0.01f), 0.2f, [(default, new(0.3f, 0.1f, 0.01f)), (new(0f, 0f, 0.1f), new(0.3f, 0.02f, 0.01f)), (new(1f, 0f, 0f), new(0.3f, 0.04f, 0.012f))], [(new(0f, 0.01f, 0.01f), 0.2f), (new(0f, -0.03f, 0.01f), 0.2f), (new(0.9f, 0.012f, 0.01f), 0.2f)]);
        check(MathF.Abs(room.Up - 0.037f) < 1e-5f && MathF.Abs(room.Down - 0.02f) < 1e-5f && Lettering.Room(default, 0.2f, [], []) is { Up: float.PositiveInfinity, Down: float.PositiveInfinity }, $"a label's room ends at its plate's edge and half way to the next line ({room.Up:F4}, {room.Down:F4})");
    }

    private static bool Point(SN.Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z) && Math.Abs(p.X) < 16 && Math.Abs(p.Y) < 16 && Math.Abs(p.Z) < 16;
    private static bool Color(SN.Vector3 p) => Point(p) && p.X is >= 0 and <= 1 && p.Y is >= 0 and <= 1 && p.Z is >= 0 and <= 1;
}
